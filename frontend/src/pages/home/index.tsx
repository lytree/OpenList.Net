import { defineComponent, computed, nextTick, onUnmounted, ref, watch } from "vue"
import { useRouter } from "vue-router"
import {
  UiAlert,
  UiBreadcrumb,
  UiBreadcrumbItem,
  UiButton,
  UiCard,
  UiCheckbox,
  UiDropdown,
  UiDropdownItem,
  UiDropdownMenu,
  UiEmpty,
  UiIcon,
  UiInput,
  UiSelect,
  UiSelectOption,
  UiSpace,
  UiTag,
  UiToggleGroup,
  UiToggleGroupItem,
  UiTooltip,
  confirm,
  prompt,
  toast,
} from "~/ui"
import { VexTable, VexColumn } from "~/components/table"
import {
  ArrowLeft,
  ArrowRight,
  Close,
  Delete,
  Download,
  Edit,
  Plus,
  Menu,
  Picture,
  List,
  DocumentCopy,
  Folder,
  FolderAdd,
  FolderOpened,
  MoreFilled,
  Refresh,
  Search,
  Sort,
  SortDown,
  SortUp,
  Upload,
} from "~/ui/icons"
import { useFileList, type SortKey } from "~/composables/useFileList"
import { useFileOps } from "~/composables/useFileOps"
import { useShortcuts } from "~/composables/useShortcuts"
import { useViewLayout, VIEW_MODES, type ViewMode } from "~/composables/useViewLayout"
import FolderPickerDialog from "~/components/FolderPickerDialog"

import FileName from "./FileName"
import FileContextMenu, { type ContextMenuItem } from "~/components/FileContextMenu"
import FileGridView from "~/pages/home/GridView"
import FileListRows from "~/pages/home/ListRows"
import ThumbIcon from "~/components/ThumbIcon"
import { rowActionsFor, type RowAction } from "~/pages/home/rowActions"
import { useIsPhone } from "~/composables/useIsPhone"
import FilePager from "~/pages/home/Pager"
import ToolbarDialogs, { type DialogKey } from "~/pages/home/toolbar/ToolbarDialogs"
import { isArchiveName } from "~/utils/archive"
import { isTorrentName, parseTorrent, torrentMagnet } from "~/utils/torrent"
import { onEvent } from "~/utils/bus"
import ReadmeCard from "~/pages/home/ReadmeCard"
import AnnouncementCard from "~/pages/home/AnnouncementCard"
import { useSettingsStore } from "~/stores/settings"
import UploadPanel from "~/pages/home/upload/UploadPanel"
import { PreviewHost } from "~/pages/home/previews"
import { humanSize, formatTime } from "~/utils/format"
import { downloadLink, thunderLink } from "~/utils/link"
import { pathDir, pathSegments } from "~/utils/path"
import { useUserStore } from "~/stores/user"
import { mediaQueryFileLinks, type MediaAssociationLink as Link } from "~/api/media/association"
import { getToken } from "~/api/client"
import FileAssociationPicker from "./FileAssociationPicker"
import { associationAction, collectAssociations, currentAssociation, type AssociationMode } from "./mediaAssociationChoices"
import { stageMediaManagement, clearMediaManagement } from "~/composables/mediaManagementIntent"
import { mediaSearchLocation } from "~/utils/mediaLinks"
import { t } from "~/i18n"
import type { Obj } from "~/api/types"

/**
 * 文件浏览器（M1 第二片）。
 *
 * 本片范围：导航/列表/排序/密码门 + 操作集（新建/重命名/移动/复制/删除、
 * 多选批量、行内操作菜单）。上传与打包下载按方案第 10 节顺序后续补。
 */
export default defineComponent({
  name: "HomePage",
  setup() {
    const router = useRouter()
    const files = useFileList()
    const ops = useFileOps(files)
    const settings = useSettingsStore()
    const user = useUserStore()
    const showMedia = ref(localStorage.getItem("files.showMedia") === "1")
    const associations = ref(new Map<string, Link[]>())
    const handoffBusy = ref(false)
    const linkFailed = ref(false)
    const associationChoice = ref<{ obj: Obj; path: string; links: Link[]; mode: AssociationMode; ticket: number; token: string }>()
    const linksFor = (obj: Obj) => associations.value.get(files.objPath(obj)) ?? []
    const canDisplay = (obj: Obj) => !obj.is_dir && user.isLogin && writable.value
    function mediaLabel(obj:Obj) {
      const hits = linksFor(obj)
      if (!hits.length) return ""
      if (hits.length > 1) return t("fileAssociations.count", { count: hits.length })
      const hit = hits[0]!
      if (hit.hidden) return t("ops.restore_display")
      return hit.missing ? t("media.missing_file") : t("ops.displayed") + " · " + hit.title
    }
    const displayPending = new Set<number>()
    function displayAction(obj: Obj) {
      const hits = linksFor(obj)
      if (!hits.length || !canDisplay(obj)) return ""
      if (hits.length > 1) return t("fileAssociations.choose_display")
      return t(hits[0]!.hidden ? "ops.restore_display" : "ops.hide_display")
    }
    async function displayExact(obj: Obj, hit: Link) {
      if (!canDisplay(obj) || displayPending.has(hit.fileId)) return
      displayPending.add(hit.fileId)
      try {
        stageMediaManagement({ kind: "display", link: { ...hit }, returnTo: router.currentRoute.value.fullPath })
        if (await router.push({ name: "manage-media-import" })) clearMediaManagement()
      } finally { displayPending.delete(hit.fileId) }
    }
    function actOnAssociation(obj: Obj, selected: Link, mode: AssociationMode) {
      const hit = currentAssociation(linksFor(obj), selected)
      if (!hit) return
      const action = associationAction(hit, mode, canDisplay(obj))
      if (action === "display") return void displayExact(obj, hit)
      if (action === "open") {
        rememberRow(obj)
        void router.push({name:"media-item", params:{id:hit.itemId}, query:{focus:hit.fileId}})
      }
    }
    function pickAssociation(obj: Obj, mode: AssociationMode) {
      const hits = linksFor(obj)
      if (!hits.length || mode === "display" && !canDisplay(obj)) return
      if (hits.length === 1) return actOnAssociation(obj, hits[0]!, mode)
      associationChoice.value = { obj, path: files.objPath(obj), links: hits.map(link => ({ ...link })),
        mode, ticket: linkTicket, token: getToken() }
    }
    function chooseAssociation(selected: Link) {
      const choice = associationChoice.value
      associationChoice.value = undefined
      if (!choice || choice.ticket !== linkTicket || choice.token !== getToken() ||
        files.objPath(choice.obj) !== choice.path || !user.isLogin || !showMedia.value) return
      actOnAssociation(choice.obj, selected, choice.mode)
    }
    function toggleDisplay(obj: Obj) { pickAssociation(obj, "display") }
    function openMedia(obj: Obj) { pickAssociation(obj, "open") }
    function focused(obj:Obj) { return router.currentRoute.value.query.focus === files.objPath(obj) }
    let linkTicket = 0
    async function links() {
      const ticket = ++linkTicket, token = getToken()
      associationChoice.value = undefined
      linkFailed.value = false
      associations.value = new Map()
      if (!showMedia.value || !user.isLogin) return
      const paths = [...new Set(files.viewObjs.value.filter(o => !o.is_dir).map(o => files.objPath(o)))]
      for (let i = 0; i < paths.length; i += 100) {
        const batch = paths.slice(i, i + 100)
        const result = await mediaQueryFileLinks(batch).catch(() => null)
        if (ticket !== linkTicket || token !== getToken()) return
        if (!result || result.code !== 200) { linkFailed.value = true; continue }
        const grouped = collectAssociations(batch, result.data ?? [])
        for (const [path, hits] of grouped) associations.value.set(path, hits)
      }
    }
    watch([showMedia, files.viewObjs, () => user.isLogin, getToken], () => void links(), { immediate: true })
    onUnmounted(() => { linkTicket++; associationChoice.value = undefined })
    function batchAction(label: string, Icon: typeof Plus, run: () => void, disabled = false, danger = false) {
      return <UiTooltip content={label} placement="top">
        <button type="button" class={["ol-batch-action", danger && "is-danger"]}
          aria-label={label} disabled={disabled} onClick={run}>
          <UiIcon><Icon /></UiIcon>
        </button>
      </UiTooltip>
    }

    async function addSelection() {
      if (ops.selected.value.some(o => o.is_dir)) return toast.warning(t("ops.files_only"))
      const paths = ops.selected.value.map(o => files.objPath(o))
      if (!paths.length || paths.length > 100) return toast.warning(t("media.flow.limit"))
      if (handoffBusy.value) return
      handoffBusy.value = true
      stageMediaManagement({ kind: "import", paths, returnTo: router.currentRoute.value.fullPath })
      try { if (await router.push({ name: "manage-media-import" })) clearMediaManagement() }
      finally { handoffBusy.value = false }
    }

    /**
     * 打包下载总开关（设置项 `package_download`，种子默认开启 —— 接线前入口恒在，
     * 默认关会让人以为功能没了）。
     * 关闭时右键菜单与批量操作条都不出现入口 —— 打包是纯浏览器端行为（streamsaver），
     * 后端没有可拦的端点，所以这个开关只能在前端生效。
     */
    const packageDownloadEnabled = computed(() => settings.getBool("package_download"))
    const passwordInput = ref("")
    const { mode } = useViewLayout()

    /**
     * 手机断点内列表模式换成卡片行：表格四列在 390px 下必然横向溢出。
     * 这是「换结构」而不是「改尺寸」，所以由 JS 决定而不是纯 CSS。
     */
    const isPhone = useIsPhone()

    /** FolderPicker 的用途：move / copy；null 表示关着。 */
    const pickerMode = ref<"move" | "copy" | null>(null)

    /** VexTable 实例：Ctrl+A 走 toggleAllSelection；切回列表视图时恢复勾选。 */
    const tableRef = ref<{
      toggleAllSelection: () => void
      toggleRowSelection: (row: Obj, selected?: boolean) => void
      clearSelection: () => void
    } | null>(null)

    /** 前端内存「剪贴板」：Ctrl+C/X 存放，Ctrl+V 粘贴到当前目录。 */
    const clipboard = ref<{ mode: "copy" | "move"; objs: Obj[] } | null>(null)

    /** 右键菜单：null 表示关着。 */
    const ctxMenu = ref<{ x: number; y: number; items: ContextMenuItem[] } | null>(null)

    function objPath(obj: Obj) {
      return files.objPath(obj)
    }

    /** 搜索结果的父目录；普通当前目录行不展示这一列。 */
    function resultDirectory(obj: Obj) {
      return obj.parent || (obj.path ? pathDir(obj.path) : files.path.value)
    }

    function copyObjLink(obj: Obj) {
      return copyRawUrl(downloadLink(objPath(obj), obj.sign))
    }

    /** 把直链交给本机迅雷：`thunder://` 会触发浏览器的外部协议处理器。 */
    function openWithThunder(obj: Obj) {
      window.location.href = thunderLink(downloadLink(objPath(obj), obj.sign))
      toast.info(t("home.toolbar.thunder_hint"))
    }

    let previewOrigin: (ReturnType<typeof files.rememberOrigin> & {
      y: number; names: Set<string>; target: string
    }) | undefined
    function rememberRow(obj: Obj) {
        previewOrigin = { ...files.rememberOrigin(), y: window.scrollY, target: files.objPath(obj),
          names: new Set(files.filtering.value ? [] : ops.selected.value.map(row => row.name)) }
        // 预览期间刷新也能通过浏览器后退恢复，记录只属于当前目录的历史条目。
        try {
          history.replaceState({ ...history.state, fileOrigin: previewOrigin }, "")
        } catch {
          // 浏览器限制历史记录大小时，仍保留本页内存中的快照。
        }
    }
    function openObj(obj: Obj) {
      if (!obj.is_dir || files.filtering.value) rememberRow(obj)
      // 目录进列表，文件进预览页（`?path=/a/b.txt` 由 useFileList 判定为文件态）。
      // 不再 window.open 直链：「打开」应该停在应用内，下载另有入口。
      void files.open(obj)
    }

    /** 行右键菜单：打开/下载/复制直链/打包 + 写操作（按权限与文件类型显隐）。 */
    function rowMenuItems(obj: Obj): ContextMenuItem[] {
      const items: ContextMenuItem[] = [
        { key: "open", label: t("ops.open"), handler: () => openObj(obj) },
        {
          key: "search_media",
          label: t("media.search_in_media"),
          handler: () => void router.push(mediaSearchLocation(obj.name)),
        },
      ]
      const label = displayAction(obj)
      if (label) items.push({ key: "display", label, handler: () => void toggleDisplay(obj) })
      if (!obj.is_dir) {
        items.push(
          {
            key: "download",
            label: t("home.toolbar.download"),
            handler: () => window.open(downloadLink(objPath(obj), obj.sign), "_blank", "noopener"),
          },
          { key: "copy_link", label: t("home.toolbar.copy_link"), handler: () => void copyObjLink(obj) },
          { key: "thunder", label: t("home.toolbar.thunder_download"), handler: () => openWithThunder(obj) },
        )
        if (packageDownloadEnabled.value) {
          items.push({ key: "package", label: "打包下载", handler: () => openDialog("package-download", [obj]) })
        }
        if (isArchiveName(obj.name)) {
          items.push({ key: "decompress", label: "解压", handler: () => openDialog("decompress", [obj]) })
        }
      } else {
        if (packageDownloadEnabled.value) {
          items.push({ key: "package", label: "打包下载", handler: () => openDialog("package-download", [obj]) })
        }
      }
      if (canManageResults.value) {
        items.push(
          { key: "rename", label: t("ops.rename"), divided: true, handler: () => void promptRename(obj) },
          { key: "move", label: t("ops.move_to"), handler: () => openPicker("move", [obj]) },
          { key: "copy", label: t("ops.copy_to"), handler: () => openPicker("copy", [obj]) },
        )
        if (obj.is_dir) {
          items.push({
            key: "recursive_move",
            label: "递归移动",
            handler: () => openDialog("recursive-move", [obj]),
          })
        }
        items.push({ key: "delete", label: t("ops.delete"), danger: true, handler: () => void confirmRemove([obj]) })
      } else if (obj.path && resultDirectory(obj) !== files.path.value) {
        items.push({
          key: "open_location",
          label: t("home.search.open_location"),
          divided: true,
          handler: () => void files.go(resultDirectory(obj)),
        })
      }
      return items
    }

    /** 空白处右键菜单：新建/上传/全选/粘贴/刷新。 */
    function blankMenuItems(): ContextMenuItem[] {
      const items: ContextMenuItem[] = [
        { key: "refresh", label: t("global.refresh"), handler: () => void files.refresh() },
        { key: "select_all", label: t("home.toolbar.select_all"), handler: () => tableRef.value?.toggleAllSelection() },
      ]
      if (writable.value && !files.filtering.value) {
        items.unshift(
          { key: "mkdir", label: t("ops.new_folder"), handler: () => void promptMkdir() },
          { key: "new_file", label: "新建文件", handler: () => openDialog("new-file") },
          ...(files.canUpload.value ? [{ key: "upload", label: t("home.upload.upload_files"), handler: () => (uploadVisible.value = true) }] : []),
          { key: "offline_download", label: "离线下载", handler: () => openDialog("offline-download") },
          { key: "remove_empty_dir", label: "删除空目录", handler: () => openDialog("remove-empty-dir") },
        )
      }
      if (clipboard.value && writable.value && !files.filtering.value) {
        items.splice(2, 0, {
          key: "paste",
          label: `${t("global.paste")} (${clipboard.value.objs.length})`,
          handler: () => void pasteClipboard(),
        })
      }
      return items
    }

    function openRowCtx(obj: Obj, e: MouseEvent) {
      e.preventDefault()
      e.stopPropagation()
      ctxMenu.value = { x: e.clientX, y: e.clientY, items: rowMenuItems(obj) }
    }

    function openBlankCtx(e: MouseEvent) {
      if (files.state.value !== "folder") return
      e.preventDefault()
      ctxMenu.value = { x: e.clientX, y: e.clientY, items: blankMenuItems() }
    }

    /** Ctrl+V：把剪贴板内容复制/移动到当前目录。 */
    async function pasteClipboard() {
      const cb = clipboard.value
      if (!cb || !writable.value || cb.objs.length === 0) return
      clipboard.value = null
      if (cb.mode === "move") await ops.move(cb.objs, files.path.value)
      else await ops.copy(cb.objs, files.path.value)
    }

    useShortcuts({
      onSelectAll: () => {
        if (files.state.value !== "folder" || files.filtering.value) return
        // 列表交给 VexTable（保证勾选框同步）；网格与手机卡片行没有表格实例，直接写选择数组。
        if (mode.value === "list" && !isPhone.value) tableRef.value?.toggleAllSelection()
        else ops.selected.value = [...files.viewObjs.value]
      },
      onDelete: () => {
        if (canManageResults.value && ops.selected.value.length > 0) void confirmRemove(ops.selected.value)
      },
      onRename: () => {
        if (canManageResults.value && ops.selected.value.length === 1) void promptRename(ops.selected.value[0])
      },
      onCopy: () => {
        if (!files.filtering.value && ops.selected.value.length > 0) clipboard.value = { mode: "copy", objs: [...ops.selected.value] }
      },
      onCut: () => {
        if (canManageResults.value && ops.selected.value.length > 0) clipboard.value = { mode: "move", objs: [...ops.selected.value] }
      },
      onPaste: () => {
        if (canManageResults.value) void pasteClipboard()
      },
      onEscape: () => {
        if (ops.selected.value.length > 0) {
          // 走表格的 clearSelection 让勾选框与状态同步；网格视图直接清数组。
          if (mode.value === "list" && !isPhone.value) tableRef.value?.clearSelection()
          ops.selected.value = []
        } else clipboard.value = null
      },
    })

    /** 上传面板开关；关面板时若有成功上传则刷新列表。 */
    const uploadVisible = ref(false)
    watch(files.path, () => { uploadVisible.value = false })
    const uploadedDuringSession = ref(false)
    function onUploadVisibleChange(v: boolean) {
      uploadVisible.value = v
      if (!v && uploadedDuringSession.value) {
        uploadedDuringSession.value = false
        void files.refresh()
      }
    }

    /** 工具栏对话框：同一时刻只开一个，`targets` 是发起时的选择快照。 */
    const activeDialog = ref<DialogKey | null>(null)
    const dialogTargets = ref<Obj[]>([])
    /** 预填给对话框的内容（目前只有离线下载的链接框用）。 */
    const dialogUrls = ref<string[]>([])

    function openDialog(key: DialogKey, targets: Obj[] = [], urls: string[] = []) {
      dialogTargets.value = [...targets]
      dialogUrls.value = [...urls]
      activeDialog.value = key
    }

    /**
     * 预览器（种子预览）里的「离线下载」：把磁力链接递过来，由页面打开的对话框负责
     * 选工具/策略。预览器自己不该复制一份离线下载表单。
     */
    const offOfflineDownload = onEvent("offline-download", ({ urls }) => {
      openDialog("offline-download", [], urls)
    })
    onUnmounted(offOfflineDownload)

    function closeDialog() {
      activeDialog.value = null
    }

    /** 写完数据的操作统一刷新列表（force 穿透后端目录缓存）。 */
    function onDialogDone() {
      activeDialog.value = null
      void files.refresh()
    }

    /**
     * 把 .torrent 拖进列表区 → 本地解析出磁力 → 直接开离线下载对话框。
     *
     * 为什么不走「先上传再点开预览再点离线下载」：种子的用途就是喂给下载器，
     * 多存一份到网盘反而是垃圾。解析在本地完成，连上传流量都省了。
     *
     * 混入非种子文件时**整批拒绝**并提示，而不是只处理种子 —— 用户拖一堆文件
     * 进来通常是想上传，悄悄吞掉其中一部分比明确拒绝更糟。
     */
    async function onDropFiles(event: DragEvent) {
      event.preventDefault()
      const dropped = Array.from(event.dataTransfer?.files ?? [])
      if (dropped.length === 0) return // 拖的是目录：浏览器不会给 files，交给默认行为
      if (!dropped.every((file) => isTorrentName(file.name))) {
        toast.warning(t("home.preview.torrent_drop_only"))
        return
      }
      try {
        const magnets: string[] = []
        for (const file of dropped) {
          const bytes = new Uint8Array(await file.arrayBuffer())
          magnets.push(torrentMagnet(parseTorrent(bytes)))
        }
        openDialog("offline-download", [], magnets)
      } catch (e) {
        toast.error(String((e as Error)?.message ?? e))
      }
    }

    /**
     * 选择态的唯一真源是 `ops.selected`（Obj[]）；网格视图按名字比对。
     * 两个视图写同一个数组，所以「列表里勾了几项 → 切网格继续勾」不会丢。
     */
    const selectedNames = computed(() =>
      ops.selected.value.map((obj) => (files.filtering.value && obj.path ? obj.path : obj.name)),
    )

    function toggleSelect(obj: Obj, checked: boolean) {
      const key = files.objPath(obj)
      const rest = ops.selected.value.filter((item) => files.objPath(item) !== key)
      ops.selected.value = checked ? [...rest, obj] : rest
    }

    // 切回列表视图时按名字把已选行重新勾上（VexTable 不读外部状态）；
    // 同时把「图墙只看目录+图片」这个约束交给数据层，让分页口径跟着变。
    watch(
      () => mode.value,
      async (next) => {
        files.kindFilter.value = next === "image" ? "image" : "all"
        if (next !== "list") return
        await nextTick()
        const table = tableRef.value
        if (!table) return
        const names = new Set(selectedNames.value)
        files.viewObjs.value.forEach((row) => table.toggleRowSelection(row, names.has(files.filtering.value ? files.objPath(row) : row.name)))
      },
      { immediate: true },
    )

    const segments = computed(() => pathSegments(files.path.value, t("media.tab_resources")))
    const breadcrumb = ref<HTMLElement>()
    // 深链和前进后退只滚动路径栏，避免带动整个文件列表。
    watch([breadcrumb, segments], ([bar]) => {
      if (bar) bar.scrollLeft = bar.scrollWidth
    }, { flush: "post" })
    /** 目录本身为空（不是被过滤词筛成空）。 */
    const isEmpty = computed(
      () => !files.filtering.value && files.state.value === "folder" && files.objs.value.length === 0,
    )
    /** 有关键词但没有可见结果（含图墙类型过滤后为空），与“空目录”分开提示。 */
    const noMatch = computed(
      () =>
        files.state.value === "folder" &&
        !files.searchLoading.value &&
        files.filtering.value &&
        files.filteredObjs.value.length === 0 &&
        files.searchDone.value,
    )
    const writable = computed(() => files.canWrite.value)
    function fromSearch() {
      const back = history.state?.back
      return typeof back === "string" && back.startsWith("/files?") &&
        Boolean(new URLSearchParams(back.slice(7)).get("q")?.trim())
    }
    /** 跨目录搜索结果不能套用“当前目录 + 文件名”的批量写接口。 */
    const canManageResults = computed(() => files.state.value === "folder" && writable.value && !files.filtering.value)
    watch(files.path, () => { ops.selected.value = [] }, { flush: "sync" })
    watch([files.state, files.searchDone], async ([state, done]) => {
      if (state !== "folder" || (files.filtering.value && !done)) return
      const focus = router.currentRoute.value.query.focus
      if (typeof focus === "string") {
        await nextTick()
        requestAnimationFrame(() => {
          const target = Array.from(document.querySelectorAll<HTMLElement>(".ol-files [data-result-path]"))
            .find(el => el.dataset.resultPath === focus)
          target?.focus({ preventScroll:true })
          target?.scrollIntoView({block:"center"})
        })
      }
      const snapshot = history.state?.fileOrigin ?? previewOrigin
      previewOrigin = undefined
      if (history.state?.fileOrigin) {
        try { history.replaceState({ ...history.state, fileOrigin: null }, "") } catch { /* 历史记录不可写 */ }
      }
      if (!(snapshot?.names instanceof Set)) return
      if (!files.matchesOrigin(snapshot)) return
      await nextTick()
      if (files.path.value !== snapshot.dir) return
      const restored = canManageResults.value
        ? files.viewObjs.value.filter(row => snapshot.names.has(row.name)) : []
      for (const row of restored) tableRef.value?.toggleRowSelection(row, true)
      ops.selected.value = restored
      requestAnimationFrame(() => {
        if (!files.matchesOrigin(snapshot) || files.state.value !== "folder") return
        window.scrollTo(0, snapshot.y)
        if (!snapshot.keyword) return
        const row = Array.from(document.querySelectorAll<HTMLElement>(".ol-files [data-result-path]"))
          .find(el => el.dataset.resultPath === snapshot.target)
        if (!row) return
        row.focus({ preventScroll: true })
        const rect = row.getBoundingClientRect()
        if (rect.top < 56 || rect.bottom > window.innerHeight) row.scrollIntoView({ block: "center" })
      })
    })
    const searchScopeOptions = computed(() => [
      { value: "current", label: t("home.search.scope_current") },
      { value: "tree", label: t("home.search.scope_tree") },
      { value: "all", label: t("home.search.scope_all") },
    ])

    const sortOptions: { value: SortKey; label: string }[] = [
      { value: "name", label: t("global.name") },
      { value: "size", label: "大小" },
      { value: "modified", label: "修改时间" },
    ]

    async function submitPassword() {
      if (!passwordInput.value) return
      files.password.value = passwordInput.value
      await files.load(true)
    }

    async function copyRawUrl(url: string) {
      try {
        await navigator.clipboard.writeText(url)
        toast.success(t("global.copied"))
      } catch {
        toast.error(t("global.clipboard_denied"))
      }
    }

    async function promptMkdir() {
      const name = await prompt({
        title: t("ops.new_folder"),
        description: t("ops.folder_name"),
        // 新建文件夹允许空名（后端会用默认名），所以不拦空值。
        allowEmpty: true,
        confirmText: t("global.confirm"),
        cancelText: t("global.cancel"),
      })
      if (name === null) return
      await ops.mkdir(name)
    }

    async function promptRename(obj: Obj) {
      const name = await prompt({
        title: t("ops.rename"),
        description: t("ops.new_name"),
        defaultValue: obj.name,
        confirmText: t("global.confirm"),
        cancelText: t("global.cancel"),
      })
      if (name === null) return
      await ops.rename(obj, name)
    }

    async function confirmRemove(targets: Obj[]) {
      const ok = await confirm({
        title: t("ops.delete"),
        description: t("ops.delete_confirm", { count: targets.length }),
        danger: true,
        confirmText: t("global.confirm"),
        cancelText: t("global.cancel"),
      })
      if (!ok) return
      await ops.remove(targets)
    }

    function openPicker(mode: "move" | "copy", targets: Obj[]) {
      if (targets.length === 0) return
      ops.selected.value = targets
      pickerMode.value = mode
    }

    async function onPickerChosen(dst: string) {
      const mode = pickerMode.value
      pickerMode.value = null
      if (mode === "move") await ops.move(ops.selected.value, dst)
      else if (mode === "copy") await ops.copy(ops.selected.value, dst)
    }

    /** 行内菜单动作统一入口：把该行变成当前选择再复用批量逻辑。 */
    /**
     * 行内「更多」菜单：桌面表格的 `VexColumn` 与手机卡片行都用它渲染，命令统一交给
     * `onRowCommand`。规则本身在 `rowActionsFor`（纯函数，可单测）。
     */
    function rowActions(obj: Obj): RowAction[] {
      const actions = rowActionsFor(obj, { writable: writable.value })
      const label = displayAction(obj)
      if (label) actions.splice(1, 0, { command: "display", label })
      return actions
    }

    async function onRowCommand(command: string, obj: Obj) {
      if (command === "display") return toggleDisplay(obj)
      switch (command) {
        case "open":
          openObj(obj)
          break
        case "search_media":
          await router.push(mediaSearchLocation(obj.name))
          break
        case "download":
          window.open(downloadLink(objPath(obj), obj.sign), "_blank", "noopener")
          break
        case "copy_link":
          await copyObjLink(obj)
          break
        case "open_location":
          await files.go(resultDirectory(obj))
          break
        case "thunder":
          openWithThunder(obj)
          break
        case "rename":
          await promptRename(obj)
          break
        case "move":
          openPicker("move", [obj])
          break
        case "copy":
          openPicker("copy", [obj])
          break
        case "delete":
          await confirmRemove([obj])
          break
      }
    }

  return () => (
    <div
      class={["ol-files", files.state.value === "folder" && "is-mist-folder"]}
      onContextmenu={openBlankCtx}
      onDragover={(event: DragEvent) => {
        // 必须 preventDefault 才允许 drop；只对「拖动文件」生效，不干扰选中文字
        if (event.dataTransfer?.types.includes("Files")) event.preventDefault()
      }}
      onDrop={(event: DragEvent) => void onDropFiles(event)}
    >
      <div class="ol-home-main">
      <div class="ol-home-nav">
          <div class={["ol-files-bar", files.state.value === "file" && "is-preview"]}>
            <div class="ol-path-row">
              <div class="ol-bar-left" ref={breadcrumb}>
                <UiBreadcrumb separator="›">
                  {segments.value.map((seg, index) => (
                    <UiBreadcrumbItem key={seg.path}>
                      {index === segments.value.length - 1 ? (
                        <span class="ol-crumb ol-crumb-current" title={seg.name} aria-current="page">{seg.name}</span>
                      ) : (
                        <button type="button" class="ol-crumb" title={seg.name} onClick={() => void files.go(seg.path)}>
                          {seg.name}
                        </button>
                      )}
                    </UiBreadcrumbItem>
                  ))}
                </UiBreadcrumb>
              </div>
              <UiTooltip content={t("home.toolbar.copy_path")} placement="bottom">
                <UiButton size="small" aria-label={t("home.toolbar.copy_path")}
                  onClick={() => void copyRawUrl(files.path.value)}>
                  <UiIcon><DocumentCopy /></UiIcon>
                </UiButton>
              </UiTooltip>
              <UiTooltip content={t("home.up")} placement="bottom">
                <UiButton
                  size="small"
                  aria-label={t("home.up")}
                  disabled={files.path.value === "/"}
                  onClick={() => void files.goUp()}
                >
                  <UiIcon>
                    <ArrowLeft class="ol-mist-up-icon" />
                  </UiIcon>
                </UiButton>
              </UiTooltip>
              <UiTooltip content={t("home.toolbar.refresh")} placement="bottom">
                <UiButton size="small" aria-label={t("home.toolbar.refresh")} onClick={() => void files.refresh()}>
                  <UiIcon>
                    <Refresh />
                  </UiIcon>
                </UiButton>
              </UiTooltip>
            </div>

            <div class="ol-bar-right">
              {files.state.value === "file" && fromSearch() && (
                <UiButton size="small" class="ol-return-results" onClick={() => router.back()}>
                  {t("home.nav.results")}
                </UiButton>
              )}
              {files.state.value === "folder" && (
                <div class="ol-files-search-group">
                  <UiInput
                    v-model={files.keyword.value}
                    class="ol-files-search"
                    size="small"
                    aria-label={t("home.search.placeholder")}
                    placeholder={t("home.search.placeholder")}
                    clearable={true}
                    v-slots={{ prefix: () => <UiIcon><Search /></UiIcon> }}
                    onKeydown={(event: KeyboardEvent) => {
                      if (event.key === "Enter" && !event.isComposing) {
                        event.preventDefault()
                        if (files.keyword.value.trim()) void files.searchNow()
                      }
                    }}
                  />
                  <UiSelect
                    modelValue={files.searchScope.value}
                    size="xs"
                    class="ol-files-search-scope"
                    aria-label={t("home.search.scope")}
                    onUpdate:modelValue={(value: string) => {
                      files.searchScope.value = value as "current" | "tree" | "all"
                    }}
                  >
                    {searchScopeOptions.value.map((item) => (
                      <UiSelectOption key={item.value} value={item.value} label={item.label} />
                    ))}
                  </UiSelect>
                </div>
              )}
              {/*
                视图切换用自研的 UiToggleGroup（分段控件）而不是 ElButtonGroup：
                语义上它是一组互斥选项，读屏应该念「radiogroup / 已选中」，
                视觉上首尾圆外侧角、中间共享边线，是一段而不是一堆按钮。
                （Element Plus 2.9 的 ElRadioGroup 在 Vue 3.6-rc 下渲染期会抛
                `e.scope.on is not a function`，见 docs/unified-media-product-plan.md 第 9 节。）
              */}
              {files.state.value === "folder" && (
                <UiToggleGroup
                  size="sm"
                  label={t("home.toolbar.view")}
                  modelValue={mode.value}
                  onUpdate:modelValue={(value: string | number | string[] | null) => {
                    if (typeof value === "string") mode.value = value as ViewMode
                  }}
                >
                  {VIEW_MODES.map((item) => (
                    <UiToggleGroupItem key={item.value} value={item.value} aria-label={item.label}>
                      <UiIcon>{item.value === "list" ? <List/> : item.value === "grid" ? <Menu/> : <Picture/>}</UiIcon>
                    </UiToggleGroupItem>
                  ))}
                </UiToggleGroup>
              )}

              {/* 排序：字段 + 方向合成一个下拉（原来是「下拉 + 一个箭头按钮」两件套，
                  两个控件的状态互相依赖，却长得像两件不相干的事）。 */}
              {files.state.value === "folder" && (
                <UiDropdown
                  trigger="click"
                  onCommand={(cmd: string) => {
                    const [key, order] = cmd.split(":")
                    files.sortKey.value = key as SortKey
                    files.sortOrder.value = order === "desc" ? "desc" : "asc"
                  }}
                  v-slots={{
                    default: () => (
                      <UiButton size="small" class="ol-sort-btn">
                        <UiIcon style={{ marginRight: "4px" }}>
                          <Sort />
                        </UiIcon>
                        {sortOptions.find((opt) => opt.value === files.sortKey.value)?.label}
                        <UiIcon class="ui-icon--right">
                          {files.sortOrder.value === "asc" ? <SortUp /> : <SortDown />}
                        </UiIcon>
                      </UiButton>
                    ),
                    dropdown: () => (
                      <UiDropdownMenu>
                        {sortOptions.flatMap((opt, index) =>
                          (["asc", "desc"] as const).map((order, sub) => (
                            <UiDropdownItem
                              key={`${opt.value}:${order}`}
                              command={`${opt.value}:${order}`}
                              divided={index > 0 && sub === 0}
                              class={
                                files.sortKey.value === opt.value &&
                                files.sortOrder.value === order
                                  ? "is-active"
                                  : undefined
                              }
                            >
                              {opt.label} {order === "asc" ? "升序" : "降序"}
                            </UiDropdownItem>
                          )),
                        )}
                      </UiDropdownMenu>
                    ),
                  }}
                />
              )}

              {canManageResults.value && (
                <div class="ol-files-create">
                  <UiTooltip content={t("ops.new_folder")} placement="bottom">
                    <UiButton size="small" aria-label={t("ops.new_folder")} onClick={promptMkdir}>
                      <UiIcon>
                        <FolderAdd />
                      </UiIcon>
                    </UiButton>
                  </UiTooltip>
                  {files.canUpload.value && (
                    <UiButton size="small" type="primary" aria-label={t("home.upload.upload_files")} onClick={() => (uploadVisible.value = true)}>
                      <UiIcon style={{ marginRight: "4px" }}>
                        <Upload />
                      </UiIcon>

                    </UiButton>
                  )}
                  <UiDropdown
                    trigger="click"
                    onCommand={(cmd: string) => openDialog(cmd as DialogKey)}
                    v-slots={{
                      default: () => (
                        <UiButton size="small" aria-label={t("home.toolbar.more")}>
                          <UiIcon><MoreFilled /></UiIcon>
                        </UiButton>
                      ),
                      dropdown: () => (
                        <UiDropdownMenu>
                          <UiDropdownItem command="new-file">新建文件</UiDropdownItem>
                          <UiDropdownItem command="offline-download">离线下载</UiDropdownItem>
                          <UiDropdownItem command="remove-empty-dir" divided={true}>
                            删除空目录
                          </UiDropdownItem>
                        </UiDropdownMenu>
                      ),
                    }}
                  />
                </div>
              )}

              {/* 挂载点驱动信息（Local/S3/…）不再单列一个标签：参考前端这一行只有
                  面包屑 + 计数，多一个标签就会把控件挤到第二行。 */}
              {files.state.value === "folder" && (
                <UiTag size="small" class="ol-count-tag">
                  {files.filtering.value
                    ? t("home.search.result_count", { count: files.pagedObjs.value.total })
                    : files.pagedObjs.value.total === files.total.value
                      ? `共 ${files.total.value} 项`
                      : `显示 ${files.pagedObjs.value.total} / ${files.total.value} 项`}
                </UiTag>
              )}
              {user.isLogin && files.state.value === "folder" && (
                <UiCheckbox class="ol-files-links" modelValue={showMedia.value} label={t("media.flow.links")}
                  onChange={(value: boolean) => {
                    showMedia.value = value
                    localStorage.setItem("files.showMedia", value ? "1" : "0")
                  }} />
              )}
              {linkFailed.value && user.isLogin && files.state.value === "folder" &&
                <UiButton size="small" onClick={links}>{t("media.flow.retry")}</UiButton>}
              {clipboard.value && (
                <UiTag
                  size="small"
                  type={clipboard.value.mode === "move" ? "warning" : "success"}
                  style={{ cursor: "pointer" }}
                  onClick={() => void pasteClipboard()}
                >
                  {clipboard.value.mode === "move" ? "✂" : "⧉"} {clipboard.value.objs.length}
                </UiTag>
              )}
            </div>
          </div>

          {ops.selected.value.length > 0 && canManageResults.value && (
            <div class="ol-batch-bar" role="group" aria-label={t("ops.actions")}>
              {user.isLogin && batchAction(t("media.flow.add"), Plus, () => void addSelection(), handoffBusy.value)}
              <span class="ol-batch-count" aria-live="polite">
                {t("ops.selected_count", { count: ops.selected.value.length })}
              </span>
              {batchAction(t("ops.clear_selection"), Close, () => {
                tableRef.value?.clearSelection()
                ops.selected.value = []
              })}
              <span class="ol-batch-divider" aria-hidden="true" />
              {packageDownloadEnabled.value && batchAction(t("ops.package"), Download,
                () => openDialog("package-download", ops.selected.value))}
              {writable.value && <>
                {batchAction(t("ops.move_to"), ArrowRight, () => openPicker("move", ops.selected.value), ops.busy.value)}
                {batchAction(t("ops.rename"), Edit, () => openDialog("batch-rename", ops.selected.value), ops.busy.value)}
                {batchAction(t("ops.copy_to"), DocumentCopy, () => openPicker("copy", ops.selected.value), ops.busy.value)}
                <span class="ol-batch-divider" aria-hidden="true" />
                {batchAction(t("ops.delete"), Delete, () => void confirmRemove(ops.selected.value), ops.busy.value, true)}
              </>}
            </div>
          )}
        </div>

        <AnnouncementCard />

        <UiCard class="ol-mist-content"
          shadow="never"
          bodyStyle={{
            // 列表/网格自己贴边（表格自带分割线，网格自带 padding）；空态与预览要留白。
            padding:
              files.state.value === "folder" && !isEmpty.value && !noMatch.value && !files.searchError.value
                ? "0"
                : "var(--ol-file-card-padding, 20px)",
          }}
        >
          {files.state.value === "loading" && (
            <div class="ol-files-center">
              <UiIcon class="is-loading" size={22}>
                <Refresh />
              </UiIcon>
            </div>
          )}

          {files.state.value === "need-password" && (
            <div class="ol-files-center">
              <UiIcon size={32}>
                <Folder />
              </UiIcon>
              <p style={{ color: "var(--ol-text-secondary)", fontSize: "13px" }}>
                {t("home.input_password")}
              </p>
              <UiSpace>
                <UiInput
                  v-model={passwordInput.value}
                  type="password"
                  showPassword={true}
                  size="md"
                  style={{ width: "200px" }}
                  placeholder={t("home.input_password")}
                />
                <UiButton type="primary" onClick={submitPassword}>
                  {t("global.confirm")}
                </UiButton>
              </UiSpace>
            </div>
          )}

          {files.state.value === "error" && (
            <UiAlert type="error" showIcon={true} title={files.errorMessage.value} closable={false} />
          )}

          {files.state.value === "file" && files.current.value && (
            <PreviewHost
              password={files.password.value}
              obj={files.current.value}
              path={files.currentPath.value}
              provider={files.current.value.provider}
            />
          )}

          {files.state.value === "folder" && ["115", "PikPak"].includes(files.provider.value) &&
            <UiAlert type="info" showIcon={true} closable={false}
              title={files.provider.value + " 不支持上传或复制写入。可复制到其他可写存储，同盘移动请使用移动操作。"} />}

          {isEmpty.value && (
            <div class="ol-files-empty">
              <div class="ol-files-empty-art">
                <UiIcon size={26}>
                  <FolderOpened />
                </UiIcon>
              </div>
              <div class="ol-files-empty-title">{t("home.empty_dir")}</div>
              <div class="ol-files-empty-hint">
                {writable.value ? t("home.empty_hint") : t("home.empty_dir")}
              </div>
              {writable.value && (
                <div class="ol-files-empty-actions">
                  {files.canUpload.value && <UiButton type="primary" onClick={() => (uploadVisible.value = true)}>
                    <UiIcon style={{ marginRight: "4px" }}>
                      <Upload />
                    </UiIcon>
                    {t("home.empty_upload")}
                  </UiButton>}
                  <UiButton onClick={promptMkdir}>
                    <UiIcon style={{ marginRight: "4px" }}>
                      <FolderAdd />
                    </UiIcon>
                    {t("home.empty_mkdir")}
                  </UiButton>
                </div>
              )}
            </div>
          )}

          {files.searchError.value && (
            <UiAlert
              type="error"
              showIcon={true}
              title={t("home.search.failed", { message: files.searchError.value })}
              closable={false}
            />
          )}

          {noMatch.value && (
            <UiEmpty description={t("home.search.no_results", { keyword: files.keyword.value.trim() })} />
          )}

          {files.searchLoading.value && files.filtering.value && (
            <div class="ol-files-search-loading">
              <UiIcon class="is-loading" size={18}><Refresh /></UiIcon>
              <span>{t("home.search.loading")}</span>
            </div>
          )}

          {files.state.value === "folder" && !isEmpty.value && !noMatch.value && !files.searchError.value && mode.value === "list" && !isPhone.value && (
            <VexTable
              ref={tableRef}
              class="ol-files-table"
              data={files.viewObjs.value}
              rowKey={files.filtering.value ? "path" : "name"}
              size="small"
              style={{ width: "100%" }}
              onSelection-change={(rows: Obj[]) => (ops.selected.value = rows)}
              onRow-contextmenu={(row: unknown, _column: unknown, event: MouseEvent) =>
                openRowCtx(row as Obj, event)
              }
            >
              {canManageResults.value && <VexColumn type="selection" width={42} />}
              <VexColumn label={t("global.name")} minWidth={files.filtering.value ? 240 : 280}>
                {{
                  default: ({ row }) => {
                    const obj = row as unknown as Obj
                    return (
                      <span class="ol-file-name" style={focused(obj) ? {outline:"2px solid var(--ol-primary)"} : undefined} data-result-path={files.objPath(obj)} tabindex={-1} onClick={() => openObj(obj)}>
                        <ThumbIcon obj={obj} size={24} iconSize={16} />
                        <FileName obj={obj} />
                        {!obj.is_dir && (
                          <span class="ol-mist-file-type">{obj.name.includes(".") ? obj.name.split(".").pop()?.toUpperCase() : t("home.preview.kind.unknown")}</span>
                        )}
                      </span>
                    )
                  },
                }}
              </VexColumn>
              {files.filtering.value && (
                <VexColumn label={t("home.search.location")} minWidth={180}>
                  {{
                    default: ({ row }) => {
                      const obj = row as unknown as Obj
                      const directory = resultDirectory(obj)
                      return (
                        <span
                          class="ol-result-location"
                          title={directory}
                          onClick={(event: MouseEvent) => {
                            event.stopPropagation()
                            void files.go(directory)
                          }}
                        >
                          {directory || "/"}
                        </span>
                      )
                    },
                  }}
                </VexColumn>
              )}
              <VexColumn label={t("home.obj.modified")} width={180}>
                {{
                  default: ({ row }) => formatTime((row as unknown as Obj).modified),
                }}
              </VexColumn>
              <VexColumn label={t("home.obj.size")} width={130}>
                {{
                  default: ({ row }) => {
                    const obj = row as unknown as Obj
                    return obj.is_dir ? "-" : humanSize(obj.size)
                  },
                }}
              </VexColumn>
              {showMedia.value && user.isLogin && <VexColumn label={t("media.flow.links")} width={160}>{{
                default: ({ row }) => {
                  const obj = row as unknown as Obj
                  return mediaLabel(obj) ? <button type="button" class="ol-display-link" title={mediaLabel(obj)} onClick={e => { e.stopPropagation(); openMedia(obj) }}>{mediaLabel(obj)}</button> : null
                },
              }}</VexColumn>}
              <VexColumn label={t("ops.actions")} width={64} align="center">
                {{
                  default: ({ row }) => {
                    const obj = row as unknown as Obj
                    return (
                      <UiDropdown
                        trigger="click"
                        onCommand={(command: string) => void onRowCommand(command, obj)}
                        v-slots={{
                          default: () => (
                            <UiButton aria-label={t("ops.actions")} text={true} size="small" onClick={(e: MouseEvent) => e.stopPropagation()}>
                              <UiIcon>
                                <MoreFilled />
                              </UiIcon>
                            </UiButton>
                          ),
                          dropdown: () => (
                            <UiDropdownMenu>
                              {rowActions(obj).map((item) => (
                                <UiDropdownItem
                                  key={item.command}
                                  command={item.command}
                                  divided={item.divided}
                                  class={item.danger ? "is-danger" : undefined}
                                >
                                  {item.label}
                                </UiDropdownItem>
                              ))}
                            </UiDropdownMenu>
                          ),
                        }}
                      />
                    )
                  },
                }}
              </VexColumn>
            </VexTable>
          )}

          {files.state.value === "folder" && !isEmpty.value && !noMatch.value && mode.value === "list" && isPhone.value && (
            <FileListRows
              objs={files.viewObjs.value}
              fullPath={files.objPath}
              mediaLabel={mediaLabel}
              openMedia={openMedia}
              focused={focused}
              selected={selectedNames.value}
              selectable={canManageResults.value}
              showLocation={files.filtering.value}
              actions={rowActions}
              onOpen={(obj: Obj) => openObj(obj)}
              onToggle={(obj: Obj, checked: boolean) => toggleSelect(obj, checked)}
              onContextmenu={(obj: Obj, ev: MouseEvent) => openRowCtx(obj, ev)}
              onAction={(command: string, obj: Obj) => void onRowCommand(command, obj)}
            />
          )}

          {files.state.value === "folder" && !isEmpty.value && !noMatch.value && !files.searchError.value && mode.value !== "list" && (
            <FileGridView
              objs={files.viewObjs.value}
              fullPath={files.objPath}
              mediaLabel={mediaLabel}
              openMedia={openMedia}
              focused={focused}
              mode={mode.value === "image" ? "image" : "grid"}
              selected={selectedNames.value}
              path={files.path.value}
              selectable={canManageResults.value}
              showLocation={files.filtering.value}
              onOpen={(obj: Obj) => openObj(obj)}
              onToggle={(obj: Obj, checked: boolean) => toggleSelect(obj, checked)}
              onContextmenu={(obj: Obj, ev: MouseEvent) => openRowCtx(obj, ev)}
            />
          )}

          {files.state.value === "folder" && files.pagedObjs.value.total > 0 && (
            <FilePager
              page={files.page.value}
              pageSize={files.pageSize.value}
              total={files.pagedObjs.value.total}
              pages={files.pagedObjs.value.pages}
              onUpdate:page={(p: number) => (files.page.value = p)}
              onUpdate:pageSize={(s: number) => (files.pageSize.value = s)}
            />
          )}
        </UiCard>

        {files.state.value === "folder" && (
          <ReadmeCard
            objs={files.objs.value}
            readme={files.readme.value}
            path={files.path.value}
          />
        )}
      </div>

        {associationChoice.value && <FileAssociationPicker links={associationChoice.value.links} mode={associationChoice.value.mode} canDisplay={canDisplay(associationChoice.value.obj)} onClose={() => { associationChoice.value = undefined }} onChoose={chooseAssociation} />}

        <FolderPickerDialog
          visible={pickerMode.value !== null}
          title={pickerMode.value === "copy" ? t("ops.copy_to") : t("ops.move_to")}
          initialDir={files.path.value}
          sourceDir={files.path.value}
          onUpdate:visible={(v: boolean) => {
            if (!v) pickerMode.value = null
          }}
          onChosen={(dst: string) => void onPickerChosen(dst)}
        />

        <UploadPanel
          visible={uploadVisible.value && files.canUpload.value}
          canMultipart={files.canMultipart.value}
          dir={files.path.value}
          password={files.password.value}
          directUploadTools={files.directUploadTools.value}
          onUpdate:visible={onUploadVisibleChange}
          onUploaded={() => (uploadedDuringSession.value = true)}
        />

        <ToolbarDialogs
          active={activeDialog.value}
          dir={files.path.value}
          password={files.password.value}
          targets={dialogTargets.value}
          urls={dialogUrls.value}
          onClose={closeDialog}
          onDone={onDialogDone}
        />

        <FileContextMenu
          visible={ctxMenu.value !== null}
          x={ctxMenu.value?.x ?? 0}
          y={ctxMenu.value?.y ?? 0}
          items={ctxMenu.value?.items ?? []}
          onUpdate:visible={(v: boolean) => {
            if (!v) ctxMenu.value = null
          }}
        />
      </div>
    )
  },
})

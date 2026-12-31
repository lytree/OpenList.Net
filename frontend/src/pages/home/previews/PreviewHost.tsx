import { preferences } from "~/utils/playerStorage"
import {
  computed,
  defineComponent,
  h,
  nextTick,
  onErrorCaptured,
  onMounted,
  onUnmounted,
  ref,
  shallowRef,
  watch,
  type PropType,
} from "vue"
import { useVirtualList } from "@vueuse/core"
import { useRoute, useRouter } from "vue-router"
import { UiAlert, UiButton, UiIcon, UiSelect, UiSelectOption, UiTag, confirm, toast } from "~/ui"
import { ArrowLeft, ArrowRight, ArrowUp, Download, Folder, FullScreen, Link, Refresh } from "~/ui/icons"
import ThumbIcon from "~/components/ThumbIcon"
import FileName from "../FileName"
import { useSettingsStore } from "~/stores/settings"
import { humanSize, formatTime } from "~/utils/format"
import { naturalOrder, sortFiles } from "~/utils/list"
import { downloadLink, encodeFsPath, rawLink } from "~/utils/link"
import { pathBase, pathDir, pathJoin } from "~/utils/path"
import { fsList } from "~/api/fs"
import { type FsGetData, type Obj } from "~/api/types"
import { t } from "~/i18n"
import {
  buildMediaPlaylist,
  isMediaKind,
  parseExternalPreviews,
  parseExtList,
  parseIframePreviews,
  resolvePreviews,
  type MediaKind,
  type TypeExtMap,
} from "./registry"
import type { PreviewEntry, PreviewProps } from "./types"
import "./preview-directory.scss"

/**
 * 预览器宿主。
 *
 * 职责只有四件：
 * 1. 按当前文件算出可用预览器（`registry.resolvePreviews`）；
 * 2. 选中项写进 URL `?preview=`，刷新/分享/前进后退都能回到同一个预览器；
 * 3. 渲染选中组件，并把子组件的渲染错误收敛成一条提示而不是白屏；
 * 4. 提供与预览器无关的通用动作（下载、新窗口打开、全屏）。
 *
 * 具体预览能力全部在各自组件里，宿主不认识任何文件类型。
 */
export default defineComponent({
  name: "PreviewHost",
  props: {
    obj: { type: Object as PropType<FsGetData>, required: true },
    /** 文件完整路径（`obj` 不含路径）。 */
    path: { type: String, required: true },
    password: { type: String, default: "" },
    provider: { type: String, default: "" },
  },
  setup(props) {
    const route = useRoute()
    const router = useRouter()
    const settings = useSettingsStore()

    /** 剧院模式：只对视频有意义，状态放在宿主 —— 右上角工具条与播放器工具条都要切换它。 */
    const theater = ref(false)

    /** 四类可配置扩展名（`audio_types` 等）：配了就整表替换内置表。 */
    const typeExts = computed<TypeExtMap>(() => ({
      audio: parseExtList(settings.get("audio_types")),
      video: parseExtList(settings.get("video_types")),
      image: parseExtList(settings.get("image_types")),
      text: parseExtList(settings.get("text_types")),
    }))

    const entries = computed<PreviewEntry[]>(() =>
      resolvePreviews(props.obj, {
        path: props.path,
        provider: props.provider,
        iframePreviews: parseIframePreviews(settings.get("iframe_previews")),
        externalPreviews: parseExternalPreviews(settings.get("external_previews")),
        typeExts: typeExts.value,
        downloadFirst: settings.getBool("preview_download_by_default"),
        archiveDefault: settings.getBool("preview_archives_by_default"),
      }),
    )

    const selectedKey = computed(() => String(route.query.preview ?? ""))
    /**
     * 当前条目：URL 指定的预览器不存在于本文件时（例如切换文件后沿用了
     * 上一个文件的 `?preview=`），退回列表第一项而不是报错。
     */
    const current = computed<PreviewEntry | undefined>(() => {
      const list = entries.value
      return list.find((entry) => entry.key === selectedKey.value) ?? list[0]
    })

    function select(key: string) {
      if (key === current.value?.key) return
      void router.replace({
        path: route.path,
        query: { ...route.query, preview: key },
      })
    }

    // ---- 同目录播放列表（图片 / 视频的「上一张 / 下一张」） ------------------
    const mediaKind = computed<MediaKind | null>(() => {
      const key = current.value?.key
      if (key === "image") return "image"
      if (key === "video") return "video"
      return null
    })

    /** 父目录条目：视频的 `related` 只覆盖同前缀兄弟，切集要的是整个目录。 */
    const previewDir = computed(() => pathDir(props.path))
    const siblingEntries = shallowRef<Obj[]>([])
    const siblingObjs = computed(() => siblingEntries.value.filter(item => !item.is_dir))
    const siblingLoading = ref(false), siblingFailed = ref(false)
    let siblingSeq = 0
    const browserDir = ref(previewDir.value), browserEntries = shallowRef<Obj[]>([])
    const browserLoading = ref(false), browserFailed = ref(false)
    let browserSeq = 0
    const browsesPreviewDir = computed(() => browserDir.value === previewDir.value)
    const directoryEntries = computed(() => browsesPreviewDir.value ? siblingEntries.value : browserEntries.value)
    const directoryLoading = computed(() => browsesPreviewDir.value ? siblingLoading.value : browserLoading.value)
    const directoryFailed = computed(() => browsesPreviewDir.value ? siblingFailed.value : browserFailed.value)
    const canShowDirectory = computed(() => previewDir.value !== "/" || browserDir.value !== "/" || directoryEntries.value.length > 1 || directoryEntries.value.some(item => item.is_dir))
    const stepBusy = ref(false)
    let stepSeq = 0
    const validName = (name: string) => !!name && name !== "." && name !== ".." && !name.includes("/") && !name.includes("\\")

    const narrow = ref(window.innerWidth <= 1100)
    const foldKey = computed(() => narrow.value ? "files.panel.folded.mobile" : "media.panel.folded")
    const readFolded = () => (preferences.getItem(foldKey.value) ?? String(narrow.value)) === "true"
    const folded = ref(readFolded())
    function updateLayout() {
      narrow.value = window.innerWidth <= 1100
    }
    onMounted(() => window.addEventListener("resize", updateLayout))
    onUnmounted(() => window.removeEventListener("resize", updateLayout))
    watch(narrow, () => { folded.value = readFolded() })
    function toggleList() {
      folded.value = !folded.value
      preferences.setItem(foldKey.value, String(folded.value))
    }
    async function loadSiblings(dir = previewDir.value, password = props.password) {
      const seq = ++siblingSeq
      siblingEntries.value = []; siblingLoading.value = true; siblingFailed.value = false
      try {
        const resp = await fsList(dir, password, 1, 0)
        if (seq !== siblingSeq) return
        if (resp.code !== 200) siblingFailed.value = true
        else siblingEntries.value = (resp.data.content ?? []).filter(item => validName(item.name))
      } catch { if (seq === siblingSeq) siblingFailed.value = true }
      finally { if (seq === siblingSeq) siblingLoading.value = false }
    }
    async function loadBrowser(dir = browserDir.value, password = props.password) {
      const seq = ++browserSeq
      browserEntries.value = []; browserFailed.value = false; browserLoading.value = false
      if (dir === previewDir.value) return
      browserLoading.value = true
      try {
        const resp = await fsList(dir, password, 1, 0)
        if (seq !== browserSeq) return
        if (resp.code !== 200) browserFailed.value = true
        else browserEntries.value = (resp.data.content ?? []).filter(item => validName(item.name))
      } catch { if (seq === browserSeq) browserFailed.value = true }
      finally { if (seq === browserSeq) browserLoading.value = false }
    }
    watch([previewDir, () => props.password], ([dir, password]) => {
      browserDir.value = dir
      void loadSiblings(dir, password)
    }, { immediate: true })
    watch([browserDir, () => props.password], ([dir, password]) => {
      void loadBrowser(dir, password)
    }, { immediate: true })
    onUnmounted(() => { siblingSeq++; browserSeq++; stepSeq++ })

    function navigateDirectory(dir: string) {
      if (dir === browserDir.value) return
      browserDir.value = dir
    }
    function retryDirectory() {
      if (browsesPreviewDir.value) void loadSiblings()
      else void loadBrowser()
    }
    function openFile(item: Obj, dir = previewDir.value) {
      if (!validName(item.name)) return
      const target = pathJoin(dir, item.name)
      if (item.is_dir) { navigateDirectory(target); return }
      if (narrow.value && !folded.value) toggleList()
      if (target === props.path) return
      const index = dir === previewDir.value ? playlist.value.findIndex(row => row.name === item.name) : -1
      if (mediaKind.value && index >= 0) return playlistPlay(index)
      void router.replace({ path: route.path, query: { ...route.query, path: target, preview: undefined } })
    }
    const tracks = computed(() => siblingObjs.value.filter(item => isMediaKind(item, "audio", typeExts.value)).sort(naturalOrder))
    /** 播放列表：同目录图片 + 视频混排（当前文件保证在内，列表没回来时也能切）。 */
    const playlist = computed<Obj[]>(() =>
      mediaKind.value
        ? buildMediaPlaylist(siblingObjs.value, props.obj, typeExts.value)
        : [],
    )

    const imageNeighbors = computed(() => {
      const index = playlist.value.findIndex(item => item.name === props.obj.name)
      if (index < 0) return []
      return ([-1, 1] as const).flatMap(direction => {
        let target = index + direction
        while (playlist.value[target] && !isMediaKind(playlist.value[target]!, "image", typeExts.value)) target += direction
        const item = playlist.value[target]
        if (!item) return []
        // 同目录列表已有各自的签名，不能复用当前图片的签名。
        const path = pathJoin(previewDir.value, item.name)
        const src = props.obj.raw_url
          ? `/p${encodeFsPath(path)}${item.sign ? "?sign=" + encodeURIComponent(item.sign) : ""}`
          : downloadLink(path, item.sign)
        return [{ direction, name: item.name, src, target }]
      })
    })
    const documentFiles = computed(() => siblingObjs.value.filter(item => !item.is_dir && validName(item.name)).sort(naturalOrder))
    const navigationFiles = computed(() => mediaKind.value ? playlist.value : documentFiles.value)
    function stepDocument(direction: -1 | 1) {
      const index = documentFiles.value.findIndex(item => item.name === props.obj.name)
      const target = index < 0 ? undefined : documentFiles.value[index + direction]
      if (target) openFile(target)
    }

    /** 播放列表导航：改 URL 的 `path`，与视频播放器原来的切集方式一致。 */
    // 只将手动起播意图传给目标文件，普通打开图片时保持静止。
    const playingPath = ref("")
    watch(() => props.path, path => {
      if (path !== playingPath.value) playingPath.value = ""
    })
    function playlistPlay(index: number, play = playingPath.value === props.path) {
      const item = playlist.value[index]
      if (!item) return
      const path = pathJoin(pathDir(props.path), item.name)
      // 图片不再自动轮播；视频连续播放意图仅传给视频。
      // 同类型沿用当前预览器（可能选过 360 / 外部播放器）；跨类型则切到对方的默认预览器
      const targetKind: MediaKind = isMediaKind(item, "image", typeExts.value) ? "image" : "video"
      playingPath.value = play && targetKind === "video" ? path : ""
      const preview = targetKind === mediaKind.value ? (current.value?.key ?? targetKind) : targetKind
      void router.replace({
        path: route.path,
        query: {
          ...route.query,
          path,
          preview,
        },
      })
    }

    // 手动导航才允许提示切换同级目录；自动播放始终保留原目录队列。
    watch([() => props.path, () => props.password], () => { stepSeq++; stepBusy.value = false })
    async function manualStep(direction: -1 | 1, imagesOnly = false) {
      if (stepBusy.value || siblingLoading.value || siblingFailed.value) return
      const index = playlist.value.findIndex(item => item.name === props.obj.name)
      if (index < 0) return
      const next = imagesOnly ? imageNeighbors.value.find(item => item.direction === direction)?.target ?? -1 : index + direction
      if (next >= 0 && next < playlist.value.length) return playlistPlay(next)
      const dir = previewDir.value
      if (dir === "/") { toast.info(t("home.preview.no_adjacent_directory")); return }
      const seq = ++stepSeq, password = props.password, parent = pathDir(dir)
      stepBusy.value = true
      try {
        const response = await fsList(parent, password, 1, 0)
        if (seq !== stepSeq) return
        if (response.code !== 200) { toast.warning(t("home.preview.directory_load_failed")); return }
        const folders = (response.data.content ?? []).filter(item => item.is_dir && validName(item.name)).sort(naturalOrder)
        const currentIndex = folders.findIndex(item => item.name === pathBase(dir))
        const adjacent = currentIndex < 0 ? undefined : folders[currentIndex + direction]
        if (!adjacent) { toast.info(t("home.preview.no_adjacent_directory")); return }
        const targetDir = pathJoin(parent, adjacent.name)
        const agree = await confirm({ title: t("home.preview.switch_directory_title"),
          description: t("home.preview.switch_directory_confirm", { path: targetDir }),
          confirmText: t("global.yes"), cancelText: t("global.no") })
        if (!agree || seq !== stepSeq) return
        const target = await fsList(targetDir, password, 1, 0)
        if (seq !== stepSeq) return
        if (target.code !== 200) { toast.warning(t("home.preview.directory_load_failed")); return }
        const media = (target.data.content ?? []).filter(item => validName(item.name) &&
          (isMediaKind(item, "image", typeExts.value) || (!imagesOnly && isMediaKind(item, "video", typeExts.value)))).sort(naturalOrder)
        const item = direction === 1 ? media[0] : media[media.length - 1]
        if (!item) { toast.info(t("home.preview.no_directory_media")); return }
        const path = pathJoin(targetDir, item.name)
        const kind = isMediaKind(item, "image", typeExts.value) ? "image" : "video"
        playingPath.value = kind === "video" && playingPath.value === props.path ? path : ""
        void router.replace({ path: route.path, query: { ...route.query, path, preview: kind === mediaKind.value ? (current.value?.key ?? kind) : kind } })
      } catch { if (seq === stepSeq) toast.warning(t("home.preview.directory_load_failed")) }
      finally { if (seq === stepSeq) stepBusy.value = false }
    }

    /**
     * 换预览器（视频 → 图片 / 文本）时剧院模式必须复位：否则离开视频后整页仍被
     * 锁定滚动，而铺满视口的容器已经不存在。换集（只有 `path` 变化）不算，剧院保持不变。
     */
    watch(
      () => current.value?.key,
      () => (theater.value = false),
    )

    // ---- 子组件异常收敛 -------------------------------------------------
    const error = ref("")
    onErrorCaptured((err) => {
      error.value = String((err as Error)?.message ?? err)
      return false
    })
    watch(
      [() => current.value?.key, () => props.path],
      () => (error.value = ""),
    )

    // ---- 通用动作 -------------------------------------------------------
    const mediaUrl = computed(() => rawLink(props.path, props.obj.raw_url, props.obj.sign))
    const downloadUrl = computed(() => downloadLink(props.path, props.obj.sign))

    const directoryToggleButton = ref<HTMLButtonElement>()
    const pathBar = ref<HTMLElement>()
    const crumbs = computed(() => {
      const parts = browserDir.value.split("/").filter(Boolean)
      return parts.map((name, i) => ({ name, path: "/" + parts.slice(0, i + 1).join("/") }))
    })
    const filter = ref("")
    const reverse = ref(false)
    const returnFolder = ref("")
    watch(browserDir, (dir, previous) => {
      const prefix = pathJoin(dir, "")
      returnFolder.value = previous.startsWith(prefix) ? previous.slice(prefix.length).split("/")[0] ?? "" : ""
      filter.value = ""
    })
    watch([pathBar, browserDir], ([bar]) => {
      if (bar) bar.scrollLeft = bar.scrollWidth
    }, { flush: "post" })
    const orderedRows = computed(() => sortFiles(directoryEntries.value, "name", reverse.value ? "desc" : "asc")
      .map((item, index) => ({ item, index })))
    const displayed = computed(() => {
      const keyword = filter.value.trim().toLowerCase()
      const rows = orderedRows.value
      return keyword ? rows.filter(row => row.item.name.toLowerCase().includes(keyword)) : rows
    })
    const rowHeight = 44
    const { list: visibleRows, containerProps, wrapperProps, scrollTo } = useVirtualList(displayed, { itemHeight: rowHeight, overscan: 6 })
    const directoryList = containerProps.ref
    watch([directoryList, () => props.path, displayed, browserDir], ([list, path, rows], previous) => {
      if (!list) return
      if (path !== previous[1]) returnFolder.value = ""
      const target = returnFolder.value || (browsesPreviewDir.value ? props.obj.name : "")
      const index = rows.findIndex(({ item }) => item.name === target)
      if (index < 0 && rows === previous[2] && browserDir.value === previous[3]) return
      const capacity = Math.max(1, Math.floor(list.clientHeight / rowHeight))
      if (index < 0) scrollTo(0)
      else if (index * rowHeight < list.scrollTop || (index + 1) * rowHeight > list.scrollTop + list.clientHeight)
        scrollTo(Math.max(0, index - Math.floor(capacity / 2)))
    }, { flush: "post" })

    async function moveRow(event: KeyboardEvent, index: number) {
      const last = displayed.value.length - 1
      const next = event.key === "Home" ? 0 : event.key === "End" ? last
        : event.key === "ArrowDown" ? Math.min(index + 1, last) : event.key === "ArrowUp" ? Math.max(0, index - 1) : null
      if (next === null) return
      event.preventDefault()
      event.stopPropagation()
      if (!visibleRows.value.some(row => row.index === next)) scrollTo(next)
      await nextTick()
      directoryList.value?.querySelector<HTMLButtonElement>(`[data-row="${next}"]`)?.focus()
    }

    const stageRef = ref<HTMLElement | null>(null)
    const mediaTools = ref<HTMLElement>()
    const rotateTools = ref<HTMLElement>()
    // 异步预览器挂载后再定位，避免目录加载和列表滚动反复抢走页面位置。
    watch([stageRef, mediaKind, () => props.path], ([stage, kind], _, onCleanup) => {
      if (!stage || !kind || typeof ResizeObserver === "undefined") return
      let frame = 0
      const locate = () => {
        const area = stage.querySelector<HTMLElement>(".ol-image-stage, .ol-mediaplayer-stage")
        if (!area) return
        mutations.disconnect()
        const resize = new ResizeObserver(() => {
          if (!area.clientHeight) return
          cancelAnimationFrame(frame)
          frame = requestAnimationFrame(() => {
            resize.disconnect()
            if (theater.value || document.fullscreenElement) return
            const header = document.querySelector(".ol-view-header")?.getBoundingClientRect()
            const top = Math.max(0, header?.bottom ?? 0)
            const card = stage.closest<HTMLElement>(".ui-card") ?? stage
            const rect = card.getBoundingClientRect()
            // Keep visible shared controls in place when switching media. Reposition only if the card is off screen.
            if (rect.top >= top && rect.top + 48 <= window.innerHeight) return
            window.scrollBy({ top: rect.top - top - 12, behavior: "instant" })
          })
        })
        resize.observe(area)
        onCleanup(() => resize.disconnect())
      }
      const mutations = new MutationObserver(locate)
      mutations.observe(stage, { childList: true, subtree: true })
      locate()
      onCleanup(() => {
        mutations.disconnect()
        cancelAnimationFrame(frame)
      })
    }, { flush: "post" })
    const reloadTick = ref(0)

    /**
     * 全屏状态：按钮要跟着变 —— 全屏时换文案与强调色，否则同一颗按钮
     * 在两种状态下长得一模一样，看不出当前处于哪一档（退出全屏只能靠猜）。
     */
    const isFullscreen = ref(false)

    function syncFullscreen() {
      isFullscreen.value = Boolean(stageRef.value) && document.fullscreenElement === stageRef.value
    }

    onMounted(() => document.addEventListener("fullscreenchange", syncFullscreen))
    onUnmounted(() => document.removeEventListener("fullscreenchange", syncFullscreen))

    function toggleFullscreen() {
      const el = stageRef.value
      if (!el) return
      // 视频全屏只展示画面和播放器控件，目录与预览工具条留在页面内。
      const videoButton = el.querySelector("ol-video-skin")?.shadowRoot?.querySelector<HTMLElement>("media-fullscreen-button")
      if (videoButton) {
        videoButton.click()
        return
      }
      if (document.fullscreenElement) void document.exitFullscreen()
      else void el.requestFullscreen?.()
    }

    function reload() {
      // query 不变时路由不会重新导航，因此用自增 tick 强制重建预览组件
      reloadTick.value += 1
      error.value = ""
    }

    const childProps = computed<PreviewProps & Record<string, unknown>>(() => {
      const base = {
        ...(current.value?.props ?? {}),
        obj: props.obj,
        path: props.path,
        provider: props.provider,
        // 统一给子组件一个可靠的媒体源，避免每个组件各写一遍兜底逻辑
        src: mediaUrl.value,
        download_url: downloadUrl.value,
        ...(current.value?.key === "download" ? { directoryPassword: props.password } : {}),
        // 归档预览据此判断条目类型，与主列表保持同一套可配置扩展名
        typeExts: typeExts.value,
      }
      if (current.value?.key === "audio") {
        return {
          ...base,
          trackIndex: tracks.value.findIndex(item => item.name === props.obj.name),
          trackCount: tracks.value.length,
          onTrackChange: (index: number) => {
            const track = tracks.value[index]
            if (track) openFile(track)
          },
        }
      }
      // 播放列表只注入给认这两个 prop 的图片/视频预览器，
      // 否则会作为普通 attrs 落到其它预览器根节点上
      if (!mediaKind.value) return base
      const media = { ...base, playlist: playlist.value, manualStep: (direction: -1 | 1) => void manualStep(direction) }
      if (mediaKind.value === "image") {
        return {
          ...media,
          playlistPlay,
          neighbors: imageNeighbors.value,
          swipeStep: (direction: -1 | 1) => void manualStep(direction, true),
          toolbarTarget: isFullscreen.value ? undefined : mediaTools.value,
          rotateTarget: isFullscreen.value ? undefined : rotateTools.value,
        }
      }
      return {
        ...media,
        playlistPlay: (index: number) => playlistPlay(index, true),
        hostList: true,
        siblings: siblingEntries.value,
        directoryPassword: props.password,
        playing: playingPath.value === props.path,
        toolbarTarget: isFullscreen.value || theater.value ? undefined : mediaTools.value,
        rotateTarget: isFullscreen.value || theater.value ? undefined : rotateTools.value,
        theater: theater.value,
        onTheaterChange: (open: boolean) => (theater.value = open),
      }
    })

    return () => {
      const entry = current.value
      const count = navigationFiles.value.length
      const index = navigationFiles.value.findIndex(item => item.name === props.obj.name)
      const directoryToggle = canShowDirectory.value && !theater.value && (
              <div class="ol-directory-tools">
                <button ref={directoryToggleButton} type="button" aria-expanded={!folded.value && canShowDirectory.value} disabled={!canShowDirectory.value} onClick={toggleList}>
                  {t(folded.value ? "home.preview.show_files" : "home.preview.hide_files")} ({directoryEntries.value.length})
                </button>
              </div>
            )
      return (
        <div class="ol-preview">
          <div class={["ol-preview-bar", mediaKind.value && "is-media"]}>
            <div class="ol-preview-leading">
            <div class="ol-preview-meta">
              <span class="ol-preview-name" title={props.obj.name}><FileName obj={props.obj} /></span>
              <span class="ol-preview-sub">
                {humanSize(props.obj.size)} · {formatTime(props.obj.modified)}
              </span>
              {props.provider && (
                <UiTag size="small" type="info">
                  {props.provider}
                </UiTag>
              )}
            </div>

            {mediaKind.value && <div ref={mediaTools} class="ol-preview-specific" />}
            </div>
            <div class={["ol-preview-actions", mediaKind.value && "is-media"]}>
              {!isFullscreen.value && (mediaKind.value || count > 0) && <>
                <UiButton class="ol-mist-preview-step" {...{ title: t("home.preview.prev") }} aria-label={t("home.preview.prev")} size="small" disabled={index < 0 || (!mediaKind.value && index === 0) || (count <= 1 && previewDir.value === "/") || stepBusy.value || siblingLoading.value || siblingFailed.value} onClick={() => mediaKind.value ? void manualStep(-1) : stepDocument(-1)}><UiIcon><ArrowLeft /></UiIcon><span class="ol-mist-sr-only">{t("home.preview.prev")}</span></UiButton>
                <UiButton class="ol-mist-preview-step" {...{ title: t("home.preview.next") }} aria-label={t("home.preview.next")} size="small" disabled={index < 0 || (!mediaKind.value && index === count - 1) || (count <= 1 && previewDir.value === "/") || stepBusy.value || siblingLoading.value || siblingFailed.value} onClick={() => mediaKind.value ? void manualStep(1) : stepDocument(1)}><UiIcon><ArrowRight /></UiIcon><span class="ol-mist-sr-only">{t("home.preview.next")}</span></UiButton>
                <span class="ol-preview-hint ol-preview-position">{index >= 0 ? index + 1 : 0} / {count}</span>
              </>}
              {!isFullscreen.value && (directoryToggle || (mediaKind.value && <span aria-hidden="true" class="ol-preview-slot-empty" />))}
              {(entries.value.length > 1 || !!mediaKind.value) && (
                <UiSelect
                  modelValue={entry?.key ?? ""}
                  size="xs"
                  disabled={entries.value.length <= 1}
                  style={{ width: mediaKind.value ? "100%" : "clamp(112px, 10vw, 150px)" }}
                  onUpdate:modelValue={(value: string | number | boolean) => select(String(value))}
                >
                  {entries.value.map((item) => (
                    <UiSelectOption key={item.key} label={item.name} value={item.key} />
                  ))}
                </UiSelect>
              )}
              <div class="ol-preview-quick">
              {mediaKind.value && <div ref={rotateTools} class="ol-preview-rotate" />}
              <span title={t("global.refresh")}>
              <UiButton size="small" aria-label={t("global.refresh")} onClick={reload}>
                <UiIcon>
                  <Refresh />
                </UiIcon>
              </UiButton>
              </span>
              <span title={t("home.preview.open_in_new_window")}>
              <UiButton size="small" aria-label={t("home.preview.open_in_new_window")} onClick={() => window.open(mediaUrl.value, "_blank", "noopener")}>
                <UiIcon>
                  <Link />
                </UiIcon>
              </UiButton>
              </span>
              <span title={t("home.toolbar.download")}>
              <UiButton
                aria-label={t("home.toolbar.download")}
                size="small"
                onClick={() => {
                  // 用隐藏链接触发浏览器原生下载，避免 window.open 被拦截
                  const a = document.createElement("a")
                  a.href = downloadUrl.value
                  a.download = props.obj.name
                  a.rel = "noopener"
                  document.body.appendChild(a)
                  a.click()
                  a.remove()
                }}
              >
                <UiIcon>
                  <Download />
                </UiIcon>
              </UiButton>
              </span>
              <span
                title={isFullscreen.value ? t("home.preview.exit_fullscreen") : t("home.preview.fullscreen")}
              >
                <UiButton
                  size="small"
                  type={isFullscreen.value ? "primary" : "default"}
                  onClick={toggleFullscreen}
                  aria-label={isFullscreen.value ? t("home.preview.exit_fullscreen") : t("home.preview.fullscreen")}
                >
                  <UiIcon>
                    <FullScreen />
                  </UiIcon>
                </UiButton>
              </span>
              </div>
            </div>
          </div>

          <div class={["ol-preview-stage", mediaKind.value === "video" && "is-video"]} ref={stageRef}>
            {isFullscreen.value && directoryToggle}
            <div class={["ol-directory-body", !folded.value && !theater.value && canShowDirectory.value && "is-open"]}>
            {error.value ? (
              <UiAlert
                type="error"
                showIcon={true}
                title={t("home.preview.failed_to_render", { message: error.value })}
                closable={false}
              />
            ) : entry ? (
              h(entry.component, { key: `${entry.key}:${reloadTick.value}:${entry.key === "image" ? "" : props.path}`, ...childProps.value })
            ) : null}
            {!folded.value && !theater.value && canShowDirectory.value && (
              <aside class="ol-directory-panel" aria-label={t("home.preview.directory_contents")}
                onKeydown={event => {
                  if (event.key !== "Escape" || (event.target instanceof HTMLInputElement && filter.value)) return
                  toggleList()
                  directoryToggleButton.value?.focus({ preventScroll: true })
                }}>
                <div class="ol-directory-head">
                  <strong>{t(browsesPreviewDir.value && !directoryEntries.value.some(item => item.is_dir) ? "home.preview.directory_files" : "home.preview.directory_contents")} ({filter.value.trim() && displayed.value.length + " / "}{directoryEntries.value.length})</strong>
                  <button type="button" aria-label={t("home.preview.hide_files")} onClick={toggleList}>×</button>
                </div>
                <div class="ol-directory-nav">
                  <button class="ol-directory-parent" type="button" disabled={browserDir.value === "/"}
                    aria-label={t("home.preview.parent_directory")} title={t("home.preview.parent_directory")}
                    onClick={() => navigateDirectory(pathDir(browserDir.value))}>
                    <UiIcon><ArrowUp /></UiIcon><span>{t("home.preview.parent_directory")}</span>
                  </button>
                  <div ref={pathBar} class="ol-directory-path" title={browserDir.value}>
                    <button type="button" disabled={browserDir.value === "/"} onClick={() => navigateDirectory("/")}>/</button>
                    {crumbs.value.map(({ name, path }, i) => (
                      <span key={path}>{i > 0 && "/"}<button type="button" title={path} disabled={path === browserDir.value}
                        onClick={() => navigateDirectory(path)}>{name}</button></span>
                    ))}
                  </div>
                </div>
                <div class="ol-directory-filter">
                  <input type="search" placeholder={t("home.nav.search")} aria-label={t("home.nav.search")}
                    value={filter.value} onInput={e => { filter.value = (e.target as HTMLInputElement).value }} />
                  <button type="button" aria-label={t(reverse.value ? "media.sort_asc" : "media.sort_desc")}
                    onClick={() => { reverse.value = !reverse.value }}>{reverse.value ? "↑" : "↓"}</button>
                </div>
                <div ref={directoryList} class="ol-directory-list" onScroll={containerProps.onScroll}>
                {directoryLoading.value ? <small role="status">{t("global.loading")}</small> : directoryFailed.value ? <button type="button" class="ol-directory-retry" onClick={retryDirectory}>{t("home.nav.failed")}</button> : !displayed.value.length ? <small>{t("media.filter_results_count", { count: 0 })}</small> : null}
                <div style={wrapperProps.value.style}>
                {visibleRows.value.map(({data: {item, index}, index: position}) => (
                  <button key={item.name} type="button" title={item.name} data-row={position} style={{ height: rowHeight + "px" }}
                    class={{ "is-folder": item.is_dir, "is-return": item.is_dir && item.name === returnFolder.value }}
                    onKeydown={event => void moveRow(event, position)}
                    aria-current={!item.is_dir && pathJoin(browserDir.value, item.name) === props.path ? "true" : undefined}
                    onClick={() => openFile(item, browserDir.value)}>
                    <span>{item.is_dir ? <UiIcon><Folder /></UiIcon> : item.thumb ? <ThumbIcon obj={item} size={32} /> : String(index + 1).padStart(2, "0")}</span>
                    <FileName obj={item} />
                    {item.is_dir ? <UiIcon><ArrowRight /></UiIcon> : <small>{humanSize(item.size)}</small>}
                  </button>
                ))}
                </div>
                </div>
              </aside>
            )}
            </div>
          </div>
        </div>
      )
    }
  },
})

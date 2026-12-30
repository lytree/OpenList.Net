import { writeMedia } from "~/api/media/workflow"
import { computed, defineComponent, onMounted, ref } from "vue"
import { useRouter } from "vue-router"
import {
  UiButton,
  UiCard,
  UiDialog,
  UiDialogBackdrop,
  UiDialogBody,
  UiDialogClose,
  UiDialogFooter,
  UiDialogHeader,
  UiDialogPopup,
  UiDialogPortal,
  UiDialogTitle,
  UiIcon,
  UiInput,
  UiSelect,
  UiSelectOption,
  UiSwitch,
  UiTag,
  toast,
} from "~/ui"
import { VexTable, VexColumn } from "~/components/table"
import { ArrowLeft, Film, MagicStick, Refresh } from "~/ui/icons"
import {
  MediaItemStatus,
  ORGANIZE_PATTERNS,
  mediaBatchCorrectItems,
  mediaBatchItemTags,
  mediaCancelOrganize,
  mediaConfirmOrganize,
  mediaControlOperation,
  mediaImageLink,
  mediaListItems,
  mediaListLibraries,
  mediaListItemFiles,
  mediaPlanOrganize,
  mediaPreviewOrganize,
  mediaScrapeItem,
  mediaSetFileScrape,
  mediaUndoOrganize,
  type MediaCorrectReq,
  type MediaFile,
  type MediaItem,
  type MediaLibrary,
  type MediaOperation,
  type OrganizeBatch,
  type OrganizePreset,
} from "~/api/media"
import ScrapeDialog from "~/components/ScrapeDialog"
import type { ScrapeTarget } from "~/components/ScrapeDialog"
import { useScrollMemory } from "~/composables/useScrollMemory"
import { t } from "~/i18n"
import { formatDuration, humanSize } from "~/utils/format"
import OrganizePreviewDialog from "./OrganizePreviewDialog"

const PAGE_SIZE = 20

/** 状态筛选项：空串 = 全部（不传 `status` 参数）。 */
const STATUS_FILTERS: Array<{ value: "" | MediaItemStatus; labelKey: string }> = [
  { value: "", labelKey: "media.items.all_status" },
  { value: MediaItemStatus.Pending, labelKey: "media.status_pending" },
  { value: MediaItemStatus.Matched, labelKey: "media.status_matched" },
  { value: MediaItemStatus.Unmatched, labelKey: "media.status_unmatched" },
]

/**
 * 媒体条目管理页 —— `/@manage/media-items`。
 *
 * 刮削入口此前散在客户侧（浏览页「选择模式」、详情页「刮削」「刮削此视频」），
 * 现在统一收到这里：客户访问界面只负责看和播，元数据维护是管理动作。
 *
 * 三个粒度都能在这一页完成：
 *   · 整库 —— 回媒体库页点行内 ✨（`/media/manage/library/libraries/{id}/scrape`，后台跑）；
 *   · 单条 —— 本页行内「刮削」（`/media/manage/scrape/items/{id}/run`，同步返回结果）；
 *   · 单文件 —— 文件面板里「刮削此视频」（`.../files/{fid}/scrape/run`，按文件名搜）。
 *
 * 单条与单文件都是同步接口：失败原因（provider 未配置 / 没匹配上 / FC2 要 cookie）
 * 由后端原文带回，直接 toast 出来，比整库那种只剩一个 failed 计数好排查。
 */
export default defineComponent({
  name: "MediaItems",
  setup() {
    const router = useRouter()

    const libraries = ref<MediaLibrary[]>([])
    /** 0 = 全部媒体库。 */
    const libraryId = ref(0)
    const keyword = ref("")
    const status = ref<"" | MediaItemStatus>("")
    const page = ref(1)

    const items = ref<MediaItem[]>([])
    const total = ref(0)
    const loading = ref(false)
    /** 当前列表实际生效的筛选条件快照：滚动位置按它分桶记忆。 */
    const appliedFilters = ref(JSON.stringify([0, "", ""]))

    // ---- 批量选择 --------------------------------------------------------
    const selectedIds = ref<Set<number>>(new Set())
    const selectedCount = computed(() => selectedIds.value.size)
    const allSelected = computed(
      () => items.value.length > 0 && items.value.every((item) => selectedIds.value.has(item.id)),
    )
    function toggleSelect(id: number) {
      const next = new Set(selectedIds.value)
      if (next.has(id)) next.delete(id)
      else next.add(id)
      selectedIds.value = next
    }
    function toggleSelectAll() {
      const next = new Set(selectedIds.value)
      if (allSelected.value) items.value.forEach((item) => next.delete(item.id))
      else items.value.forEach((item) => next.add(item.id))
      selectedIds.value = next
    }
    function clearSelection() {
      selectedIds.value = new Set()
    }

    useScrollMemory(
      () => appliedFilters.value,
      () => !loading.value && items.value.length > 0,
    )

    const libraryName = computed(() => {
      const map = new Map<number, string>()
      for (const lib of libraries.value) map.set(lib.id, lib.name)
      return map
    })

    async function loadLibraries() {
      const resp = await mediaListLibraries()
      // 403/未登录：留空列表，筛选栏只显示「全部媒体库」，条目接口自己会报错。
      libraries.value = resp.code === 200 ? resp.data : []
    }

    async function load() {
      loading.value = true
      try {
        const resp = await mediaListItems({
          library_id: libraryId.value || undefined,
          keyword: keyword.value.trim() || undefined,
          status: status.value === "" ? undefined : status.value,
          page: page.value,
          per_page: PAGE_SIZE,
          sort: "updated",
          desc: true,
        })
        if (resp.code !== 200) {
          items.value = []
          total.value = 0
          toast.error(resp.message)
          return
        }
        items.value = resp.data?.content ?? []
        total.value = resp.data?.total ?? 0
        // 换页 / 换筛选后不再保留旧勾选，避免对看不见的条目执行批量操作
        clearSelection()
      } finally {
        loading.value = false
      }
    }

    function reload() {
      page.value = 1
      appliedFilters.value = JSON.stringify([libraryId.value, status.value, keyword.value.trim()])
      void load()
    }

    // ---- 批量标签 --------------------------------------------------------
    const catalogField = ref("persons")
    const catalogName = ref("")
    const catalogCreate = ref(false)
    const undoToken = ref("")
    const catalogBusy = ref(false)
    async function archive(undo = false) {
      if (catalogBusy.value) return
      catalogBusy.value = true
      try {
        let token = undoToken.value
        if (!undo) {
          const name = catalogName.value.trim()
          if (!name) return toast.error("请输入实体名称")
          const plan = await writeMedia<{token:string; rows:{title:string; action:string}[]}>("catalog/batch/preview",{
            ids:[...selectedIds.value],field:catalogField.value,name,create:catalogCreate.value,
          })
          if (plan.code !== 200 || !plan.data) return toast.error(plan.message)
          const rows = plan.data.rows
          const names: Record<string,string> = {add:"新增",replace:"替换",skip:"跳过"}
          const counts = Object.keys(names).map(k => names[k]+" "+rows.filter(r => r.action === k).length)
          if (!window.confirm([name,counts.join(" · "),...rows.map(r => names[r.action]+" "+r.title)].join("\n"))) return
          token = plan.data.token
        }
        const result = await writeMedia<{rows:{action:string}[]}>("catalog/batch/"+token+(undo?"/undo":"/confirm"),{})
        if (result.code !== 200) return toast.error(result.message)
        undoToken.value = undo ? "" : token
        toast.success("已处理，跳过 "+result.data.rows.filter(r => r.action === "skip").length+" 项")
        await load()
      } finally { catalogBusy.value = false }
    }

    const batchTagOpen = ref(false)
    const batchAddTags = ref("")
    const batchRemoveTags = ref("")
    const batchTagBusy = ref(false)
    const splitTags = (text: string) =>
      text.split(/[,，\n]/).map((value) => value.trim()).filter(Boolean)

    function openBatchTags() {
      batchAddTags.value = ""
      batchRemoveTags.value = ""
      batchTagOpen.value = true
    }

    async function submitBatchTags() {
      const ids = [...selectedIds.value]
      const add = splitTags(batchAddTags.value)
      const remove = splitTags(batchRemoveTags.value)
      if (!ids.length || (!add.length && !remove.length) || batchTagBusy.value) return
      batchTagBusy.value = true
      try {
        const resp = await mediaBatchItemTags(ids, add, remove)
        if (resp.code !== 200) return toast.error(resp.message)
        toast.success(t("media.items.batch_done", { count: resp.data?.updated ?? ids.length }))
        batchTagOpen.value = false
        clearSelection()
        await load()
      } finally {
        batchTagBusy.value = false
      }
    }

    // ---- 批量修改（关键字段） --------------------------------------------
    const batchEditOpen = ref(false)
    const batchEditBusy = ref(false)
    const batchTitle = ref("")
    const batchYear = ref("")
    const batchRating = ref("")
    const batchOverview = ref("")

    function openBatchCorrect() {
      batchTitle.value = ""
      batchYear.value = ""
      batchRating.value = ""
      batchOverview.value = ""
      batchEditOpen.value = true
    }

    async function submitBatchCorrect() {
      const ids = [...selectedIds.value]
      if (!ids.length || batchEditBusy.value) return
      const patch: MediaCorrectReq = {}
      if (batchTitle.value.trim()) patch.title = batchTitle.value.trim()
      if (batchYear.value.trim()) {
        const year = Number(batchYear.value)
        if (!Number.isInteger(year) || year < 1800 || year > 2200)
          return toast.error(t("media.items.batch_year_invalid"))
        patch.year = year
      }
      if (batchRating.value.trim()) {
        const rating = Number(batchRating.value)
        if (!Number.isFinite(rating) || rating < 0 || rating > 10)
          return toast.error(t("media.items.batch_rating_invalid"))
        patch.rating = rating
      }
      if (batchOverview.value.trim()) patch.overview = batchOverview.value.trim()
      if (!Object.keys(patch).length) return toast.error(t("media.items.batch_empty"))
      batchEditBusy.value = true
      try {
        const resp = await mediaBatchCorrectItems(ids, patch)
        if (resp.code !== 200) return toast.error(resp.message)
        toast.success(t("media.items.batch_done", { count: resp.data?.updated ?? ids.length }))
        batchEditOpen.value = false
        clearSelection()
        await load()
      } finally {
        batchEditBusy.value = false
      }
    }

    onMounted(() => {
      void loadLibraries()
      void load()
    })

    // ---- 刮削 ------------------------------------------------------------
    //
    // 条目级与文件级共用同一个源选择框，区别只在 target 文案与最终调用带不带 fileId。
    const scrapeDialog = ref(false)
    const scrapePending = ref(false)
    /** 正在刮的条目；null 表示对话框没开。 */
    const scrapeItem = ref<MediaItem | null>(null)
    /** 正在刮的文件；null = 针对整条。 */
    const scrapeFile = ref<MediaFile | null>(null)

    const scrapeTarget = computed<ScrapeTarget>(() =>
      scrapeFile.value
        ? {
            kind: "file" as const,
            count: 1,
            fileLabel: scrapeFile.value.path.split("/").pop() ?? "",
          }
        : { kind: "item" as const, count: 1 },
    )

    function openScrape(item: MediaItem, file: MediaFile | null = null) {
      scrapeItem.value = item
      scrapeFile.value = file
      scrapeDialog.value = true
    }

    async function runScrape(provider: string) {
      const item = scrapeItem.value
      if (!item) return
      scrapePending.value = true
      try {
        const resp = await mediaScrapeItem(item.id, provider || undefined, scrapeFile.value?.id)
        if (resp.code !== 200) {
          // 400/404/502 的 message 是后端写好的可操作原因，原样透出。
          // 失败也会改状态（未匹配会落库），所以照样刷新一次。
          toast.error(resp.message || t("media.items.scrape_fail"))
          await load()
          return
        }
        toast.success(t("media.items.scrape_ok", { title: resp.data?.title || item.title }))
        scrapeDialog.value = false
        // 文件级刮削也会改写整条元数据，两处都要刷新
        await load()
        if (filesItem.value && filesItem.value.id === item.id) await loadFiles(item.id)
      } finally {
        scrapePending.value = false
      }
    }

    // ---- 文件面板 --------------------------------------------------------
    const filesVisible = ref(false)
    const filesItem = ref<MediaItem | null>(null)
    const files = ref<MediaFile[]>([])
    const filesLoading = ref(false)
    /** 正在改开关的文件 id，逐行禁用避免连点。 */
    const fileBusy = ref<number | null>(null)

    async function loadFiles(itemId: number) {
      filesLoading.value = true
      try {
        const resp = await mediaListItemFiles(itemId)
        files.value = resp.code === 200 ? (resp.data ?? []) : []
        if (resp.code !== 200) toast.error(resp.message)
      } finally {
        filesLoading.value = false
      }
    }

    function openFiles(item: MediaItem) {
      filesItem.value = item
      files.value = []
      filesVisible.value = true
      void loadFiles(item.id)
    }

    async function toggleFileScrape(file: MediaFile, enabled: boolean) {
      const item = filesItem.value
      if (!item) return
      fileBusy.value = file.id
      try {
        const resp = await mediaSetFileScrape(item.id, file.id, enabled)
        if (resp.code !== 200 || !resp.data) {
          toast.error(resp.message || t("media.scrape_file"))
          return
        }
        const index = files.value.findIndex((row) => row.id === file.id)
        if (index >= 0) files.value[index] = resp.data
      } finally {
        fileBusy.value = null
      }
    }

    // ---- 文件重命名（整理预览 → 执行，可在数据清理页撤销） ----------------
    const renameVisible = ref(false)
    const renameFile = ref<MediaFile | null>(null)
    const renameName = ref("")
    const renameBusy = ref(false)

    function openRename(file: MediaFile) {
      renameFile.value = file
      renameName.value = (file.path.split("/").pop() ?? "").replace(/\.[^.]+$/, "")
      renameVisible.value = true
    }

    /** 整理预览确认框：重命名先出预览（源 → 目标），确认后才真正移动。 */
    const pendingOrganize = ref<MediaOperation | null>(null)
    const organizeBusy = ref(false)

    async function submitRename() {
      const item = filesItem.value
      const file = renameFile.value
      const name = renameName.value.trim()
      if (!item || !file || !name || /[\\/]/.test(name) || renameBusy.value) return
      renameBusy.value = true
      try {
        const preview = await mediaPreviewOrganize(item.library_id, { fileId: file.id, name })
        if (preview.code !== 200 || !preview.data) return toast.error(preview.message)
        pendingOrganize.value = preview.data
        renameVisible.value = false
      } finally {
        renameBusy.value = false
      }
    }

    async function confirmOrganize() {
      const op = pendingOrganize.value
      if (!op || organizeBusy.value) return
      organizeBusy.value = true
      try {
        const applied = await mediaControlOperation(op.id, "apply")
        if (applied.code !== 200) return toast.error(applied.message)
        toast.success(t("media.items.renamed"))
        pendingOrganize.value = null
        if (filesItem.value) await loadFiles(filesItem.value.id)
        await load()
      } finally {
        organizeBusy.value = false
      }
    }

    function cancelOrganize() {
      const op = pendingOrganize.value
      pendingOrganize.value = null
      if (op && op.state === "preview") void mediaControlOperation(op.id, "cancel")
    }

    // ---- 批量整理（选中条目 → 模板计划 → 分组确认 → 撤销） ----------------
    const organizeBatchOpen = ref(false)
    const organizeBatch = ref<OrganizeBatch | null>(null)
    const organizeBatchLibraryId = ref(0)
    const organizeScopeIds = ref<number[]>([])
    const organizePlanPreset = ref<OrganizePreset>("movie")
    const organizePlanPattern = ref(ORGANIZE_PATTERNS.movie)
    const organizePlanning = ref(false)
    const organizeConfirmBusy = ref(false)
    const organizeUndoBusy = ref(false)
    const organizePlanError = ref("")

    function openBatchOrganize() {
      const selected = items.value.filter((item) => selectedIds.value.has(item.id))
      const libraryIds = new Set(selected.map((item) => item.library_id))
      if (selected.length === 0) return
      if (libraryIds.size > 1) {
        toast.error(t("media.organize_batch.single_library_only"))
        return
      }
      organizeBatchLibraryId.value = [...libraryIds][0]!
      organizeScopeIds.value = selected.map((item) => item.id)
      organizePlanPreset.value = "movie"
      organizePlanPattern.value = ORGANIZE_PATTERNS.movie
      organizeBatch.value = null
      organizePlanError.value = ""
      organizeBatchOpen.value = true
      void planOrganize()
    }

    async function planOrganize() {
      if (organizePlanning.value || organizeConfirmBusy.value) return
      if (!organizeBatchLibraryId.value || !organizePlanPattern.value.trim()) return
      organizePlanning.value = true
      organizePlanError.value = ""
      try {
        const resp = await mediaPlanOrganize(organizeBatchLibraryId.value, {
          preset: organizePlanPreset.value,
          pattern: organizePlanPattern.value.trim(),
          itemIds: organizeScopeIds.value,
        })
        if (resp.code !== 200 || !resp.data) {
          organizePlanError.value = resp.message || t("media.organize_batch.empty")
          return
        }
        organizeBatch.value = resp.data
      } finally {
        organizePlanning.value = false
      }
    }

    function changeOrganizePreset(preset: OrganizePreset) {
      if (organizePlanPreset.value === preset) return
      organizePlanPreset.value = preset
      organizePlanPattern.value = ORGANIZE_PATTERNS[preset]
      void planOrganize()
    }

    async function confirmOrganizeGroups(groupIds: number[]) {
      const batch = organizeBatch.value
      if (!batch || organizeConfirmBusy.value || groupIds.length === 0) return
      organizeConfirmBusy.value = true
      organizePlanError.value = ""
      try {
        const resp = await mediaConfirmOrganize(batch.id, batch.revision, groupIds)
        if (resp.code !== 200 || !resp.data) {
          organizePlanError.value = resp.message
          toast.error(resp.message)
          return
        }
        organizeBatch.value = resp.data
        toast.success(t("media.organize_batch.done"))
        await load()
      } finally {
        organizeConfirmBusy.value = false
      }
    }

    async function undoOrganizeBatch() {
      const batch = organizeBatch.value
      if (!batch || organizeUndoBusy.value) return
      organizeUndoBusy.value = true
      organizePlanError.value = ""
      try {
        const resp = await mediaUndoOrganize(batch.id, batch.revision)
        if (resp.code !== 200 || !resp.data) {
          organizePlanError.value = resp.message
          toast.error(resp.message)
          return
        }
        organizeBatch.value = resp.data
        toast.success(t("media.organize_batch.undone"))
        await load()
      } finally {
        organizeUndoBusy.value = false
      }
    }

    async function cancelOrganizeBatch() {
      const batch = organizeBatch.value
      if (!batch || organizeConfirmBusy.value) return
      if (batch.state !== "preview") {
        closeOrganizeBatch()
        return
      }
      organizeConfirmBusy.value = true
      try {
        const resp = await mediaCancelOrganize(batch.id, batch.revision)
        if (resp.code === 200 && resp.data) organizeBatch.value = resp.data
        toast.success(t("media.organize_batch.cancelled"))
        closeOrganizeBatch()
      } finally {
        organizeConfirmBusy.value = false
      }
    }

    function closeOrganizeBatch() {
      organizeBatchOpen.value = false
      organizeBatch.value = null
      organizePlanError.value = ""
    }

    // ---- 展示 ------------------------------------------------------------
    const pages = computed(() => Math.max(1, Math.ceil(total.value / PAGE_SIZE)))
    const enabledFiles = computed(() => files.value.filter((f) => f.scrape_enabled !== false).length)
    const allFilesOff = computed(
      () => files.value.length > 0 && enabledFiles.value === 0,
    )

    function statusLabel(value: MediaItemStatus): string {
      switch (value) {
        case MediaItemStatus.Matched:
          return t("media.status_matched")
        case MediaItemStatus.Unmatched:
          return t("media.status_unmatched")
        case MediaItemStatus.Ignored:
          return t("media.status_ignored")
        default:
          return t("media.status_pending")
      }
    }

    function statusType(value: MediaItemStatus): "success" | "warning" | "danger" | "info" {
      switch (value) {
        case MediaItemStatus.Matched:
          return "success"
        case MediaItemStatus.Unmatched:
          return "danger"
        case MediaItemStatus.Ignored:
          return "info"
        default:
          return "warning"
      }
    }

    /** 来源显示：人工改过的记 local，其余显示 provider 名（tmdb / code）；空则是没刮过。 */
    function providerLabel(item: MediaItem): string {
      const provider = item.metadata_provider
      if (!provider) return "—"
      if (provider.toLowerCase() === "local") return t("media.items.provider_local")
      return provider.toUpperCase()
    }

    return () => (
      <div class="ol-manage-page">
        <div class="ol-manage-toolbar">
          <h2 class="ol-manage-h2">{t("media.items.title")}</h2>
          <div class="ol-manage-actions">
            <UiButton size="small" onClick={() => router.push("/@manage/media")}>
              <UiIcon style={{ marginRight: "4px" }}>
                <ArrowLeft />
              </UiIcon>
              {t("media.items.back")}
            </UiButton>
            <UiButton size="small" loading={loading.value} onClick={() => void load()}>
              <UiIcon>
                <Refresh />
              </UiIcon>
            </UiButton>
          </div>
        </div>

        <UiCard shadow="never">
          {/* 筛选栏：换库/换状态立刻回第一页 —— 留在第 7 页看一个只有 2 页的结果集是空页 */}
          <div class="ol-media-items-filters">
            <UiSelect
              modelValue={libraryId.value}
              size="small"
              style={{ width: "180px" }}
              onUpdate:modelValue={(value: number | string) => {
                libraryId.value = Number(value)
                reload()
              }}
            >
              <UiSelectOption label={t("media.items.all_libraries")} value={0} />
              {libraries.value.map((lib) => (
                <UiSelectOption key={lib.id} label={lib.name} value={lib.id} />
              ))}
            </UiSelect>

            <UiSelect
              modelValue={status.value}
              size="small"
              style={{ width: "150px" }}
              onUpdate:modelValue={(value: number | string) => {
                status.value = value === "" ? "" : (Number(value) as MediaItemStatus)
                reload()
              }}
            >
              {STATUS_FILTERS.map((filter) => (
                <UiSelectOption key={String(filter.value)} label={t(filter.labelKey)} value={filter.value} />
              ))}
            </UiSelect>

            <UiInput
              modelValue={keyword.value}
              size="sm"
              style={{ width: "220px" }}
              placeholder={t("media.items.keyword_placeholder")}
              onUpdate:modelValue={(value: string) => (keyword.value = value)}
              onKeydown={(event: KeyboardEvent) => {
                if (event.key === "Enter" && !event.isComposing) reload()
              }}
            />
            <UiButton size="small" onClick={reload}>
              {t("media.items.search")}
            </UiButton>
            <span class="ol-field-help">
              {t("media.items.total", { count: total.value })}
            </span>
            {items.value.length > 0 && (
              <label class="ol-field-help" style={{ display: "inline-flex", alignItems: "center", gap: "4px" }}>
                <input type="checkbox" checked={allSelected.value} onChange={toggleSelectAll} />
                {t("media.items.select_all")}
              </label>
            )}
          </div>

          {/* 批量操作条：勾选条目后出现 */}
          {!!undoToken.value && <UiButton disabled={catalogBusy.value} onClick={() => archive(true)}>撤销上次归档</UiButton>}
          {selectedCount.value > 0 && (
            <div
              class="ol-media-items-batch"
              style={{ display: "flex", alignItems: "center", gap: "8px", margin: "8px 0" }}
            >
              <span class="ol-field-help">
                {t("media.items.selected_count", { count: selectedCount.value })}
              </span>
              <select aria-label="归档字段" value={catalogField.value} onChange={e => catalogField.value = (e.target as HTMLSelectElement).value}>
                <option value="persons">追加演员</option><option value="studio">片商</option><option value="series">系列</option>
              </select>
              <input aria-label="归档名称" placeholder="名称或人物别名" value={catalogName.value} onInput={e => catalogName.value = (e.target as HTMLInputElement).value}/>
              <label><input type="checkbox" checked={catalogCreate.value} onChange={e => catalogCreate.value = (e.target as HTMLInputElement).checked}/>新建</label>
              <UiButton size="small" disabled={catalogBusy.value} onClick={() => archive()}>预览归档</UiButton>
              <UiButton size="small" onClick={openBatchTags}>
                {t("media.items.batch_tags")}
              </UiButton>
              <UiButton size="small" onClick={openBatchCorrect}>
                {t("media.items.batch_edit")}
              </UiButton>
              <UiButton size="small" onClick={openBatchOrganize}>
                {t("media.organize_batch.button")}
              </UiButton>
              <UiButton size="small" text={true} onClick={clearSelection}>
                {t("media.items.clear_selection")}
              </UiButton>
            </div>
          )}

          <VexTable data={items.value} size="small" style={{ width: "100%" }} v-loading={loading.value}>
            <VexColumn label="" width={40}>
              {{
                default: ({ row }: { row: MediaItem }) => (
                  <input
                    type="checkbox"
                    checked={selectedIds.value.has(row.id)}
                    onChange={() => toggleSelect(row.id)}
                    aria-label={row.title}
                  />
                ),
              }}
            </VexColumn>
            <VexColumn label={t("media.items.col_poster")} width={72}>
              {{
                default: ({ row }: { row: MediaItem }) => (
                  // 没刮到海报时 /items/{id}/image 会 404：隐藏 img 露出底色占位，
                  // 比在表格里挂一个破图标干净
                  <span class="ol-media-items-poster">
                    <img
                      src={mediaImageLink(row.id)}
                      alt=""
                      onError={(event: Event) => {
                        const img = event.currentTarget as HTMLImageElement
                        img.style.visibility = "hidden"
                      }}
                    />
                  </span>
                ),
              }}
            </VexColumn>
            <VexColumn label={t("media.items.col_title")} minWidth={260}>
              {{
                default: ({ row }: { row: MediaItem }) => (
                  <div>
                    <div>
                      {row.title}
                      {row.year ? <span class="ol-muted"> ({row.year})</span> : null}
                      {row.code ? <span class="ol-muted"> · {row.code}</span> : null}
                    </div>
                    <div class="ol-field-help">{row.directory_path}</div>
                  </div>
                ),
              }}
            </VexColumn>
            <VexColumn label={t("media.items.col_library")} width={130}>
              {{
                default: ({ row }: { row: MediaItem }) =>
                  libraryName.value.get(row.library_id) ?? `#${row.library_id}`,
              }}
            </VexColumn>
            <VexColumn label={t("media.items.col_status")} width={100}>
              {{
                default: ({ row }: { row: MediaItem }) => (
                  <UiTag size="small" type={statusType(row.status)}>
                    {statusLabel(row.status)}
                  </UiTag>
                ),
              }}
            </VexColumn>
            <VexColumn label={t("media.items.col_provider")} width={110}>
              {{ default: ({ row }: { row: MediaItem }) => providerLabel(row) }}
            </VexColumn>
            <VexColumn label={t("global.operations")} width={160} align="center" fixed="right">
              {{
                default: ({ row }: { row: MediaItem }) => (
                  <div class="ol-manage-row-ops">
                    <span title={t("media.items.action_scrape")}>
                      <UiButton
                        size="small"
                        text={true}
                        type="primary"
                        onClick={() => openScrape(row)}
                      >
                        <UiIcon>
                          <MagicStick />
                        </UiIcon>
                      </UiButton>
                    </span>
                    <span title={t("media.items.action_files")}>
                      <UiButton size="small" text={true} onClick={() => openFiles(row)}>
                        <UiIcon>
                          <Film />
                        </UiIcon>
                      </UiButton>
                    </span>
                  </div>
                ),
              }}
            </VexColumn>
          </VexTable>

          <div style={{ display: "flex", justifyContent: "flex-end", gap: "8px", marginTop: "12px" }}>
            <UiButton
              size="small"
              disabled={page.value <= 1}
              onClick={() => {
                page.value -= 1
                void load()
              }}
            >
              {t("media.items.prev")}
            </UiButton>
            <span class="ol-field-help" style={{ alignSelf: "center" }}>
              {page.value} / {pages.value}
            </span>
            <UiButton
              size="small"
              disabled={page.value >= pages.value}
              onClick={() => {
                page.value += 1
                void load()
              }}
            >
              {t("media.items.next")}
            </UiButton>
          </div>
        </UiCard>

        {/* 文件面板：单条目录里混了多个视频时，条目级刮削只能挑一个名字去搜 */}
        <UiDialog open={filesVisible.value} onOpenChange={(open: boolean) => (filesVisible.value = open)}>
          <UiDialogPortal>
            <UiDialogBackdrop />
            <UiDialogPopup style={{ "--ui-dialog-width": "960px" }}>
              <UiDialogHeader>
                <UiDialogTitle>
                  {t("media.items.files_title", { name: filesItem.value?.title ?? "" })}
                </UiDialogTitle>
              </UiDialogHeader>
              <UiDialogBody>
                <div class="ol-dialog-stack">
                  <div class="ol-dialog-hint">{t("media.items.files_hint")}</div>
                  {allFilesOff.value ? (
                    <div class="ol-scrape-source-warn">{t("media.items.all_files_off")}</div>
                  ) : null}

                  <VexTable data={files.value} size="small" style={{ width: "100%" }} v-loading={filesLoading.value}>
                    <VexColumn label={t("media.items.col_file")} minWidth={240}>
                      {{
                        default: ({ row }: { row: MediaFile }) => (
                          <div class="ol-media-items-file">
                            <div>{row.path.split("/").pop()}</div>
                            <div class="ol-field-help">{row.path}</div>
                          </div>
                        ),
                      }}
                    </VexColumn>
                    <VexColumn label={t("media.items.col_duration")} width={90}>
                      {{ default: ({ row }: { row: MediaFile }) => formatDuration(row.duration_seconds) }}
                    </VexColumn>
                    <VexColumn label={t("media.items.col_resolution")} width={100}>
                      {{ default: ({ row }: { row: MediaFile }) => row.resolution || "—" }}
                    </VexColumn>
                    <VexColumn label={t("media.items.col_size")} width={90}>
                      {{ default: ({ row }: { row: MediaFile }) => humanSize(row.size) }}
                    </VexColumn>
                    <VexColumn label={t("media.scrape_file")} width={100}>
                      {{
                        default: ({ row }: { row: MediaFile }) => (
                          <UiSwitch
                            modelValue={row.scrape_enabled !== false}
                            disabled={fileBusy.value === row.id}
                            onUpdate:modelValue={(value: boolean | string | number) =>
                              void toggleFileScrape(row, !!value)
                            }
                          />
                        ),
                      }}
                    </VexColumn>
                    <VexColumn label={t("global.operations")} width={180}>
                      {{
                        default: ({ row }: { row: MediaFile }) => (
                          <div class="ol-manage-row-ops">
                            <span title={t("media.scrape_file_run_hint")}>
                              <UiButton
                                size="small"
                                text={true}
                                type="primary"
                                onClick={() => filesItem.value && openScrape(filesItem.value, row)}
                              >
                                {t("media.scrape_file_run")}
                              </UiButton>
                            </span>
                            <UiButton size="small" text={true} onClick={() => openRename(row)}>
                              {t("media.items.rename")}
                            </UiButton>
                          </div>
                        ),
                      }}
                    </VexColumn>
                  </VexTable>

                  {files.value.length === 0 && !filesLoading.value ? (
                    <div class="ol-muted" style={{ padding: "12px 0", textAlign: "center" }}>
                      {t("media.items.no_files")}
                    </div>
                  ) : null}
                </div>
              </UiDialogBody>
              <UiDialogFooter>
                <UiDialogClose asChild>
                  <UiButton>{t("global.close")}</UiButton>
                </UiDialogClose>
              </UiDialogFooter>
            </UiDialogPopup>
          </UiDialogPortal>
        </UiDialog>

        {/* 重命名对话框：只改文件名（保留扩展名），会生成可撤销的整理记录 */}
        <UiDialog open={renameVisible.value} onOpenChange={(open: boolean) => (renameVisible.value = open)}>
          <UiDialogPortal>
            <UiDialogBackdrop />
            <UiDialogPopup style={{ "--ui-dialog-width": "420px" }}>
              <UiDialogHeader>
                <UiDialogTitle>{t("media.items.rename")}</UiDialogTitle>
              </UiDialogHeader>
              <UiDialogBody>
                <div class="ol-dialog-stack">
                  <div class="ol-dialog-hint">{t("media.items.rename_hint")}</div>
                  <UiInput
                    modelValue={renameName.value}
                    placeholder={t("media.items.rename_name")}
                    onUpdate:modelValue={(value: string) => (renameName.value = value)}
                    onKeydown={(event: KeyboardEvent) => {
                      if (event.key === "Enter" && !event.isComposing) void submitRename()
                    }}
                  />
                </div>
              </UiDialogBody>
              <UiDialogFooter>
                <UiDialogClose asChild>
                  <UiButton>{t("global.close")}</UiButton>
                </UiDialogClose>
                <UiButton
                  loading={renameBusy.value}
                  disabled={!renameName.value.trim()}
                  onClick={() => void submitRename()}
                >
                  {t("media.items.rename")}
                </UiButton>
              </UiDialogFooter>
            </UiDialogPopup>
          </UiDialogPortal>
        </UiDialog>

        {/* 批量标签：加/减标签同时应用到所有选中条目，其余标签保持不动 */}
        <UiDialog open={batchTagOpen.value} onOpenChange={(open: boolean) => (batchTagOpen.value = open)}>
          <UiDialogPortal>
            <UiDialogBackdrop />
            <UiDialogPopup style={{ "--ui-dialog-width": "460px" }}>
              <UiDialogHeader>
                <UiDialogTitle>{t("media.items.batch_tags")}</UiDialogTitle>
              </UiDialogHeader>
              <UiDialogBody>
                <div class="ol-dialog-stack">
                  <div class="ol-dialog-hint">
                    {t("media.items.batch_tags_hint", { count: selectedCount.value })}
                  </div>
                  <UiInput
                    modelValue={batchAddTags.value}
                    placeholder={t("media.items.batch_add_tags")}
                    onUpdate:modelValue={(value: string) => (batchAddTags.value = value)}
                  />
                  <UiInput
                    modelValue={batchRemoveTags.value}
                    placeholder={t("media.items.batch_remove_tags")}
                    onUpdate:modelValue={(value: string) => (batchRemoveTags.value = value)}
                  />
                </div>
              </UiDialogBody>
              <UiDialogFooter>
                <UiDialogClose asChild>
                  <UiButton>{t("global.close")}</UiButton>
                </UiDialogClose>
                <UiButton loading={batchTagBusy.value} onClick={() => void submitBatchTags()}>
                  {t("media.items.batch_apply")}
                </UiButton>
              </UiDialogFooter>
            </UiDialogPopup>
          </UiDialogPortal>
        </UiDialog>

        {/* 批量修改：留空的字段不改，其余应用到所有选中条目（字段所有权记为 manual） */}
        <UiDialog open={batchEditOpen.value} onOpenChange={(open: boolean) => (batchEditOpen.value = open)}>
          <UiDialogPortal>
            <UiDialogBackdrop />
            <UiDialogPopup style={{ "--ui-dialog-width": "460px" }}>
              <UiDialogHeader>
                <UiDialogTitle>{t("media.items.batch_edit")}</UiDialogTitle>
              </UiDialogHeader>
              <UiDialogBody>
                <div class="ol-dialog-stack">
                  <div class="ol-dialog-hint">
                    {t("media.items.batch_edit_hint", { count: selectedCount.value })}
                  </div>
                  <UiInput
                    modelValue={batchTitle.value}
                    placeholder={t("media.items.batch_title")}
                    onUpdate:modelValue={(value: string) => (batchTitle.value = value)}
                  />
                  <UiInput
                    modelValue={batchYear.value}
                    placeholder={t("media.items.batch_year")}
                    onUpdate:modelValue={(value: string) => (batchYear.value = value)}
                  />
                  <UiInput
                    modelValue={batchRating.value}
                    placeholder={t("media.items.batch_rating")}
                    onUpdate:modelValue={(value: string) => (batchRating.value = value)}
                  />
                  <UiInput
                    modelValue={batchOverview.value}
                    placeholder={t("media.items.batch_overview")}
                    onUpdate:modelValue={(value: string) => (batchOverview.value = value)}
                  />
                </div>
              </UiDialogBody>
              <UiDialogFooter>
                <UiDialogClose asChild>
                  <UiButton>{t("global.close")}</UiButton>
                </UiDialogClose>
                <UiButton loading={batchEditBusy.value} onClick={() => void submitBatchCorrect()}>
                  {t("media.items.batch_apply")}
                </UiButton>
              </UiDialogFooter>
            </UiDialogPopup>
          </UiDialogPortal>
        </UiDialog>

        {/* 整理预览确认：展示源/目标路径，确认后执行移动（可去数据清理页撤销） */}
        <OrganizePreviewDialog
          open={Boolean(pendingOrganize.value)}
          operation={pendingOrganize.value}
          busy={organizeBusy.value}
          onConfirm={() => void confirmOrganize()}
          onCancel={cancelOrganize}
        />

        {/* 批量整理：模板预览 → 分组确认 → 结果与撤销 */}
        <OrganizePreviewDialog
          mode="batch"
          open={organizeBatchOpen.value}
          batch={organizeBatch.value}
          planning={organizePlanning.value}
          planError={organizePlanError.value}
          preset={organizePlanPreset.value}
          pattern={organizePlanPattern.value}
          busy={organizeConfirmBusy.value}
          undoBusy={organizeUndoBusy.value}
          onPresetChange={changeOrganizePreset}
          onPatternChange={(value: string) => (organizePlanPattern.value = value)}
          onRegenerate={() => void planOrganize()}
          onConfirmGroups={(ids: number[]) => void confirmOrganizeGroups(ids)}
          onUndoBatch={() => void undoOrganizeBatch()}
          onCancelBatch={() => void cancelOrganizeBatch()}
          onCancel={closeOrganizeBatch}
        />

        <ScrapeDialog
          visible={scrapeDialog.value}
          target={scrapeTarget.value}
          pending={scrapePending.value}
          onUpdate:visible={(visible: boolean) => (scrapeDialog.value = visible)}
          onConfirm={(provider: string) => void runScrape(provider)}
        />
      </div>
    )
  },
})

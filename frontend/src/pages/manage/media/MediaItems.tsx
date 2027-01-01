import { mediaPreviewCatalogBatch, mediaApplyCatalogBatch, type CatalogRow } from "~/api/media/catalogAdmin"
import { computed, defineComponent, onBeforeUnmount, onMounted, ref } from "vue"
import { useRouter } from "vue-router"
import {
  UiAlert,
  UiButton,
  UiCard,
  UiCheckbox,
  confirm,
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
import { ArrowLeft, Film, Link, MagicStick, Refresh } from "~/ui/icons"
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
  mediaMissingFiles,
  type MissingMediaFile,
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
import ResourceGraphDialog from "./ResourceGraphDialog"
import ReaderGrantWorkPicker from "./ReaderGrantWorkPicker"
import StandaloneWorkPanel from "./StandaloneWorkPanel"
import { useIsPhone } from "~/composables/useIsPhone"
import { stageMediaManagement, clearMediaManagement } from "~/composables/mediaManagementIntent"
import "./mediaManagement.scss"

const PAGE_SIZE = 20

/** 状态筛选项：空串 = 全部（不传 `status` 参数）。 */
const STATUS_FILTERS: Array<{ value: "" | MediaItemStatus; labelKey: string }> = [
  { value: "", labelKey: "media.items.all_status" },
  { value: MediaItemStatus.Pending, labelKey: "media.status_pending" },
  { value: MediaItemStatus.Matched, labelKey: "media.status_matched" },
  { value: MediaItemStatus.Unmatched, labelKey: "media.status_unmatched" },
  { value: MediaItemStatus.Candidate, labelKey: "media.review.candidate" },
  { value: MediaItemStatus.Ignored, labelKey: "media.status_ignored" },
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
    const isPhone = useIsPhone()
    const tr=(key:string)=>t("media.items."+key)
    let disposed=false,listSeq=0,fileSeq=0
    onBeforeUnmount(()=>{disposed=true;listSeq++;fileSeq++})

    const libraries = ref<MediaLibrary[]>([])
    /** 0 = 全部媒体库。 */
    const libraryId = ref(0)
    const keyword = ref("")
    const status = ref<"" | MediaItemStatus>("")
    const page = ref(1)

    const items = ref<MediaItem[]>([])
    const total = ref(0)
    const loading = ref(false)
    const listError = ref("")
    const listNotice = ref("")
    /** 当前列表实际生效的筛选条件快照：滚动位置按它分桶记忆。 */
    const appliedFilters = ref(JSON.stringify([0, "", ""]))

    // ---- 批量选择 --------------------------------------------------------
    const selectedIds = ref<Set<number>>(new Set())
    const selectedCount = computed(() => selectedIds.value.size)
    const allSelected = computed(
      () => items.value.some(item=>!item.additional_read_only&&!item.content_protected) && items.value.filter(item=>!item.additional_read_only&&!item.content_protected).every(item=>selectedIds.value.has(item.id)),
    )
    function toggleSelect(id: number) {
      if (loading.value || pageLocked.value || !items.value.some(i=>i.id===id&&!i.additional_read_only&&!i.content_protected)) return
      const next = new Set(selectedIds.value)
      if (next.has(id)) next.delete(id)
      else next.add(id)
      selectedIds.value = next
    }
    function toggleSelectAll() {
      if(loading.value||pageLocked.value)return
      const next = new Set(selectedIds.value)
      if (allSelected.value) items.value.forEach((item) => next.delete(item.id))
      else items.value.filter(item=>!item.additional_read_only&&!item.content_protected).forEach((item) => next.add(item.id))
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
      try{const resp=await mediaListLibraries();if(!disposed)libraries.value=resp.code===200?(resp.data??[]):[]}catch{if(!disposed)libraries.value=[]}
    }

    async function load() {
      const ticket=++listSeq;loading.value=true;listError.value="";items.value=[];total.value=0;clearSelection()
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
        if(disposed||ticket!==listSeq)return
        if(resp.code!==200||!resp.data||!Array.isArray(resp.data.content)){listError.value=resp.message||tr("list_failed");return}
        if(!resp.data.content.length&&resp.data.total>0&&page.value>1){page.value=Math.max(1,Math.min(page.value-1,Math.ceil(resp.data.total/PAGE_SIZE)));return await load()}
        items.value=resp.data.content;total.value=resp.data.total
      }catch{if(!disposed&&ticket===listSeq)listError.value=tr("list_failed")}
      finally{if(!disposed&&ticket===listSeq)loading.value=false}
    }

    function reload() {
      if(pageLocked.value)return
      listNotice.value="";page.value = 1
      appliedFilters.value = JSON.stringify([libraryId.value, status.value, keyword.value.trim()])
      void load()
    }

    // ---- 批量标签 --------------------------------------------------------
    const catalogField = ref("persons")
    const catalogName = ref("")
    const catalogCreate = ref(false)
    const undoToken = ref("")
    const catalogBusy = ref(false)
    const catalogUncertain=ref(false)
    const catalogReceipt=ref<CatalogRow[]>([])
    const catalogPending=ref<{token:string;action:"confirm"|"undo";ids:number[]}>()
    function exactCatalog(rows:CatalogRow[]|undefined,ids:number[]){return Array.isArray(rows)&&rows.length===ids.length&&new Set(rows.map(r=>r.id)).size===ids.length&&rows.every(r=>ids.includes(r.id)&&Number.isSafeInteger(r.revision)&&["add","replace","skip"].includes(r.action))}
    async function applyCatalog(input:{token:string;action:"confirm"|"undo";ids:number[]}){
      catalogPending.value=input
      try{const r=await mediaApplyCatalogBatch(input.token,input.action)
        if(r.code!==200||r.data?.state!==input.action||!exactCatalog(r.data?.rows,input.ids)||!Array.isArray(r.data?.plan?.ids)||r.data.plan.ids.length!==input.ids.length||!input.ids.every(id=>r.data.plan.ids.includes(id))){catalogUncertain.value=true;listNotice.value=tr("catalog_unknown");return}
        catalogUncertain.value=false;catalogPending.value=undefined;listNotice.value="";catalogReceipt.value=r.data.rows;undoToken.value=input.action==="undo"?"":input.token
        toast.success(tr("catalog_done"));await load()
      }catch{catalogUncertain.value=true;listNotice.value=tr("catalog_unknown")}
    }
    async function retryCatalog(){const input=catalogPending.value;if(!input||pageLocked.value)return;catalogBusy.value=true;try{if(await confirm({title:tr("catalog_retry"),description:tr("catalog_retry_hint"),confirmText:tr("catalog_retry"),cancelText:t("media.cancel")}))await applyCatalog(input)}finally{catalogBusy.value=false}}
    async function archive(undo = false) {
      if (catalogBusy.value||loading.value||catalogUncertain.value) return
      catalogBusy.value = true
      try {
        let token = undoToken.value
        const ids=undo?catalogReceipt.value.map(r=>r.id):[...selectedIds.value]
        if (!undo) {
          const name = catalogName.value.trim()
          if (!name||!selectedIds.value.size) return toast.error(tr("catalog_name_required"))
          const plan = await mediaPreviewCatalogBatch({
            ids,field:catalogField.value,name,create:catalogCreate.value,
          })
          if (plan.code !== 200 || !plan.data) return toast.error(plan.message)
          const rows = plan.data.rows
          const names:Record<string,string>={add:tr("catalog_add"),replace:tr("catalog_replace"),skip:tr("catalog_skip")}
          if(!plan.data.token||!exactCatalog(rows,ids))return toast.error(tr("catalog_invalid"))
          const counts=Object.keys(names).map(k=>names[k]+" "+rows.filter(r=>r.action===k).length)
          if(!await confirm({title:tr("catalog_preview"),description:[name,counts.join(" · "),...rows.map(r=>names[r.action]+" "+r.title)].join("\n"),confirmText:tr("catalog_confirm"),cancelText:t("media.cancel")}))return
          token=plan.data.token
        }
        if(undo&&!await confirm({title:tr("catalog_undo"),description:tr("catalog_undo_hint"),confirmText:tr("catalog_undo"),cancelText:t("media.cancel")}))return
        if(token&&ids.length)await applyCatalog({token,action:undo?"undo":"confirm",ids})
      }catch{listNotice.value=tr("list_failed")}finally{catalogBusy.value=false}
    }

    const batchTagOpen = ref(false)
    const batchTargetIds=ref<number[]>([])
    const batchUncertain=ref(false)
    const batchAddTags = ref("")
    const batchRemoveTags = ref("")
    const batchTagBusy = ref(false)
    const splitTags = (text: string) =>
      text.split(/[,，\n]/).map((value) => value.trim()).filter(Boolean)

    function openBatchTags() {
      if(loading.value||pageLocked.value||!selectedCount.value)return
      batchTargetIds.value=[...selectedIds.value];batchUncertain.value=false
      batchAddTags.value = ""
      batchRemoveTags.value = ""
      batchTagOpen.value = true
    }

    async function submitBatchTags() {
      const ids = [...batchTargetIds.value]
      const add = [...new Set(splitTags(batchAddTags.value))]
      const remove = [...new Set(splitTags(batchRemoveTags.value))]
      if(!ids.length||(!add.length&&!remove.length)||batchTagBusy.value||batchUncertain.value)return
      if(add.some(tag=>remove.includes(tag)))return toast.error(tr("tag_conflict"))
      batchTagBusy.value = true
      try {
        const resp = await mediaBatchItemTags(ids, add, remove)
        if(resp.code!==200||!Number.isInteger(resp.data?.updated)||resp.data.updated<0||resp.data.updated>ids.length){batchUncertain.value=true;listNotice.value=tr("batch_unknown");return}
        toast.success(t("media.items.batch_done",{count:resp.data.updated}))
        batchTagOpen.value = false
        clearSelection()
        await load()
      }catch{batchUncertain.value=true;listNotice.value=tr("batch_unknown")}finally{batchTagBusy.value=false}
    }

    // ---- 批量修改（关键字段） --------------------------------------------
    const batchEditOpen = ref(false)
    const batchEditBusy = ref(false)
    const batchTitle = ref("")
    const batchYear = ref("")
    const batchRating = ref("")
    const batchOverview = ref("")

    function openBatchCorrect() {
      if(loading.value||pageLocked.value||!selectedCount.value)return
      batchTargetIds.value=[...selectedIds.value];batchUncertain.value=false
      batchTitle.value = ""
      batchYear.value = ""
      batchRating.value = ""
      batchOverview.value = ""
      batchEditOpen.value = true
    }

    async function submitBatchCorrect() {
      const ids = [...batchTargetIds.value]
      if (!ids.length || batchEditBusy.value || batchUncertain.value) return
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
        if(resp.code!==200||!Number.isInteger(resp.data?.updated)||resp.data.updated<0||resp.data.updated>ids.length){batchUncertain.value=true;listNotice.value=tr("batch_unknown");return}
        toast.success(t("media.items.batch_done",{count:resp.data.updated}))
        batchEditOpen.value = false
        clearSelection()
        await load()
      }catch{batchUncertain.value=true;listNotice.value=tr("batch_unknown")}finally{batchEditBusy.value=false}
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
      if(item.additional_read_only||item.content_protected||scrapePending.value||(!file&&(pageLocked.value||loading.value)))return
      scrapeItem.value = item
      scrapeFile.value = file
      scrapeDialog.value = true
    }

    async function runScrape(provider: string) {
      const item = scrapeItem.value
      if (!item||scrapePending.value) return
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
    const fileError=ref(""),missingError=ref(""),missingFiles=ref<MissingMediaFile[]>([])
    /** 正在改开关的文件 id，逐行禁用避免连点。 */
    const fileBusy = ref<number | null>(null)

    async function loadFiles(itemId: number) {
      const ticket=++fileSeq;filesLoading.value=true;files.value=[];missingFiles.value=[];fileError.value="";missingError.value=""
      try{const [resp,missing]=await Promise.all([mediaListItemFiles(itemId),mediaMissingFiles(itemId)])
        if(disposed||ticket!==fileSeq||filesItem.value?.id!==itemId)return
        if(resp.code===200&&Array.isArray(resp.data))files.value=resp.data;else fileError.value=resp.message||tr("list_failed")
        if(missing.code===200&&Array.isArray(missing.data))missingFiles.value=missing.data;else missingError.value=missing.message||tr("list_failed")
      }catch{if(!disposed&&ticket===fileSeq)fileError.value=tr("list_failed")}
      finally{if(!disposed&&ticket===fileSeq)filesLoading.value=false}
    }

    const graphItem = ref<{id:number} | null>(null)
    function openGraph(item: MediaItem) {
      if (!loading.value && !pageLocked.value) graphItem.value = item
    }
    function openFiles(item: MediaItem) {
      if(loading.value||pageLocked.value)return
      filesItem.value = item
      files.value = []
      filesVisible.value = true
      void loadFiles(item.id)
    }

    async function toggleFileScrape(file: MediaFile, enabled: boolean) {
      const item=filesItem.value
      if(!item||item.additional_read_only||item.content_protected||fileBusy.value!==null||!files.value.some(f=>f.id===file.id))return
      fileBusy.value = file.id
      try {
        const resp = await mediaSetFileScrape(item.id, file.id, enabled)
        if (resp.code !== 200 || !resp.data) {
          toast.error(resp.message || t("media.scrape_file"))
          return
        }
        if(disposed||filesItem.value?.id!==item.id)return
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
      if(!filesItem.value||filesItem.value.additional_read_only||filesItem.value.content_protected||fileBusy.value!==null)return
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
      if(loading.value||pageLocked.value)return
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
    const pageLocked=computed(()=>catalogBusy.value||batchTagOpen.value||batchEditOpen.value||filesVisible.value||!!graphItem.value||scrapeDialog.value||organizeBatchOpen.value||!!pendingOrganize.value||organizeBusy.value)
    const pages = computed(() => Math.max(1, Math.ceil(total.value / PAGE_SIZE)))
    async function repair(file:MissingMediaFile){
      const item=filesItem.value
      if(!item||item.additional_read_only||item.content_protected||!file.fileId||filesLoading.value)return
      stageMediaManagement({kind:"relink",libraryId:item.library_id,fileId:file.fileId,returnTo:"/@manage/media-items"})
      if(await router.push({name:"manage-media-import"}))clearMediaManagement()
    }
    async function closeBatchEdits(kind:"tag"|"edit"){
      if(batchTagBusy.value||batchEditBusy.value)return
      if(batchUncertain.value){await load();batchUncertain.value=false}
      if(kind==="tag")batchTagOpen.value=false;else batchEditOpen.value=false
    }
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
        case MediaItemStatus.Candidate:
          return t("media.review.candidate")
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
      <div class="ol-media-management ol-items-workbench">
        <div class="ol-manage-toolbar">
          <div><h2 class="ol-manage-h2">{t("media.items.title")}</h2><p class="ol-field-help">{tr("description")}</p></div>
          <div class="ol-manage-actions">
            <StandaloneWorkPanel disabled={pageLocked.value||loading.value}/>
            <ReaderGrantWorkPicker disabled={pageLocked.value||loading.value} onOpenWork={(id:number)=>{if(!pageLocked.value&&!loading.value)graphItem.value={id}}}/>
            <UiButton size="small" onClick={() => router.push("/@manage/media")}>
              <UiIcon style={{ marginRight: "4px" }}>
                <ArrowLeft />
              </UiIcon>
              {t("media.items.back")}
            </UiButton>
            <UiButton size="small" aria-label={t("global.refresh")} disabled={pageLocked.value} loading={loading.value} onClick={() => void load()}>
              <UiIcon>
                <Refresh />
              </UiIcon>
            </UiButton>
          </div>
        </div>

        {listNotice.value&&<UiAlert type="warning" title={listNotice.value} closable={false}/>}
        {listError.value&&<UiAlert type="error" title={listError.value} closable={false}/>}
        <UiCard shadow="never" class="ol-items-card">
          {/* 筛选栏：换库/换状态立刻回第一页 —— 留在第 7 页看一个只有 2 页的结果集是空页 */}
          <div class="ol-media-items-filters">
            <UiSelect
              modelValue={libraryId.value}
              aria-label={tr("all_libraries")}
              disabled={pageLocked.value||loading.value}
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
              aria-label={tr("all_status")}
              disabled={pageLocked.value||loading.value}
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
              aria-label={tr("keyword_placeholder")}
              disabled={pageLocked.value}
              size="sm"
              style={{ width: "220px" }}
              placeholder={t("media.items.keyword_placeholder")}
              onUpdate:modelValue={(value: string) => (keyword.value = value)}
              onKeydown={(event: KeyboardEvent) => {
                if (event.key === "Enter" && !event.isComposing) reload()
              }}
            />
            <UiButton size="small" disabled={pageLocked.value} onClick={reload}>
              {t("media.items.search")}
            </UiButton>
            <span class="ol-field-help">
              {t("media.items.total", { count: total.value })}
            </span>
            {items.value.length > 0 && (
              <label class="ol-field-help" style={{ display: "inline-flex", alignItems: "center", gap: "4px" }}>
                <input type="checkbox" disabled={loading.value||pageLocked.value} checked={allSelected.value} onChange={toggleSelectAll} />
                {t("media.items.select_all")}
              </label>
            )}
          </div>

          {/* 批量操作条：勾选条目后出现 */}
          <div class="ol-review-toolbar">{!!undoToken.value && <UiButton disabled={pageLocked.value||catalogUncertain.value} onClick={() => archive(true)}>{tr("catalog_undo")}</UiButton>}
            {catalogUncertain.value&&<><UiButton size="small" disabled={pageLocked.value||!catalogPending.value} onClick={()=>void retryCatalog()}>{tr("catalog_retry")}</UiButton><UiButton size="small" disabled={pageLocked.value} onClick={async()=>{await load();catalogUncertain.value=false;catalogPending.value=undefined;undoToken.value=""}}>{tr("catalog_stop_check")}</UiButton></>}
            {catalogReceipt.value.length>0&&<details class="ol-catalog-receipt"><summary>{tr("catalog_done")} · {catalogReceipt.value.filter(r=>r.action==="skip").length} {tr("catalog_skip")}</summary>{catalogReceipt.value.map(r=><div class="ol-missing-row" key={r.id}><UiTag size="small" type={r.action==="skip"?"warning":"info"}>{tr("catalog_"+r.action)}</UiTag><div>#{r.id} · {r.title}</div></div>)}</details>}
          </div>
          {selectedCount.value > 0 && (
            <div
              class="ol-media-items-batch"
              style={{ display: "flex", alignItems: "center", gap: "8px", margin: "8px 0" }}
            >
              <span class="ol-field-help">
                {t("media.items.selected_count", { count: selectedCount.value })}
              </span>
              <UiSelect aria-label={tr("catalog_field")} modelValue={catalogField.value} disabled={pageLocked.value||catalogUncertain.value} onUpdate:modelValue={(v:string)=>catalogField.value=v}>
                <UiSelectOption value="persons" label={tr("catalog_persons")}/><UiSelectOption value="studio" label={tr("catalog_studio")}/><UiSelectOption value="series" label={tr("catalog_series")}/>
              </UiSelect>
              <UiInput aria-label={tr("catalog_name")} placeholder={tr("catalog_name")} modelValue={catalogName.value} disabled={pageLocked.value||catalogUncertain.value} onUpdate:modelValue={(v:string)=>catalogName.value=v}/>
              <UiCheckbox modelValue={catalogCreate.value} disabled={pageLocked.value||catalogUncertain.value} onUpdate:modelValue={(v:boolean)=>catalogCreate.value=v}>{tr("catalog_create")}</UiCheckbox>
              <UiButton size="small" disabled={pageLocked.value||catalogUncertain.value} onClick={() => archive()}>{tr("catalog_preview")}</UiButton>
              <UiButton size="small" disabled={pageLocked.value||loading.value} onClick={openBatchTags}>
                {t("media.items.batch_tags")}
              </UiButton>
              <UiButton size="small" disabled={pageLocked.value||loading.value} onClick={openBatchCorrect}>
                {t("media.items.batch_edit")}
              </UiButton>
              <UiButton size="small" disabled={pageLocked.value||loading.value} onClick={openBatchOrganize}>
                {t("media.organize_batch.button")}
              </UiButton>
              <UiButton size="small" text={true} disabled={pageLocked.value} onClick={clearSelection}>
                {t("media.items.clear_selection")}
              </UiButton>
            </div>
          )}

          {isPhone.value?<div class="ol-items-mobile-list" aria-busy={loading.value}>
            {items.value.map(row=><div key={row.id} class={["ol-items-mobile-row",selectedIds.value.has(row.id)&&"is-selected"]}>
              <UiCheckbox aria-label={row.title} modelValue={selectedIds.value.has(row.id)} disabled={pageLocked.value||loading.value||!!row.additional_read_only||!!row.content_protected} onUpdate:modelValue={()=>toggleSelect(row.id)}/>
              <div><strong>{row.title}</strong><p class="ol-field-help">{row.directory_path}</p><span class="ol-field-help">{libraryName.value.get(row.library_id)??"#"+row.library_id} · {providerLabel(row)}</span></div>
              <UiTag type={statusType(row.status)} size="small">{statusLabel(row.status)}</UiTag>
              <div class="ol-library-actions"><UiButton size="small" disabled={pageLocked.value||loading.value||!!row.additional_read_only||!!row.content_protected} onClick={()=>openScrape(row)}>{tr("action_scrape")}</UiButton><UiButton size="small" disabled={pageLocked.value||loading.value} onClick={()=>openFiles(row)}>{tr("action_files")}</UiButton><UiButton size="small" text={true} disabled={pageLocked.value||loading.value} aria-label={t("media.resource_graph.title")} onClick={()=>openGraph(row)}><UiIcon><Link /></UiIcon></UiButton></div>
            </div>)}
            {!items.value.length&&<div class="ol-library-empty">{loading.value?t("global.loading"):listError.value?tr("list_failed"):tr("empty_list")}</div>}
          </div>:<VexTable data={items.value} size="small" style={{ width: "100%" }} v-loading={loading.value}>
            <VexColumn label="" width={40}>
              {{
                default: ({ row }: { row: MediaItem }) => (
                  <input
                    type="checkbox"
                    checked={selectedIds.value.has(row.id)}
                    disabled={pageLocked.value||loading.value||!!row.additional_read_only||!!row.content_protected}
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
                        aria-label={tr("action_scrape")}
                        disabled={pageLocked.value||loading.value||!!row.additional_read_only||!!row.content_protected}
                        onClick={() => openScrape(row)}
                      >
                        <UiIcon>
                          <MagicStick />
                        </UiIcon>
                      </UiButton>
                    </span>
                    <span title={t("media.resource_graph.title")}>
                      <UiButton size="small" text={true} aria-label={t("media.resource_graph.title")} disabled={pageLocked.value||loading.value} onClick={() => openGraph(row)}>
                        <UiIcon><Link /></UiIcon>
                      </UiButton>
                    </span>
                    <span title={t("media.items.action_files")}>
                      <UiButton size="small" text={true} aria-label={tr("action_files")} disabled={pageLocked.value||loading.value} onClick={() => openFiles(row)}>
                        <UiIcon>
                          <Film />
                        </UiIcon>
                      </UiButton>
                    </span>
                  </div>
                ),
              }}
            </VexColumn>
          </VexTable>}

          <div class="ol-review-toolbar">
            <UiButton
              size="small"
              disabled={page.value <= 1||pageLocked.value||loading.value}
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
              disabled={page.value >= pages.value||pageLocked.value||loading.value}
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
            <UiDialogPopup class="ol-items-popup" style={{ "--ui-dialog-width": "960px" }}>
              <UiDialogHeader>
                <UiDialogTitle>
                  {t("media.items.files_title", { name: filesItem.value?.title ?? "" })}
                </UiDialogTitle>
              </UiDialogHeader>
              <UiDialogBody>
                <div class="ol-dialog-stack">
                  <div class="ol-dialog-hint">{t("media.items.files_hint")}</div>
                  {fileError.value&&<UiAlert type="error" title={fileError.value} closable={false}/>}
                  {missingError.value&&<UiAlert type="warning" title={missingError.value} closable={false}/>}
                  {missingFiles.value.length>0&&<section class="ol-review-card"><h3>{t("media.flow.review")}</h3><p class="ol-field-help">{tr("repair_hint")}</p>{missingFiles.value.map((f,i)=><div key={f.fileId??i} class="ol-missing-row"><div><strong>{f.name}</strong><p class="ol-field-help">{f.disposition||""} · {(f.reasons??[]).map(r=>t("media.retention."+r)).join(" · ")}</p></div><UiButton size="small" disabled={!f.fileId||filesLoading.value||!!filesItem.value?.additional_read_only||!!filesItem.value?.content_protected} onClick={()=>void repair(f)}>{t("media.flow.relink")}</UiButton></div>)}</section>}
                  {allFilesOff.value ? (
                    <div class="ol-scrape-source-warn">{t("media.items.all_files_off")}</div>
                  ) : null}

                  {isPhone.value?<div class="ol-items-mobile-list">{files.value.map(f=><div key={f.id} class="ol-items-mobile-row"><div><strong>{f.path.split("/").pop()}</strong><p class="ol-field-help">{f.path}</p><p class="ol-field-help">{formatDuration(f.duration_seconds)} · {f.resolution||"—"} · {humanSize(f.size)}</p></div><UiSwitch aria-label={t("media.scrape_file")} modelValue={f.scrape_enabled!==false} disabled={fileBusy.value!==null||!!filesItem.value?.additional_read_only||!!filesItem.value?.content_protected} onUpdate:modelValue={(v:boolean)=>void toggleFileScrape(f,v)}/><div class="ol-library-actions"><UiButton size="small" disabled={!!filesItem.value?.additional_read_only||!!filesItem.value?.content_protected} onClick={()=>filesItem.value&&openScrape(filesItem.value,f)}>{t("media.scrape_file_run")}</UiButton><UiButton size="small" disabled={!!filesItem.value?.additional_read_only||!!filesItem.value?.content_protected} onClick={()=>openRename(f)}>{tr("rename")}</UiButton></div></div>)}</div>:<VexTable data={files.value} size="small" style={{ width: "100%" }} v-loading={filesLoading.value}>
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
                            disabled={fileBusy.value!==null||!!filesItem.value?.additional_read_only||!!filesItem.value?.content_protected}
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
                                disabled={!!filesItem.value?.additional_read_only||!!filesItem.value?.content_protected}
                                onClick={() => filesItem.value && openScrape(filesItem.value, row)}
                              >
                                {t("media.scrape_file_run")}
                              </UiButton>
                            </span>
                            <UiButton size="small" text={true} disabled={!!filesItem.value?.additional_read_only||!!filesItem.value?.content_protected} onClick={() => openRename(row)}>
                              {t("media.items.rename")}
                            </UiButton>
                          </div>
                        ),
                      }}
                    </VexColumn>
                  </VexTable>}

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
        <UiDialog open={batchTagOpen.value} onOpenChange={(open:boolean)=>{if(!open)void closeBatchEdits("tag")}}>
          <UiDialogPortal>
            <UiDialogBackdrop />
            <UiDialogPopup style={{ "--ui-dialog-width": "460px" }}>
              <UiDialogHeader>
                <UiDialogTitle>{t("media.items.batch_tags")}</UiDialogTitle>
              </UiDialogHeader>
              <UiDialogBody>
                <div class="ol-dialog-stack">
                  <div class="ol-dialog-hint">
                    {t("media.items.batch_tags_hint", { count: batchTargetIds.value.length })}
                  </div>
                  {batchUncertain.value&&<UiAlert type="warning" title={tr("batch_unknown")} closable={false}/>}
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
                <UiButton loading={batchTagBusy.value} disabled={batchUncertain.value} onClick={() => void submitBatchTags()}>
                  {t("media.items.batch_apply")}
                </UiButton>
              </UiDialogFooter>
            </UiDialogPopup>
          </UiDialogPortal>
        </UiDialog>

        {/* 批量修改：留空的字段不改，其余应用到所有选中条目（字段所有权记为 manual） */}
        <UiDialog open={batchEditOpen.value} onOpenChange={(open:boolean)=>{if(!open)void closeBatchEdits("edit")}}>
          <UiDialogPortal>
            <UiDialogBackdrop />
            <UiDialogPopup style={{ "--ui-dialog-width": "460px" }}>
              <UiDialogHeader>
                <UiDialogTitle>{t("media.items.batch_edit")}</UiDialogTitle>
              </UiDialogHeader>
              <UiDialogBody>
                <div class="ol-dialog-stack">
                  <div class="ol-dialog-hint">
                    {t("media.items.batch_edit_hint", { count: batchTargetIds.value.length })}
                  </div>
                  {batchUncertain.value&&<UiAlert type="warning" title={tr("batch_unknown")} closable={false}/>}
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
                <UiButton loading={batchEditBusy.value} disabled={batchUncertain.value} onClick={() => void submitBatchCorrect()}>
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

        {graphItem.value && <ResourceGraphDialog open={true} itemId={graphItem.value.id} onClose={() => { graphItem.value = null }} />}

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

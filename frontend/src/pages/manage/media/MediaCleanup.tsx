import { mediaPreviewDuplicate, mediaConfirmDuplicate, mediaPreviewEmptyTrash, type PhysicalCleanupPreview } from "~/api/media/cleanup"
import { computed, defineComponent, onBeforeUnmount, onMounted, ref, watch } from "vue"
import { useRouter } from "vue-router"
import {
  UiAlert,
  UiButton,
  UiCard,
  UiIcon,
  UiInput,
  UiSelect,
  UiSelectOption,
  UiTag,
  confirm,
  toast,
} from "~/ui"
import { ArrowLeft, Delete, Refresh } from "~/ui/icons"
import { VexTable, VexColumn } from "~/components/table"
import {
  mediaCancelOrganize,
  mediaConfirmOrganize,
  mediaControlOperation,
  mediaDeleteOrphans,
  mediaEmptyTrash,
  mediaGetOrganizeBatch,
  mediaGetTrash,
  mediaListDuplicates,
  mediaListLibraries,
  mediaListOperations,
  mediaListOrphans,
  mediaListOrganizeBatches,
  mediaPreviewOrganize,
  mediaSetTrashDirectory,
  mediaUndoOrganize,
  type DuplicateGroup,
  type MediaLibrary,
  type MediaOperation,
  type OrphanItem,
  type OrganizeBatch,
  type OrganizeBatchSummary,
  type OrganizePreset,
} from "~/api/media"
import { humanSize } from "~/utils/format"
import { t } from "~/i18n"
import MissingReview from "./MissingReview"
import OrganizePreviewDialog from "./OrganizePreviewDialog"
import PhysicalCleanupPreviewDialog from "./PhysicalCleanupPreviewDialog"
import PhysicalCleanupReceipts from "./PhysicalCleanupReceipts"
import { useIsPhone } from "~/composables/useIsPhone"
import "./mediaManagement.scss"

/**
 * 媒体库数据清理。
 *
 * 两块：**孤儿条目**（文件已全部消失，只剩数据库行）和**重复文件**（同大小同时长，
 * 再用前 1 MB 哈希确认）。两块的交互都是「先列出来 → 用户看清楚 → 再删」，
 * 后端不提供一键盲删：误删文件的代价远高于多点一次。
 *
 * 删除口径由库决定：
 * - 孤儿只删数据库行（文件本来就不在了）；
 * - 重复 / 单条删除会碰文件，库配了回收站就移进去，否则直接删。
 *
 * 重复组内提供「保留最早入库的一条，删掉其余」的批量动作 —— 这是清理重复时
 * 最常用的一步，逐个点太慢，而「全部删掉」又会把片子删空。
 */
export default defineComponent({
  name: "MediaCleanupPage",
  setup() {
    const router=useRouter(),isPhone=useIsPhone(),tr=(k:string)=>t("media.cleanup."+k)
    let disposed=false,listSeq=0,selectedSeq=0
    onBeforeUnmount(()=>{disposed=true;listSeq++;selectedSeq++})

    const libraries = ref<MediaLibrary[]>([])
    /** 0 = 全部可见库。 */
    const libraryId = ref(0)
    const orphans = ref<OrphanItem[]>([])
    const duplicates = ref<DuplicateGroup[]>([])
    const loading = ref(false)
    const keep = ref(0)
    async function reviewCopy(remove:number) {
      if (scopeLocked.value || loading.value || !keep.value || keep.value === remove) return
      const pair = { keep:keep.value, remove }
      busy.value = true
      try {
        const result = await mediaPreviewDuplicate(pair)
        if (result.code !== 200 || !result.data) return toast.error(result.message)
        const p = result.data
        const action=p.permanent?tr("permanent_copy"):tr("trash_copy")+" "+p.remove.trash
        const text=[tr("verified_copy"),tr("keep_copy")+" "+p.keep.title+" "+p.keep.path,action+" (1 · "+humanSize(p.remove.size)+")",p.remove.title+" "+p.remove.path,tr("other_unchanged"),...p.unaffected].join("\n")
        if(!await confirm({title:tr("review_copy"),description:text,danger:p.permanent,confirmText:tr("confirm_copy"),cancelText:t("media.cancel")}))return
        if(p.permanent&&!await confirm({title:tr("permanent_copy"),description:p.remove.path,danger:true,confirmText:tr("permanent_copy"),cancelText:t("media.cancel")}))return
        if(disposed)return
        const done = await mediaConfirmDuplicate({...pair,token:p.token,confirmPermanent:p.permanent})
        if(done.code!==200){mutationNotice.value=tr("cleanup_unknown");await load();return toast.error(done.message||tr("cleanup_unknown"))}
        toast.success(action)
        keep.value = 0
        await load()
      }catch{mutationNotice.value=tr("cleanup_unknown");await load()}finally{busy.value=false}
    }
    const busy = ref(false)
    const error = ref("")
    const mutationNotice=ref(""),selectedError=ref(""),selectedLoading=ref(false),confirming=ref(false)

    const currentLibrary = computed(() => libraries.value.find((l) => l.id === libraryId.value) ?? null)
    /** 只有选定单个库、且该库配了回收站，才允许清空回收站。 */
    const trashStatus = ref<"idle" | "ready" | "unavailable">("idle")
    const canEmptyTrash = computed(() => Boolean(currentLibrary.value?.trash_directory) && trashStatus.value === "ready")
    const physicalPreview = ref<PhysicalCleanupPreview | null>(null)
    const physicalBusy = ref(false)

    const trash = ref<{ directory?: string | null; paths: string[] }>({ paths: [] })
    const trashInput = ref("")
    const trashBusy = ref(false)
    const restoreBusy = ref("")
    const operations = ref<MediaOperation[]>([])
    const opBusy = ref<number | null>(null)
    const organizeBatches = ref<OrganizeBatchSummary[]>([])

    async function loadLibraries() {
      try{const resp=await mediaListLibraries();if(!disposed&&resp.code===200)libraries.value=resp.data??[]}catch{if(!disposed)selectedError.value=tr("load_failed")}
    }

    /** 回收站清单与整理任务记录都按「单个库」查询；未选库时清空展示。 */
    async function loadSelected() {
      const ticket=++selectedSeq;selectedError.value="";selectedLoading.value=true;operations.value=[];organizeBatches.value=[];trash.value={paths:[]};physicalPreview.value=null
      const lib = currentLibrary.value
      if (!lib) {
        trash.value = { paths: [] }
        trashStatus.value = "idle"
        physicalPreview.value = null
        trashInput.value = ""
        operations.value = []
        organizeBatches.value = []
        selectedLoading.value=false;return
      }
      trashStatus.value = "idle"
      physicalPreview.value = null
      trashInput.value = lib.trash_directory ?? ""
      try{const [trashResp,opsResp,batchResp]=await Promise.all([mediaGetTrash(lib.id),mediaListOperations(lib.id),mediaListOrganizeBatches(lib.id)])
        if(disposed||ticket!==selectedSeq||currentLibrary.value?.id!==lib.id)return
        trashStatus.value=trashResp.code===200&&trashResp.data?"ready":"unavailable"
        trash.value=trashResp.code===200&&trashResp.data?{directory:trashResp.data.directory,paths:trashResp.data.paths??[]}:{paths:[]}
        operations.value=opsResp.code===200?(opsResp.data??[]):[]
        organizeBatches.value=batchResp.code===200?(batchResp.data??[]):[]
        selectedError.value=[trashResp,opsResp,batchResp].filter(r=>r.code!==200).map(r=>r.message||tr("load_failed")).join(" · ")
      }catch{if(!disposed&&ticket===selectedSeq){trashStatus.value="unavailable";selectedError.value=tr("load_failed")}}
      finally{if(!disposed&&ticket===selectedSeq)selectedLoading.value=false}
    }

    async function load() {
      const ticket=++listSeq;loading.value=true;error.value="";keep.value=0;orphans.value=[];duplicates.value=[]
      try {
        const [orphanResp, dupResp] = await Promise.all([
          mediaListOrphans(libraryId.value),
          mediaListDuplicates(libraryId.value),
        ])
        if(disposed||ticket!==listSeq)return
        if (orphanResp.code !== 200 || dupResp.code !== 200) {
          error.value = orphanResp.code !== 200 ? orphanResp.message : dupResp.message
          orphans.value = []
          duplicates.value = []
          return
        }
        orphans.value = orphanResp.data ?? []
        duplicates.value = dupResp.data ?? []
      }catch{if(!disposed&&ticket===listSeq)error.value=tr("load_failed")}finally{if(!disposed&&ticket===listSeq)loading.value=false}
    }

    onMounted(async () => {
      await Promise.all([loadLibraries(), load()])
      await loadSelected()
    })
    watch(libraryId, () => {
      mutationNotice.value="";keep.value=0;void load()
      void loadSelected()
    })

    /** 统一的「确认 → 执行 → 重新拉清单」流程。 */
    async function run(action: () => Promise<{ code: number; message: string }>, successText: string) {
      if(busy.value)return
      busy.value=true
      try{const resp=await action()
        if(resp.code!==200){mutationNotice.value=tr("cleanup_unknown");toast.error(resp.message||tr("cleanup_unknown"));await Promise.all([load(),loadSelected()]);return}
        toast.success(successText)
        await Promise.all([load(), loadSelected()])
      }catch{mutationNotice.value=tr("cleanup_unknown");await Promise.all([load(),loadSelected()])}finally{busy.value=false}
    }

    async function removeOrphan(row:OrphanItem){
      if(scopeLocked.value||loading.value||!orphans.value.some(r=>r.item_id===row.item_id))return
      const ticket=listSeq;confirming.value=true
      try{if(!await confirm({title:tr("delete_orphan"),description:t("media.cleanup.confirm_orphan",{name:row.title}),danger:true})||disposed||ticket!==listSeq)return
        await run(()=>mediaDeleteOrphans([row.item_id]),t("media.deleted"))
      }finally{confirming.value=false}
    }

    async function removeAllOrphans(){
      if(scopeLocked.value||loading.value||!orphans.value.length)return
      const ids=orphans.value.map(o=>o.item_id),ticket=listSeq;confirming.value=true
      try{if(!await confirm({title:tr("delete_all_orphans"),description:t("media.cleanup.confirm_orphan_all",{count:ids.length}),danger:true})||disposed||ticket!==listSeq)return
        await run(()=>mediaDeleteOrphans(ids),t("media.deleted"))
      }finally{confirming.value=false}
    }

    async function emptyTrash() {
      const lib = currentLibrary.value
      if(!lib||!canEmptyTrash.value||scopeLocked.value||selectedLoading.value)return
      physicalBusy.value = true
      try {
        const preview = await mediaPreviewEmptyTrash(lib.id)
        if (currentLibrary.value?.id !== lib.id) return
        if (preview.code !== 200 || !preview.data) return toast.error(preview.message)
        if (preview.data.files.length === 0 &&
            (!preview.data.removesEmptyDirectories || preview.data.directories.length === 0)) {
          toast.success(t("media.cleanup.trash_empty"))
          return
        }
        physicalPreview.value = preview.data
      } finally {
        physicalBusy.value = false
      }
    }

    async function confirmEmptyTrash() {
      const preview = physicalPreview.value
      if (!preview || physicalBusy.value || currentLibrary.value?.id !== preview.libraryId) return
      physicalBusy.value = true
      try {
        const result = await mediaEmptyTrash(preview.libraryId, preview.token, true)
        physicalPreview.value = null
        if(result.code!==200){mutationNotice.value=tr("cleanup_unknown");toast.error(t("media.physical_review_refresh")+" "+(result.message||""));await loadSelected();return}
        toast.success(t("media.cleanup.trash_emptied"))
        await Promise.all([load(), loadSelected()])
      }catch{physicalPreview.value=null;mutationNotice.value=tr("cleanup_unknown");await loadSelected()}finally{physicalBusy.value=false}
    }

    async function saveTrashDirectory() {
      const lib = currentLibrary.value
      if(!lib||scopeLocked.value||selectedLoading.value)return
      const desired=trashInput.value.trim();trashBusy.value=true
      try {
        const resp = await mediaSetTrashDirectory(lib.id,desired)
        if (resp.code !== 200) {
          toast.error(resp.message)
          return
        }
        await loadLibraries();await loadSelected()
        if(currentLibrary.value?.id===lib.id&&(currentLibrary.value.trash_directory??"")===desired)toast.success(tr("trash_saved"))
        else mutationNotice.value=tr("cleanup_unknown")
      }catch{mutationNotice.value=tr("cleanup_unknown");await loadSelected()}finally{trashBusy.value=false}
    }

    /** 整理预览确认框：恢复同样先出预览（源 → 目标），确认后执行并可撤销。 */
    const pendingOrganize = ref<MediaOperation | null>(null)
    const organizeBusy = ref(false)

    async function restoreFromTrash(path: string) {
      const lib = currentLibrary.value
      if(!lib||scopeLocked.value||selectedLoading.value||!trash.value.paths.includes(path))return
      restoreBusy.value = path
      try {
        const preview = await mediaPreviewOrganize(lib.id, { trashPath: path })
        if(disposed||currentLibrary.value?.id!==lib.id)return
        if(preview.code!==200||!preview.data||preview.data.libraryId!==lib.id)return toast.error(preview.message||tr("load_failed"))
        pendingOrganize.value=preview.data
      } finally {
        restoreBusy.value = ""
      }
    }

    async function confirmOrganize() {
      const op = pendingOrganize.value
      if (!op || organizeBusy.value) return
      organizeBusy.value = true
      try {
        const applied = await mediaControlOperation(op.id, "apply")
        if(applied.code!==200){pendingOrganize.value=null;mutationNotice.value=tr("cleanup_unknown");await loadSelected();return toast.error(applied.message||tr("cleanup_unknown"))}
        toast.success(t("media.cleanup.restored"))
        pendingOrganize.value = null
        await Promise.all([load(), loadSelected()])
      }catch{pendingOrganize.value=null;mutationNotice.value=tr("cleanup_unknown");await loadSelected()}finally{organizeBusy.value=false}
    }

    /** 批量整理记录：查看历史批次（可确认预览 / 撤销已完成项）。 */
    const batchOpen = ref(false)
    const batch = ref<OrganizeBatch | null>(null)
    const batchBusy = ref(false)
    const batchUndoBusy = ref(false)
    const batchError = ref("")

    async function openBatch(id:number){
      if(scopeLocked.value||selectedLoading.value)return
      const library=currentLibrary.value?.id;batchError.value="";batchBusy.value=true
      try{const resp=await mediaGetOrganizeBatch(id);if(disposed||currentLibrary.value?.id!==library)return
        if(resp.code!==200||!resp.data||resp.data.libraryId!==library)return toast.error(resp.message||tr("load_failed"))
        batch.value=resp.data;batchOpen.value=true
      }catch{toast.error(tr("load_failed"))}finally{batchBusy.value=false}
    }

    function closeBatch() {
      batchOpen.value = false
      batch.value = null
      batchError.value = ""
    }

    async function confirmBatchGroups(groupIds: number[]) {
      const current = batch.value
      if (!current || current.reviewRequired || batchBusy.value || groupIds.length === 0) return
      batchBusy.value = true
      batchError.value = ""
      try {
        const resp = await mediaConfirmOrganize(current.id, current.revision, groupIds)
        if (resp.code !== 200 || !resp.data) {
          if ((resp.message||"").includes("root_conflict")) batch.value = { ...current, reviewRequired: true }
          batchError.value=current.reviewRequired||(resp.message||"").includes("root_conflict")?t("media.organize_review_hint"):resp.message||tr("cleanup_unknown")
          if(!Number.isFinite(resp.code)||resp.code>=500){batch.value={...current,reviewRequired:true};batchError.value=tr("cleanup_unknown")}
          return toast.error(batchError.value)
        }
        batch.value = resp.data
        toast.success(t("media.organize_batch.done"))
        await Promise.all([load(), loadSelected()])
      } finally {
        batchBusy.value = false
      }
    }

    async function undoBatch() {
      const current = batch.value
      if (!current || current.reviewRequired || batchUndoBusy.value) return
      batchUndoBusy.value = true
      batchError.value = ""
      try {
        const resp = await mediaUndoOrganize(current.id, current.revision)
        if (resp.code !== 200 || !resp.data) {
          if ((resp.message||"").includes("root_conflict")) batch.value = { ...current, reviewRequired: true }
          batchError.value=current.reviewRequired||(resp.message||"").includes("root_conflict")?t("media.organize_review_hint"):resp.message||tr("cleanup_unknown")
          if(!Number.isFinite(resp.code)||resp.code>=500){batch.value={...current,reviewRequired:true};batchError.value=tr("cleanup_unknown")}
          return toast.error(batchError.value)
        }
        batch.value = resp.data
        toast.success(t("media.organize_batch.undone"))
        await Promise.all([load(), loadSelected()])
      } finally {
        batchUndoBusy.value = false
      }
    }

    async function cancelBatchPlan() {
      const current = batch.value
      if (!current || batchBusy.value) return
      if (current.state !== "preview") {
        closeBatch()
        return
      }
      batchBusy.value = true
      try {
        const resp = await mediaCancelOrganize(current.id, current.revision)
        if(resp.code!==200||!resp.data){batchError.value=resp.message||tr("cleanup_unknown");return toast.error(batchError.value)}
        batch.value=resp.data;toast.success(t("media.organize_batch.cancelled"));closeBatch()
        await loadSelected()
      } finally {
        batchBusy.value = false
      }
    }

    function cancelOrganize() {
      const op = pendingOrganize.value
      if(organizeBusy.value)return
      pendingOrganize.value=null
      if(op&&op.state==="preview")void mediaControlOperation(op.id,"cancel")
    }

    /** 按任务类型与状态给出可执行动作（与后端 Control 的状态机一致）。 */
    function operationActions(op: MediaOperation): string[] {
      if (op.kind === "rename" || op.kind === "restore") {
        if (op.reviewRequired) return op.state === "preview" ? ["review", "cancel"] : ["review"]
        if (op.state === "preview") return ["apply", "cancel"]
        if (op.state === "failed") return ["apply"]
        if (op.state === "completed") return ["undo"]
        return []
      }
      if (op.state === "running") return ["pause", "cancel"]
      if (op.state === "paused") return ["resume", "cancel"]
      if (op.state === "cancelled" || op.state === "failed") return ["retry"]
      return []
    }

    async function reviewCurrent(op?: MediaOperation) {
      // The original record is deliberately not passed to the new preview.
      // The administrator selects the current actual file or current trash entry again.
      if (op?.kind === "restore" && (op.state === "preview" || op.state === "failed")) {
        await loadSelected()
        document.getElementById("ol-current-trash")?.scrollIntoView?.({ block: "start" })
        return
      }
      closeBatch()
      await router.push("/@manage/media-items")
    }

    async function operate(op: MediaOperation, action: string) {
      if(scopeLocked.value||selectedLoading.value||!operations.value.some(r=>r.id===op.id))return
      if (action === "review") {
        await reviewCurrent(op)
        return
      }
      opBusy.value=op.id
      try{
        if(!operationActions(op).includes(action))return
        if(!await confirm({title:tr("op_"+action),description:[op.kind+" #"+op.id,op.source||"",op.target||"",tr("operation_confirm_hint")].join("\n"),confirmText:tr("op_"+action),cancelText:t("media.cancel")}))return
        if(disposed||currentLibrary.value?.id!==op.libraryId)return
        const resp=await mediaControlOperation(op.id,action)
        if (resp.code !== 200) {
          if ((resp.message||"").includes("root_conflict")) {
            toast.error(t("media.organize_review_hint"))
            await loadSelected()
            return
          }
          mutationNotice.value=tr("cleanup_unknown");await loadSelected();return toast.error(resp.message||tr("cleanup_unknown"))
        }
        toast.success(t("media.cleanup.operation_done"))
        await Promise.all([load(), loadSelected()])
      }catch{mutationNotice.value=tr("cleanup_unknown");await loadSelected()}finally{opBusy.value=null}
    }
    const scopeLocked=computed(()=>busy.value||confirming.value||physicalBusy.value||!!physicalPreview.value||trashBusy.value||!!restoreBusy.value||organizeBusy.value||!!pendingOrganize.value||batchBusy.value||batchUndoBusy.value||batchOpen.value||opBusy.value!==null)
    function copyActions(file:DuplicateGroup["items"][number],group:DuplicateGroup){
      const candidates=group.items.filter(x=>x.local_candidate)
      if(!file.local_candidate||candidates.length<2)return <span>{tr("copy_readonly")}</span>
      return <div class="ol-library-actions"><label><input type="radio" name="keep-copy" disabled={scopeLocked.value||loading.value} checked={keep.value===file.file_id} onChange={()=>keep.value=file.file_id}/>{tr("keep_copy")}</label>
        {candidates.some(x=>x.file_id===keep.value)&&keep.value!==file.file_id&&<UiButton size="small" disabled={scopeLocked.value||loading.value} onClick={()=>void reviewCopy(file.file_id)}>{tr("review_copy")}</UiButton>}</div>
    }

    return () => (
      <div class="ol-media-management ol-cleanup-workbench">
        <UiCard shadow="never" class="ol-items-card">
          <div class="ol-manage-toolbar">
            <h2 class="ol-manage-h2">{t("media.cleanup.title")}</h2>
            <div class="ol-manage-actions">
              <UiButton size="small" onClick={() => router.push("/@manage/media")}>
                <UiIcon>
                  <ArrowLeft />
                </UiIcon>
                {t("media.cleanup.back")}
              </UiButton>
              <UiSelect
                aria-label={tr("all_libraries")}
                disabled={scopeLocked.value||selectedLoading.value||loading.value}
                modelValue={libraryId.value}
                onUpdate:modelValue={(v: number) => (libraryId.value = v)}
                size="small"
                style={{ width: "180px" }}
                placeholder={t("media.cleanup.all_libraries")}
              >
                <UiSelectOption label={t("media.cleanup.all_libraries")} value={0} />
                {libraries.value.map((lib) => (
                  <UiSelectOption key={lib.id} label={lib.name} value={lib.id} />
                ))}
              </UiSelect>
              <UiButton size="small" loading={loading.value||selectedLoading.value} disabled={scopeLocked.value} onClick={()=>void Promise.all([load(),loadSelected()])}>
                <UiIcon>
                  <Refresh />
                </UiIcon>
                {t("media.cleanup.scan")}
              </UiButton>
            </div>
          </div>

          <UiAlert
            type="info"
            showIcon={true}
            closable={false}
            class="ol-manage-tip"
            title={t("media.cleanup.hint")}
          />

          {error.value&&<UiAlert type="error" showIcon={true} closable={false} title={error.value}/>}
          {selectedError.value&&<UiAlert type="warning" title={selectedError.value} closable={false}/>}
          {mutationNotice.value&&<UiAlert type="warning" title={mutationNotice.value} closable={false}/>}

          {libraryId.value > 0 && <MissingReview library={libraryId.value} onChanged={() => void load()} />}
          {/* ---------- 孤儿条目 ---------- */}
          <h3 class="ol-manage-h3">
            {t("media.cleanup.orphans")}
            <UiTag size="small" type="info" class="ol-cleanup-count">
              {orphans.value.length}
            </UiTag>
            {orphans.value.length > 0 && (
              <UiButton
                size="small"
                type="danger"
                plain={true}
                loading={busy.value}
                disabled={scopeLocked.value||loading.value}
                class="ol-cleanup-section-action"
                onClick={() => void removeAllOrphans()}
              >
                {t("media.cleanup.delete_all_orphans")}
              </UiButton>
            )}
          </h3>
          {orphans.value.length === 0 ? (
            <p class="ol-field-help">{loading.value?t("global.loading"):error.value?tr("load_failed"):tr("no_orphans")}</p>
          ) : isPhone.value ? <div class="ol-items-mobile-list">{orphans.value.map(r=><div key={r.item_id} class="ol-items-mobile-row"><div><strong>{r.title}</strong><p class="ol-field-help">{r.directory_path}</p><p>{r.library_name} · {r.missing_files}</p></div><UiButton type="danger" disabled={scopeLocked.value||loading.value} size="small" onClick={()=>void removeOrphan(r)}>{tr("delete_orphan")}</UiButton></div>)}</div> : (
            <VexTable data={orphans.value} size="small" style={{ width: "100%" }}>
              <VexColumn label={t("media.cleanup.col_title")} minWidth={160} showOverflowTooltip={true}>
                {{
                  default: ({ row }) => {
                    const r = row as OrphanItem
                    return <strong>{r.title}</strong>
                  },
                }}
              </VexColumn>
              <VexColumn label={t("media.field_path")} minWidth={240} showOverflowTooltip={true}>
                {{
                  default: ({ row }) => <span class="ol-mono">{(row as OrphanItem).directory_path}</span>,
                }}
              </VexColumn>
              <VexColumn label={t("media.cleanup.col_library")} width={130}>
                {{
                  default: ({ row }) => (row as OrphanItem).library_name,
                }}
              </VexColumn>
              <VexColumn label={t("media.cleanup.col_missing_files")} width={110} align="center">
                {{
                  default: ({ row }) => (row as OrphanItem).missing_files,
                }}
              </VexColumn>
              <VexColumn label={t("media.cleanup.col_actions")} width={100} align="right">
                {{
                  default: ({ row }) => (
                    <UiButton
                      size="small"
                      type="danger"
                      text={true}
                      loading={busy.value}
                      disabled={scopeLocked.value||loading.value}
                      aria-label={tr("delete_orphan")}
                      onClick={() => void removeOrphan(row as OrphanItem)}
                    >
                      <UiIcon>
                        <Delete />
                      </UiIcon>
                    </UiButton>
                  ),
                }}
              </VexColumn>
            </VexTable>
          )}

          {/* ---------- 重复文件 ---------- */}
          <h3 class="ol-manage-h3">
            {t("media.cleanup.duplicates")}
            <UiTag size="small" type="info" class="ol-cleanup-count">
              {duplicates.value.length}
            </UiTag>
          </h3>
          {duplicates.value.length === 0 ? (
            <p class="ol-field-help">{loading.value?t("global.loading"):error.value?tr("load_failed"):tr("no_duplicates")}</p>
          ) : (
            <div class="ol-cleanup-groups">
              {duplicates.value.map((group, index) => (
                <div class="ol-cleanup-group" key={`${group.size_bytes}-${index}`}>
                  <div class="ol-cleanup-group-head">
                    <span class="ol-cleanup-group-title">
                      {t("media.cleanup.group_summary", {
                        size: humanSize(group.size_bytes),
                        count: group.count,
                      })}
                    </span>
                    <span class="ol-field-help">{tr("duplicate_hint")}</span>
                  </div>
                  {isPhone.value?<div class="ol-items-mobile-list">{group.items.map(file=><div key={file.file_id} class="ol-items-mobile-row"><div><strong>{file.title}</strong><p class="ol-field-help">{file.file_path}</p><p>{file.resolution||"—"}</p></div>{copyActions(file,group)}</div>)}</div>:<VexTable data={group.items} size="small" style={{ width: "100%" }}>
                    <VexColumn label={t("media.cleanup.col_title")} minWidth={140} showOverflowTooltip={true}>
                      {{
                        default: ({ row }) => <strong>{(row as DuplicateItemLike).title}</strong>,
                      }}
                    </VexColumn>
                    <VexColumn label={t("media.cleanup.col_file")} minWidth={240} showOverflowTooltip={true}>
                      {{
                        default: ({ row }) => <span class="ol-mono">{(row as DuplicateItemLike).file_path}</span>,
                      }}
                    </VexColumn>
                    <VexColumn label={tr("review_copy")} width={200}>
                      {{default:({row})=>copyActions(row as DuplicateGroup["items"][number],group)}}
                    </VexColumn>
                    <VexColumn label={t("media.cleanup.col_quality")} width={140}>
                      {{
                        default: ({ row }) => {
                          const r = row as DuplicateItemLike
                          const parts = [r.resolution, r.duration_seconds ? `${Math.round(r.duration_seconds / 60)} min` : null]
                          return parts.filter(Boolean).join(" · ") || "-"
                        },
                      }}
                    </VexColumn>
                  </VexTable>}
                </div>
              ))}
            </div>
          )}

          {/* ---------- 回收站 ---------- */}
          {currentLibrary.value && <PhysicalCleanupReceipts key={"physical-receipts-" + currentLibrary.value.id} libraryId={currentLibrary.value.id} />}
          <h3 id="ol-current-trash" class="ol-manage-h3">{t("media.cleanup.trash")}</h3>
          {!currentLibrary.value ? (
            <p class="ol-field-help">{t("media.cleanup.select_library_hint")}</p>
          ) : (
            <>
              <div class="ol-cleanup-trash">
                <UiInput
                  modelValue={trashInput.value}
                  size="sm"
                  aria-label={tr("trash_directory_placeholder")}
                  disabled={scopeLocked.value||selectedLoading.value}
                  style={{minWidth:"0"}}
                  placeholder={t("media.cleanup.trash_directory_placeholder")}
                  onUpdate:modelValue={(value: string) => (trashInput.value = value)}
                />
                <div class="ol-cleanup-trash-actions">
                  <UiButton size="small" loading={trashBusy.value} disabled={scopeLocked.value||selectedLoading.value} onClick={() => void saveTrashDirectory()}>
                    {t("media.cleanup.save_trash_dir")}
                  </UiButton>
                  {canEmptyTrash.value && (
                    <UiButton size="small" type="danger" plain={true} loading={physicalBusy.value} disabled={scopeLocked.value||selectedLoading.value} onClick={() => void emptyTrash()}>
                      {t("media.cleanup.empty_trash")}
                    </UiButton>
                  )}
                </div>
              </div>
              {trashStatus.value === "unavailable" ? (
                <p role="alert" class="ol-field-help">{t("media.trash_unavailable")}</p>
              ) : canEmptyTrash.value ? (
                trash.value.paths.length === 0 ? (
                  <p class="ol-field-help">{t("media.cleanup.trash_empty")}</p>
                ) : (
                  <div class="ol-cleanup-trash-list">
                    {trash.value.paths.map((path) => (
                      <div class="ol-cleanup-trash-row" key={path}>
                        <span class="ol-mono">{path}</span>
                        <UiButton
                          size="small"
                          loading={restoreBusy.value === path}
                          disabled={scopeLocked.value||selectedLoading.value}
                          onClick={() => void restoreFromTrash(path)}
                        >
                          {t("media.cleanup.restore")}
                        </UiButton>
                      </div>
                    ))}
                  </div>
                )
              ) : (
                <p class="ol-field-help">{t("media.cleanup.trash_unavailable")}</p>
              )}
            </>
          )}

          {/* ---------- 整理与后台任务记录 ---------- */}
          <h3 class="ol-manage-h3">
            {t("media.cleanup.operations")}
            <UiTag size="small" type="info" class="ol-cleanup-count">
              {operations.value.length}
            </UiTag>
          </h3>
          {!currentLibrary.value ? (
            <p class="ol-field-help">{t("media.cleanup.select_library_hint")}</p>
          ) : operations.value.length === 0 ? (
            <p class="ol-field-help">{selectedLoading.value?t("global.loading"):selectedError.value?tr("load_failed"):tr("no_operations")}</p>
          ) : isPhone.value?<div class="ol-items-mobile-list">{operations.value.map(op=><div key={op.id} class="ol-items-mobile-row"><div><strong>#{op.id} · {op.kind} · {op.state}</strong><p class="ol-field-help">{op.source} {op.target?" → "+op.target:""}</p>{op.reviewRequired&&<UiTag type="warning">{t("media.organize_review_required")}</UiTag>}</div><div class="ol-library-actions">{operationActions(op).map(a=><UiButton size="small" disabled={scopeLocked.value||selectedLoading.value} onClick={()=>void operate(op,a)}>{a==="review"?t("media.organize_review_action"):tr("op_"+a)}</UiButton>)}</div></div>)}</div> : (
            <VexTable data={operations.value} size="small" style={{ width: "100%" }}>
              <VexColumn label="#" width={64}>
                {{ default: ({ row }) => `#${(row as MediaOperation).id}` }}
              </VexColumn>
              <VexColumn label={t("media.cleanup.col_operation")} width={130}>
                {{ default: ({ row }) => (row as MediaOperation).kind }}
              </VexColumn>
              <VexColumn label={t("media.cleanup.col_state")} width={110}>
                {{
                  default: ({ row }) => {
                    const op = row as MediaOperation
                    return op.reviewRequired
                      ? <span title={t("media.organize_review_hint")}><UiTag size="small" type="warning">{t("media.organize_review_required")}</UiTag></span>
                      : <span title={op.error || undefined}>{op.state}</span>
                  },
                }}
              </VexColumn>
              <VexColumn label={t("media.cleanup.col_paths")} minWidth={260} showOverflowTooltip={true}>
                {{
                  default: ({ row }) => {
                    const op = row as MediaOperation
                    return (
                      <span class="ol-mono">
                        {op.source && op.target ? `${op.source} → ${op.target}` : op.source || op.target || "—"}
                      </span>
                    )
                  },
                }}
              </VexColumn>
              <VexColumn label={t("media.cleanup.col_actions")} width={190} align="right">
                {{
                  default: ({ row }) => {
                    const op = row as MediaOperation
                    return (
                      <div class="ol-manage-row-ops">
                        {operationActions(op).map((action) => (
                          <UiButton
                            key={action}
                            size="small"
                            loading={opBusy.value === op.id}
                            disabled={scopeLocked.value||selectedLoading.value}
                            onClick={() => void operate(op, action)}
                          >
                            {action === "review" ? t("media.organize_review_action") : t("media.cleanup.op_" + action)}
                          </UiButton>
                        ))}
                      </div>
                    )
                  },
                }}
              </VexColumn>
            </VexTable>
          )}
          {/* ---------- 批量整理记录 ---------- */}
          <h3 class="ol-manage-h3">
            {t("media.cleanup.batch_history")}
            <UiTag size="small" type="info" class="ol-cleanup-count">
              {organizeBatches.value.length}
            </UiTag>
          </h3>
          {!currentLibrary.value ? (
            <p class="ol-field-help">{t("media.cleanup.select_library_hint")}</p>
          ) : organizeBatches.value.length === 0 ? (
            <p class="ol-field-help">{selectedLoading.value?t("global.loading"):selectedError.value?tr("load_failed"):tr("no_batches")}</p>
          ) : isPhone.value?<div class="ol-items-mobile-list">{organizeBatches.value.map(b=><div key={b.id} class="ol-items-mobile-row"><div><strong>#{b.id} · {b.state}</strong><p class="ol-field-help">{b.pattern}</p>{b.reviewRequired&&<UiTag type="warning">{t("media.organize_review_required")}</UiTag>}</div><UiButton size="small" disabled={scopeLocked.value||selectedLoading.value} onClick={()=>void openBatch(b.id)}>{tr("view")}</UiButton></div>)}</div> : (
            <VexTable data={organizeBatches.value} size="small" style={{ width: "100%" }}>
              <VexColumn label="#" width={64}>
                {{ default: ({ row }) => `#${(row as OrganizeBatchSummary).id}` }}
              </VexColumn>
              <VexColumn label={t("media.cleanup.col_pattern")} minWidth={220} showOverflowTooltip={true}>
                {{
                  default: ({ row }) => (
                    <span class="ol-mono">{(row as OrganizeBatchSummary).pattern}</span>
                  ),
                }}
              </VexColumn>
              <VexColumn label={t("media.cleanup.col_state")} width={130}>
                {{
                  default: ({ row }) => {
                    const item = row as OrganizeBatchSummary
                    return (
                      <span title={item.error || undefined}>
                        {item.reviewRequired ? t("media.organize_review_required") : item.state}
                        {item.error ? ` · ${item.error}` : ""}
                      </span>
                    )
                  },
                }}
              </VexColumn>
              <VexColumn label={t("media.cleanup.col_groups")} minWidth={200}>
                {{
                  default: ({ row }) => {
                    const item = row as OrganizeBatchSummary
                    return t("media.cleanup.batch_summary", {
                      ready: item.readyGroups,
                      conflict: item.conflictGroups,
                      skipped: item.skippedGroups,
                    })
                  },
                }}
              </VexColumn>
              <VexColumn label={t("media.cleanup.col_actions")} width={110} align="right">
                {{
                  default: ({ row }) => (
                    <UiButton size="small" disabled={scopeLocked.value||selectedLoading.value} onClick={() => void openBatch((row as OrganizeBatchSummary).id)}>
                      {t("media.cleanup.view")}
                    </UiButton>
                  ),
                }}
              </VexColumn>
            </VexTable>
          )}
        </UiCard>

        <PhysicalCleanupPreviewDialog
          preview={physicalPreview.value}
          busy={physicalBusy.value}
          onConfirm={() => void confirmEmptyTrash()}
          onCancel={() => { if (!physicalBusy.value) physicalPreview.value = null }}
        />

        <OrganizePreviewDialog
          open={Boolean(pendingOrganize.value)}
          operation={pendingOrganize.value}
          busy={organizeBusy.value}
          onConfirm={() => void confirmOrganize()}
          onCancel={cancelOrganize}
        />

        <OrganizePreviewDialog
          mode="batch"
          editor={false}
          open={batchOpen.value}
          batch={batch.value}
          planError={batchError.value}
          preset={(batch.value?.preset as OrganizePreset) ?? "movie"}
          pattern={batch.value?.pattern ?? ""}
          busy={batchBusy.value}
          undoBusy={batchUndoBusy.value}
          onConfirmGroups={(ids: number[]) => void confirmBatchGroups(ids)}
          onUndoBatch={() => void undoBatch()}
          onCancelBatch={() => void cancelBatchPlan()}
          onReviewCurrent={() => void reviewCurrent()}
          onCancel={closeBatch}
        />
      </div>
    )
  },
})

/** 组内条目与单条删除共用同一形状（`DuplicateItem` 的字段子集）。 */
type DuplicateItemLike = {
  item_id: number
  title: string
  file_path: string
  resolution?: string | null
  duration_seconds?: number | null
}

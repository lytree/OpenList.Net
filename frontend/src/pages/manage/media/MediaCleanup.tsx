import { mediaPreviewDuplicate, mediaConfirmDuplicate, mediaPreviewEmptyTrash, type PhysicalCleanupPreview } from "~/api/media/cleanup"
import { computed, defineComponent, onMounted, ref, watch } from "vue"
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
    const router = useRouter()

    const libraries = ref<MediaLibrary[]>([])
    /** 0 = 全部可见库。 */
    const libraryId = ref(0)
    const orphans = ref<OrphanItem[]>([])
    const duplicates = ref<DuplicateGroup[]>([])
    const loading = ref(false)
    const keep = ref(0)
    async function reviewCopy(remove:number) {
      if (busy.value || !keep.value || keep.value === remove) return
      const pair = { keep:keep.value, remove }
      busy.value = true
      try {
        const result = await mediaPreviewDuplicate(pair)
        if (result.code !== 200 || !result.data) return toast.error(result.message)
        const p = result.data
        const action = p.permanent ? "永久删除，无法恢复" : "移入回收站 "+p.remove.trash
        const text = ["两份本地文件已全文核验一致","保留 "+p.keep.title+" "+p.keep.path,
          action+"（1 个文件，"+humanSize(p.remove.size)+"）",p.remove.title+" "+p.remove.path,
          "其余文件保持不变",...p.unaffected].join("\n")
        if (!window.confirm(text)) return
        if (p.permanent && !window.confirm("再次确认永久删除，无法恢复："+p.remove.path)) return
        const done = await mediaConfirmDuplicate({...pair,token:p.token,confirmPermanent:p.permanent})
        if (done.code !== 200) return toast.error(done.message+" "+p.token)
        toast.success(action)
        keep.value = 0
        await load()
      } finally { busy.value = false }
    }
    const busy = ref(false)
    const error = ref("")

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
      const resp = await mediaListLibraries()
      if (resp.code === 200) libraries.value = resp.data ?? []
    }

    /** 回收站清单与整理任务记录都按「单个库」查询；未选库时清空展示。 */
    async function loadSelected() {
      const lib = currentLibrary.value
      if (!lib) {
        trash.value = { paths: [] }
        trashStatus.value = "idle"
        physicalPreview.value = null
        trashInput.value = ""
        operations.value = []
        organizeBatches.value = []
        return
      }
      trashStatus.value = "idle"
      physicalPreview.value = null
      trashInput.value = lib.trash_directory ?? ""
      const [trashResp, opsResp, batchResp] = await Promise.all([
        mediaGetTrash(lib.id),
        mediaListOperations(lib.id),
        mediaListOrganizeBatches(lib.id),
      ])
      if (currentLibrary.value?.id !== lib.id) return
      trashStatus.value = trashResp.code === 200 && trashResp.data ? "ready" : "unavailable"
      trash.value =
        trashResp.code === 200 && trashResp.data
          ? { directory: trashResp.data.directory, paths: trashResp.data.paths ?? [] }
          : { paths: [] }
      operations.value = opsResp.code === 200 ? (opsResp.data ?? []) : []
      organizeBatches.value = batchResp.code === 200 ? (batchResp.data ?? []) : []
    }

    async function load() {
      loading.value = true
      error.value = ""
      try {
        const [orphanResp, dupResp] = await Promise.all([
          mediaListOrphans(libraryId.value),
          mediaListDuplicates(libraryId.value),
        ])
        if (orphanResp.code !== 200 || dupResp.code !== 200) {
          error.value = orphanResp.code !== 200 ? orphanResp.message : dupResp.message
          orphans.value = []
          duplicates.value = []
          return
        }
        orphans.value = orphanResp.data ?? []
        duplicates.value = dupResp.data ?? []
      } finally {
        loading.value = false
      }
    }

    onMounted(async () => {
      await Promise.all([loadLibraries(), load()])
      await loadSelected()
    })
    watch(libraryId, () => {
      void load()
      void loadSelected()
    })

    /** 统一的「确认 → 执行 → 重新拉清单」流程。 */
    async function run(action: () => Promise<{ code: number; message: string }>, successText: string) {
      busy.value = true
      try {
        const resp = await action()
        if (resp.code !== 200) {
          toast.error(resp.message)
          return
        }
        toast.success(successText)
        await Promise.all([load(), loadSelected()])
      } finally {
        busy.value = false
      }
    }

    async function removeOrphan(row: OrphanItem) {
      if (
        !(await confirm({
          title: t("media.cleanup.delete_orphan"),
          description: t("media.cleanup.confirm_orphan", { name: row.title }),
          danger: true,
        }))
      )
        return
      await run(() => mediaDeleteOrphans([row.item_id]), t("media.deleted"))
    }

    async function removeAllOrphans() {
      if (orphans.value.length === 0) return
      if (
        !(await confirm({
          title: t("media.cleanup.delete_all_orphans"),
          description: t("media.cleanup.confirm_orphan_all", { count: orphans.value.length }),
          danger: true,
        }))
      )
        return
      await run(
        () => mediaDeleteOrphans(orphans.value.map((o) => o.item_id)),
        t("media.deleted"),
      )
    }

    async function emptyTrash() {
      const lib = currentLibrary.value
      if (!lib || !canEmptyTrash.value || physicalBusy.value) return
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
        if (result.code !== 200) {
          toast.error(t("media.physical_review_refresh") + " " + result.message)
          await loadSelected()
          return
        }
        toast.success(t("media.cleanup.trash_emptied"))
        await Promise.all([load(), loadSelected()])
      } finally {
        physicalBusy.value = false
      }
    }

    async function saveTrashDirectory() {
      const lib = currentLibrary.value
      if (!lib || trashBusy.value) return
      trashBusy.value = true
      try {
        const resp = await mediaSetTrashDirectory(lib.id, trashInput.value.trim())
        if (resp.code !== 200) {
          toast.error(resp.message)
          return
        }
        toast.success(t("media.cleanup.trash_saved"))
        await loadLibraries()
        await loadSelected()
      } finally {
        trashBusy.value = false
      }
    }

    /** 整理预览确认框：恢复同样先出预览（源 → 目标），确认后执行并可撤销。 */
    const pendingOrganize = ref<MediaOperation | null>(null)
    const organizeBusy = ref(false)

    async function restoreFromTrash(path: string) {
      const lib = currentLibrary.value
      if (!lib || restoreBusy.value) return
      restoreBusy.value = path
      try {
        const preview = await mediaPreviewOrganize(lib.id, { trashPath: path })
        if (preview.code !== 200 || !preview.data) return toast.error(preview.message)
        pendingOrganize.value = preview.data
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
        if (applied.code !== 200) return toast.error(applied.message)
        toast.success(t("media.cleanup.restored"))
        pendingOrganize.value = null
        await Promise.all([load(), loadSelected()])
      } finally {
        organizeBusy.value = false
      }
    }

    /** 批量整理记录：查看历史批次（可确认预览 / 撤销已完成项）。 */
    const batchOpen = ref(false)
    const batch = ref<OrganizeBatch | null>(null)
    const batchBusy = ref(false)
    const batchUndoBusy = ref(false)
    const batchError = ref("")

    async function openBatch(id: number) {
      batchError.value = ""
      const resp = await mediaGetOrganizeBatch(id)
      if (resp.code !== 200 || !resp.data) return toast.error(resp.message)
      batch.value = resp.data
      batchOpen.value = true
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
          if (resp.message.includes("root_conflict")) batch.value = { ...current, reviewRequired: true }
          batchError.value = current.reviewRequired || resp.message.includes("root_conflict") ? t("media.organize_review_hint") : resp.message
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
          if (resp.message.includes("root_conflict")) batch.value = { ...current, reviewRequired: true }
          batchError.value = current.reviewRequired || resp.message.includes("root_conflict") ? t("media.organize_review_hint") : resp.message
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
        if (resp.code === 200 && resp.data) batch.value = resp.data
        toast.success(t("media.organize_batch.cancelled"))
        closeBatch()
        await loadSelected()
      } finally {
        batchBusy.value = false
      }
    }

    function cancelOrganize() {
      const op = pendingOrganize.value
      pendingOrganize.value = null
      if (op && op.state === "preview") void mediaControlOperation(op.id, "cancel")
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
      if (opBusy.value !== null) return
      if (action === "review") {
        await reviewCurrent(op)
        return
      }
      opBusy.value = op.id
      try {
        const resp = await mediaControlOperation(op.id, action)
        if (resp.code !== 200) {
          if (resp.message.includes("root_conflict")) {
            toast.error(t("media.organize_review_hint"))
            await loadSelected()
            return
          }
          return toast.error(resp.message)
        }
        toast.success(t("media.cleanup.operation_done"))
        await Promise.all([load(), loadSelected()])
      } finally {
        opBusy.value = null
      }
    }

    return () => (
      <div class="ol-manage-page">
        <UiCard shadow="never">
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
              <UiButton size="small" loading={loading.value} onClick={() => void load()}>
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

          {error.value && <UiAlert type="error" showIcon={true} closable={false} title={error.value} />}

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
                class="ol-cleanup-section-action"
                onClick={() => void removeAllOrphans()}
              >
                {t("media.cleanup.delete_all_orphans")}
              </UiButton>
            )}
          </h3>
          {orphans.value.length === 0 ? (
            <p class="ol-field-help">{t("media.cleanup.no_orphans")}</p>
          ) : (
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
            <p class="ol-field-help">{t("media.cleanup.no_duplicates")}</p>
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
                    <span>大小与时长相同，尚未核验内容。仅 Windows 本机独立 NTFS 副本可复核。</span>
                  </div>
                  <VexTable data={group.items} size="small" style={{ width: "100%" }}>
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
                    <VexColumn label="本地复核" width={200}>
                      {{default:({row}) => {
                        const file = row as DuplicateGroup["items"][number]
                        const candidates = group.items.filter(x => x.local_candidate)
                        if (!file.local_candidate || candidates.length < 2) return <span>仅展示</span>
                        return <div>
                          <label><input type="radio" name="keep-copy" disabled={busy.value} checked={keep.value === file.file_id} onChange={() => keep.value = file.file_id}/>保留</label>
                          {candidates.some(x => x.file_id === keep.value) && keep.value !== file.file_id &&
                            <UiButton disabled={busy.value} onClick={() => reviewCopy(file.file_id)}>核验此副本</UiButton>}
                        </div>
                      }}}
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
                  </VexTable>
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
                  style={{ minWidth: "260px" }}
                  placeholder={t("media.cleanup.trash_directory_placeholder")}
                  onUpdate:modelValue={(value: string) => (trashInput.value = value)}
                />
                <div class="ol-cleanup-trash-actions">
                  <UiButton size="small" loading={trashBusy.value} onClick={() => void saveTrashDirectory()}>
                    {t("media.cleanup.save_trash_dir")}
                  </UiButton>
                  {canEmptyTrash.value && (
                    <UiButton size="small" type="danger" plain={true} loading={physicalBusy.value} disabled={busy.value} onClick={() => void emptyTrash()}>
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
            <p class="ol-field-help">{t("media.cleanup.no_operations")}</p>
          ) : (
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
            <p class="ol-field-help">{t("media.cleanup.no_batches")}</p>
          ) : (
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
                    <UiButton size="small" onClick={() => void openBatch((row as OrganizeBatchSummary).id)}>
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

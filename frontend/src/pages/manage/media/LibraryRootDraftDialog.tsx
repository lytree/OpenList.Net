import { computed, defineComponent, onBeforeUnmount, onMounted, ref } from "vue"
import FolderPickerDialog from "~/components/FolderPickerDialog"
import LibraryRootBatchPanel from "~/pages/manage/media/LibraryRootBatchPanel"
import LibraryRootPilotPanel from "~/pages/manage/media/LibraryRootPilotPanel"
import { requestKey } from "~/api/media/workflow"
import { mediaConfirmRootDrafts, mediaListRootDrafts, mediaPreviewRootDrafts, mediaPreviewRootReservation, mediaConfirmRootReservation, type RootDrafts, type RootDraftPreview, type RootReservationPreview, type RootDraft, mediaInspectRoots, mediaLatestRootInspection, type RootInspectionReport } from "~/api/media/roots"
import { t } from "~/i18n"
import { humanSize } from "~/utils/format"
import { toast, UiAlert, UiButton, UiDialog, UiDialogBackdrop, UiDialogBody, UiDialogFooter,
  UiDialogHeader, UiDialogPopup, UiDialogPortal, UiDialogTitle, UiInput, UiTag } from "~/ui"

export default defineComponent({
  props: { id: { type: Number, required: true }, name: { type: String, required: true } },
  emits: ["close"],
  setup(props, { emit }) {
    const state = ref<RootDrafts>()
    const pilotSelected = ref<RootDraft>()
    const batchOpen = ref(false)
    const batchBusy = ref(false)
    const paths = ref<string[]>([])
    const input = ref("")
    const busy = ref(false)
    const picker = ref(false)
    const preview = ref<RootDraftPreview>()
    const requestId = ref("")
    const error = ref("")
    const reservation = ref<RootReservationPreview>()
    const reservationRequest = ref("")
    const inspection = ref<RootInspectionReport | null>(null)
    const inspectionEmpty = ref(false)
    const inspectionRunning = ref(false)
    let inspectionController: AbortController | undefined
    onBeforeUnmount(() => inspectionController?.abort())
    const unchanged = computed(() => !!state.value && !input.value && !preview.value &&
      !batchOpen.value && paths.value.length === state.value.drafts.length && paths.value.every(p => state.value?.drafts.some(d => d.path === p)))
    const tr = (key: string) => t("media.manage.root_" + key)
    function resetReservation() { reservation.value = undefined; reservationRequest.value = "" }
    function invalidate() { preview.value = undefined; requestId.value = ""; resetReservation(); inspection.value = null; inspectionEmpty.value = false; pilotSelected.value = undefined }
    function change(next: string[]) { paths.value = next; invalidate() }
    function accept(data: RootDrafts) { state.value = data; change(data.drafts.map(root => root.path)) }
    async function load() {
      busy.value = true
      error.value = ""
      try {
        const res = await mediaListRootDrafts(props.id)
        if (res.code === 200 && res.data) accept(res.data)
        else error.value = res.message
      } catch { error.value = tr("failed") }
      finally { busy.value = false }
    }
    onMounted(load)
    function add() {
      if (!input.value || busy.value || paths.value.length >= 32) return
      if (!paths.value.includes(input.value)) change([...paths.value, input.value])
      input.value = ""
    }
    async function previewReservation(draft: RootDraft) {
      if (!unchanged.value || busy.value || reservation.value || pilotSelected.value || (!draft.reserved && (draft.conflict || state.value?.primary.valid === false))) return
      busy.value = true; error.value = ""
      try {
        const res = await mediaPreviewRootReservation(props.id, draft.id, draft.reserved ? "release" : "reserve")
        if (res.code !== 200 || !res.data) { error.value = res.message; return }
        reservation.value = res.data; reservationRequest.value = requestKey()
      } catch { error.value = tr("failed") }
      finally { busy.value = false }
    }
    async function confirmReservation() {
      const plan = reservation.value
      if (!plan || busy.value) return
      busy.value = true; error.value = ""
      try {
        const res = await mediaConfirmRootReservation(props.id, plan.draftId, plan.previewId, reservationRequest.value)
        if (res.code !== 200 || !res.data) { error.value = res.message; resetReservation(); return }
        accept(res.data); toast.success(tr("reservation_saved"))
      } catch { error.value = tr("failed") }
      finally { busy.value = false }
    }
    async function inspect(latest = false) {
      if (busy.value || !state.value || !unchanged.value || reservation.value || pilotSelected.value || (!latest && !state.value.drafts.some(d => d.reserved))) return
      const ctl = new AbortController(); inspectionController = ctl
      error.value = ""; inspection.value = null; inspectionEmpty.value = false; busy.value = true; inspectionRunning.value = true
      try {
        const res = latest ? await mediaLatestRootInspection(props.id, ctl.signal) : await mediaInspectRoots(props.id, ctl.signal)
        if (ctl.signal.aborted || inspectionController !== ctl) return
        if (res.code !== 200) { error.value = res.message; return }
        if (res.data) inspection.value = res.data
        else inspectionEmpty.value = true
      } catch { if (!ctl.signal.aborted) error.value = tr("inspection_failed") }
      finally { if (inspectionController === ctl) { inspectionController = undefined; busy.value = false; inspectionRunning.value = false } }
    }
    function cancelInspection() { inspectionController?.abort() }
    async function stage() {
      if (busy.value || !state.value || reservation.value) return
      busy.value = true
      error.value = ""
      try {
        if (!preview.value) {
          const res = await mediaPreviewRootDrafts(props.id, paths.value)
          if (res.code !== 200 || !res.data) { error.value = res.message; return }
          preview.value = res.data
          requestId.value = requestKey()
        } else {
          const res = await mediaConfirmRootDrafts(props.id, preview.value.previewId, requestId.value)
          if (res.code !== 200 || !res.data) { error.value = res.message; invalidate(); return }
          accept(res.data)
          toast.success(tr("saved"))
        }
      } catch { error.value = tr("failed") }
      finally { busy.value = false }
    }
    return () => <>
      <UiDialog open={true} onOpenChange={open => { if (!open && !busy.value && !batchBusy.value) emit("close") }}>
        <UiDialogPortal><UiDialogBackdrop />
          <UiDialogPopup class="ol-library-root-popup" style={{ "--ui-dialog-width": "620px", overflow: "hidden" }}>
            <UiDialogHeader style={{ flexShrink: 0 }}><UiDialogTitle>{tr("title")} · {props.name}</UiDialogTitle></UiDialogHeader>
            <UiDialogBody style={{ minHeight: 0, flex: "1 1 auto", overflowY: "auto", overscrollBehavior: "contain" }}>
              <div style={{ display: "grid", gap: "10px", overflowWrap: "anywhere" }}>
                <UiAlert type="warning" title={tr("hint")} closable={false} />
                <p class="ol-field-help">{tr("reservation_hint")}</p>
                {error.value && <UiAlert type="error" title={error.value} closable={false} />}
                {state.value ? <>
                  <div class="ol-library-root-record" style={{ display: "flex", gap: "8px", alignItems: "center", flexWrap: "wrap" }}>
                    <strong>{tr("primary")}</strong> <span class="ol-mono ol-library-root-record-path">{state.value.primary.path}</span>
                    {state.value.primary.valid === false
                      ? <UiTag type="danger">{tr("identity_conflict")}</UiTag>
                      : state.value.primary.version != null && <span title={state.value.primary.identity}><UiTag type="info">{tr("version")} {state.value.primary.version}</UiTag></span>}
                  </div>
                  <div><strong>{tr("drafts")}</strong></div>
                  {paths.value.map(path => {
                    const draft = state.value?.drafts.find(root => root.path === path)
                    return <div key={path} class="ol-library-root-record" style={{ display: "flex", alignItems: "center", gap: "8px", flexWrap: "wrap" }}>
                      <span class="ol-mono ol-library-root-record-path">{path}</span>
                      {draft?.conflict && <UiTag type="warning">{tr("conflict")}</UiTag>}
                      {draft?.reserved && <UiTag type="info">{tr("reserved")}</UiTag>}
                      {draft && <UiButton size="small" disabled={busy.value || !unchanged.value || !!reservation.value || !!pilotSelected.value || (!draft.reserved && (draft.conflict || state.value?.primary.valid === false))} onClick={() => void previewReservation(draft)}>{tr(draft.reserved ? "reservation_release" : "reservation_reserve")}</UiButton>}
                      <UiButton size="small" disabled={busy.value || batchOpen.value || !!draft?.reserved || !!reservation.value} onClick={() => change(paths.value.filter(p => p !== path))}>{tr("remove")}</UiButton>
                      {draft?.reserved && draft.pilotEligible !== undefined && <UiButton size="small" disabled={busy.value || !unchanged.value || !!reservation.value} onClick={() => pilotSelected.value = pilotSelected.value?.id === draft.id ? undefined : draft}>{tr("pilot_title")}</UiButton>}
                    </div>
                  })}
                  {pilotSelected.value && <LibraryRootPilotPanel key={pilotSelected.value.id} libraryId={props.id} draftId={pilotSelected.value.id} path={pilotSelected.value.path} eligible={pilotSelected.value.pilotEligible} onClose={() => pilotSelected.value = undefined} />}
                  {state.value.drafts.some(d => d.reserved) && !batchOpen.value &&
                    <UiButton size="small" disabled={busy.value || !unchanged.value || !!reservation.value || !!pilotSelected.value} onClick={() => batchOpen.value = true}>{tr("batch_title")}</UiButton>}
                  {batchOpen.value && <LibraryRootBatchPanel libraryId={props.id} onBusy={value => batchBusy.value = value} onClose={() => batchOpen.value = false} />}
                  {reservation.value && <div aria-label={tr("reservation_review")} style={{ borderTop: "1px solid var(--ol-border)", paddingTop: "8px" }}>
                    <strong>{tr(reservation.value.action === "reserve" ? "reservation_reserve" : "reservation_release")}</strong>
                    <p class="ol-mono">{reservation.value.path}</p>
                    <p class="ol-field-help">{tr("reservation_hint")}</p>
                  </div>}
                  <div style={{ display: "flex", flexWrap: "wrap", gap: "8px" }}>
                    <UiInput modelValue={input.value} disabled={busy.value || batchOpen.value || !!reservation.value} aria-label={tr("path")} placeholder="/storage/folder"
                      onUpdate:modelValue={value => input.value = value} />
                    <UiButton size="small" disabled={busy.value || batchOpen.value || !!reservation.value} onClick={() => picker.value = true}>{tr("pick")}</UiButton>
                    <UiButton size="small" disabled={busy.value || batchOpen.value || !!reservation.value || !input.value || paths.value.length >= 32} onClick={add}>{tr("add")}</UiButton>
                  </div>
                  {<div aria-label={tr("inspection_title")} style={{ borderTop: "1px solid var(--ol-border)", paddingTop: "8px" }}>
                    <strong>{tr("inspection_title")}</strong>
                    <p class="ol-field-help">{tr("inspection_hint")}</p>
                    <div style={{ display: "flex", gap: "8px", flexWrap: "wrap" }}>
                      <UiButton size="small" loading={inspectionRunning.value} disabled={busy.value || !unchanged.value || !!reservation.value || state.value.primary.valid === false || !state.value.drafts.some(d => d.reserved)} onClick={() => void inspect()}>{tr("inspection_start")}</UiButton>
                      <UiButton size="small" disabled={busy.value || !unchanged.value || !!reservation.value} onClick={() => void inspect(true)}>{tr("inspection_latest")}</UiButton>
                    </div>
                    {inspectionEmpty.value && <p class="ol-field-help">{tr("inspection_empty")}</p>}
                    {inspection.value && <div role="status" style={{ display: "grid", gap: "8px", marginTop: "8px" }}>
                      <div><UiTag type="info">{tr(inspection.value.status === "historical_read_only" ? "inspection_history" : "inspection_complete")}</UiTag> <span class="ol-field-help">{new Date(inspection.value.completedAt).toLocaleString()}</span></div>
                      {inspection.value.roots.map(root => <div key={root.key} style={{ borderTop: "1px solid var(--ol-border)", paddingTop: "6px", overflowWrap: "anywhere" }}>
                        <strong>{tr(root.kind === "primary" ? "primary" : "reserved")}</strong> <span class="ol-mono">{root.path}</span>
                        <p class="ol-field-help">{t("media.manage.root_inspection_counts", { videos: root.videos, directories: root.directories, entries: root.entries, size: humanSize(root.bytes) })}</p>
                        <p class="ol-field-help">{t("media.manage.root_inspection_skipped", { filtered: root.filteredVideos, skipped: root.skippedBoundaries })}</p>
                      </div>)}
                    </div>}
                  </div>}
                  {preview.value && <div style={{ borderTop: "1px solid var(--ol-border)", paddingTop: "8px" }}>
                    <strong>{tr("review")}</strong>
                    {preview.value.add.map(path => <div key={"+" + path}>＋ {path}</div>)}
                    {preview.value.remove.map(path => <div key={"-" + path}>− {path}</div>)}
                    {preview.value.keep.map(path => <div key={"=" + path}>＝ {path}</div>)}
                  </div>}
                </> : <UiButton disabled={busy.value} onClick={load}>{tr("reload")}</UiButton>}
              </div>
            </UiDialogBody>
            <UiDialogFooter style={{ flexShrink: 0, flexWrap: "wrap" }}>
              <UiButton disabled={batchBusy.value || (busy.value && !inspectionRunning.value)} onClick={() => inspectionRunning.value ? cancelInspection() : reservation.value ? resetReservation() : emit("close")}>{inspectionRunning.value ? tr("inspection_cancel") : t("media.cancel")}</UiButton>
              {reservation.value
                ? <UiButton type="primary" loading={busy.value} disabled={busy.value} onClick={() => void confirmReservation()}>{tr("reservation_confirm")}</UiButton>
                : <UiButton type="primary" loading={busy.value} disabled={!state.value || state.value.primary.valid === false || busy.value || batchOpen.value || !!pilotSelected.value || Boolean(input.value)} onClick={stage}>
                    {tr(preview.value ? "confirm" : "preview")}
                  </UiButton>}
            </UiDialogFooter>
          </UiDialogPopup>
        </UiDialogPortal>
      </UiDialog>
      <FolderPickerDialog visible={picker.value} initialDir="/" title={tr("pick")}
        onUpdate:visible={value => picker.value = value} onChosen={value => input.value = value} />
    </>
  },
})

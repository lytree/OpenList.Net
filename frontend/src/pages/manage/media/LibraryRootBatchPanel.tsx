import { defineComponent, onBeforeUnmount, onMounted, ref } from "vue"
import { requestKey } from "~/api/media/workflow"
import { mediaRootBatchCandidates, mediaPreviewRootBatch, mediaConfirmRootBatch, mediaLatestRootBatch, mediaRootBatchReceipt,
  type RootBatchCandidates, type RootBatchPreview, type RootBatchReceipt } from "~/api/media/roots"
import { t } from "~/i18n"
import { UiAlert, UiButton, UiCheckbox, UiTag } from "~/ui"

export default defineComponent({
  props: { libraryId: { type: Number, required: true } },
  emits: ["close", "busy"],
  setup(props, { emit }) {
    const candidates = ref<RootBatchCandidates>()
    const selected = ref<number[]>([])
    const preview = ref<RootBatchPreview>()
    const receipt = ref<RootBatchReceipt>()
    const busy = ref(false)
    const confirming = ref(false)
    const emptyHistory = ref(false)
    const lastAttempt = ref("")
    const error = ref("")
    let controller: AbortController | undefined
    let requestId = ""
    const tr = (key: string) => t("media.manage.root_batch_" + key)
    onBeforeUnmount(() => controller?.abort())
    async function run(action: (signal: AbortSignal) => Promise<void>) {
      if (busy.value) return
      const ctl = new AbortController(); controller = ctl; busy.value = true; emit("busy", true); error.value = ""
      try { await action(ctl.signal) }
      catch { if (!ctl.signal.aborted) error.value = tr("failed") }
      finally {
        if (controller === ctl) {
          controller = undefined; busy.value = false; confirming.value = false; emit("busy", false)
        }
      }
    }
    function load() { return run(async signal => {
      preview.value = undefined; selected.value = []; candidates.value = undefined
      const res = await mediaRootBatchCandidates(props.libraryId, signal)
      if (signal.aborted) return
      if (res.code === 200 && res.data) candidates.value = res.data
      else error.value = res.message || tr("failed")
    }) }
    onMounted(load)
    function prepare() { return run(async signal => {
      const res = await mediaPreviewRootBatch(props.libraryId, [...selected.value], signal)
      if (signal.aborted) return
      if (res.code === 200 && res.data) { preview.value = res.data; requestId = requestKey() }
      else error.value = res.message || tr("failed")
    }) }
    function confirm() {
      const current = preview.value
      if (!current || busy.value) return
      return run(async signal => {
        confirming.value = true; lastAttempt.value = requestId; emptyHistory.value = false; receipt.value = undefined
        const res = await mediaConfirmRootBatch(props.libraryId, current.previewId, requestId, signal)
        preview.value = undefined; candidates.value = undefined; selected.value = []; requestId = ""
        if (signal.aborted) { error.value = tr("stopped"); return }
        if (res.code === 200 && res.data) receipt.value = res.data
        else error.value = res.message || tr("review_latest")
      })
    }
    function stop() { if (confirming.value) controller?.abort() }
    function latest(exact = false) { return run(async signal => {
      emptyHistory.value = false; receipt.value = undefined
      const res = exact && lastAttempt.value ? await mediaRootBatchReceipt(props.libraryId, lastAttempt.value, signal)
        : await mediaLatestRootBatch(props.libraryId, signal)
      if (signal.aborted) return
      if (res.code !== 200) error.value = res.message || tr("failed")
      else if (res.data) receipt.value = res.data
      else emptyHistory.value = true
    }) }
    function toggle(id: number, checked: boolean) {
      if (busy.value || preview.value) return
      if (!checked) selected.value = selected.value.filter(value => value !== id)
      else if (selected.value.length < (candidates.value?.maxRoots ?? 0)) selected.value = [...selected.value, id]
    }
    return () => <section aria-label={tr("title")} style={{ border: "1px solid var(--ol-border)", borderRadius: "8px", padding: "10px", display: "grid", gap: "8px", minWidth: "0" }}>
      <div style={{ display: "flex", gap: "8px", alignItems: "center", flexWrap: "wrap" }}>
        <strong>{tr("title")}</strong>
        <UiButton size="small" disabled={busy.value} style={{ marginLeft: "auto" }} onClick={() => emit("close")}>{tr("close")}</UiButton>
      </div>
      <p class="ol-field-help">{tr("hint")}</p>
      {error.value && <UiAlert type="warning" title={error.value} closable={false} />}
      {preview.value ? <div aria-label={tr("review")} style={{ display: "grid", gap: "6px" }}>
        <strong>{tr("review")}</strong>
        {preview.value.roots.map(root => <span class="ol-mono" key={root.draftId} style={{ overflowWrap: "anywhere" }}>{root.path}</span>)}
        <p class="ol-field-help">{tr("confirm_hint")}</p>
        <div style={{ display: "flex", flexWrap: "wrap", gap: "6px" }}>
          <UiButton type="primary" size="small" loading={confirming.value} disabled={busy.value} onClick={confirm}>{tr("confirm")}</UiButton>
          <UiButton size="small" disabled={busy.value && !confirming.value} onClick={() => confirming.value ? stop() : (preview.value = undefined)}>{tr(confirming.value ? "stop" : "cancel")}</UiButton>
        </div>
      </div> : <>
        {candidates.value && <div role="group" aria-label={tr("select")} style={{ display: "grid", gap: "6px" }}>
          {candidates.value.roots.map(root => <div key={root.draftId} style={{ display: "flex", flexWrap: "wrap", gap: "8px", alignItems: "center" }}>
            <UiCheckbox modelValue={selected.value.includes(root.draftId)} disabled={busy.value || (!selected.value.includes(root.draftId) && selected.value.length >= candidates.value!.maxRoots)}
              onUpdate:modelValue={checked => toggle(root.draftId, checked === true)}>
              <span class="ol-mono" style={{ overflowWrap: "anywhere" }}>{root.path}</span>
            </UiCheckbox>
            <span class="ol-field-help">{root.fileCount ?? 0} {tr("files")}</span>
          </div>)}
          {!candidates.value.roots.length && <p class="ol-field-help">{tr("none")}</p>}
          <span class="ol-field-help">{selected.value.length} / {candidates.value.maxRoots}</span>
        </div>}
        <div style={{ display: "flex", flexWrap: "wrap", gap: "6px" }}>
          <UiButton size="small" disabled={busy.value} onClick={load}>{tr("reload")}</UiButton>
          <UiButton type="primary" size="small" disabled={busy.value || !selected.value.length} onClick={prepare}>{tr("preview")}</UiButton>
          <UiButton size="small" disabled={busy.value} onClick={() => latest()}>{tr("latest")}</UiButton>
          {lastAttempt.value && <UiButton size="small" disabled={busy.value} onClick={() => latest(true)}>{tr("this_receipt")}</UiButton>}
        </div>
      </>}
      {emptyHistory.value && <p class="ol-field-help">{tr("no_history")}</p>}
      {receipt.value && <div role="status" aria-label={tr("result")} style={{ display: "grid", gap: "6px" }}>
        <strong>{tr(receipt.value.status === "completed" ? "all_completed" : "partial")}</strong>
        <span class="ol-field-help">{new Date(receipt.value.startedAt).toLocaleString()} · {tr("historical")}</span>
        {receipt.value.roots.map(root => <div key={root.draftId} style={{ display: "flex", flexWrap: "wrap", gap: "6px", alignItems: "center", borderTop: "1px solid var(--ol-border)", paddingTop: "6px" }}>
          <span class="ol-mono" style={{ flex: 1, minWidth: 0, overflowWrap: "anywhere" }}>{root.path}</span>
          <UiTag type={root.status === "completed" ? "success" : root.status === "failed" ? "danger" : "info"}>{tr(root.status)}</UiTag>
          {root.message && <span class="ol-field-help" style={{ flexBasis: "100%", overflowWrap: "anywhere" }}>{root.message}</span>}
        </div>)}
      </div>}
    </section>
  },
})

import { computed, defineComponent, onBeforeUnmount, ref, watch } from "vue"
import { requestKey } from "~/api/media/workflow"
import { mediaRootPilotStatus, mediaPreviewRootPilot, mediaConfirmRootPilot, mediaDisableRootPilot,
  mediaListRootPilotFiles, mediaCanonicalizeRootPilot, mediaClearCanonicalRootPilot, mediaRootOperations,
  type RootPilotStatus, type RootPilotPreview, type RootPilotPage, type RootOperations, type RootOperationKind } from "~/api/media/roots"
import { t } from "~/i18n"
import { humanSize } from "~/utils/format"
import { UiAlert, UiButton, UiTag } from "~/ui"

const gateKeys: RootOperationKind[] = ["metadata","rename","physicalWrite","scrape","download","intake","landing","publication"]
const states = new Set(["not_indexed","ready","requires_reindex","disabled","restricted","review_required"])
const historyStates = new Set(["reviewed_not_imported","observed_requires_reindex","reviewed_metadata_only"])

export default defineComponent({
  props: { libraryId: { type: Number, required: true }, draftId: { type: Number, required: true },
    path: { type: String, required: true }, eligible: { type: Boolean, default: false } },
  emits: ["close"],
  setup(props, { emit }) {
    const status = ref<RootPilotStatus>()
    const plan = ref<RootPilotPreview>()
    const page = ref<RootPilotPage>()
    const operations = ref<RootOperations>()
    const busy = ref(false)
    const error = ref("")
    const operationsUnknown = ref(false)
    const historyOpen = ref(false)
    const indexAction = ref<"canonical" | "clear">()
    let controller: AbortController | undefined
    let requestId = ""
    const tr = (key: string) => t("media.manage.root_pilot_" + key)
    const blocked = computed(() => !status.value || !states.has(status.value.status) || status.value.readOnly !== true ||
      status.value.status === "restricted" || status.value.status === "review_required" || operations.value?.currentReviewRequired === true || operations.value?.access === "restricted" || operations.value?.invalidHistory === true)
    onBeforeUnmount(() => { controller?.abort(); controller = undefined })

    async function run(action: (signal: AbortSignal) => Promise<void>) {
      if (busy.value) return
      const ctl = new AbortController(); controller = ctl; busy.value = true; error.value = ""
      try { await action(ctl.signal) }
      catch { if (!ctl.signal.aborted) { error.value = tr("failed"); plan.value = undefined; page.value = undefined; indexAction.value = undefined; status.value = undefined } }
      finally { if (controller === ctl) { controller = undefined; busy.value = false } }
    }
    async function loadOperations(signal: AbortSignal) {
      // An older server without a reporting endpoint is not permission to
      // activate experimental actions. Report unknown/closed, independently
      // of the existing safe read-only index lifecycle.
      operations.value = undefined; operationsUnknown.value = false
      try {
        const res = await mediaRootOperations(props.libraryId, props.draftId, signal)
        if (signal.aborted) return
        const data = res.data
        if (res.code !== 200 || !data || data.readOnly !== true || data.formalWriteGrant !== false ||
          !["owner","restricted"].includes(data.access) || !data.gates || !Array.isArray(data.history) ||
          gateKeys.some(key => !["closed","test_only"].includes(data.gates[key]))) { operationsUnknown.value = true; return }
        operations.value = data
      } catch { if (!signal.aborted) operationsUnknown.value = true }
    }
    async function files(n: number, signal: AbortSignal) {
      const generation = status.value?.generation
      if (blocked.value || status.value?.status !== "ready" || !generation) { page.value = undefined; return }
      const res = await mediaListRootPilotFiles(props.libraryId, props.draftId, generation, n, 30, signal)
      if (signal.aborted) return
      if (res.code === 200 && res.data?.generation === generation) page.value = res.data
      else {
        page.value = undefined
        if (status.value) status.value = { ...status.value, status: "requires_reindex" }
        error.value = res.message || tr("failed")
      }
    }
    function load() { return run(async signal => {
      page.value = undefined; plan.value = undefined; indexAction.value = undefined; requestId = ""
      status.value = undefined; operations.value = undefined
      const res = await mediaRootPilotStatus(props.libraryId, props.draftId, signal)
      if (signal.aborted) return
      if (res.code !== 200 || !res.data || !states.has(res.data.status) || res.data.readOnly !== true) {
        error.value = res.message || tr("failed"); return
      }
      status.value = res.data
      await loadOperations(signal)
      if (!signal.aborted) await files(1, signal)
    }) }
    watch(() => [props.libraryId, props.draftId], () => {
      controller?.abort(); controller = undefined; busy.value = false
      status.value = undefined; page.value = undefined; plan.value = undefined; operations.value = undefined
      indexAction.value = undefined; historyOpen.value = false; requestId = ""
      void load()
    }, {immediate:true})
    function preview(syncCanonical = false) {
      if (blocked.value || !props.eligible || !status.value || syncCanonical && (status.value.status !== "ready" || !status.value.canSyncCanonical)) return
      return run(async signal => {
        const res = await mediaPreviewRootPilot(props.libraryId, props.draftId, signal, syncCanonical)
        if (signal.aborted) return
        if (res.code === 200 && res.data && res.data.readOnly === true) { plan.value = res.data; requestId = requestKey() }
        else error.value = res.message || tr("failed")
      })
    }
    function confirm() { const current = plan.value; if (!current || blocked.value || !props.eligible) return
      return run(async signal => {
        const res = await mediaConfirmRootPilot(props.libraryId, props.draftId, current.previewId, requestId, signal)
        if (signal.aborted) return
        if (res.code !== 200 || !res.data) {
          plan.value = undefined; page.value = undefined; status.value = undefined; error.value = res.message || tr("failed"); return
        }
        status.value = res.data; plan.value = undefined; requestId = ""
        await loadOperations(signal); if (!signal.aborted) await files(1, signal)
      })
    }
    function disable() {
      if (blocked.value || !status.value?.enabled) return
      return run(async signal => {
        const res = await mediaDisableRootPilot(props.libraryId, props.draftId, signal)
        if (signal.aborted) return
        if (res.code !== 200 || !res.data) { error.value = res.message || tr("failed"); status.value = undefined; page.value = undefined; return }
        status.value = res.data; page.value = undefined; plan.value = undefined
        await loadOperations(signal)
      })
    }
    function changeCanonical() { const selected = indexAction.value; const generation = status.value?.generation
      if (blocked.value || !selected || (selected === "canonical" ? status.value?.status !== "ready" || !generation :
        status.value?.status !== "disabled" || !status.value.canonicalRetained)) return
      return run(async signal => {
        const res = selected === "canonical"
          ? await mediaCanonicalizeRootPilot(props.libraryId, props.draftId, generation!, signal)
          : await mediaClearCanonicalRootPilot(props.libraryId, props.draftId, signal)
        if (signal.aborted) return
        if (res.code !== 200 || !res.data) { error.value = res.message || tr("failed"); status.value = undefined; page.value = undefined; indexAction.value = undefined; return }
        status.value = res.data; indexAction.value = undefined
        await loadOperations(signal); if (!signal.aborted) await files(1, signal)
      })
    }
    const safeHistory = computed(() => operations.value?.access === "owner" ? operations.value.history.filter(r =>
      r.historicalOnly === true && ["intake","landing","scrape"].includes(r.kind) && historyStates.has(r.historicalState)) : [])
    return () => <section aria-label={tr("title")} class="ol-root-pilot">
      <div class="ol-root-pilot-heading">
        <strong>{tr("title")}</strong>
        {status.value && <UiTag type={status.value.status === "ready" ? "success" : status.value.status === "review_required" ? "danger" : "info"}>{tr(status.value.status)}</UiTag>}
        <UiButton size="small" style={{ marginLeft: "auto" }} onClick={() => emit("close")}>{tr("close")}</UiButton>
      </div>
      <span class="ol-mono ol-media-management-path">{props.path}</span>
      <p class="ol-field-help">{tr("hint")}</p>
      {status.value?.status === "review_required" || operations.value?.currentReviewRequired
        ? <UiAlert type="warning" title={tr("review_required_hint")} closable={false}/> : null}
      {!blocked.value && status.value?.canonical && <UiTag type="success">{tr("canonical_ready")}</UiTag>}
      {indexAction.value && !blocked.value && <div role="group" aria-label={tr("canonical_confirm")}>
        <p class="ol-field-help">{tr(indexAction.value === "canonical" ? "canonical_hint" : "clear_hint")}</p>
        <div class="ol-library-actions"><UiButton type="primary" size="small" disabled={busy.value} onClick={changeCanonical}>{tr("canonical_confirm")}</UiButton>
        <UiButton size="small" disabled={busy.value} onClick={() => indexAction.value = undefined}>{tr("cancel")}</UiButton></div>
      </div>}
      {error.value && <UiAlert type="error" title={error.value} closable={false} />}
      {!blocked.value && status.value?.status === "ready" && <div role="status">{t("media.manage.root_pilot_count", { files: status.value.fileCount ?? 0, size: humanSize(status.value.bytes ?? 0) })}</div>}
      {plan.value && !blocked.value ? <div class="ol-root-pilot">
        <p class="ol-field-help">{t("media.manage.root_pilot_" + (plan.value.canonical ? "sync_confirm_hint" : "confirm_hint"), { max: plan.value.maxFiles })}</p>
        <div class="ol-library-actions">
          <UiButton type="primary" size="small" loading={busy.value} disabled={busy.value} onClick={confirm}>{tr(plan.value.canonical ? "sync_confirm" : "confirm")}</UiButton>
          <UiButton size="small" disabled={busy.value} onClick={() => plan.value = undefined}>{tr("cancel")}</UiButton>
        </div>
      </div> : <div class="ol-library-actions">
        <UiButton size="small" disabled={busy.value} onClick={load}>{tr("reload")}</UiButton>
        {!blocked.value && props.eligible && status.value && <UiButton size="small" disabled={busy.value} onClick={() => preview()}>{tr(status.value.enabled ? "refresh" : "preview")}</UiButton>}
        {!blocked.value && props.eligible && status.value?.status === "ready" && status.value.canSyncCanonical &&
          <UiButton type="primary" size="small" disabled={busy.value || !!indexAction.value} onClick={() => preview(true)}>{tr("sync_refresh")}</UiButton>}
        {!blocked.value && status.value?.status === "ready" && !status.value.canonical && !indexAction.value &&
          <UiButton size="small" disabled={busy.value} onClick={() => indexAction.value = "canonical"}>{tr("canonical_add")}</UiButton>}
        {!blocked.value && status.value?.status === "disabled" && status.value.canonicalRetained && !indexAction.value &&
          <UiButton size="small" disabled={busy.value} onClick={() => indexAction.value = "clear"}>{tr("canonical_clear")}</UiButton>}
        {!blocked.value && status.value?.enabled && <UiButton size="small" disabled={busy.value || !!indexAction.value} onClick={disable}>{tr("disable")}</UiButton>}
      </div>}
      {page.value && !plan.value && !blocked.value && <>
        <div class="ol-root-pilot-files">
          {page.value.content.map(file => <div key={file.ordinal} class="ol-root-pilot-file">
            <span class="ol-mono" style={{ flex: 1, minWidth: "0", overflowWrap: "anywhere" }}>{file.relativePath}</span>
            <span class="ol-field-help">{humanSize(file.size)}</span>
            <a href={"/files?path=" + encodeURIComponent(file.path) + "&preview=video"} target="_blank" rel="noopener noreferrer">{tr("source")}</a>
          </div>)}
          {page.value.total === 0 && <span class="ol-field-help">{tr("empty")}</span>}
        </div>
        <div class="ol-library-actions">
          <UiButton size="small" disabled={busy.value || page.value.page === 1} onClick={() => void run(signal => files(page.value!.page - 1, signal))}>{tr("prev")}</UiButton>
          <span>{page.value.page} / {Math.max(1, Math.ceil(page.value.total / page.value.perPage))}</span>
          <UiButton size="small" disabled={busy.value || page.value.page * page.value.perPage >= page.value.total} onClick={() => void run(signal => files(page.value!.page + 1, signal))}>{tr("next")}</UiButton>
        </div>
      </>}
      <section class="ol-root-operations" aria-label={tr("operations")}>
        <div class="ol-library-section-heading"><strong>{tr("operations")}</strong><UiTag size="small" type="info">{tr("formal_closed")}</UiTag></div>
        {operationsUnknown.value && <span class="ol-field-help">{tr("operations_unknown")}</span>}
        {operations.value && <div class="ol-root-operation-gates">
          {gateKeys.map(key => <div key={key}><span>{tr("gate_" + key)}</span>
            <UiTag size="small" type="info">{tr(operations.value!.gates[key])}</UiTag></div>)}
        </div>}
        {operations.value?.access === "owner" && <>
          <UiButton size="small" onClick={() => historyOpen.value = !historyOpen.value} aria-expanded={historyOpen.value}>{tr("history")} · {safeHistory.value.length}</UiButton>
          {operations.value.invalidHistory && <UiAlert type="warning" title={tr("invalid_history")} closable={false}/>}
          {historyOpen.value && <div class="ol-root-pilot-files">
            {!safeHistory.value.length && <span class="ol-field-help">{tr("history_empty")}</span>}
            {safeHistory.value.map((r,i) => <div key={r.recordedAt + i} class="ol-root-pilot-file">
              <span>{tr("gate_" + r.kind)}</span><UiTag size="small" type="info">{tr(r.historicalState)}</UiTag>
              <span class="ol-field-help">{new Date(r.recordedAt).toLocaleString()}</span>
            </div>)}
            {operations.value.historyTruncated && <span class="ol-field-help">{tr("history_truncated")}</span>}
            <p class="ol-field-help">{tr("history_not_authorization")}</p>
          </div>}
        </>}
      </section>
    </section>
  },
})

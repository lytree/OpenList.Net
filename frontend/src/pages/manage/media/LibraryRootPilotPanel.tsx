import { defineComponent, onBeforeUnmount, onMounted, ref } from "vue"
import { requestKey } from "~/api/media/workflow"
import { mediaRootPilotStatus, mediaPreviewRootPilot, mediaConfirmRootPilot, mediaDisableRootPilot,
  mediaListRootPilotFiles, mediaCanonicalizeRootPilot, mediaClearCanonicalRootPilot, type RootPilotStatus, type RootPilotPreview, type RootPilotPage } from "~/api/media/roots"
import { t } from "~/i18n"
import { humanSize } from "~/utils/format"
import { UiAlert, UiButton, UiTag } from "~/ui"

export default defineComponent({
  props: { libraryId: { type: Number, required: true }, draftId: { type: Number, required: true },
    path: { type: String, required: true }, eligible: { type: Boolean, default: false } },
  emits: ["close"],
  setup(props, { emit }) {
    const status = ref<RootPilotStatus>()
    const plan = ref<RootPilotPreview>()
    const page = ref<RootPilotPage>()
    const busy = ref(false)
    const error = ref("")
    const indexAction = ref<"canonical" | "clear">()
    let controller: AbortController | undefined
    let requestId = ""
    const tr = (key: string) => t("media.manage.root_pilot_" + key)
    onBeforeUnmount(() => controller?.abort())

    async function run(action: (signal: AbortSignal) => Promise<void>) {
      if (busy.value) return
      const ctl = new AbortController(); controller = ctl; busy.value = true; error.value = ""
      try { await action(ctl.signal) }
      catch { if (!ctl.signal.aborted) error.value = tr("failed") }
      finally { if (controller === ctl && !ctl.signal.aborted) busy.value = false }
    }
    async function files(n: number, signal: AbortSignal) {
      const generation = status.value?.generation
      if (status.value?.status !== "ready" || !generation) { page.value = undefined; return }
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
      page.value = undefined; plan.value = undefined
      const res = await mediaRootPilotStatus(props.libraryId, props.draftId, signal)
      if (signal.aborted) return
      if (res.code !== 200 || !res.data) { error.value = res.message || tr("failed"); return }
      status.value = res.data
      await files(1, signal)
    }) }
    onMounted(load)
    function preview(syncCanonical = false) { return run(async signal => {
      const res = await mediaPreviewRootPilot(props.libraryId, props.draftId, signal, syncCanonical)
      if (signal.aborted) return
      if (res.code === 200 && res.data) { plan.value = res.data; requestId = requestKey() }
      else error.value = res.message || tr("failed")
    }) }
    function confirm() { const current = plan.value; if (!current) return
      return run(async signal => {
        const res = await mediaConfirmRootPilot(props.libraryId, props.draftId, current.previewId, requestId, signal)
        if (signal.aborted) return
        if (res.code !== 200 || !res.data) { plan.value = undefined; page.value = undefined; error.value = res.message || tr("failed"); return }
        status.value = res.data; plan.value = undefined; requestId = ""
        await files(1, signal)
      })
    }
    function disable() { return run(async signal => {
      const res = await mediaDisableRootPilot(props.libraryId, props.draftId, signal)
      if (signal.aborted) return
      if (res.code !== 200 || !res.data) { error.value = res.message || tr("failed"); return }
      status.value = res.data; page.value = undefined; plan.value = undefined
    }) }
    function changeCanonical() { const selected = indexAction.value; const generation = status.value?.generation
      if (!selected || (selected === "canonical" && !generation)) return
      return run(async signal => {
        const res = selected === "canonical"
          ? await mediaCanonicalizeRootPilot(props.libraryId, props.draftId, generation!, signal)
          : await mediaClearCanonicalRootPilot(props.libraryId, props.draftId, signal)
        if (signal.aborted) return
        if (res.code !== 200 || !res.data) { error.value = res.message || tr("failed"); return }
        status.value = res.data; indexAction.value = undefined
      })
    }
    return () => <section aria-label={tr("title")} style={{ border: "1px solid var(--ol-border)", borderRadius: "8px", padding: "10px", display: "grid", gap: "8px" }}>
      <div style={{ display: "flex", alignItems: "center", gap: "8px", flexWrap: "wrap" }}>
        <strong>{tr("title")}</strong>
        {status.value && <UiTag type={status.value.status === "ready" ? "success" : "info"}>{tr(status.value.status)}</UiTag>}
        <UiButton size="small" style={{ marginLeft: "auto" }} onClick={() => emit("close")}>{tr("close")}</UiButton>
      </div>
      <span class="ol-mono" style={{ overflowWrap: "anywhere" }}>{props.path}</span>
      <p class="ol-field-help">{tr("hint")}</p>
      {status.value?.canonical && <UiTag type="success">{tr("canonical_ready")}</UiTag>}
      {indexAction.value && <div role="group" aria-label={tr("canonical_confirm")}>
        <p class="ol-field-help">{tr(indexAction.value === "canonical" ? "canonical_hint" : "clear_hint")}</p>
        <UiButton type="primary" size="small" disabled={busy.value} onClick={changeCanonical}>{tr("canonical_confirm")}</UiButton>
        <UiButton size="small" disabled={busy.value} onClick={() => indexAction.value = undefined}>{tr("cancel")}</UiButton>
      </div>}
      {error.value && <UiAlert type="error" title={error.value} closable={false} />}
      {status.value?.status === "ready" && <div role="status">{t("media.manage.root_pilot_count", { files: status.value.fileCount ?? 0, size: humanSize(status.value.bytes ?? 0) })}</div>}
      {plan.value ? <div style={{ display: "grid", gap: "8px" }}>
        <p class="ol-field-help">{t("media.manage.root_pilot_" + (plan.value.canonical ? "sync_confirm_hint" : "confirm_hint"), { max: plan.value.maxFiles })}</p>
        <div style={{ display: "flex", flexWrap: "wrap", gap: "6px" }}>
          <UiButton type="primary" size="small" loading={busy.value} disabled={busy.value} onClick={confirm}>{tr(plan.value.canonical ? "sync_confirm" : "confirm")}</UiButton>
          <UiButton size="small" disabled={busy.value} onClick={() => plan.value = undefined}>{tr("cancel")}</UiButton>
        </div>
      </div> : <div style={{ display: "flex", flexWrap: "wrap", gap: "6px" }}>
        <UiButton size="small" disabled={busy.value || !status.value} onClick={load}>{tr("reload")}</UiButton>
        {props.eligible && status.value?.status !== "restricted" && <UiButton size="small" disabled={busy.value || !status.value} onClick={() => preview()}>{tr(status.value?.enabled ? "refresh" : "preview")}</UiButton>}
        {props.eligible && status.value?.canSyncCanonical &&
          <UiButton type="primary" size="small" disabled={busy.value || !!indexAction.value} onClick={() => preview(true)}>{tr("sync_refresh")}</UiButton>}
        {status.value?.status === "ready" && !status.value.canonical && !indexAction.value &&
          <UiButton size="small" disabled={busy.value} onClick={() => indexAction.value = "canonical"}>{tr("canonical_add")}</UiButton>}
        {status.value?.status === "disabled" && status.value.canonicalRetained && !indexAction.value &&
          <UiButton size="small" disabled={busy.value} onClick={() => indexAction.value = "clear"}>{tr("canonical_clear")}</UiButton>}
        {status.value?.enabled && <UiButton size="small" disabled={busy.value || !!indexAction.value} onClick={disable}>{tr("disable")}</UiButton>}
      </div>}
      {page.value && !plan.value && <>
        <div style={{ display: "grid", gap: "4px", maxHeight: "240px", overflowY: "auto" }}>
          {page.value.content.map(file => <div key={file.ordinal} style={{ display: "flex", gap: "8px", alignItems: "baseline", borderTop: "1px solid var(--ol-border)", paddingTop: "4px", flexWrap: "wrap" }}>
            <span class="ol-mono" style={{ flex: 1, minWidth: "0", overflowWrap: "anywhere" }}>{file.relativePath}</span>
            <span class="ol-field-help">{humanSize(file.size)}</span>
            <a href={"/files?path=" + encodeURIComponent(file.path) + "&preview=video"} target="_blank" rel="noopener noreferrer">{tr("source")}</a>
          </div>)}
          {page.value.total === 0 && <span class="ol-field-help">{tr("empty")}</span>}
        </div>
        <div style={{ display: "flex", alignItems: "center", gap: "8px" }}>
          <UiButton size="small" disabled={busy.value || page.value.page === 1} onClick={() => void run(signal => files(page.value!.page - 1, signal))}>{tr("prev")}</UiButton>
          <span>{page.value.page} / {Math.max(1, Math.ceil(page.value.total / page.value.perPage))}</span>
          <UiButton size="small" disabled={busy.value || page.value.page * page.value.perPage >= page.value.total} onClick={() => void run(signal => files(page.value!.page + 1, signal))}>{tr("next")}</UiButton>
        </div>
      </>}
    </section>
  },
})

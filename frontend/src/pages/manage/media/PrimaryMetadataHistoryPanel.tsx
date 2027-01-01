import { defineComponent, onBeforeUnmount, ref, watch } from "vue"
import { getToken } from "~/api/client"
import { readPrimaryAsset, readPrimaryHistory, type PrimaryAssetKind, type PrimaryHistory, type PrimaryHistoryRevision } from "~/api/media/primaryMetadata"
import { t, locale } from "~/i18n"
import { UiAlert, UiButton, UiTag } from "~/ui"

const tr = (key: string) => t("primaryMetadata." + key)
const kinds: PrimaryAssetKind[] = ["poster", "backdrop"]
type Asset = { state: "missing" | "loading" | "ready" | "error"; url?: string; contentType?: string }
const emptyAssets = (): Record<PrimaryAssetKind, Asset> => ({ poster: { state: "missing" }, backdrop: { state: "missing" } })
const displayFields = ["Title", "OriginalTitle", "Year", "Overview", "Rating", "Genres"] as const
const fieldKeys = ["field_title", "field_original_title", "field_year", "field_overview", "field_rating", "field_genres"] as const

// Explicit allowlist: no raw JSON, provider URLs, identity stamps, paths, field owner maps,
// session evidence or exception strings enter the DOM.
export function revisionFields(row: PrimaryHistoryRevision) {
  try {
    const json = JSON.parse(row.metadataJson) as Record<string, unknown>
    if (!json || typeof json !== "object" || Array.isArray(json)) return []
    return displayFields.flatMap((key, index) => {
      const value = json[key]
      if (typeof value === "string" || typeof value === "number") return [{ key: fieldKeys[index], value: String(value) }]
      if (key === "Genres" && Array.isArray(value) && value.every(x => typeof x === "string")) return [{ key: fieldKeys[index], value: value.join(", ") }]
      return []
    })
  } catch { return [] }
}
function timestamp(value: string) {
  const date = new Date(value)
  return Number.isFinite(date.getTime()) ? new Intl.DateTimeFormat(locale.value, { dateStyle: "medium", timeStyle: "short" }).format(date) : "—"
}
const validKind = (value: string): value is PrimaryAssetKind => kinds.includes(value as PrimaryAssetKind)
const operationStates = new Set(["awaiting_confirmation", "applied", "failed", "superseded", "cancelled"])

export default defineComponent({
  name: "PrimaryMetadataHistoryPanel",
  props: { itemId: { type: Number, required: true }, refreshKey: { type: Number, default: 0 } },
  setup(props) {
    const history = ref<PrimaryHistory>()
    const assets = ref(emptyAssets())
    const state = ref<"loading" | "ready" | "error" | "cancelled">("loading")
    let controller: AbortController | undefined
    let sequence = 0
    function clear() {
      sequence++
      controller?.abort(); controller = undefined
      for (const asset of Object.values(assets.value)) if (asset.url) URL.revokeObjectURL(asset.url)
      assets.value = emptyAssets(); history.value = undefined
    }
    async function load() {
      clear(); state.value = "loading"
      const seq = sequence, itemId = props.itemId, token = getToken()
      const current = new AbortController(); controller = current
      const active = () => sequence === seq && props.itemId === itemId && getToken() === token && !current.signal.aborted
      if (!token || itemId <= 0) { state.value = "error"; return }
      try {
        const result = await readPrimaryHistory(itemId, current.signal)
        if (!active()) return
        if (result.code !== 200 || !result.data || !Array.isArray(result.data.revisions) || !Array.isArray(result.data.images) || !Array.isArray(result.data.operations)) {
          state.value = "error"; return
        }
        history.value = result.data; state.value = "ready"
        await Promise.all(kinds.map(async kind => {
          if (!active()) return
          assets.value[kind] = { state: "loading" }
          try {
            const blob = await readPrimaryAsset(itemId, kind, token, current.signal)
            if (!active()) return
            assets.value[kind] = blob
              ? { state: "ready", url: URL.createObjectURL(blob), contentType: blob.type }
              : { state: "missing" }
          } catch {
            if (active()) assets.value[kind] = { state: "error" }
          }
        }))
      } catch { if (active()) state.value = "error" }
    }
    function cancel() { clear(); state.value = "cancelled" }
    watch(() => [props.itemId, props.refreshKey, getToken()], () => void load(), { immediate: true, flush: "sync" })
    onBeforeUnmount(clear)
    return () => <section class="ol-graph-facts ol-primary-history" data-primary-history aria-busy={state.value === "loading" || kinds.some(kind => assets.value[kind].state === "loading")}>
      <div class="ol-primary-history-heading"><strong>{tr("history_title")}</strong><div class="ol-graph-membership-actions">
        {state.value === "loading" || kinds.some(kind => assets.value[kind].state === "loading")
          ? <UiButton size="small" onClick={cancel}>{tr("history_cancel")}</UiButton>
          : <UiButton size="small" onClick={() => void load()}>{tr("history_reload")}</UiButton>}
      </div></div>
      {state.value === "loading" && <p role="status" class="ol-field-help">{tr("history_loading")}</p>}
      {state.value === "cancelled" && <p role="status" class="ol-field-help">{tr("history_cancelled")}</p>}
      {state.value === "error" && <UiAlert type="warning" title={tr("history_unavailable")} closable={false}/>}
      {state.value === "ready" && history.value && <>
        <strong>{tr("history_assets")}</strong>
        <p class="ol-field-help">{tr("history_latest_only")}</p>
        <div class="ol-primary-assets">
          {kinds.map(kind => { const asset = assets.value[kind]; return <figure key={kind} data-primary-asset={kind} class="ol-primary-asset">
            <figcaption><strong>{tr(kind)}</strong></figcaption>
            {asset.state === "ready" && asset.url ? <img src={asset.url} alt={tr(kind)} loading="lazy" />
              : <div class="ol-primary-asset-placeholder" role="status">{tr(asset.state === "loading" ? "history_loading" : asset.state === "error" ? "history_asset_error" : "history_asset_missing")}</div>}
            {asset.contentType && <span class="ol-field-help">{asset.contentType}</span>}
          </figure> })}
        </div>
        {history.value.images.some(x => validKind(x.kind)) && <details class="ol-primary-history-row"><summary>{tr("history_asset_records")} · {history.value.images.filter(x=>validKind(x.kind)).length}</summary>
          <div class="ol-primary-history-list">{history.value.images.filter(x=>validKind(x.kind)).map((image,i)=><div key={i} class="ol-primary-history-line"><UiTag size="small">v{image.revision}</UiTag><span>{tr(image.kind)} · {image.contentType}{image.source ? ` · ${image.source}` : ""}</span></div>)}</div>
        </details>}
        <strong>{tr("history_revisions")} · {history.value.revisions.length}</strong>
        {history.value.revisions.length === 0 ? <p role="status" class="ol-field-help">{tr("history_empty")}</p> : <div class="ol-primary-history-list">
          {history.value.revisions.map(row=><details class="ol-primary-history-row" key={row.revision} data-primary-revision={row.revision}>
            <summary><UiTag size="small">v{row.revision}</UiTag> <span>{row.provider || "—"}</span> <span class="ol-field-help">{timestamp(row.createdAt)}</span></summary>
            <dl>{revisionFields(row).map(field=><div key={field.key}><dt>{tr(field.key)}</dt><dd>{field.value || "—"}</dd></div>)}</dl>
          </details>)}
        </div>}
        <strong>{tr("history_operations")} · {history.value.operations.length}</strong>
        {history.value.operations.length === 0 ? <p role="status" class="ol-field-help">{tr("history_no_operations")}</p> : <div class="ol-primary-history-list">
          {history.value.operations.map(op=><div class="ol-primary-history-line" key={op.id}>
            <UiTag size="small">{tr(operationStates.has(op.state) ? "history_state_" + op.state : "history_state_unknown")}</UiTag><span>{op.source || "—"}{op.appliedRevision != null ? ` · v${op.appliedRevision}` : ""}</span><span class="ol-field-help">{timestamp(op.createdAt)}</span>
          </div>)}
        </div>}
      </>}
    </section>
  }
})
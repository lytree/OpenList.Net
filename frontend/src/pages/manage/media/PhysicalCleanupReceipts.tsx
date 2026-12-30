import { defineComponent, ref } from "vue"
import { mediaListPhysicalReceipts, mediaGetPhysicalReceipt, type PhysicalReceiptSummary, type PhysicalReceiptDetail } from "~/api/media/cleanup"
import { UiAlert, UiButton, UiTag } from "~/ui"
import { humanSize } from "~/utils/format"
import { t } from "~/i18n"

export default defineComponent({
  name: "PhysicalCleanupReceipts",
  props: { libraryId: { type: Number, required: true } },
  setup(props) {
    const opened = ref(false)
    const busy = ref(false)
    const error = ref(false)
    const rows = ref<PhysicalReceiptSummary[]>([])
    const next = ref<number | null>(null)
    const detail = ref<PhysicalReceiptDetail | null>(null)
    let generation = 0
    async function load(before?: number) {
      const request = ++generation
      const libraryId = props.libraryId
      busy.value = true
      error.value = false
      detail.value = null
      if (!before) { rows.value = []; next.value = null }
      try {
        const response = await mediaListPhysicalReceipts(libraryId, before)
        if (generation !== request || props.libraryId !== libraryId || !opened.value) return
        if (response.code !== 200 || !response.data) { error.value = true; return }
        rows.value = before ? [...rows.value, ...response.data.content] : response.data.content
        next.value = response.data.nextBeforeId ?? null
      } catch {
        if (generation === request) error.value = true
      } finally {
        if (generation === request) busy.value = false
      }
    }
    async function inspect(id: number) {
      const request = ++generation
      const libraryId = props.libraryId
      busy.value = true
      error.value = false
      detail.value = null
      try {
        const response = await mediaGetPhysicalReceipt(libraryId, id)
        if (generation !== request || props.libraryId !== libraryId || !opened.value) return
        if (response.code !== 200 || !response.data) { error.value = true; return }
        detail.value = response.data
      } catch {
        if (generation === request) error.value = true
      } finally {
        if (generation === request) busy.value = false
      }
    }
    function toggle() {
      opened.value = !opened.value
      if (opened.value) void load()
      else { generation++; busy.value = false; error.value = false; rows.value = []; detail.value = null; next.value = null }
    }
    const status = (value: string) => t("media.physical_receipt_" + value)
    return () => (
      <section aria-label={t("media.physical_receipts")} style={{ marginTop: "16px" }}>
        <h3 class="ol-manage-h3">
          {t("media.physical_receipts")}
          <UiButton class="ol-cleanup-section-action" size="small" onClick={toggle}>
            {t(opened.value ? "media.physical_receipt_close" : "media.physical_receipt_open")}
          </UiButton>
        </h3>
        {opened.value && <>
          <UiAlert type="info" closable={false} title={t("media.physical_receipt_hint")} />
          <div class="ol-manage-actions" style={{ margin: "8px 0" }}>
            <UiButton size="small" loading={busy.value} onClick={() => void load()}>{t("media.physical_receipt_refresh")}</UiButton>
          </div>
          {error.value && <p role="alert" class="ol-field-help">{t("media.physical_receipt_unavailable")}</p>}
          {!busy.value && !error.value && rows.value.length === 0 && <p class="ol-field-help">{t("media.physical_receipt_empty")}</p>}
          {rows.value.map(row => (
            <div key={row.id} class="ol-cleanup-group" style={{ padding: "8px", marginTop: "4px", overflowWrap: "anywhere" }}>
              <div class="ol-cleanup-group-head" style={{ flexWrap: "wrap", gap: "8px" }}>
                <strong>#{row.id} · {t(row.action === "trash" ? "media.physical_receipt_trash" : "media.physical_receipt_item")}</strong>
                <UiTag size="small" type={row.status === "completed" ? "success" : "warning"}>{status(row.status)}</UiTag>
                <span>{new Date(row.createdAt).toLocaleString()}</span>
                <UiButton size="small" disabled={busy.value} onClick={() => void inspect(row.id)}>{t("media.physical_receipt_details")}</UiButton>
              </div>
              <p class="ol-mono" style={{ overflowWrap: "anywhere" }}>{row.path}</p>
              <p class="ol-field-help">{t("media.physical_receipt_count", { files: row.fileCount, directories: row.directoryCount })} · {t(row.permanent ? "media.physical_receipt_permanent" : "media.physical_receipt_move")}</p>
              {detail.value?.summary.id === row.id && (
                <div aria-label={t("media.physical_receipt_details")} style={{ maxHeight: "360px", overflowY: "auto" }}>
                  {detail.value.entries.map(entry => (
                    <div key={entry.kind + ":" + entry.path} style={{ padding: "7px 0", borderTop: "1px solid var(--ol-border)" }}>
                      <UiTag size="small" type={entry.status === "verified" ? "success" : entry.status === "uncertain" ? "warning" : "info"}>{status(entry.status)}</UiTag>
                      <p class="ol-mono" style={{ overflowWrap: "anywhere" }}>{entry.path}{entry.destination && <> → {entry.destination}</>}</p>
                      <p class="ol-field-help">{entry.kind === "file" ? humanSize(entry.size) : t("media.physical_receipt_directory")}</p>
                    </div>
                  ))}
                </div>
              )}
            </div>
          ))}
          {next.value != null && <UiButton size="small" loading={busy.value} onClick={() => void load(next.value!)}>{t("media.physical_receipt_more")}</UiButton>}
        </>}
      </section>
    )
  },
})

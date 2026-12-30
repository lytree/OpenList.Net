import { defineComponent, type PropType } from "vue"
import {
  UiButton, UiDialog, UiDialogBackdrop, UiDialogBody, UiDialogFooter,
  UiDialogHeader, UiDialogPopup, UiDialogPortal, UiDialogTitle,
} from "~/ui"
import type { PhysicalCleanupPreview } from "~/api/media/cleanup"
import { t } from "~/i18n"
import { humanSize } from "~/utils/format"

export default defineComponent({
  name: "PhysicalCleanupPreviewDialog",
  props: {
    preview: { type: Object as PropType<PhysicalCleanupPreview | null>, default: null },
    busy: { type: Boolean, default: false },
    onConfirm: { type: Function as PropType<() => void>, default: undefined },
    onCancel: { type: Function as PropType<() => void>, default: undefined },
  },
  setup(props) {
    return () => {
      const p = props.preview
      return (
        <UiDialog open={Boolean(p)} onOpenChange={(open: boolean) => { if (!open && !props.busy) props.onCancel?.() }}>
          <UiDialogPortal>
            <UiDialogBackdrop/>
            <UiDialogPopup style={{ "--ui-dialog-width": "620px" }}>
              <UiDialogHeader><UiDialogTitle>{t("media.physical_review_title")}</UiDialogTitle></UiDialogHeader>
              <UiDialogBody>
                {p && <div class="ol-dialog-stack ol-physical-review">
                  <p role="alert" class="ol-dialog-hint">{t(p.permanent ? "media.physical_review_permanent" : "media.physical_review_move")}</p>
                  <code class="ol-mono" style={{ overflowWrap: "anywhere" }}>{p.path}</code>
                  <strong>{t("media.physical_review_summary", { count: p.files.length, size: humanSize(p.totalBytes) })}</strong>
                  <div style={{ maxHeight: "45vh", overflowY: "auto", overflowWrap: "anywhere", display: "grid", gap: "8px" }}>
                    {p.files.map(f => <div key={f.path} class="ol-organize-preview-row">
                      <code class="ol-mono">{f.path}</code>
                      <span>{humanSize(f.size)}</span>
                      {f.destination && <code class="ol-mono">{f.destination}</code>}
                    </div>)}
                    {p.removesEmptyDirectories && p.directories.map(d => <div key={d}>
                      <code class="ol-mono">{d}</code> <span>{t("media.physical_review_empty_directory")}</span>
                    </div>)}
                  </div>
                  {p.directories.length > 0 && !p.removesEmptyDirectories &&
                    <p class="ol-field-help">{t("media.physical_review_keep_directories")}</p>}
                  <p class="ol-field-help">{t("media.physical_review_expiry")}</p>
                </div>}
              </UiDialogBody>
              <UiDialogFooter>
                <UiButton disabled={props.busy} onClick={() => props.onCancel?.()}>{t("media.cleanup.op_cancel")}</UiButton>
                <UiButton type="danger" loading={props.busy} disabled={!p} onClick={() => props.onConfirm?.()}>
                  {t(p?.permanent ? "media.physical_review_confirm_permanent" : "media.cleanup.op_apply")}
                </UiButton>
              </UiDialogFooter>
            </UiDialogPopup>
          </UiDialogPortal>
        </UiDialog>
      )
    }
  },
})

import { defineComponent, type PropType } from "vue"
import { UiButton, UiDialog, UiDialogBackdrop, UiDialogBody, UiDialogClose, UiDialogFooter,
  UiDialogHeader, UiDialogPopup, UiDialogPortal, UiDialogTitle, UiTag } from "~/ui"
import { t } from "~/i18n"
import type { MediaAssociationLink as Link } from "~/api/media/association"
import { associationAction, associationKey, type AssociationMode } from "./mediaAssociationChoices"

const tr = (key: string, params?: Record<string, string | number>) => t("fileAssociations." + key, params)
export default defineComponent({
  name: "FileAssociationPicker",
  props: {
    links: { type: Array as PropType<Link[]>, required: true },
    mode: { type: String as PropType<AssociationMode>, required: true },
    canDisplay: { type: Boolean, default: false },
  },
  emits: { close: () => true, choose: (_link: Link) => true },
  setup(props, { emit }) {
    return () => <UiDialog open={true} onOpenChange={(open: boolean) => { if (!open) emit("close") }}>
      <UiDialogPortal><UiDialogBackdrop />
        <UiDialogPopup style={{ "--ui-dialog-width": "540px" }} data-testid="file-association-picker">
          <UiDialogHeader><UiDialogTitle>{tr(props.mode === "display" ? "choose_display" : "choose_work")}</UiDialogTitle></UiDialogHeader>
          <UiDialogBody><p class="ol-field-help">{tr("hint")}</p>
            <div style={{ display: "grid", gap: "var(--ol-space-2)" }}>
              {props.links.map(link => {
                const action = associationAction(link, props.mode, props.canDisplay)
                return <div key={associationKey(link)} style={{ display: "flex", justifyContent: "space-between",
                  alignItems: "center", gap: "var(--ol-space-3)", borderBottom: "1px solid var(--ui-border)", padding: "var(--ol-space-3) 0" }}>
                  <div style={{ minWidth: 0, overflowWrap: "anywhere" }}>
                    <strong>{link.title}</strong>
                    <div class="ol-field-help">{tr("library", { id: link.libraryId })} · {tr("work", { id: link.itemId })}</div>
                    <UiTag size="small" type={link.hidden || link.missing ? "warning" : "info"}>{link.hidden ? tr("hidden") : t("ops.displayed")}</UiTag>
                    {link.missing && <UiTag size="small" type="warning">{t("media.missing_file")}</UiTag>}
                  </div>
                  <UiButton size="small" disabled={!action} onClick={() => { if (action) emit("choose", link) }}>
                    {action === "open" ? tr("open_work") : t(link.hidden ? "ops.restore_display" : "ops.hide_display")}
                  </UiButton>
                </div>
              })}
            </div>
          </UiDialogBody>
          <UiDialogFooter><UiDialogClose asChild><UiButton>{t("global.cancel")}</UiButton></UiDialogClose></UiDialogFooter>
        </UiDialogPopup>
      </UiDialogPortal>
    </UiDialog>
  },
})
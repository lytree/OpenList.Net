import { defineComponent, type PropType } from "vue"
import { t } from "~/i18n"
import {
  UiButton,
  UiDialog,
  UiDialogBackdrop,
  UiDialogBody,
  UiDialogFooter,
  UiDialogHeader,
  UiDialogPopup,
  UiDialogPortal,
  UiDialogTitle,
} from "~/ui"
import type { MediaOperation } from "~/api/media"
import { humanSize } from "~/utils/format"

/**
 * 整理预览确认框：展示「源路径 → 目标路径」和任务类型，确认后才真正移动文件。
 *
 * 重命名与回收站恢复都先调用 `/libraries/{id}/organize/preview` 生成预览任务，
 * 再由这里让用户确认/取消；取消会调用 `cancel` 收掉预览记录，不留悬挂任务。
 */
export default defineComponent({
  name: "OrganizePreviewDialog",
  props: {
    open: { type: Boolean, default: false },
    operation: { type: Object as PropType<MediaOperation | null>, default: null },
    busy: { type: Boolean, default: false },
    onConfirm: { type: Function as PropType<() => void>, default: undefined },
    onCancel: { type: Function as PropType<() => void>, default: undefined },
  },
  setup(props) {
    return () => {
      const op = props.operation
      return (
        <UiDialog
          open={props.open}
          onOpenChange={(open: boolean) => {
            if (!open) props.onCancel?.()
          }}
        >
          <UiDialogPortal>
            <UiDialogBackdrop />
            <UiDialogPopup style={{ "--ui-dialog-width": "520px" }}>
              <UiDialogHeader>
                <UiDialogTitle>{t("media.organize_preview")}</UiDialogTitle>
              </UiDialogHeader>
              <UiDialogBody>
                <div class="ol-dialog-stack">
                  <div class="ol-dialog-hint">{t("media.organize_preview_hint")}</div>
                  {op && (
                    <div class="ol-organize-preview">
                      <div class="ol-organize-preview-row">
                        <span>{t("media.cleanup.col_operation")}</span>
                        <strong>{op.kind}</strong>
                      </div>
                      <div class="ol-organize-preview-row">
                        <span>{t("media.organize_preview_source")}</span>
                        <code class="ol-mono">{op.source || "—"}</code>
                      </div>
                      <div class="ol-organize-preview-row">
                        <span>{t("media.organize_preview_target")}</span>
                        <code class="ol-mono">{op.target || "—"}</code>
                      </div>
                      <div class="ol-organize-preview-row">
                        <span>{t("media.organize_preview_size")}</span>
                        <span>{humanSize(op.size)}</span>
                      </div>
                    </div>
                  )}
                </div>
              </UiDialogBody>
              <UiDialogFooter>
                <UiButton disabled={props.busy} onClick={() => props.onCancel?.()}>
                  {t("media.cleanup.op_cancel")}
                </UiButton>
                <UiButton type="primary" loading={props.busy} onClick={() => props.onConfirm?.()}>
                  {t("media.cleanup.op_apply")}
                </UiButton>
              </UiDialogFooter>
            </UiDialogPopup>
          </UiDialogPortal>
        </UiDialog>
      )
    }
  },
})

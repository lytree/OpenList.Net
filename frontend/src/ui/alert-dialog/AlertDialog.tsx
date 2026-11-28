import { defineComponent, h } from "vue"
import type { PropType } from "vue"
import { UiDialog } from "../dialog/Dialog"

/**
 * AlertDialog —— base-ui 的 AlertDialog：Dialog 的「确认」语义变体。
 *
 * 与 Dialog 的区别只有三条，全部来自无障碍规范（不是审美选择）：
 *   1. `role="alertdialog"` —— 读屏会把它当打断式通知，先念完标题与描述再念按钮；
 *   2. 点遮罩**不关闭** —— 危险操作不该被一次误触「取消」；
 *   3. 通常没有右上角的 X（`UiAlertDialogPopup.closable=false`）。
 *
 * 结构件直接复用 Dialog 的，不再复制一遍样式与焦点逻辑：
 *
 *   <UiAlertDialog v-model:open={open}>
 *     <UiAlertDialogPortal>
 *       <UiAlertDialogBackdrop />
 *       <UiAlertDialogPopup closable={false}>
 *         <UiAlertDialogHeader>
 *           <UiAlertDialogTitle>删除 3 项？</UiAlertDialogTitle>
 *           <UiAlertDialogDescription>删除后不可恢复。</UiAlertDialogDescription>
 *         </UiAlertDialogHeader>
 *         <UiAlertDialogFooter>…</UiAlertDialogFooter>
 *       </UiAlertDialogPopup>
 *     </UiAlertDialogPortal>
 *   </UiAlertDialog>
 *
 * 绝大多数字符串式确认用不着拼这么多 —— 直接调 `confirm()` / `prompt()` 即可。
 */

export const UiAlertDialog = defineComponent({
  name: "UiAlertDialog",
  inheritAttrs: false,
  props: {
    open: { type: Boolean as PropType<boolean | undefined>, default: undefined },
    defaultOpen: { type: Boolean, default: false },
    /** Esc 视为「取消」是常规做法（Element Plus 的 MessageBox 同行为）。 */
    closeOnEscape: { type: Boolean, default: true },
    modal: { type: Boolean, default: true },
  },
  emits: ["update:open", "openChange"],
  setup(props, { slots, emit }) {
    return () =>
      h(
        UiDialog,
        {
          open: props.open,
          defaultOpen: props.defaultOpen,
          role: "alertdialog",
          dismissible: false,
          closeOnEscape: props.closeOnEscape,
          modal: props.modal,
          "onUpdate:open": (value: boolean) => emit("update:open", value),
          onOpenChange: (value: boolean) => emit("openChange", value),
        },
        slots,
      )
  },
})

export {
  UiDialogPortal as UiAlertDialogPortal,
  UiDialogBackdrop as UiAlertDialogBackdrop,
  UiDialogPopup as UiAlertDialogPopup,
  UiDialogHeader as UiAlertDialogHeader,
  UiDialogTitle as UiAlertDialogTitle,
  UiDialogDescription as UiAlertDialogDescription,
  UiDialogBody as UiAlertDialogBody,
  UiDialogFooter as UiAlertDialogFooter,
  UiDialogClose as UiAlertDialogClose,
} from "../dialog/Dialog"

export default UiAlertDialog

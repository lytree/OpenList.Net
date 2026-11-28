import { defineComponent, h } from "vue"
import type { PropType } from "vue"
import { cn } from "../lib/cn"
import { extractStyle, splitClass } from "../lib/attrs"
import { Primitive } from "../lib/primitive"
import type { PrimitiveAs } from "../lib/primitive"
import "./form.scss"

/**
 * Form / FormField —— 接替 `ElForm` + `ElFormItem` 的两个零件。
 *
 * 为什么不是「一个带 rules 的 Form」：这个项目里 **没有任何校验规则** ——
 * 8 个文件、30 个 ElFormItem 全部只用 `label` 与 `required`，提交前用普通
 * `if (!x) { toast.warning(...) }` 手写判断。所以 EP 那套 `rules` / `validate()`
 * 在这套界面里从未被用到，照搬反而会拖进一整个异步校验引擎。
 *
 * 因此这里只做两件事：
 *
 *   UiForm       布局容器：`labelWidth` + `labelPosition`，用 CSS 变量传给子项；
 *   UiFormField  一行字段：标签（含必填星号）+ 控件 + 说明/错误文案。
 *
 * 与 EP 的差异只在「结构更直白」：EP 是 flex + 内联 width，这里是 grid 两列，
 * 所以 `labelWidth` 一处设定，多行字段天然对齐，不需要每个 item 再传一次。
 *
 * 迁移对照：
 *
 *   <ElForm labelWidth="160px">
 *     <ElFormItem label="名称" required>…</ElFormItem>
 *   </ElForm>
 *
 *   <UiForm labelWidth="160px">
 *     <UiFormField label="名称" required>…</UiFormField>
 *   </UiForm>
 *
 * `required` 只画红点星号、不拦截提交 —— 与 EP 同语义（EP 也只有接了 rules 才拦截）。
 * 真要拦，就在提交函数里判断后把 `error` 传给对应字段，错误文案会渲染在控件下方。
 */

export type FormLabelPosition = "left" | "right" | "top"
export type FormAsterisk = "left" | "right"

function toCssLength(value: string | number | undefined, fallback: string): string {
  if (value === undefined || value === "") return fallback
  return typeof value === "number" ? `${value}px` : value
}

export const UiForm = defineComponent({
  name: "UiForm",
  inheritAttrs: false,
  props: {
    /** 标签列宽；`labelPosition="top"` 时忽略。 */
    labelWidth: { type: [String, Number] as PropType<string | number>, default: "160px" },
    /** 与 EP 同名同义：默认右对齐，`top` 是标签在上。 */
    labelPosition: { type: String as PropType<FormLabelPosition>, default: "right" },
    /** 字段之间的垂直间距。 */
    gap: { type: [String, Number] as PropType<string | number>, default: 18 },
    as: { type: [String, Object, Function] as PropType<PrimitiveAs>, default: "div" },
    asChild: { type: Boolean, default: false },
  },
  setup(props, { attrs, slots }) {
    return () => {
      const [attrsClass, rest] = splitClass(attrs)
      const attrsStyle = extractStyle(rest)

      return h(
        Primitive,
        {
          as: props.as,
          asChild: props.asChild,
          ...rest,
          class: cn("ui-form", `ui-form--${props.labelPosition}`, attrsClass),
          style: [
            {
              "--ui-form-label-width": toCssLength(props.labelWidth, "160px"),
              "--ui-form-gap": toCssLength(props.gap, "18px"),
            },
            attrsStyle,
          ],
          "data-slot": "form",
        },
        // 传 slots 而不是 children 数组：数组会被 Vue 当成「非函数 slot」并告警
        { default: () => slots.default?.() },
      )
    }
  },
})

export const UiFormField = defineComponent({
  name: "UiFormField",
  inheritAttrs: false,
  props: {
    label: { type: String, default: undefined },
    /** 必填：只画星号，不做校验（见文件头）。 */
    required: { type: Boolean, default: false },
    /** 星号在标签前还是后；EP 默认在前。 */
    asterisk: { type: String as PropType<FormAsterisk>, default: "left" },
    /** 关联控件的 id（读屏点标签能聚焦到控件）。 */
    for: { type: String, default: undefined },
    /** 控件下方的灰色说明。 */
    description: { type: String, default: undefined },
    /** 控件下方的红色错误文案；给了就是错误态。 */
    error: { type: String, default: undefined },
    as: { type: [String, Object, Function] as PropType<PrimitiveAs>, default: "div" },
    asChild: { type: Boolean, default: false },
  },
  setup(props, { attrs, slots }) {
    return () => {
      const [attrsClass, rest] = splitClass(attrs)
      const hasLabel = Boolean(props.label) || Boolean(slots.label)

      const labelNode = hasLabel
        ? h(
            "label",
            {
              class: "ui-form-field__label",
              for: props.for,
              "data-required": props.required ? "true" : undefined,
              "data-asterisk": props.asterisk,
            },
            slots.label ? slots.label() : props.label,
          )
        : null

      const messages = [
        props.description
          ? h("p", { class: "ui-form-field__description", "data-slot": "form-description" }, props.description)
          : null,
        props.error
          ? h(
              "p",
              { class: "ui-form-field__error", role: "alert", "data-slot": "form-error" },
              props.error,
            )
          : null,
      ]

      return h(
        Primitive,
        {
          as: props.as,
          asChild: props.asChild,
          ...rest,
          class: cn("ui-form-field", !hasLabel && "ui-form-field--labelless", attrsClass),
          "data-slot": "form-field",
          "data-invalid": props.error ? "true" : undefined,
          "data-required": props.required ? "true" : undefined,
        },
        {
          default: () => [
            labelNode,
            h(
              "div",
              { class: "ui-form-field__control", "data-slot": "form-control" },
              [slots.default?.(), ...messages],
            ),
          ],
        },
      )
    }
  },
})

import { computed, defineComponent, h } from "vue"
import type { PropType } from "vue"
import { cn } from "../lib/cn"
import { splitClass } from "../lib/attrs"
import { CheckIcon, MinusIcon } from "../lib/icons"
import "./checkbox.scss"

/**
 * Checkbox —— base-ui 的 Checkbox 形态 + shadcn/ui 的视觉。
 *
 * 与 Element Plus 的差异只在「根元素是什么」：
 *   EP 是 `<label><input type="checkbox">…</label>`，自研是
 *   `<button role="checkbox" aria-checked>` —— 因为我们要自己画那个方框
 *   （1px 描边、主色实心、勾/横两套图标），而原生 input 在不同浏览器下
 *   没法可靠地改外观（`appearance: none` 之后仍要自己补焦点、禁用、对齐）。
 *   button 天生可聚焦、空格/回车即点击、`disabled` 自动屏蔽交互。
 *
 * 用法与 EP 一致，因此替换只是换 import：
 *
 *   <UiCheckbox modelValue={checked} onChange={(v) => (checked = Boolean(v))}>
 *     覆盖同名文件
 *   </UiCheckbox>
 *   <UiCheckbox modelValue={checked} indeterminate />   // 表头全选
 *
 * 状态机：`unchecked → checked → unchecked`，`indeterminate` 是独立展示态
 * （点一下按「全选」处理，与 EP、原生 checkbox 的行为一致）。
 */

export type CheckboxSize = "sm" | "md"
/** Element Plus 的尺寸写法。 */
export type LegacyCheckboxSize = "small" | "default" | "large"

export function resolveCheckboxSize(size: CheckboxSize | LegacyCheckboxSize | undefined): CheckboxSize {
  switch (size) {
    case "small":
    case "sm":
      return "sm"
    case "default":
    case "md":
    case "large":
      return "md"
    default:
      return "sm"
  }
}

export const UiCheckbox = defineComponent({
  name: "UiCheckbox",
  inheritAttrs: false,
  props: {
    /** 布尔值；也接受 EP 常见的 0/1、空串（按真值判定）。 */
    modelValue: { type: [Boolean, Number, String] as PropType<boolean | number | string | null>, default: false },
    /** 复选框右侧文案；也可以直接用默认插槽（两者等价）。 */
    label: { type: String, default: undefined },
    /** 半选：只影响展示，读屏播报为 mixed。 */
    indeterminate: { type: Boolean, default: false },
    disabled: { type: Boolean, default: false },
    size: { type: String as PropType<CheckboxSize | LegacyCheckboxSize>, default: undefined },
  },
  emits: ["update:modelValue", "change"],
  setup(props, { attrs, slots, emit }) {
    const checked = computed(() => Boolean(props.modelValue))
    const state = computed(() => (props.indeterminate ? "indeterminate" : checked.value ? "checked" : "unchecked"))

    function toggle() {
      if (props.disabled) return
      const next = !checked.value
      emit("update:modelValue", next)
      // EP 的 change 抛的就是「新值」，这里保持同一口径，onChange 的调用点不用改。
      emit("change", next)
    }

    return () => {
      const [attrsClass, rest] = splitClass(attrs)
      const label = slots.default ? slots.default() : props.label ? [props.label] : null

      return h(
        "button",
        {
          ...rest,
          type: "button",
          role: "checkbox",
          "aria-checked": state.value === "indeterminate" ? "mixed" : checked.value ? "true" : "false",
          class: cn("ui-checkbox", `ui-checkbox--${resolveCheckboxSize(props.size)}`, attrsClass),
          "data-slot": "checkbox",
          "data-state": state.value,
          "data-disabled": props.disabled ? "true" : undefined,
          disabled: props.disabled,
          onClick: toggle,
        },
        [
          h("span", { class: "ui-checkbox__indicator", "aria-hidden": "true" }, [
            state.value === "indeterminate"
              ? h(MinusIcon)
              : checked.value
                ? h(CheckIcon)
                : null,
          ]),
          label ? h("span", { class: "ui-checkbox__label" }, label) : null,
        ],
      )
    }
  },
})

export default UiCheckbox

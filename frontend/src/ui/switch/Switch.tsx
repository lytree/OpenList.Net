import { computed, defineComponent, h } from "vue"
import type { PropType } from "vue"
import { cn } from "../lib/cn"
import { splitClass } from "../lib/attrs"
import "./switch.scss"

/**
 * Switch —— base-ui 的 Switch 形态 + shadcn/ui 的视觉。
 *
 * 根元素是 `button[role="switch"]`，滑块是它内部的一个 span。不用原生
 * `input[type=checkbox]` 翻样子的老套路：那是「语义是 checkbox、看起来是
 * switch」的妥协品，读屏会念「复选框」；role="switch" 才是它本来的名字，
 * 而且 button 天生可聚焦、空格即切换、`disabled` 自动屏蔽交互。
 *
 * 滑块位移靠 `data-state`（checked/unchecked）驱动 transform 过渡 ——
 * 状态是事实，位置是表现，两者不写死在一起。
 *
 * 用法与 EP 的 ElSwitch 一致，替换只是换 import：
 *
 *   <UiSwitch modelValue={on} onUpdate:modelValue={(v) => (on = Boolean(v))} />
 *   <UiSwitch modelValue={on} size="sm">随流量自动删源文件</UiSwitch>
 *
 * EP 的 `active-text` / `inactive-text` 没有照搬：项目里 24 处 ElSwitch
 * 全部把文案放在外面的 FormItem 标签上，没人用过这两个 prop。
 */

export type SwitchSize = "sm" | "md"
/** Element Plus 的尺寸写法。 */
export type LegacySwitchSize = "small" | "default" | "large"

export function resolveSwitchSize(size: SwitchSize | LegacySwitchSize | undefined): SwitchSize {
  switch (size) {
    case "small":
    case "sm":
      return "sm"
    case "default":
    case "md":
    case "large":
      return "md"
    default:
      return "md"
  }
}

export const UiSwitch = defineComponent({
  name: "UiSwitch",
  inheritAttrs: false,
  props: {
    /** 布尔值；也接受 EP 常见的 0/1、空串（按真值判定）。 */
    modelValue: { type: [Boolean, Number, String] as PropType<boolean | number | string | null>, default: false },
    disabled: { type: Boolean, default: false },
    /** 开关右侧文案；也可以直接用默认插槽（两者等价）。 */
    label: { type: String, default: undefined },
    size: { type: String as PropType<SwitchSize | LegacySwitchSize>, default: undefined },
  },
  emits: ["update:modelValue", "change"],
  setup(props, { attrs, slots, emit }) {
    const checked = computed(() => Boolean(props.modelValue))

    function toggle() {
      if (props.disabled) return
      const next = !checked.value
      emit("update:modelValue", next)
      // EP 的 change 抛的就是「新值」，保持同一口径。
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
          role: "switch",
          "aria-checked": checked.value ? "true" : "false",
          class: cn("ui-switch", `ui-switch--${resolveSwitchSize(props.size)}`, attrsClass),
          "data-slot": "switch",
          "data-state": checked.value ? "checked" : "unchecked",
          "data-disabled": props.disabled ? "true" : undefined,
          disabled: props.disabled,
          onClick: toggle,
        },
        [
          h("span", { class: "ui-switch__track", "aria-hidden": "true" }, [
            h("span", { class: "ui-switch__thumb" }),
          ]),
          label ? h("span", { class: "ui-switch__label" }, label) : null,
        ],
      )
    }
  },
})

export default UiSwitch

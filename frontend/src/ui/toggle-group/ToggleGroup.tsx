import { computed, defineComponent, h, inject, provide, ref } from "vue"
import type { InjectionKey, PropType, Ref } from "vue"
import { cn } from "../lib/cn"
import { splitClass } from "../lib/attrs"
import "./toggle-group.scss"

/**
 * ToggleGroup —— base-ui 的 ToggleGroup（单选/多选两种模式）+ shadcn 的分段控件视觉。
 *
 * 用它替换「一排 ElButton 拼出来的视图切换」：
 *
 *   <UiToggleGroup v-model={mode.value} size="sm">
 *     <UiToggleGroupItem value="list">列表</UiToggleGroupItem>
 *     <UiToggleGroupItem value="grid">网格</UiToggleGroupItem>
 *   </UiToggleGroup>
 *
 * 为什么不是一堆按钮 + `type="primary"` 判断：那样每个按钮都要自己算「我是不是
 * 当前项」，键盘还得逐个 Tab 过去。分组之后：
 *   · 语义是 radiogroup/radio（单选）或 group/checkbox（多选），读屏能播报；
 *   · 整组只占一个 Tab 停点，←/→ 在项之间移动并即时切换（原生 radio 的肌肉记忆）；
 *   · 视觉上首尾只圆外侧角、中间共享边线，天然是「一段」而不是「一堆」。
 */

export type ToggleGroupType = "single" | "multiple"
export type ToggleGroupVariant = "default" | "outline"
export type ToggleGroupSize = "sm" | "md"

interface ToggleGroupContext {
  type: Ref<ToggleGroupType>
  isOn: (value: string) => boolean
  toggle: (value: string) => void
  disabled: Ref<boolean>
}

const GROUP_KEY: InjectionKey<ToggleGroupContext> = Symbol("UiToggleGroup")

function toArray(value: unknown): string[] {
  if (Array.isArray(value)) return value.map(String)
  if (value === null || value === undefined || value === "") return []
  return [String(value)]
}

export const UiToggleGroup = defineComponent({
  name: "UiToggleGroup",
  inheritAttrs: false,
  props: {
    /** 单选传字符串，多选传数组。 */
    modelValue: { type: [String, Number, Array] as PropType<string | number | string[] | null>, default: undefined },
    type: { type: String as PropType<ToggleGroupType>, default: "single" },
    variant: { type: String as PropType<ToggleGroupVariant>, default: "default" },
    size: { type: String as PropType<ToggleGroupSize>, default: "sm" },
    disabled: { type: Boolean, default: false },
    /** 无障碍名称：分组必须有名字，否则读屏只会念「组」。 */
    label: { type: String, default: undefined },
  },
  emits: ["update:modelValue", "change"],
  setup(props, { attrs, slots, emit }) {
    const group = ref<HTMLElement | null>(null)
    const selected = computed(() => toArray(props.modelValue))

    function isOn(value: string) {
      return selected.value.includes(value)
    }

    function toggle(value: string) {
      if (props.disabled) return

      if (props.type === "multiple") {
        const next = isOn(value) ? selected.value.filter((item) => item !== value) : [...selected.value, value]
        emit("update:modelValue", next)
        emit("change", next)
        return
      }

      // 单选不提供「取消选中」：这是分段控件，不是开关 ——
      // 点当前项应该什么都不发生，而不是让视图进入「没选」的非法状态。
      if (isOn(value)) return
      emit("update:modelValue", value)
      emit("change", value)
    }

    provide(GROUP_KEY, { type: computed(() => props.type), isOn, toggle, disabled: computed(() => props.disabled) })

    function items(): HTMLElement[] {
      return Array.from(group.value?.querySelectorAll<HTMLElement>('[data-slot="toggle-group-item"]') ?? []).filter(
        (el) => el.getAttribute("data-disabled") !== "true",
      )
    }

    function onKeydown(event: KeyboardEvent) {
      const list = items()
      if (list.length === 0) return
      const index = list.indexOf(document.activeElement as HTMLElement)

      let next = -1
      if (event.key === "ArrowRight" || event.key === "ArrowDown") next = index < 0 ? 0 : (index + 1) % list.length
      else if (event.key === "ArrowLeft" || event.key === "ArrowUp") next = index < 0 ? list.length - 1 : (index - 1 + list.length) % list.length
      else if (event.key === "Home") next = 0
      else if (event.key === "End") next = list.length - 1
      if (next < 0) return

      event.preventDefault()
      const el = list[next]
      el.focus()
      // 单选组跟随焦点即选中（WAI-ARIA radio group 的标准行为）
      if (props.type === "single") el.click()
    }

    return () => {
      const [attrsClass, rest] = splitClass(attrs)
      return h(
        "div",
        {
          ...rest,
          ref: group,
          role: props.type === "single" ? "radiogroup" : "group",
          "aria-label": props.label,
          class: cn(
            "ui-toggle-group",
            `ui-toggle-group--${props.variant}`,
            `ui-toggle-group--${props.size}`,
            attrsClass,
          ),
          "data-slot": "toggle-group",
          "data-type": props.type,
          "data-disabled": props.disabled ? "true" : undefined,
          onKeydown,
        },
        slots.default?.(),
      )
    }
  },
})

export const UiToggleGroupItem = defineComponent({
  name: "UiToggleGroupItem",
  inheritAttrs: false,
  props: {
    value: { type: String, required: true },
    disabled: { type: Boolean, default: false },
  },
  setup(props, { attrs, slots }) {
    const group = inject(GROUP_KEY, null)

    return () => {
      const [attrsClass, rest] = splitClass(attrs)
      const on = group?.isOn(props.value) ?? false
      const ariaType = group?.type.value === "multiple" ? "checkbox" : "radio"
      // 单选组的 roving tabindex：整组只有一个 Tab 停点，其余项靠方向键进入
      const tabbable = group?.type.value === "single" ? (on ? 0 : -1) : 0

      return h(
        "button",
        {
          ...rest,
          type: "button",
          role: ariaType,
          "aria-checked": on ? "true" : "false",
          tabindex: tabbable,
          class: cn("ui-toggle-group__item", on && "is-on", attrsClass),
          "data-slot": "toggle-group-item",
          "data-state": on ? "on" : "off",
          "data-disabled": props.disabled ? "true" : undefined,
          disabled: props.disabled,
          onClick: () => group?.toggle(props.value),
        },
        slots.default?.(),
      )
    }
  },
})

export default UiToggleGroup

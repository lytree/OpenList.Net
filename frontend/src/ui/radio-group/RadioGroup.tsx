import { computed, defineComponent, h, inject, onBeforeUnmount, onMounted, provide, ref, shallowRef } from "vue"
import type { InjectionKey, PropType, Ref } from "vue"
import { cn } from "../lib/cn"
import { splitClass } from "../lib/attrs"
import "./radio-group.scss"

/**
 * RadioGroup —— base-ui 的 `RadioGroup.Root` / `RadioGroup.Item` 形态 + shadcn/ui 的视觉。
 *
 * 为什么不用原生 `<input type="radio">`：
 *   原生的「同名单选」由浏览器按 `name` 分组，而我们有几处对话框是**动态重建**
 *   一组选项的（批量重命名切模式就换一套），维护 name 唯一性反而更容易出错；
 *   另外圆点要靠 `appearance: none` 自己画，与 Checkbox 是同一个理由。
 *
 * 键盘行为按 WAI-ARIA 的 radiogroup 规范实现，所以它是一组**罗盘式**控件，
 * 而不是一堆彼此独立的按钮：
 *   · 整组只占一个 Tab 位（选中项 `tabindex=0`，其余 -1）；一项都没选中时第一项接焦；
 *   · ←/↑ 上一个、→/↓ 下一个，Home/End 跳首尾，**移动即选中**；
 *   · 禁用的项被跳过（停在不能选的位置等于死路），但 Tab 进组时焦点仍能落到它上。
 *
 *   <UiRadioGroup v-model={mode}>
 *     <UiRadioGroupItem value="regex">正则替换</UiRadioGroupItem>
 *     <UiRadioGroupItem value="sequence">序号命名</UiRadioGroupItem>
 *   </UiRadioGroup>
 */

export type RadioGroupOrientation = "horizontal" | "vertical"
export type RadioGroupSize = "sm" | "md" | "lg"
/** Element Plus 的尺寸写法。 */
export type LegacyRadioSize = "small" | "default" | "large"

interface RadioItem {
  el: HTMLButtonElement | null
  value: string | number | boolean
  /** 用取值器而不是快照：禁用状态可能在挂载后才变（父级 disabled 联动）。 */
  readonly disabled: boolean
}

interface RadioGroupContext {
  value: Ref<string | number | boolean | undefined>
  select: (value: string | number | boolean) => void
  root: Ref<HTMLElement | null>
  /** 组内已挂载的选项，罗盘键按这里的顺序（= DOM 顺序）走。 */
  items: Ref<RadioItem[]>
  disabled: Ref<boolean>
  name: string | undefined
}

const RADIO_GROUP: InjectionKey<RadioGroupContext> = Symbol("ui-radio-group")

/** 尺寸归一：EP 的 small/default/large ↔ 自研的 sm/md/lg。 */
export function resolveRadioSize(size: RadioGroupSize | LegacyRadioSize | undefined): RadioGroupSize {
  switch (size) {
    case "small":
      return "sm"
    case "large":
      return "lg"
    case "default":
      return "md"
    case "sm":
    case "md":
    case "lg":
      return size
    default:
      return "md"
  }
}

/** 可参与罗盘键的项：没被禁用（元素本身要到聚焦时才用得上，不参与筛选）。 */
function operable(items: RadioItem[]): RadioItem[] {
  return items.filter((item) => !item.disabled)
}

export const UiRadioGroup = defineComponent({
  name: "UiRadioGroup",
  inheritAttrs: false,
  props: {
    modelValue: {
      type: [String, Number, Boolean] as PropType<string | number | boolean | null | undefined>,
      default: undefined,
    },
    /** 原生 name：只用于表单提交与读屏分组，分组本身靠 context。 */
    name: { type: String, default: undefined },
    disabled: { type: Boolean, default: false },
    orientation: { type: String as PropType<RadioGroupOrientation>, default: "horizontal" },
    size: { type: String as PropType<RadioGroupSize | LegacyRadioSize>, default: undefined },
  },
  emits: ["update:modelValue", "change"],
  setup(props, { attrs, slots, emit }) {
    const root = ref<HTMLElement | null>(null)
    // shallowRef 而不是 ref：ref 会把数组元素转成响应式代理，而下面靠
    // `operable(...)[0] === entry` 判断「第一个可用项是不是我」—— 代理和原对象
    // 不相等，判定永远为假（整组 tabindex 会全变 -1）。数组整体替换照样能触发更新。
    const items = shallowRef<RadioItem[]>([])
    const value = computed(() => (props.modelValue === null ? undefined : props.modelValue))
    const disabled = computed(() => props.disabled)

    function select(next: string | number | boolean) {
      if (props.disabled) return
      if (value.value === next) return
      emit("update:modelValue", next)
      // EP 的 radio change 抛新值，这里同口径，onChange 的调用点不用改。
      emit("change", next)
    }

    provide(RADIO_GROUP, { value, select, root, items, disabled, name: props.name })

    return () => {
      const [attrsClass, rest] = splitClass(attrs)
      return h(
        "div",
        {
          ...rest,
          ref: root,
          role: "radiogroup",
          "aria-orientation": props.orientation,
          "aria-disabled": props.disabled ? "true" : undefined,
          class: cn(
            "ui-radio-group",
            `ui-radio-group--${props.orientation}`,
            `ui-radio-group--${resolveRadioSize(props.size)}`,
            attrsClass,
          ),
          "data-slot": "radio-group",
          "data-orientation": props.orientation,
          "data-disabled": props.disabled ? "true" : undefined,
        },
        slots.default?.(),
      )
    }
  },
})

export const UiRadioGroupItem = defineComponent({
  name: "UiRadioGroupItem",
  inheritAttrs: false,
  props: {
    value: { type: [String, Number, Boolean] as PropType<string | number | boolean>, required: true },
    disabled: { type: Boolean, default: false },
    /** 无障碍名；有文案插槽时可以省略。 */
    label: { type: String, default: undefined },
  },
  setup(props, { attrs, slots }) {
    const injected = inject(RADIO_GROUP, null)
    if (!injected) throw new Error("[ui] UiRadioGroupItem 必须放在 UiRadioGroup 内")
    // 重新绑一个非空的 const：narrow 不会带进下面那几个闭包，类型会在回调里退回可空。
    const group: RadioGroupContext = injected

    const el = ref<HTMLButtonElement | null>(null)
    const checked = computed(() => group.value.value === props.value)
    const disabled = computed(() => props.disabled || group.disabled.value)
    /** 同一个对象既当注册表条目又当身份标识，`indexOf` 才能找到「我」。 */
    const entry: RadioItem = {
      el: null,
      value: props.value,
      get disabled() {
        return disabled.value
      },
    }

    onMounted(() => {
      entry.el = el.value
      group.items.value = [...group.items.value, entry]
    })

    onBeforeUnmount(() => {
      group.items.value = group.items.value.filter((item) => item !== entry)
    })

    /**
     * 整组只占一个 Tab 位：选中项接焦；**整组都没选中**时第一个可用项接焦。
     * 「我是不是第一个可用项」这个判断必须加上「组里还没人选」这个前提，
     * 否则选中 b 的同时 a 也会拿到 0，整组就有两个 Tab 位了。
     */
    const tabIndex = computed(() => {
      if (disabled.value) return -1
      if (checked.value) return 0
      const selected = group.items.value.some((item) => item.value === group.value.value)
      if (selected) return -1
      return operable(group.items.value)[0] === entry ? 0 : -1
    })

    function step(from: RadioItem, delta: number | "first" | "last") {
      const list = operable(group.items.value)
      if (list.length === 0) return

      let next: RadioItem | undefined
      if (delta === "first") next = list[0]
      else if (delta === "last") next = list[list.length - 1]
      else {
        // 当前项若已被禁用（不在可用列表里），indexOf 得到 -1，正好从头部继续。
        const index = list.indexOf(from)
        next = list[(index + delta + list.length) % list.length]
      }

      group.select(next.value)
      next.el?.focus()
    }

    function onKeydown(event: KeyboardEvent) {
      if (disabled.value) return

      // 纵横两向都收：横向组里按 ↓ 也是「下一个」，用户不必先确认方向。
      let delta: number | "first" | "last" | null = null
      if (event.key === "ArrowRight" || event.key === "ArrowDown") delta = 1
      else if (event.key === "ArrowLeft" || event.key === "ArrowUp") delta = -1
      else if (event.key === "Home") delta = "first"
      else if (event.key === "End") delta = "last"
      if (delta === null) return

      event.preventDefault()
      step(entry, delta)
    }

    return () => {
      const [attrsClass, rest] = splitClass(attrs)
      const label = slots.default ? slots.default() : props.label ? [props.label] : null

      return h(
        "button",
        {
          ...rest,
          ref: el,
          type: "button",
          role: "radio",
          "aria-checked": checked.value ? "true" : "false",
          name: group.name,
          value: String(props.value),
          tabindex: tabIndex.value,
          disabled: disabled.value,
          class: cn("ui-radio", attrsClass),
          "data-slot": "radio-group-item",
          "data-state": checked.value ? "checked" : "unchecked",
          "data-disabled": disabled.value ? "true" : undefined,
          onClick: () => {
            if (!disabled.value) group.select(props.value)
          },
          onKeydown,
        },
        [
          // 圆点常驻，靠 data-state 换样式：勾选时只是「填色」，不插入新节点 ——
          // 否则每次切换都会重排，整行文字会横跳半像素。
          h("span", { class: "ui-radio__indicator", "aria-hidden": "true" }, [
            h("span", { class: "ui-radio__dot" }),
          ]),
          label ? h("span", { class: "ui-radio__label" }, label) : null,
        ],
      )
    }
  },
})

export default UiRadioGroup

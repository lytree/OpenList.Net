import { computed, defineComponent, h, inject, provide } from "vue"
import type { InjectionKey, PropType, Ref } from "vue"
import { cn } from "../lib/cn"
import { splitClass } from "../lib/attrs"
import { Primitive } from "../lib/primitive"
import type { PrimitiveAs } from "../lib/primitive"
import "./tabs.scss"

/**
 * Tabs —— base-ui 的 `Tabs.Root / List / Tab / Panel` 形态 + shadcn/ui 的视觉。
 *
 * 只保留这个项目真正用到的能力：受控单选、横向标签栏、按值显示的面板。
 * 没有动画指示条（标签栏本来就要能横向滚动，指示条一滚就错位），
 * 选中态靠 `data-state="active"` 的底色与文字色表达。
 *
 *   <UiTabs modelValue={active} onUpdate:modelValue={(v) => (active = String(v))}>
 *     <UiTabsList>
 *       <UiTabsTrigger value="general">常规</UiTabsTrigger>
 *       <UiTabsTrigger value="network">网络</UiTabsTrigger>
 *     </UiTabsList>
 *     <UiTabsContent value="general">…</UiTabsContent>
 *     <UiTabsContent value="network">…</UiTabsContent>
 *   </UiTabs>
 *
 * 键盘遵循 WAI-ARIA tabs：整条标签栏只占一个 Tab 停点，←/→ 循环切换并即时选中，
 * Home/End 跳首尾。
 */

interface TabsContext {
  value: Ref<string>
  select: (value: string) => void
  disabled: Ref<boolean>
}

const TABS_KEY: InjectionKey<TabsContext> = Symbol("UiTabs")

export const UiTabs = defineComponent({
  name: "UiTabs",
  inheritAttrs: false,
  props: {
    /** 受控值；传数字时回传数字（兼容迁移前以 group 序号为值的写法）。 */
    modelValue: { type: [String, Number] as PropType<string | number | null | undefined>, default: undefined },
    disabled: { type: Boolean, default: false },
    as: { type: [String, Object, Function] as PropType<PrimitiveAs>, default: "div" },
    asChild: { type: Boolean, default: false },
  },
  emits: ["update:modelValue", "change"],
  setup(props, { attrs, slots, emit }) {
    const value = computed(() => (props.modelValue === null || props.modelValue === undefined ? "" : String(props.modelValue)))
    const disabled = computed(() => props.disabled)

    function select(next: string) {
      if (props.disabled || value.value === next) return
      const out = typeof props.modelValue === "number" ? Number(next) : next
      emit("update:modelValue", out)
      emit("change", next)
    }

    provide(TABS_KEY, { value, select, disabled })

    return () => {
      const [attrsClass, rest] = splitClass(attrs)
      return h(
        Primitive,
        {
          as: props.as,
          asChild: props.asChild,
          ...rest,
          class: cn("ui-tabs", attrsClass),
          "data-slot": "tabs",
          "data-disabled": props.disabled ? "true" : undefined,
        },
        { default: () => slots.default?.() },
      )
    }
  },
})

export const UiTabsList = defineComponent({
  name: "UiTabsList",
  inheritAttrs: false,
  setup(_props, { attrs, slots }) {
    const ctx = inject(TABS_KEY, null)

    function triggers(root: HTMLElement | null): HTMLElement[] {
      return Array.from(root?.querySelectorAll<HTMLElement>('[role="tab"]:not([data-disabled="true"])') ?? [])
    }

    function onKeydown(event: KeyboardEvent) {
      const list = triggers(event.currentTarget as HTMLElement)
      if (list.length === 0) return
      const index = list.indexOf(document.activeElement as HTMLElement)

      let next = -1
      if (event.key === "ArrowRight") next = (index + 1) % list.length
      else if (event.key === "ArrowLeft") next = (index - 1 + list.length) % list.length
      else if (event.key === "Home") next = 0
      else if (event.key === "End") next = list.length - 1
      else return

      event.preventDefault()
      const target = list[next]
      target?.focus()
      const value = target?.dataset.value
      if (value !== undefined) ctx?.select(value)
    }

    return () => {
      const [attrsClass, rest] = splitClass(attrs)
      return h(
        "div",
        {
          ...rest,
          role: "tablist",
          class: cn("ui-tabs__list", attrsClass),
          "data-slot": "tabs-list",
          onKeydown,
        },
        slots.default?.(),
      )
    }
  },
})

export const UiTabsTrigger = defineComponent({
  name: "UiTabsTrigger",
  inheritAttrs: false,
  props: {
    value: { type: String, required: true },
    disabled: { type: Boolean, default: false },
  },
  setup(props, { attrs, slots }) {
    const ctx = inject(TABS_KEY, null)

    return () => {
      const [attrsClass, rest] = splitClass(attrs)
      const active = ctx?.value.value === props.value
      const disabled = props.disabled || Boolean(ctx?.disabled.value)

      return h(
        "button",
        {
          ...rest,
          type: "button",
          role: "tab",
          "aria-selected": active ? "true" : "false",
          tabindex: active ? 0 : -1,
          disabled,
          "data-value": props.value,
          class: cn("ui-tabs__trigger", attrsClass),
          "data-slot": "tabs-trigger",
          "data-state": active ? "active" : "inactive",
          "data-disabled": disabled ? "true" : undefined,
          onClick: () => {
            if (!disabled) ctx?.select(props.value)
          },
        },
        slots.default?.(),
      )
    }
  },
})

export const UiTabsContent = defineComponent({
  name: "UiTabsContent",
  inheritAttrs: false,
  props: {
    value: { type: String, required: true },
  },
  setup(props, { attrs, slots }) {
    const ctx = inject(TABS_KEY, null)

    return () => {
      const [attrsClass, rest] = splitClass(attrs)
      const active = ctx?.value.value === props.value

      return h(
        "div",
        {
          ...rest,
          role: "tabpanel",
          hidden: !active,
          class: cn("ui-tabs__content", attrsClass),
          "data-slot": "tabs-content",
          "data-state": active ? "active" : "inactive",
        },
        active ? (slots.default?.() ?? undefined) : undefined,
      )
    }
  },
})

export default UiTabs

import { defineComponent, h, isVNode } from "vue"
import type { PropType, StyleValue, VNode, VNodeChild } from "vue"
import { cn } from "../lib/cn"
import { splitClass } from "../lib/attrs"
import { Primitive } from "../lib/primitive"
import type { PrimitiveAs } from "../lib/primitive"
import "./card.scss"

/**
 * Card —— shadcn 的组合式卡片，同时兼容 Element Plus 的 `<ElCard shadow header>`。
 *
 * 组合式（推荐）：
 *   <UiCard>
 *     <UiCardHeader><UiCardTitle>媒体库</UiCardTitle></UiCardHeader>
 *     <UiCardContent>…</UiCardContent>
 *   </UiCard>
 *
 * 兼容旧写法：
 *   <UiCard shadow="never" header="媒体库">…</UiCard>
 */

export type CardShadow = "always" | "hover" | "never"

const sharedAs = {
  as: { type: [String, Object, Function] as PropType<PrimitiveAs>, default: "div" },
  asChild: { type: Boolean, default: false },
}

/** 把 slot 产出的嵌套数组拍平，便于判断里面有没有组合式子组件。 */
function flattenChildren(nodes: unknown[]): VNode[] {
  const out: VNode[] = []

  for (const node of nodes) {
    if (Array.isArray(node)) {
      out.push(...flattenChildren(node))
    } else if (isVNode(node)) {
      out.push(node)
    }
  }

  return out
}

export const UiCard = defineComponent({
  name: "UiCard",
  inheritAttrs: false,
  props: {
    shadow: { type: String as PropType<CardShadow>, default: "always" },
    /** ElCard 的 header：字符串直接渲染，也可传 VNode。 */
    header: { type: [String, Object, Array, Function] as PropType<VNodeChild>, default: undefined },
    /**
     * 是否把默认插槽包进带内边距的 body：
     *   · 不传（默认）= 自动判断 —— 子节点里出现 UiCardHeader / Content / Footer 等
     *     组合部件时按 shadcn 结构直出，否则按 Element Plus 语义包一层 body；
     *   · true / false = 强制。
     * 之所以要这层，是因为 ElCard 恒定渲染 `.el-card__body`（padding 20px），
     * 大量现有页面依赖这份内边距，不补就会「内容贴边」。
     */
    body: { type: Boolean, default: undefined },
    /** ElCard 的 body-style：直接落到内层 body 上（用于把内边距改成 0 等）。 */
    bodyStyle: { type: [Object, Array, String] as PropType<StyleValue>, default: undefined },
    ...sharedAs,
  },
  setup(props, { attrs, slots }) {
    return () => {
      const [attrsClass, rest] = splitClass(attrs)
      const headerSlot = slots.header?.()

      const headerContent = headerSlot ?? (props.header ? [props.header] : null)
      const children = slots.default?.() ?? []

      // 组合式结构：子节点已经是 CardHeader / CardContent 这类部件，不能再包一层。
      const structured = flattenChildren([children]).some(
        (child) =>
          child.type === UiCardHeader ||
          child.type === UiCardTitle ||
          child.type === UiCardDescription ||
          child.type === UiCardContent ||
          child.type === UiCardFooter,
      )

      const wrap = props.body === undefined ? !structured : props.body

      return h(
        Primitive,
        {
          as: props.as,
          asChild: props.asChild,
          ...rest,
          class: cn(
            "ui-card",
            props.shadow === "hover" && "ui-card--hover",
            props.shadow === "never" && "ui-card--flush",
            attrsClass,
          ),
          "data-slot": "card",
          "data-shadow": props.shadow,
          "data-structure": structured ? "compound" : "flat",
        },
        () => [
          headerContent
            ? h("div", { class: "ui-card__header ui-card__header--bordered", "data-slot": "card-header" }, [
                h("div", { class: "ui-card__header-main" }, headerContent),
              ])
            : null,
          wrap
            ? h("div", { class: "ui-card__body", style: props.bodyStyle, "data-slot": "card-body" }, children)
            : children,
        ],
      )
    }
  },
})

/** 卡片头部：标题 + 描述 + 右侧动作。 */
export const UiCardHeader = defineComponent({
  name: "UiCardHeader",
  inheritAttrs: false,
  props: { ...sharedAs },
  setup(props, { attrs, slots }) {
    return () => {
      const [attrsClass, rest] = splitClass(attrs)
      return h(
        Primitive,
        {
          as: props.as,
          asChild: props.asChild,
          ...rest,
          class: cn("ui-card__header", "ui-card__header--bordered", attrsClass),
          "data-slot": "card-header",
        },
        () => [
          h("div", { class: "ui-card__header-main" }, [slots.default?.()]),
          slots.action ? h("div", { class: "ui-card__action" }, slots.action()) : null,
        ],
      )
    }
  },
})

export const UiCardTitle = defineComponent({
  name: "UiCardTitle",
  inheritAttrs: false,
  props: { ...sharedAs, as: { type: [String, Object, Function] as PropType<PrimitiveAs>, default: "h3" } },
  setup(props, { attrs, slots }) {
    return () => {
      const [attrsClass, rest] = splitClass(attrs)
      return h(
        Primitive,
        {
          as: props.as,
          asChild: props.asChild,
          ...rest,
          class: cn("ui-card__title", attrsClass),
          "data-slot": "card-title",
        },
        slots,
      )
    }
  },
})

export const UiCardDescription = defineComponent({
  name: "UiCardDescription",
  inheritAttrs: false,
  props: { ...sharedAs, as: { type: [String, Object, Function] as PropType<PrimitiveAs>, default: "p" } },
  setup(props, { attrs, slots }) {
    return () => {
      const [attrsClass, rest] = splitClass(attrs)
      return h(
        Primitive,
        {
          as: props.as,
          asChild: props.asChild,
          ...rest,
          class: cn("ui-card__description", attrsClass),
          "data-slot": "card-description",
        },
        slots,
      )
    }
  },
})

export const UiCardContent = defineComponent({
  name: "UiCardContent",
  inheritAttrs: false,
  props: { ...sharedAs },
  setup(props, { attrs, slots }) {
    return () => {
      const [attrsClass, rest] = splitClass(attrs)
      return h(
        Primitive,
        {
          as: props.as,
          asChild: props.asChild,
          ...rest,
          class: cn("ui-card__content", attrsClass),
          "data-slot": "card-content",
        },
        slots,
      )
    }
  },
})

export const UiCardFooter = defineComponent({
  name: "UiCardFooter",
  inheritAttrs: false,
  props: { ...sharedAs },
  setup(props, { attrs, slots }) {
    return () => {
      const [attrsClass, rest] = splitClass(attrs)
      return h(
        Primitive,
        {
          as: props.as,
          asChild: props.asChild,
          ...rest,
          class: cn("ui-card__footer", attrsClass),
          "data-slot": "card-footer",
        },
        slots,
      )
    }
  },
})

export default UiCard

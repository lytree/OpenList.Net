import { Comment, Fragment, Text, cloneVNode, defineComponent, h, isVNode } from "vue"
import type { Component, PropType, VNode } from "vue"

/**
 * 多态根元素（base-ui / radix 的 `asChild` 形式）。
 *
 * 自研组件不把标签写死：默认渲染语义化的默认标签，但允许调用方
 *   · `as="a"` / `as={RouterLink}` —— 换掉根元素的标签或组件；
 *   · `asChild` —— 把属性合并到「唯一子节点」上，由子节点决定结构。
 *
 * 这样 `ui-button` 既能当 `<button>`，也能当 `<a>`、`<RouterLink>`，
 * 不必为「按钮样式的链接」再写一个组件。
 */

/** 可以充当根元素的东西：HTML 标签名或任意组件。 */
export type PrimitiveAs = string | Component

/** 把 slot 产出的嵌套数组 / 空值拍平成 VNode 列表。 */
function collectVNodes(nodes: unknown[]): VNode[] {
  const out: VNode[] = []

  for (const node of nodes) {
    if (Array.isArray(node)) {
      out.push(...collectVNodes(node))
      continue
    }

    if (!isVNode(node)) continue

    // slot 里的 null / 条件渲染会被 Vue 规范成注释占位（Comment），
    // 它们不算「子节点」—— 否则 asChild 永远会数到 2 个。
    if (node.type === Comment) continue

    // 返回值是数组时（`() => [icon, text]`），Vue 会把整个数组包成一个
    // Fragment。asChild 需要的是真实元素，所以要把 Fragment 展开。
    if (node.type === Fragment) {
      out.push(...collectVNodes((node.children as VNode[] | null) ?? []))
      continue
    }

    // 纯空白文本是同级的排版噪声（JSX 换行产生的），一并丢掉。
    if (node.type === Text && String(node.children ?? "").trim() === "") continue

    out.push(node)
  }

  return out
}

export const Primitive = defineComponent({
  name: "UiPrimitive",
  inheritAttrs: false,
  props: {
    as: { type: [String, Object, Function] as PropType<PrimitiveAs>, default: "div" },
    asChild: { type: Boolean, default: false },
  },
  setup(props, { slots, attrs }) {
    return (): VNode => {
      if (!props.asChild) {
        return h(props.as as never, attrs, slots) as VNode
      }

      // 组件内部常把「图标 + 文本」排成一个数组，其中还夹着 null，
      // 所以这里先拍平再取，而不是直接取 slots.default()[0]。
      const children = collectVNodes(slots.default?.() ?? [])

      if (children.length !== 1) {
        throw new Error(
          `[ui] asChild 需要且只需要一个子节点，实际收到 ${children.length} 个：` +
            `<UiButton asChild><a/></UiButton>`,
        )
      }

      // cloneVNode 的第三个参数打开 ref 合并；class / style / onXxx 由内部 mergeProps 合并，
      // 所以调用方写在组件上的 attrs 不会覆盖子节点自己的 class。
      return cloneVNode(children[0], attrs, true)
    }
  },
})

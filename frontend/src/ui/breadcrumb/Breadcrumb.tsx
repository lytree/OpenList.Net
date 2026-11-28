import { defineComponent, h, inject, provide } from "vue"
import type { InjectionKey } from "vue"
import { cn } from "../lib/cn"
import { splitClass } from "../lib/attrs"
import "./breadcrumb.scss"

/**
 * Breadcrumb —— base-ui 的 Breadcrumb 形态（nav > ol > li）+ shadcn/ui 的排版。
 *
 *   <UiBreadcrumb separator="/">
 *     <UiBreadcrumbItem><span class="ol-crumb">根目录</span></UiBreadcrumbItem>
 *     <UiBreadcrumbItem><span class="ol-crumb ol-crumb-current">文档</span></UiBreadcrumbItem>
 *   </UiBreadcrumb>
 *
 * 三点与 EP 不同、但对调用方透明：
 *   · 根元素是 `<nav aria-label="面包屑">`，读屏能把它当成一个地标；
 *   · 层级用 `<ol>`，顺序本身有语义（EP 也是 div，靠视觉表达）；
 *   · 分隔符由 item 自己渲染，最后一项用 CSS 的 `:last-child` 藏掉 ——
 *     不需要父组件数一遍子节点，也就不怕条件渲染把「最后一项」算错。
 */

interface BreadcrumbContext {
  separator: () => string
}

const BREADCRUMB_KEY: InjectionKey<BreadcrumbContext> = Symbol("UiBreadcrumb")

export const UiBreadcrumb = defineComponent({
  name: "UiBreadcrumb",
  inheritAttrs: false,
  props: {
    separator: { type: String, default: "/" },
    /** 无障碍名称；单页里通常只有一条面包屑，用默认值就够。 */
    label: { type: String, default: "面包屑" },
  },
  setup(props, { attrs, slots }) {
    provide(BREADCRUMB_KEY, { separator: () => props.separator })

    return () => {
      const [attrsClass, rest] = splitClass(attrs)
      return h(
        "nav",
        {
          ...rest,
          class: cn("ui-breadcrumb", attrsClass),
          "aria-label": props.label,
          "data-slot": "breadcrumb",
        },
        h("ol", { class: "ui-breadcrumb__list" }, slots.default?.()),
      )
    }
  },
})

export const UiBreadcrumbItem = defineComponent({
  name: "UiBreadcrumbItem",
  inheritAttrs: false,
  setup(_props, { attrs, slots }) {
    const ctx = inject(BREADCRUMB_KEY, null)

    return () => {
      const [attrsClass, rest] = splitClass(attrs)
      return h(
        "li",
        {
          ...rest,
          class: cn("ui-breadcrumb__item", attrsClass),
          "data-slot": "breadcrumb-item",
        },
        [
          h("span", { class: "ui-breadcrumb__text" }, slots.default?.()),
          h("span", { class: "ui-breadcrumb__separator", "aria-hidden": "true" }, ctx?.separator() ?? "/"),
        ],
      )
    }
  },
})

export default UiBreadcrumb

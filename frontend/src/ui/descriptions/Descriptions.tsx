import { defineComponent, h } from "vue"
import type { PropType } from "vue"
import { cn } from "../lib/cn"
import { splitClass } from "../lib/attrs"
import { Primitive } from "../lib/primitive"
import type { PrimitiveAs } from "../lib/primitive"
import "./descriptions.scss"

/**
 * Descriptions —— 键值明细表，接替 `ElDescriptions` + `ElDescriptionsItem`。
 *
 * 预览页（信息 / IPA / Plist）只需要「标签列 + 值列」的静态展示，不需要
 * EP 的合并单元格与响应式堆叠。实现成一个 CSS Grid：
 *
 *   <UiDescriptions column={1} border>
 *     <UiDescriptionsItem label="名称">a.mkv</UiDescriptionsItem>
 *     <UiDescriptionsItem label="大小">1.2 GB</UiDescriptionsItem>
 *   </UiDescriptions>
 *
 * `column` 是「一组 label+value 占几列」，与 EP 同义；窄屏由容器自动降为单列。
 */

export const UiDescriptions = defineComponent({
  name: "UiDescriptions",
  inheritAttrs: false,
  props: {
    /** 每行放几组键值（EP 同义）。 */
    column: { type: Number, default: 3 },
    border: { type: Boolean, default: false },
    size: { type: String as PropType<"sm" | "md">, default: "md" },
    as: { type: [String, Object, Function] as PropType<PrimitiveAs>, default: "dl" },
    asChild: { type: Boolean, default: false },
  },
  setup(props, { attrs, slots }) {
    return () => {
      const [attrsClass, rest] = splitClass(attrs)
      return h(
        Primitive,
        {
          as: props.as,
          asChild: props.asChild,
          ...rest,
          class: cn(
            "ui-descriptions",
            `ui-descriptions--${props.size}`,
            props.border && "ui-descriptions--bordered",
            attrsClass,
          ),
          style: [{ "--ui-desc-columns": String(Math.max(1, props.column)) }, rest.style],
          "data-slot": "descriptions",
        },
        { default: () => slots.default?.() },
      )
    }
  },
})

export const UiDescriptionsItem = defineComponent({
  name: "UiDescriptionsItem",
  inheritAttrs: false,
  props: {
    label: { type: String, default: undefined },
    /** 跨几组键值（EP 的 span）。 */
    span: { type: Number, default: 1 },
  },
  setup(props, { attrs, slots }) {
    return () => {
      const [attrsClass, rest] = splitClass(attrs)
      return h(
        "div",
        {
          ...rest,
          class: cn("ui-descriptions__item", attrsClass),
          style: [{ "--ui-desc-span": String(Math.max(1, props.span)) }, rest.style],
          "data-slot": "descriptions-item",
        },
        [
          h("dt", { class: "ui-descriptions__label" }, props.label),
          h("dd", { class: "ui-descriptions__value" }, slots.default?.()),
        ],
      )
    }
  },
})

export default UiDescriptions

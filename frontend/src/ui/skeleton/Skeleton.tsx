import { defineComponent, h } from "vue"
import type { PropType, VNode } from "vue"
import { cn } from "../lib/cn"
import { extractStyle, splitClass } from "../lib/attrs"
import { Primitive } from "../lib/primitive"
import type { PrimitiveAs } from "../lib/primitive"
import "./skeleton.scss"

/**
 * Skeleton —— shadcn 的单块骨架，同时兼容 Element Plus 的 `<ElSkeleton :rows animated>`。
 *
 *   <UiSkeleton class="h-4 w-32" />                    // 单块
 *   <UiSkeleton :rows="5" animated />                   // 标题 + 5 行（EP 语义）
 *   <UiSkeleton avatar :rows="3" animated />            // 头像 + 3 行
 */

function toCssSize(value: string | number | undefined): string | undefined {
  if (value === undefined) return undefined
  return typeof value === "number" ? `${value}px` : value
}

export const UiSkeleton = defineComponent({
  name: "UiSkeleton",
  inheritAttrs: false,
  props: {
    /** 单块宽度/高度（数字按 px）。 */
    width: { type: [Number, String], default: undefined },
    height: { type: [Number, String], default: undefined },
    circle: { type: Boolean, default: false },
    animated: { type: Boolean, default: false },

    /* Element Plus 兼容 */
    rows: { type: Number, default: 0 },
    avatar: { type: Boolean, default: false },
    title: { type: Boolean, default: true },
    loading: { type: Boolean, default: true },

    as: { type: [String, Object, Function] as PropType<PrimitiveAs>, default: "div" },
    asChild: { type: Boolean, default: false },
  },
  setup(props, { attrs, slots }) {
    return () => {
      if (!props.loading) {
        return h(Primitive, { as: props.as, ...attrs }, slots)
      }

      const [attrsClass, rest] = splitClass(attrs)
      const attrsStyle = extractStyle(rest)

      const blockStyle = {
        width: toCssSize(props.width),
        height: toCssSize(props.height),
      }

      // 组合形态：EP 的 rows / avatar / title
      const grouped = props.rows > 0 || props.avatar || !props.title

      if (!grouped) {
        return h(Primitive, {
          as: props.as,
          asChild: props.asChild,
          ...rest,
          class: cn(
            "ui-skeleton",
            "ui-skeleton--block",
            props.circle && "ui-skeleton--circle",
            props.animated && "ui-skeleton--animated",
            attrsClass,
          ),
          style: [attrsStyle, blockStyle],
          "data-slot": "skeleton",
        })
      }

      const lines: VNode[] = []

      if (props.title) {
        lines.push(h("div", { class: "ui-skeleton__item", style: { width: "38%", height: "16px" } }))
      }

      for (let i = 0; i < Math.max(props.rows, 0); i += 1) {
        const last = i === props.rows - 1 && props.rows > 1
        lines.push(
          h("div", {
            class: "ui-skeleton__item",
            style: { width: last ? "62%" : "100%", height: "14px" },
          }),
        )
      }

      return h(
        Primitive,
        {
          as: props.as,
          asChild: props.asChild,
          ...rest,
          class: cn("ui-skeleton", props.animated && "ui-skeleton--animated", attrsClass),
          "data-slot": "skeleton",
          "aria-busy": "true",
        },
        () => [
          h("div", { class: "ui-skeleton__row" }, [
            props.avatar ? h("div", { class: "ui-skeleton__avatar" }) : null,
            h("div", { class: "ui-skeleton__lines" }, lines),
          ]),
        ],
      )
    }
  },
})

export default UiSkeleton

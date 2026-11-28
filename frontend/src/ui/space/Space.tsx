import { computed, defineComponent, h } from "vue"
import type { PropType } from "vue"
import { cn } from "../lib/cn"
import { extractStyle, splitClass } from "../lib/attrs"
import { Primitive } from "../lib/primitive"
import type { PrimitiveAs } from "../lib/primitive"
import "./space.scss"

/**
 * Space —— Element Plus `<ElSpace direction size wrap alignment>` 的替代。
 *
 *   <UiSpace :size="12"><UiButton/><UiButton/></UiSpace>
 *   <UiSpace direction="vertical" size="large">…</UiSpace>
 */

export type SpaceSize = "small" | "default" | "large" | number
export type SpaceAlignment = "start" | "center" | "end" | "baseline"

const sizeMap: Record<string, number> = { small: 8, default: 12, large: 16 }

function normalizeGap(size: SpaceSize | [number, number]): string {
  if (Array.isArray(size)) {
    const [x, y] = size
    return `${x}px ${y}px`
  }
  if (typeof size === "number") return `${size}px`
  return `${sizeMap[size] ?? sizeMap.default}px`
}

export const UiSpace = defineComponent({
  name: "UiSpace",
  inheritAttrs: false,
  props: {
    direction: { type: String as PropType<"horizontal" | "vertical">, default: "horizontal" },
    size: { type: [String, Number, Array] as PropType<SpaceSize | [number, number]>, default: "small" },
    wrap: { type: Boolean, default: false },
    fill: { type: Boolean, default: false },
    inline: { type: Boolean, default: true },
    alignment: { type: String as PropType<SpaceAlignment>, default: undefined },

    as: { type: [String, Object, Function] as PropType<PrimitiveAs>, default: "div" },
    asChild: { type: Boolean, default: false },
  },
  setup(props, { attrs, slots }) {
    const gap = computed(() => normalizeGap(props.size))

    return () => {
      const [attrsClass, rest] = splitClass(attrs)
      const attrsStyle = extractStyle(rest)

      return h(
        Primitive,
        {
          as: props.as,
          asChild: props.asChild,
          ...rest,
          class: cn(
            "ui-space",
            props.direction === "vertical" && "ui-space--vertical",
            props.wrap && "ui-space--wrap",
            props.fill && "ui-space--fill",
            !props.inline && "ui-space--fill",
            props.alignment && `ui-space--align-${props.alignment}`,
            attrsClass,
          ),
          style: [attrsStyle, { "--ui-space-gap": gap.value }],
          "data-slot": "space",
        },
        slots,
      )
    }
  },
})

export default UiSpace

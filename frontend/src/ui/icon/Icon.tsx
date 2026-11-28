import { defineComponent, h } from "vue"
import type { PropType, StyleValue } from "vue"
import { cn } from "../lib/cn"
import { extractStyle, splitClass } from "../lib/attrs"
import { Primitive } from "../lib/primitive"
import type { PrimitiveAs } from "../lib/primitive"
import "./icon.scss"

/**
 * Icon —— Element Plus `<ElIcon>` 的替代。
 *
 * Element Plus 的图标组件必须套一层 `<ElIcon>` 才有正确的 1em 方框与居中，
 * 迁移时调用点整片改成了 `<UiIcon>`，这里的语义保持一致：
 *
 *   <UiIcon><Search /></UiIcon>                  // 跟随父级字号
 *   <UiIcon size={16}><Search /></UiIcon>        // 数字按 px 写死
 *   <UiIcon size={16} color="#e6a23c"><Folder /></UiIcon>
 *   <UiIcon class="ui-icon--right"><ArrowDown /></UiIcon>   // 按钮里的尾随图标
 *   <UiIcon class="is-loading"><Refresh /></UiIcon>          // 转圈
 */

/** 数字按 px；字符串原样透传（`1.2em` / `20px`）。 */
function toCssSize(value: string | number | undefined): string | undefined {
  if (value === undefined) return undefined
  return typeof value === "number" ? `${value}px` : value
}

export const UiIcon = defineComponent({
  name: "UiIcon",
  inheritAttrs: false,
  props: {
    /** 图标方框尺寸（数字按 px），同时写进 font-size 让子级 `1em` 跟着缩放。 */
    size: { type: [Number, String], default: undefined },
    /** 图标颜色，默认继承父级（currentColor）。 */
    color: { type: String, default: undefined },

    as: { type: [String, Object, Function] as PropType<PrimitiveAs>, default: "span" },
    asChild: { type: Boolean, default: false },
  },
  setup(props, { attrs, slots }) {
    return () => {
      const [attrsClass, rest] = splitClass(attrs)
      const attrsStyle = extractStyle(rest)

      const size = toCssSize(props.size)
      const boxStyle: Record<string, string> = {}

      if (size) {
        boxStyle.width = size
        boxStyle.height = size
        boxStyle.fontSize = size
      }

      if (props.color) boxStyle.color = props.color

      return h(
        Primitive,
        {
          as: props.as,
          asChild: props.asChild,
          ...rest,
          class: cn("ui-icon", attrsClass),
          style: [attrsStyle, boxStyle] as StyleValue,
          "data-slot": "icon",
        },
        slots,
      )
    }
  },
})

export default UiIcon

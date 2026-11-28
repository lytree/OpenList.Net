import { defineComponent, h } from "vue"
import type { PropType } from "vue"
import { cn } from "../lib/cn"
import { extractStyle, splitClass } from "../lib/attrs"
import { Primitive } from "../lib/primitive"
import type { PrimitiveAs } from "../lib/primitive"
import { InboxIcon } from "../lib/icons"
import "./empty.scss"

/**
 * Empty —— Element Plus `<ElEmpty description image-size>` 的替代。
 *
 *   <UiEmpty description="没有匹配的文件" />
 *   <UiEmpty title="媒体库还是空的" description="扫描一个媒体目录试试。">
 *     {{ action: () => <UiButton>去扫描</UiButton> }}   // 具名 slot
 *   </UiEmpty>
 */

export const UiEmpty = defineComponent({
  name: "UiEmpty",
  inheritAttrs: false,
  props: {
    /** EP 的 description。 */
    description: { type: String, default: undefined },
    /** shadcn 风格的小标题（EP 没有，可选）。 */
    title: { type: String, default: undefined },
    /** 空状态插图尺寸，对应 EP 的 image-size（只取数字，默认 64）。 */
    imageSize: { type: [Number, String], default: 64 },
    size: { type: String as PropType<"sm" | "md">, default: "md" },

    as: { type: [String, Object, Function] as PropType<PrimitiveAs>, default: "div" },
    asChild: { type: Boolean, default: false },
  },
  setup(props, { attrs, slots }) {
    return () => {
      const [attrsClass, rest] = splitClass(attrs)
      const attrsStyle = extractStyle(rest)

      const media = slots.image?.() ?? [h(InboxIcon)]

      const body = [
        slots.title
          ? slots.title()
          : props.title
            ? h("div", { class: "ui-empty__title", "data-slot": "empty-title" }, props.title)
            : null,
        slots.description
          ? slots.description()
          : props.description
            ? h(
                "div",
                { class: "ui-empty__description", "data-slot": "empty-description" },
                props.description,
              )
            : null,
        slots.action ? h("div", { class: "ui-empty__actions" }, slots.action()) : null,
        // EP 的默认 slot 是 description 的补充说明，直接排在描述后面
        slots.default?.(),
      ]

      return h(
        Primitive,
        {
          as: props.as,
          asChild: props.asChild,
          ...rest,
          class: cn("ui-empty", props.size === "sm" && "ui-empty--sm", attrsClass),
          style: [attrsStyle, { "--ui-empty-size": `${props.imageSize}px` }],
          "data-slot": "empty",
        },
        () => [
          h("div", { class: "ui-empty__media", "data-slot": "empty-media" }, media),
          h("div", { class: "ui-empty__body" }, body),
        ],
      )
    }
  },
})

export default UiEmpty

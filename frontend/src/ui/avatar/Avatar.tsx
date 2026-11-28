import { computed, defineComponent, h, ref } from "vue"
import type { PropType } from "vue"
import { cn } from "../lib/cn"
import { splitClass } from "../lib/attrs"
import "./avatar.scss"

/**
 * Avatar —— base-ui 的 Avatar 形态 + shadcn/ui 的圆形视觉。
 *
 *   <UiAvatar size={26}>{(name || "?").slice(0, 1).toUpperCase()}</UiAvatar>
 *   <UiAvatar src={url} alt={name} size="lg" />
 *
 * 图片加载失败时自动退回默认插槽（首字母），不会留下一个破图标；
 * 没有图片又没给插槽时渲染一个中性的人形底。
 */

export type AvatarSize = "sm" | "md" | "lg"

export const UiAvatar = defineComponent({
  name: "UiAvatar",
  inheritAttrs: false,
  props: {
    src: { type: String, default: undefined },
    alt: { type: String, default: "" },
    /** 数字按像素处理；预设 sm/md/lg 对应 24/32/40。 */
    size: { type: [Number, String] as PropType<number | AvatarSize>, default: "md" },
  },
  setup(props, { attrs, slots }) {
    const broken = ref(false)

    const cssSize = computed(() => {
      if (typeof props.size === "number") return `${props.size}px`
      switch (props.size) {
        case "sm":
          return "24px"
        case "lg":
          return "40px"
        default:
          return "32px"
      }
    })

    return () => {
      const [attrsClass, rest] = splitClass(attrs)
      const showImage = Boolean(props.src) && !broken.value

      return h(
        "span",
        {
          ...rest,
          class: cn("ui-avatar", attrsClass),
          style: [{ "--ui-avatar-size": cssSize.value }, rest.style],
          "data-slot": "avatar",
        },
        showImage
          ? h("img", {
              class: "ui-avatar__image",
              src: props.src,
              alt: props.alt,
              onError: () => (broken.value = true),
            })
          : h("span", { class: "ui-avatar__fallback" }, slots.default?.()),
      )
    }
  },
})

export default UiAvatar

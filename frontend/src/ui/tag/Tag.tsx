import { computed, defineComponent, h } from "vue"
import type { PropType } from "vue"
import { cn } from "../lib/cn"
import { splitClass } from "../lib/attrs"
import { variants } from "../lib/variants"
import { Primitive } from "../lib/primitive"
import type { PrimitiveAs } from "../lib/primitive"
import "./tag.scss"

/**
 * Tag —— shadcn 的 Badge 视觉，兼容 Element Plus 的 `<ElTag type effect>`。
 *
 *   <UiTag variant="success" effect="dark">已完成</UiTag>
 *   <UiTag type="danger" effect="plain" :closable="true" @close="onClose">旧写法</UiTag>
 */

export type TagVariant = "default" | "secondary" | "outline" | "destructive" | "success" | "warning"
export type TagEffect = "light" | "dark" | "plain"
export type TagSize = "sm" | "md" | "lg"
export type LegacyTagSize = "small" | "default" | "large"
export type LegacyTagType = "primary" | "success" | "warning" | "danger" | "error" | "info"

/** 尺寸归一：EP 的 small/default/large ↔ 自研的 sm/md/lg。 */
export function resolveTagSize(input: TagSize | LegacyTagSize | undefined): TagSize {
  switch (input) {
    case "small":
      return "sm"
    case "large":
      return "lg"
    case "default":
      return "md"
    case "sm":
    case "md":
    case "lg":
      return input
    default:
      return "md"
  }
}

export interface TagVariantInput {
  variant?: TagVariant
  type?: LegacyTagType
}

export function resolveTagVariant(input: TagVariantInput): TagVariant {
  if (input.variant) return input.variant

  switch (input.type) {
    case "primary":
      return "default"
    case "danger":
    case "error":
      return "destructive"
    case "success":
      return "success"
    case "warning":
      return "warning"
    case "info":
      return "secondary"
    // EP 的 ElTag 默认 type 就是 "primary"（浅主色底 + 主色字），
    // 所以「没写 type」也要落到 default，不能落到中性灰，否则全站徽标一起褪色。
    default:
      return "default"
  }
}

const tagVariants = variants({
  base: "ui-tag",
  variants: {
    variant: {
      default: "ui-tag--default",
      secondary: "ui-tag--secondary",
      outline: "ui-tag--outline",
      destructive: "ui-tag--destructive",
      success: "ui-tag--success",
      warning: "ui-tag--warning",
    },
    size: {
      sm: "ui-tag--sm",
      md: "ui-tag--md",
      lg: "ui-tag--lg",
    },
    shape: {
      pill: "ui-tag--pill",
    },
  },
  defaultVariants: { variant: "default", size: "md" },
})

export const UiTag = defineComponent({
  name: "UiTag",
  inheritAttrs: false,
  props: {
    variant: { type: String as PropType<TagVariant>, default: undefined },
    size: { type: String as PropType<TagSize | LegacyTagSize>, default: "md" },
    effect: { type: String as PropType<TagEffect>, default: "light" },

    /* Element Plus 兼容 */
    type: { type: String as PropType<LegacyTagType>, default: undefined },
    round: { type: Boolean, default: false },
    closable: { type: Boolean, default: false },
    disableTransitions: { type: Boolean, default: true },

    as: { type: [String, Object, Function] as PropType<PrimitiveAs>, default: "span" },
    asChild: { type: Boolean, default: false },
  },
  emits: {
    close: (event: MouseEvent) => event instanceof MouseEvent,
  },
  setup(props, { attrs, slots, emit }) {
    const resolved = computed(() => resolveTagVariant({ variant: props.variant, type: props.type }))
    const resolvedSize = computed(() => resolveTagSize(props.size))

    return () => {
      const [attrsClass, rest] = splitClass(attrs)

      const closeButton = props.closable
        ? h(
            "button",
            {
              type: "button",
              class: "ui-tag__close",
              "aria-label": "移除",
              onClick: (event: MouseEvent) => emit("close", event),
            },
            "×",
          )
        : null

      return h(
        Primitive,
        {
          as: props.as,
          asChild: props.asChild,
          ...rest,
          class: cn(
            tagVariants({
              variant: resolved.value,
              size: resolvedSize.value,
              shape: props.round ? "pill" : undefined,
            }),
            attrsClass,
          ),
          "data-slot": "tag",
          "data-variant": resolved.value,
          "data-effect": props.effect,
          "data-size": resolvedSize.value,
        },
        () => [h("span", { class: "ui-tag__label" }, slots.default?.()), closeButton],
      )
    }
  },
})

export default UiTag

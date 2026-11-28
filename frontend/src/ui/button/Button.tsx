import { computed, defineComponent, h } from "vue"
import type { Component, PropType } from "vue"
import { cn } from "../lib/cn"
import { splitClass } from "../lib/attrs"
import { variants } from "../lib/variants"
import { Primitive } from "../lib/primitive"
import type { PrimitiveAs } from "../lib/primitive"
import "./button.scss"

/**
 * Button —— shadcn/ui 的视觉 + base-ui 的形态，同时向后兼容 Element Plus 的写法。
 *
 * 兼容是这次改造能「逐步」的前提：现有 452 处 `<ElButton type="primary" text />`
 * 只需把 import 换成 `UiButton`，视觉与行为保持不变；新代码则用 shadcn 的
 * `variant` / `size` 语义。
 *
 *   <UiButton variant="default" size="sm">保存</UiButton>
 *   <UiButton asChild><RouterLink to="/x">去</RouterLink></UiButton>
 *   <UiButton type="primary" :loading="busy">兼容旧写法</UiButton>
 */

export type ButtonVariant =
  | "default"
  | "secondary"
  | "outline"
  | "ghost"
  | "link"
  | "destructive"
  | "success"
  | "warning"

export type ButtonSize = "sm" | "md" | "lg" | "icon"

/** Element Plus 的 size 取值。 */
export type LegacyButtonSize = "small" | "default" | "large"

/** 尺寸归一：EP 的 small/default/large ↔ 自研的 sm/md/lg。 */
export function resolveButtonSize(size: ButtonSize | LegacyButtonSize | undefined): ButtonSize {
  switch (size) {
    case "small":
      return "sm"
    case "large":
      return "lg"
    case "default":
      return "md"
    case "sm":
    case "md":
    case "lg":
    case "icon":
      return size
    default:
      return "md"
  }
}

/** Element Plus 的 type 取值（含 element-plus 里已废弃的 "text"）。 */
export type LegacyButtonType = "primary" | "success" | "warning" | "danger" | "error" | "info" | "text" | "default" | ""

const buttonVariants = variants({
  base: "ui-button",
  variants: {
    variant: {
      default: "ui-button--default",
      secondary: "ui-button--secondary",
      outline: "ui-button--outline",
      ghost: "ui-button--ghost",
      link: "ui-button--link",
      destructive: "ui-button--destructive",
      success: "ui-button--success",
      warning: "ui-button--warning",
    },
    size: {
      sm: "ui-button--sm",
      md: "ui-button--md",
      lg: "ui-button--lg",
      icon: "ui-button--icon",
    },
    shape: {
      pill: "ui-button--pill",
    },
  },
  defaultVariants: { variant: "outline", size: "md" },
})

export interface ButtonVariantInput {
  variant?: ButtonVariant
  type?: LegacyButtonType
  text?: boolean
  link?: boolean
}

/**
 * 把 Element Plus 的 props 归一成 shadcn 的 variant。
 *
 * 两条硬规则：
 *   · 显式传了 `variant` 就完全听它的（新写法优先）；
 *   · 什么都没传时落到 `outline` —— 也就是 EP 默认按钮（白底描边）的样子，
 *     这样批量替换 import 不会出现大面积视觉突变。
 */
export function resolveButtonVariant(input: ButtonVariantInput): ButtonVariant {
  if (input.variant) return input.variant
  if (input.text) return "ghost"
  if (input.link) return "link"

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
    case "text":
      return "ghost"
    default:
      return "outline"
  }
}

export const UiButton = defineComponent({
  name: "UiButton",
  inheritAttrs: false,
  props: {
    /* ---- shadcn 形态 ---- */
    variant: { type: String as PropType<ButtonVariant>, default: undefined },
    size: { type: String as PropType<ButtonSize | LegacyButtonSize>, default: undefined },

    /* ---- Element Plus 兼容（迁移期保留，最后一并清理） ---- */
    type: { type: String as PropType<LegacyButtonType>, default: undefined },
    plain: { type: Boolean, default: false },
    text: { type: Boolean, default: false },
    link: { type: Boolean, default: false },
    round: { type: Boolean, default: false },
    circle: { type: Boolean, default: false },
    loading: { type: Boolean, default: false },
    icon: { type: [Object, Function] as PropType<Component>, default: undefined },

    /* ---- 原生与多态 ---- */
    disabled: { type: Boolean, default: false },
    nativeType: { type: String as PropType<"button" | "submit" | "reset">, default: "button" },
    as: { type: [String, Object, Function] as PropType<PrimitiveAs>, default: "button" },
    asChild: { type: Boolean, default: false },
  },
  setup(props, { attrs, slots }) {
    const resolvedVariant = computed(() =>
      resolveButtonVariant({
        variant: props.variant,
        type: props.type,
        text: props.text,
        link: props.link,
      }),
    )

    const resolvedSize = computed<ButtonSize>(() => {
      if (props.circle) return "icon"
      return resolveButtonSize(props.size)
    })

    const isDisabled = computed(() => props.disabled || props.loading)

    const classes = computed(() =>
      buttonVariants({
        variant: resolvedVariant.value,
        size: resolvedSize.value,
        shape: props.round ? "pill" : undefined,
      }),
    )

    return () => {
      const [attrsClass, rest] = splitClass(attrs)

      // asChild 时根元素是调用方给的组件（可能是 <a> / <RouterLink>），
      // 原生 disabled / type 落上去没有意义，只用 aria-disabled 表达。
      const nativeButton = !props.asChild && props.as === "button"

      const children = [
        props.loading
          ? h("span", { class: "ui-button__spinner", "aria-hidden": "true" })
          : props.icon
            ? h("span", { class: "ui-button__icon", "aria-hidden": "true" }, [h(props.icon)])
            : null,
        slots.default?.(),
      ]

      return h(
        Primitive,
        {
          as: props.as,
          asChild: props.asChild,
          ...rest,
          class: cn(classes.value, attrsClass),
          "data-slot": "button",
          "data-variant": resolvedVariant.value,
          "data-size": resolvedSize.value,
          "data-plain": props.plain ? "true" : undefined,
          "data-loading": props.loading ? "true" : undefined,
          "data-disabled": isDisabled.value ? "true" : undefined,
          disabled: nativeButton ? isDisabled.value : undefined,
          type: nativeButton ? props.nativeType : undefined,
          "aria-disabled": isDisabled.value || undefined,
          "aria-busy": props.loading || undefined,
        },
        () => children,
      )
    }
  },
})

export default UiButton

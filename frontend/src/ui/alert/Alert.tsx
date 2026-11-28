import { computed, defineComponent, h } from "vue"
import type { PropType } from "vue"
import { cn } from "../lib/cn"
import { splitClass } from "../lib/attrs"
import { variants } from "../lib/variants"
import { Primitive } from "../lib/primitive"
import type { PrimitiveAs } from "../lib/primitive"
import { CloseIcon, DangerIcon, InfoIcon, SuccessIcon, WarningIcon } from "../lib/icons"
import "./alert.scss"

/**
 * Alert —— shadcn 的 Alert 结构，兼容 Element Plus 的 `<ElAlert type title description closable>`。
 *
 *   <UiAlert variant="warning" title="扫描中断" description="该库将在下次扫描时续传。" />
 *   <UiAlert type="error" show-icon :closable="true" @close="hide">旧写法</UiAlert>
 */

export type AlertVariant = "default" | "info" | "success" | "warning" | "destructive"
export type AlertEffect = "light" | "dark"
export type LegacyAlertType = "success" | "warning" | "info" | "error"

export function resolveAlertVariant(input: { variant?: AlertVariant; type?: LegacyAlertType }): AlertVariant {
  if (input.variant) return input.variant

  switch (input.type) {
    case "success":
      return "success"
    case "warning":
      return "warning"
    case "error":
      return "destructive"
    case "info":
      return "info"
    default:
      return "default"
  }
}

/** 每个变体的默认图标。 */
const variantIcons = {
  default: InfoIcon,
  info: InfoIcon,
  success: SuccessIcon,
  warning: WarningIcon,
  destructive: DangerIcon,
} as const

const alertVariants = variants({
  base: "ui-alert",
  variants: {
    variant: {
      default: "ui-alert--default",
      info: "ui-alert--info",
      success: "ui-alert--success",
      warning: "ui-alert--warning",
      destructive: "ui-alert--destructive",
    },
  },
  defaultVariants: { variant: "default" },
})

export const UiAlert = defineComponent({
  name: "UiAlert",
  inheritAttrs: false,
  props: {
    variant: { type: String as PropType<AlertVariant>, default: undefined },
    effect: { type: String as PropType<AlertEffect>, default: "light" },

    /* Element Plus 兼容 */
    type: { type: String as PropType<LegacyAlertType>, default: undefined },
    title: { type: String, default: undefined },
    description: { type: String, default: undefined },
    closable: { type: Boolean, default: false },
    showIcon: { type: Boolean, default: true },
    center: { type: Boolean, default: false },

    as: { type: [String, Object, Function] as PropType<PrimitiveAs>, default: "div" },
    asChild: { type: Boolean, default: false },
  },
  emits: {
    close: (event: MouseEvent) => event instanceof MouseEvent,
  },
  setup(props, { attrs, slots, emit }) {
    const resolved = computed(() => resolveAlertVariant({ variant: props.variant, type: props.type }))

    return () => {
      const [attrsClass, rest] = splitClass(attrs)

      const iconSlot = slots.icon?.()
      const IconComponent = variantIcons[resolved.value]
      const icon = props.showIcon
        ? h("span", { class: "ui-alert__icon" }, iconSlot ?? [h(IconComponent)])
        : null

      const titleSlot = slots.title?.()
      const title = titleSlot ?? props.title
      const descriptionSlot = slots.default?.() ?? (props.description ? [props.description] : undefined)
      const description = slots.description?.() ?? descriptionSlot

      return h(
        Primitive,
        {
          as: props.as,
          asChild: props.asChild,
          ...rest,
          class: cn(
            alertVariants({ variant: resolved.value }),
            props.center && "ui-alert--center",
            attrsClass,
          ),
          role: rest.role ?? "alert",
          "data-slot": "alert",
          "data-variant": resolved.value,
          "data-effect": props.effect,
        },
        () => [
          icon,
          h("div", { class: "ui-alert__body" }, [
            title ? h("div", { class: "ui-alert__title", "data-slot": "alert-title" }, title) : null,
            description
              ? h("div", { class: "ui-alert__description", "data-slot": "alert-description" }, description)
              : null,
          ]),
          props.closable
            ? h(
                "button",
                {
                  type: "button",
                  class: "ui-alert__close",
                  "aria-label": "关闭",
                  onClick: (event: MouseEvent) => emit("close", event),
                },
                [h(CloseIcon)],
              )
            : null,
        ],
      )
    }
  },
})

export default UiAlert

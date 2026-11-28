import { defineComponent, h, onBeforeUnmount, ref, Teleport } from "vue"
import type { PropType } from "vue"
import { cn } from "../lib/cn"
import { splitClass } from "../lib/attrs"
import { useFloating } from "../lib/floating"
import type { FloatingPlacement } from "../lib/floating"
import "./tooltip.scss"

/**
 * Tooltip —— base-ui 的 Tooltip（触发器包一层、浮层 Teleport 到 body）。
 *
 * 保留 Element Plus `<ElTooltip content placement>` 的用法，所以工具栏里
 * 40 多处写法不需要改结构；只是浮层的样式与定位换成自己的实现。
 *
 *   <UiTooltip content="刷新"><UiButton>…</UiButton></UiTooltip>
 *   <UiTooltip placement="right" :delay="0">…</UiTooltip>
 *
 * 交互契约（与 base-ui 对齐）：
 *   · hover 进入有 120ms 延迟（避免扫过一排图标时闪出一串提示），离开立即收起；
 *   · focus 立即显示 —— 键盘用户不需要「悬停」；
 *   · Escape 收起；
 *   · 浮层 `role="tooltip"`，触发器 `aria-describedby` 指向它。
 */

let uid = 0

export const UiTooltip = defineComponent({
  name: "UiTooltip",
  inheritAttrs: false,
  props: {
    content: { type: String, default: "" },
    placement: { type: String as PropType<FloatingPlacement>, default: "top" },
    /** 与触发器的间距。 */
    offset: { type: Number, default: 8 },
    /** hover 显示的延迟；`0` 用于连续操作（拖动、连续点击）后的即时回显。 */
    delay: { type: Number, default: 120 },
    disabled: { type: Boolean, default: false },
    /** 触发方式：hover / focus / click。 */
    trigger: { type: String as PropType<"hover" | "focus" | "click">, default: "hover" },
  },
  setup(props, { attrs, slots }) {
    const id = `ui-tooltip-${++uid}`
    const open = ref(false)
    const reference = ref<HTMLElement | null>(null)
    const floating = ref<HTMLElement | null>(null)

    const { style, resolvedPlacement, layer } = useFloating({
      open,
      reference,
      floating,
      placement: () => props.placement,
      offset: () => props.offset,
    })

    let timer: ReturnType<typeof setTimeout> | undefined

    function cancel() {
      if (timer !== undefined) {
        clearTimeout(timer)
        timer = undefined
      }
    }

    function show(immediate = false) {
      if (props.disabled) return
      cancel()
      const wait = immediate ? 0 : props.delay
      if (wait <= 0) open.value = true
      else timer = setTimeout(() => (open.value = true), wait)
    }

    function hide() {
      cancel()
      open.value = false
    }

    onBeforeUnmount(cancel)

    const hoverable = props.trigger === "hover"
    const focusable = props.trigger === "hover" || props.trigger === "focus"

    return () => {
      const [attrsClass, rest] = splitClass(attrs)

      return h("span", {
        ...rest,
        ref: reference,
        class: cn("ui-tooltip-trigger", attrsClass),
        "data-slot": "tooltip-trigger",
        "data-state": open.value ? "open" : "closed",
        "aria-describedby": open.value ? id : undefined,
        onMouseenter: hoverable ? () => show() : undefined,
        onMouseleave: hoverable ? hide : undefined,
        onFocusin: focusable ? () => show(true) : undefined,
        onFocusout: focusable ? hide : undefined,
        onClick: props.trigger === "click" ? () => (open.value ? hide() : show(true)) : undefined,
        onKeydown: (event: KeyboardEvent) => {
          if (event.key === "Escape" && open.value) {
            event.stopPropagation()
            hide()
          }
        },
      }, [
        slots.default?.(),
        open.value
          ? h(Teleport, { to: "body" }, [
              h(
                "div",
                {
                  id,
                  ref: floating,
                  class: "ui-tooltip",
                  role: "tooltip",
                  style: style.value,
                  "data-slot": "tooltip",
                  "data-placement": resolvedPlacement.value,
                "data-layer": layer.value,
                  "data-state": "open",
                },
                slots.content?.() ?? props.content,
              ),
            ])
          : null,
      ])
    }
  },
})

export default UiTooltip

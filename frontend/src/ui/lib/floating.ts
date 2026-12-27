import { autoUpdate, computePosition, flip, offset, shift, size } from "@floating-ui/dom"
import type { Placement } from "@floating-ui/dom"
import { ref, watch } from "vue"
import type { Ref } from "vue"

export type FloatingSide = "top" | "right" | "bottom" | "left"
export type FloatingAlign = "start" | "center" | "end"

/**
 * 浮层所在层级。
 *
 * `--ui-z-popover`(1900) 低于对话框的遮罩（从 2001 起），
 * 所以从对话框里弹出的浮层必须抬到 `--ui-z-modal` 之上，否则会被遮罩压住 ——
 * 既看不见也点不到。浮层是 Teleport 到 body 的，靠 CSS 选择器判不出祖先，
 * 只能在触发器上 `closest()` 判一次，写回 `data-layer` 交给样式处理。
 */
export type FloatingLayer = "page" | "dialog"

const DIALOG_SELECTOR = '.ui-dialog, [role="dialog"], [role="alertdialog"]'

/** `side-align`；只写 side 时 align 视为 center（如 `"bottom"`）。 */
export type FloatingPlacement =
  | FloatingSide
  | `${FloatingSide}-${FloatingAlign}`

export interface UseFloatingOptions {
  /** 打开状态；关闭时移除监听。 */
  open: Ref<boolean>
  /** 触发器元素。 */
  reference: Ref<HTMLElement | null | undefined>
  /** 浮层元素。 */
  floating: Ref<HTMLElement | null | undefined>
  /** 期望位置（每次测量时读取，支持随 props 变化）。 */
  placement: () => FloatingPlacement
  /** 与触发器之间的间距，默认 6px。 */
  offset?: () => number
  /** 与视口的最小距离，默认 8px。 */
  padding?: number
  /** 是否让浮层与触发器等宽（下拉、Select 常用）。 */
  matchWidth?: () => boolean
}

export interface UseFloatingReturn {
  /** 直接绑到浮层上的内联样式。 */
  style: Ref<Record<string, string>>
  /** 实际落位（翻面之后），写到 `data-placement` 上供样式使用。 */
  resolvedPlacement: Ref<FloatingPlacement>
  /** 浮层所处的层级，写到 `data-layer` 上供样式抬高 z-index。 */
  layer: Ref<FloatingLayer>
  /** 手动重算（内容变化、图片加载完）。 */
  update: () => void
}

export function useFloating(options: UseFloatingOptions): UseFloatingReturn {
  const style = ref<Record<string, string>>({ position: "fixed", top: "0px", left: "0px" })
  const resolvedPlacement = ref<FloatingPlacement>(options.placement())
  const layer = ref<FloatingLayer>("page")
  const padding = options.padding ?? 8
  let revision = 0

  async function update() {
    const reference = options.reference.value
    const floating = options.floating.value
    if (!options.open.value || !reference || !floating) return

    const current = ++revision
    layer.value = reference.closest(DIALOG_SELECTOR) ? "dialog" : "page"
    const result = await computePosition(reference, floating, {
      strategy: "fixed",
      placement: options.placement().replace(/-center$/, "") as Placement,
      middleware: [
        offset(options.offset?.() ?? 6),
        flip({ padding }),
        shift({ padding }),
        size({
          padding,
          apply({ availableWidth, availableHeight, rects }) {
            if (current !== revision) return
            const width = Math.max(0, Math.floor(availableWidth))
            floating.style.setProperty("--ui-floating-width", `${width}px`)
            floating.style.setProperty("--ui-floating-height", `${Math.max(0, Math.floor(availableHeight))}px`)
            floating.style.minWidth = options.matchWidth?.() ? `${Math.min(rects.reference.width, width)}px` : ""
          },
        }),
      ],
    })

    // 快速切换菜单或滚动时，旧测量可能比新测量更晚完成。
    if (current !== revision) return
    resolvedPlacement.value = result.placement
    style.value = {
      position: "fixed",
      top: `${Math.round(result.y)}px`,
      left: `${Math.round(result.x)}px`,
    }
  }

  watch(
    [options.open, options.reference, options.floating, options.placement, () => options.offset?.(), () => options.matchWidth?.()],
    (_, __, onCleanup) => {
      const reference = options.reference.value
      const floating = options.floating.value
      if (!options.open.value || !reference || !floating) return
      const stop = autoUpdate(reference, floating, update)
      onCleanup(() => {
        revision++
        stop()
      })
    },
    { immediate: true, flush: "post" },
  )

  return { style, resolvedPlacement, layer, update }
}

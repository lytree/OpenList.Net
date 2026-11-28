import { nextTick, onBeforeUnmount, ref, watch } from "vue"
import type { Ref } from "vue"

/**
 * 浮层定位（base-ui 的 `useFloating` 最小实现）。
 *
 * 为什么要自己写：Tooltip / Dropdown / 后续的 Popover、Select 都需要「把浮层贴到
 * 触发器旁边」，而项目里能用的只有 Element Plus 的 popper（跟着 EP 走，组件一旦
 * 自研就断了）。这里只保留真正需要的三件事：
 *
 *   1. `position: fixed` + 视口坐标 —— 浮层 Teleport 到 body，不受任何
 *      `overflow: hidden` / `transform` 祖先的影响（卡片、表格滚动容器里尤其重要）；
 *   2. 空间不够时翻面（bottom ↔ top / right ↔ left），再夹进视口留 8px 边距；
 *   3. 打开期间跟随滚动与尺寸变化（scroll 用捕获阶段，祖先容器滚动也能收到）。
 *
 * 不做箭头、不做自动尺寸测量缓存 —— 一次 `getBoundingClientRect` 足够，
 * 浮层内容都是菜单/文本，量级不构成性能问题。
 */

export type FloatingSide = "top" | "right" | "bottom" | "left"
export type FloatingAlign = "start" | "center" | "end"

/**
 * 浮层所在层级。
 *
 * `--ui-z-popover`(1900) 低于 Element Plus 对话框的遮罩（从 2001 起），
 * 所以从对话框里弹出的浮层必须抬到 `--ui-z-modal` 之上，否则会被遮罩压住 ——
 * 既看不见也点不到。浮层是 Teleport 到 body 的，靠 CSS 选择器判不出祖先，
 * 只能在触发器上 `closest()` 判一次，写回 `data-layer` 交给样式处理。
 */
export type FloatingLayer = "page" | "dialog"

const DIALOG_SELECTOR = '.el-overlay, .el-dialog, .ui-dialog, [role="dialog"], [role="alertdialog"]'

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

function splitPlacement(placement: FloatingPlacement): [FloatingSide, FloatingAlign] {
  const [side, align] = placement.split("-")
  return [side as FloatingSide, (align as FloatingAlign | undefined) ?? "center"]
}

export function useFloating(options: UseFloatingOptions): UseFloatingReturn {
  const style = ref<Record<string, string>>({ position: "fixed", top: "0px", left: "0px" })
  const resolvedPlacement = ref<FloatingPlacement>(options.placement())
  const layer = ref<FloatingLayer>("page")

  let listening = false
  let frame = 0
  let observer: ResizeObserver | null = null

  function update() {
    const reference = options.reference.value
    const floating = options.floating.value
    if (!reference || !floating) return

    const rect = reference.getBoundingClientRect()
    const box = floating.getBoundingClientRect()
    const gap = options.offset?.() ?? 6
    const pad = options.padding ?? 8
    const viewportW = window.innerWidth
    const viewportH = window.innerHeight

    let [side, align] = splitPlacement(options.placement())

    // 翻面：只在「这一侧放不下、对面放得下」时翻，避免两侧都放不下时来回横跳。
    const fitsBottom = rect.bottom + gap + box.height <= viewportH - pad
    const fitsTop = rect.top - gap - box.height >= pad
    const fitsRight = rect.right + gap + box.width <= viewportW - pad
    const fitsLeft = rect.left - gap - box.width >= pad

    if (side === "bottom" && !fitsBottom && fitsTop) side = "top"
    else if (side === "top" && !fitsTop && fitsBottom) side = "bottom"
    else if (side === "right" && !fitsRight && fitsLeft) side = "left"
    else if (side === "left" && !fitsLeft && fitsRight) side = "right"

    let top: number
    let left: number

    if (side === "top" || side === "bottom") {
      top = side === "bottom" ? rect.bottom + gap : rect.top - gap - box.height
      if (align === "start") left = rect.left
      else if (align === "end") left = rect.right - box.width
      else left = rect.left + rect.width / 2 - box.width / 2
    } else {
      left = side === "right" ? rect.right + gap : rect.left - gap - box.width
      if (align === "start") top = rect.top
      else if (align === "end") top = rect.bottom - box.height
      else top = rect.top + rect.height / 2 - box.height / 2
    }

    // 夹进视口：宽度超过视口时，`viewportW - box.width - pad` 会是负数，
    // 用 `Math.max(pad, …)` 兜住，否则浮层会被推到屏幕外。
    left = Math.min(Math.max(pad, left), Math.max(pad, viewportW - box.width - pad))
    top = Math.min(Math.max(pad, top), Math.max(pad, viewportH - box.height - pad))

    const next: Record<string, string> = {
      position: "fixed",
      top: `${Math.round(top)}px`,
      left: `${Math.round(left)}px`,
    }

    if (options.matchWidth?.()) next.minWidth = `${Math.round(rect.width)}px`

    style.value = next
    resolvedPlacement.value = (align === "center" ? side : `${side}-${align}`) as FloatingPlacement
    layer.value = reference.closest(DIALOG_SELECTOR) ? "dialog" : "page"
  }

  /** 一帧内多次触发（滚动 + resize 同时来）合并成一次测量。 */
  function schedule() {
    if (frame) return
    const raf = typeof requestAnimationFrame === "function" ? requestAnimationFrame : (cb: () => void) => setTimeout(cb, 16) as unknown as number
    frame = raf(() => {
      frame = 0
      update()
    }) as unknown as number
  }

  function onScroll() {
    // 浮层自己滚（长菜单）不应触发重定位。
    schedule()
  }

  function attach() {
    if (listening) return
    listening = true
    window.addEventListener("scroll", onScroll, true)
    window.addEventListener("resize", onScroll)

    const floating = options.floating.value
    if (floating && typeof ResizeObserver === "function") {
      observer = new ResizeObserver(schedule)
      observer.observe(floating)
    }
  }

  function detach() {
    if (!listening) return
    listening = false
    window.removeEventListener("scroll", onScroll, true)
    window.removeEventListener("resize", onScroll)
    observer?.disconnect()
    observer = null
  }

  watch(
    options.open,
    async (open) => {
      if (!open) {
        detach()
        return
      }
      // 浮层是 `v-if` 渲染的，得等这一帧挂上去才量得到尺寸。
      await nextTick()
      update()
      attach()
    },
    { immediate: true },
  )

  onBeforeUnmount(() => {
    detach()
    if (frame) {
      if (typeof cancelAnimationFrame === "function") cancelAnimationFrame(frame)
      else clearTimeout(frame)
      frame = 0
    }
  })

  return { style, resolvedPlacement, layer, update: schedule }
}

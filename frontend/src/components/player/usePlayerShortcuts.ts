import { hasBlockingOverlay, isTypingTarget } from "~/composables/useShortcuts"

/** 播放器内快捷键白名单（只有这些键会被拦下来）。 */
const SHORTCUT_KEYS = new Set([
  " ",
  "Spacebar",
  "ArrowLeft",
  "ArrowRight",
  "ArrowUp",
  "ArrowDown",
  "f",
  "F",
  "m",
  "M",
  "d",
  "D",
  "[",
  "]",
])

export interface PlayerShortcutActions {
  /** 快捷键是否在当前上下文生效（悬停 / 持有焦点 / 整页失效开关）。 */
  active: () => boolean
  togglePlay: () => void
  /** 相对当前位置快进 / 快退（秒）。 */
  seekBy: (delta: number) => void
  /** 相对当前音量加减（0–1）。 */
  volumeBy: (delta: number) => void
  toggleMute: () => void
  toggleFullscreen: () => void
  toggleDanmaku: () => void
  /** 倍速档位循环：+1 下一档，-1 上一档。 */
  rateStep: (direction: 1 | -1) => void
  prev: () => void
  next: () => void
}

/**
 * 生成播放器键盘快捷键处理器（绑定 document keydown 即可）。
 *
 * 只做「按键 → 意图」映射：是否生效、播放器是否存活、音量/倍速怎么变都由传入的回调决定，
 * 这样拆出来之后舞台组件不必把整张按键表和一排播放器句柄混在一起。
 */
export function createPlayerShortcuts(actions: PlayerShortcutActions) {
  return (event: KeyboardEvent) => {
    if (!actions.active()) return
    // 正在输入 / 弹窗打开时让位（整页生效的场景尤其需要这一条）
    if (isTypingTarget(event.target) || hasBlockingOverlay()) return
    if (!SHORTCUT_KEYS.has(event.key)) return

    switch (event.key) {
      case " ":
      case "Spacebar":
        event.preventDefault()
        actions.togglePlay()
        return
      case "ArrowLeft":
        event.preventDefault()
        // Shift+←/→：上一集 / 下一集（与文件预览、媒体详情页的切集按钮同义）
        if (event.shiftKey) actions.prev()
        else actions.seekBy(-5)
        return
      case "ArrowRight":
        event.preventDefault()
        if (event.shiftKey) actions.next()
        else actions.seekBy(5)
        return
      case "ArrowUp":
        event.preventDefault()
        actions.volumeBy(0.1)
        return
      case "ArrowDown":
        event.preventDefault()
        actions.volumeBy(-0.1)
        return
      case "m":
      case "M":
        event.preventDefault()
        actions.toggleMute()
        return
      case "f":
      case "F":
        event.preventDefault()
        actions.toggleFullscreen()
        return
      case "d":
      case "D":
        event.preventDefault()
        actions.toggleDanmaku()
        return
      case "[":
      case "]":
        event.preventDefault()
        actions.rateStep(event.key === "]" ? 1 : -1)
        return
      default:
        return
    }
  }
}

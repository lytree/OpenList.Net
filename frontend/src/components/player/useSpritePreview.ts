import { mediaSpriteMeta, mediaSpriteUrl, type MediaSpriteMeta } from "~/api/media"
import { formatClock } from "./playbackSource"

/** 精灵图预览只需要的最小播放器能力。 */
interface SpritePlayer {
  el: () => Element | null
  duration: () => number | undefined
}

/**
 * 时间轴预览：悬停在 Video.js 进度条上显示缩略帧（没装 ffmpeg 时退化为时间标签）。
 *
 * 全部是命令式 DOM 操作（挂在 Video.js 自建的 `.vjs-progress-control` 上），
 * 因此独立于 Vue 渲染：由舞台在播放器 ready / 换集 / 卸载时调用 ensure / load / reset / dispose。
 */
export function useSpritePreview(
  player: () => SpritePlayer | null,
  itemId: () => number,
  fileId: () => number,
) {
  let meta: MediaSpriteMeta | null = null
  let requested = false
  let el: HTMLDivElement | null = null
  let control: HTMLElement | null = null
  let move: ((event: MouseEvent) => void) | null = null
  let leave: (() => void) | null = null

  function duration(): number {
    const value = player()?.duration() ?? 0
    return Number.isFinite(value) && value > 0 ? value : 0
  }

  function dispose() {
    if (control && move) control.removeEventListener("mousemove", move)
    if (control && leave) control.removeEventListener("mouseleave", leave)
    el?.remove()
    el = null
    control = null
    move = null
    leave = null
  }

  function paint(event: MouseEvent) {
    const owner = control
    const tip = el
    if (!owner || !tip) return
    const bar = owner.querySelector(".vjs-progress-holder") as HTMLElement | null
    if (!bar) return
    const barRect = bar.getBoundingClientRect()
    if (barRect.width <= 0) return
    const total = duration()
    if (total <= 0) {
      tip.hidden = true
      return
    }
    const ratio = Math.min(1, Math.max(0, (event.clientX - barRect.left) / barRect.width))
    const label = tip.querySelector(".ol-vjs-sprite-time")
    if (label) label.textContent = formatClock(ratio * total)

    const current = meta
    if (current) {
      const cells = current.columns * current.rows
      const index = Math.min(cells - 1, Math.max(0, Math.floor(ratio * cells)))
      const col = index % current.columns
      const row = Math.floor(index / current.columns)
      tip.classList.remove("is-time-only")
      tip.style.setProperty("--ol-sprite-w", `${current.frame_width}px`)
      tip.style.setProperty("--ol-sprite-h", `${current.frame_height}px`)
      tip.style.backgroundImage = `url(${mediaSpriteUrl(itemId(), fileId())})`
      tip.style.backgroundSize = `${current.frame_width * current.columns}px ${current.frame_height * current.rows}px`
      tip.style.backgroundPosition = `-${col * current.frame_width}px -${row * current.frame_height}px`
    } else {
      // 没有精灵图时退化成「只显示时间」的小标签，至少不让悬停进度条毫无反馈。
      tip.classList.add("is-time-only")
      tip.style.removeProperty("--ol-sprite-w")
      tip.style.removeProperty("--ol-sprite-h")
      tip.style.removeProperty("background-image")
      tip.style.removeProperty("background-size")
      tip.style.removeProperty("background-position")
    }

    const controlRect = owner.getBoundingClientRect()
    const center = barRect.left - controlRect.left + ratio * barRect.width
    // 先显形再量宽度：只显示时间时尺寸由内容决定，隐藏状态下 offsetWidth 是 0。
    tip.hidden = false
    const half = (current ? current.frame_width : tip.offsetWidth) / 2
    tip.style.left = `${Math.min(controlRect.width - half, Math.max(half, center))}px`
  }

  function ensure() {
    const p = player()
    if (!p || el) return
    const owner = p.el()?.querySelector(".vjs-progress-control") as HTMLElement | null
    if (!owner) return
    const tip = document.createElement("div")
    tip.className = "ol-vjs-sprite is-time-only"
    tip.hidden = true
    const label = document.createElement("span")
    label.className = "ol-vjs-sprite-time"
    label.textContent = "0:00"
    tip.appendChild(label)
    owner.appendChild(tip)

    el = tip
    control = owner
    move = (event) => paint(event)
    leave = () => {
      if (el) el.hidden = true
    }
    owner.addEventListener("mousemove", move)
    owner.addEventListener("mouseleave", leave)
  }

  async function load() {
    const id = itemId()
    if (requested || !id) return
    requested = true
    const fid = fileId()
    const resp = await mediaSpriteMeta(id, fid)
    if (id !== itemId() || fid !== fileId()) return
    if (resp.code === 200 && resp.data) meta = resp.data
  }

  /** 换集 / 换文件：拆掉旧浮层并允许按新 itemId/fileId 重新拉元数据。 */
  function reset() {
    dispose()
    meta = null
    requested = false
  }

  return { ensure, load, reset, dispose }
}

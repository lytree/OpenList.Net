import { mediaSpriteMeta, mediaSpriteUrl, type MediaSpriteMeta } from "~/api/media"
import { formatClock } from "./playbackSource"
import { getToken } from "~/api/client"

export function useSpritePreview(
  host: () => HTMLElement | null,
  duration: () => number,
  itemId: () => number,
  fileId: () => number,
  restricted: () => boolean = () => false,
  publishedAvailable: () => boolean = () => false,
) {
  let meta: MediaSpriteMeta | null = null
  let requested = false
  let protectedBlob = ""
  let protectedToken = ""
  let generation = 0
  let abort: AbortController | undefined
  let el: HTMLDivElement | null = null
  let control: HTMLElement | null = null
  let move: ((event: MouseEvent) => void) | null = null
  let leave: (() => void) | null = null
  let lastHover: MouseEvent | null = null

  function dispose() {
    generation++
    abort?.abort()
    abort = undefined
    if (protectedBlob) URL.revokeObjectURL(protectedBlob)
    protectedBlob = ""
    protectedToken = ""
    if (control && move) control.removeEventListener("mousemove", move)
    if (control && leave) control.removeEventListener("mouseleave", leave)
    el?.remove()
    el = null
    control = null
    move = null
    leave = null
    lastHover = null
  }

  function paint(event: MouseEvent) {
    if (restricted() && protectedBlob && protectedToken !== getToken()) {
      reset()
      ensure()
      return
    }
    if (restricted() && publishedAvailable() && !requested) void load(true)
    const owner = control
    const tip = el
    if (!owner || !tip) return
    const barRect = owner.getBoundingClientRect()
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
      // A short protected video may populate fewer than all 100 cells.
      // Use the actual extraction interval instead of stretching blank cells.
      const slot = restricted() ? ratio * total / current.interval_seconds : ratio * cells
      const index = Math.min(cells - 1, Math.max(0, Math.floor(slot)))
      const col = index % current.columns
      const row = Math.floor(index / current.columns)
      tip.classList.remove("is-time-only")
      tip.style.setProperty("--ol-sprite-w", `${current.frame_width}px`)
      tip.style.setProperty("--ol-sprite-h", `${current.frame_height}px`)
      const imageUrl = restricted() ? protectedBlob : mediaSpriteUrl(itemId(), fileId())
      tip.style.backgroundImage = imageUrl ? `url(${imageUrl})` : ""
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

    const controlRect = tip.parentElement!.getBoundingClientRect()
    tip.style.bottom = `${controlRect.bottom - barRect.top + 24}px`
    const center = barRect.left - controlRect.left + ratio * barRect.width
    // 先显形再量宽度：只显示时间时尺寸由内容决定，隐藏状态下 offsetWidth 是 0。
    tip.hidden = false
    const half = (current ? current.frame_width : tip.offsetWidth) / 2
    tip.style.left = `${Math.min(controlRect.width - half, Math.max(half, center))}px`
  }

  function ensure() {
    const skin = host()?.querySelector("ol-video-skin")
    if (!skin || el) return
    const owner = skin.shadowRoot?.querySelector<HTMLElement>("media-time-slider")
    if (!owner) return
    const tip = document.createElement("div")
    tip.className = "ol-vjs-sprite is-time-only"
    tip.hidden = true
    const label = document.createElement("span")
    label.className = "ol-vjs-sprite-time"
    label.textContent = "0:00"
    tip.appendChild(label)
    skin.appendChild(tip)

    el = tip
    control = owner
    move = (event) => { lastHover = event; paint(event) }
    leave = () => {
      lastHover = null
      if (el) el.hidden = true
      // Do not retain a released authorization between protected hover sessions.
      if (restricted()) {
        generation++
        abort?.abort()
        abort = undefined
        if (protectedBlob) URL.revokeObjectURL(protectedBlob)
        protectedBlob = ""
        protectedToken = ""
        meta = null
        requested = false
        el?.style.removeProperty("background-image")
      }
    }
    owner.addEventListener("mousemove", move)
    owner.addEventListener("mouseleave", leave)
  }

  async function load(hover = false) {
    const id = itemId(), fid = fileId()
    const protectedSource = restricted()
    if (requested || !id || protectedSource && (!hover || !fid || !publishedAvailable())) return
    requested = true
    const request = ++generation
    if (!protectedSource) {
      const resp = await mediaSpriteMeta(id, fid).catch(() => null)
      if (request !== generation || id !== itemId() || fid !== fileId() || restricted()) return
      if (resp?.code === 200 && resp.data) meta = resp.data
      return
    }
    const controller = abort = new AbortController()
    const token = getToken()
    const current = () => request === generation && restricted() && publishedAvailable() &&
      id === itemId() && fid === fileId() && token === getToken()
    const path = "/api/media/items/" + id + "/sprite?file_id=" + fid
    const options: RequestInit = { redirect: "error", cache: "no-store", signal: controller.signal,
      headers: token ? { Authorization: token } : {} }
    try {
      // A protected hover needs a single authorized binary response; layout
      // metadata travels in its headers, avoiding a second expensive decode.
      const image = await fetch(path, options)
      if (!current() || !image.ok || !image.headers.get("content-type")?.toLowerCase().startsWith("image/jpeg")) return
      const m: MediaSpriteMeta = {
        url: path,
        columns: Number(image.headers.get("x-sprite-columns")),
        rows: Number(image.headers.get("x-sprite-rows")),
        frame_width: Number(image.headers.get("x-sprite-frame-width")),
        frame_height: Number(image.headers.get("x-sprite-frame-height")),
        interval_seconds: Number(image.headers.get("x-sprite-interval-seconds")),
      }
      if (m.columns !== 10 || m.rows !== 10 || m.frame_width !== 160 || m.frame_height !== 90 ||
          !Number.isFinite(m.interval_seconds) || m.interval_seconds <= 0) return
      const length = Number(image.headers.get("content-length"))
      if (Number.isFinite(length) && length > 4 * 1024 * 1024) return
      const reader = image.body?.getReader()
      if (!reader) return
      const chunks: Uint8Array<ArrayBuffer>[] = []
      let size = 0
      try {
        while (true) {
          const { done, value } = await reader.read()
          if (done) break
          size += value.length
          if (!current() || size > 4 * 1024 * 1024) { await reader.cancel(); return }
          chunks.push(new Uint8Array(value))
        }
      } finally { reader.releaseLock() }
      if (!current() || size < 5) return
      protectedBlob = URL.createObjectURL(new Blob(chunks, { type: "image/jpeg" }))
      protectedToken = token
      meta = m
      if (lastHover) paint(lastHover)
    } catch {
      // Protected preview failure falls back to time-only, not the old path.
    }
  }

  /** 换集 / 换文件：拆掉旧浮层并允许按新 itemId/fileId 重新拉元数据。 */
  function reset() {
    dispose()
    meta = null
    requested = false
  }

  return { ensure, load, reset, dispose }
}

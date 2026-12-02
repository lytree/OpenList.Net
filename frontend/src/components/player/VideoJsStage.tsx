import { defineComponent, onBeforeUnmount, onMounted, ref, watch, type PropType } from "vue"
import videojs from "video.js"
import "video.js/dist/video-js.css"
import zhCN from "video.js/dist/lang/zh-CN.json"
import { locale } from "~/i18n"
import { mediaSpriteMeta, mediaSpriteUrl, type MediaSpriteMeta } from "~/api/media"
import type { PlayerSubtitleTrack } from "./types"

/**
 * Video.js 播放舞台。
 *
 * 与 Peach 的做法一致：**本地打包固定版本的 Video.js**（不使用 CDN），
 * 由它接管 `<video>`、控制条、全屏与画中画；本组件只负责「片源 / 字幕 / 起播位置」
 * 以及与业务相关的那一层——进度上报、时间轴精灵图预览、画面旋转。
 *
 * 为什么把 `<video>` 用命令式创建而不是交给 Vue 渲染：Video.js 会原地包一层
 * `.video-js` 容器并接管子节点，Vue 的 diff 不认识这层结构；让 Vue 只拥有外层挂载点，
 * 卸载时先 `dispose()` 再移除，才不会出现「DOM 被两个框架同时改」。
 */

videojs.addLanguage("zh-CN", zhCN)

/** 倍速菜单项（与控制条内置的 PlaybackRateMenuButton 对应）。 */
export const PLAYBACK_RATES = [0.5, 0.75, 1, 1.25, 1.5, 2]

type VjsPlayer = ReturnType<typeof videojs>

/** 按地址后缀猜 MIME：签名代理地址可能没有扩展名，此时按 MP4 处理。 */
function guessType(src: string): string {
  const path = src.split("?")[0]!.toLowerCase()
  if (path.endsWith(".m3u8")) return "application/x-mpegURL"
  if (path.endsWith(".mpd")) return "application/dash+xml"
  if (path.endsWith(".webm")) return "video/webm"
  if (path.endsWith(".ogv") || path.endsWith(".ogg")) return "video/ogg"
  return "video/mp4"
}

/** 秒 → mm:ss / h:mm:ss（时间轴悬浮提示用）。 */
function formatClock(seconds: number): string {
  const total = Math.max(0, Math.floor(seconds))
  const h = Math.floor(total / 3600)
  const m = Math.floor((total % 3600) / 60)
  const s = total % 60
  const mm = String(m).padStart(2, "0")
  const ss = String(s).padStart(2, "0")
  return h > 0 ? `${h}:${mm}:${ss}` : `${mm}:${ss}`
}

export default defineComponent({
  name: "VideoJsStage",
  props: {
    src: { type: String, required: true },
    poster: { type: String, default: "" },
    /** 起播位置（秒），来自条目的 `progress_seconds`。只消费一次。 */
    startAt: { type: Number, default: 0 },
    autoplay: { type: Boolean, default: false },
    /** 画面旋转角度（0/90/180/270）。 */
    rotation: { type: Number, default: 0 },
    /** 条目 id：用于取时间轴预览精灵图（0 = 不请求）。 */
    itemId: { type: Number, default: 0 },
    rates: { type: Array as PropType<number[]>, default: () => PLAYBACK_RATES },
    /** 字幕轨道（空数组则不出现字幕按钮）。 */
    tracks: { type: Array as PropType<PlayerSubtitleTrack[]>, default: () => [] },
  },
  emits: {
    /** 元数据加载完，片长已知。 */
    loaded: (_duration: number) => true,
    /** 播放位置变化（未节流，节流由父组件负责）。 */
    progress: (_seconds: number, _duration: number) => true,
    /** 用户拖动 / 跳转。 */
    seek: () => true,
    ended: () => true,
    error: () => true,
  },
  setup(props, { emit }) {
    const hostRef = ref<HTMLDivElement | null>(null)
    let player: VjsPlayer | null = null
    let startAtConsumed = false

    // ---- 字幕轨道 ----
    // Video.js 有自己的一套 Track 类型（不是 lib.dom 的 HTMLTrackElement）。
    let remoteTracks: Array<ReturnType<VjsPlayer["addRemoteTextTrack"]>> = []

    function syncTracks() {
      const p = player
      if (!p) return
      for (const track of remoteTracks) {
        try {
          p.removeRemoteTextTrack(track)
        } catch {
          // 已被 Video.js 清理过的轨道再删会抛错，忽略即可
        }
      }
      remoteTracks = []
      for (const track of props.tracks) {
        remoteTracks.push(
          p.addRemoteTextTrack(
            {
              kind: "subtitles",
              src: track.src,
              srclang: track.lang || "und",
              label: track.label,
              default: false,
            },
            false,
          ),
        )
      }
    }

    // ---- 时间轴精灵图预览 ----
    let spriteMeta: MediaSpriteMeta | null = null
    let spriteRequested = false
    let spriteEl: HTMLDivElement | null = null
    let spriteControl: HTMLElement | null = null
    let spriteMove: ((event: MouseEvent) => void) | null = null
    let spriteLeave: (() => void) | null = null

    function durationOf(): number {
      const value = player?.duration() ?? 0
      return Number.isFinite(value) && value > 0 ? value : 0
    }

    function disposeSprite() {
      if (spriteControl && spriteMove) spriteControl.removeEventListener("mousemove", spriteMove)
      if (spriteControl && spriteLeave) spriteControl.removeEventListener("mouseleave", spriteLeave)
      spriteEl?.remove()
      spriteEl = null
      spriteControl = null
      spriteMove = null
      spriteLeave = null
    }

    function paintSprite(event: MouseEvent) {
      const control = spriteControl
      const el = spriteEl
      if (!control || !el) return
      const bar = control.querySelector(".vjs-progress-holder") as HTMLElement | null
      if (!bar) return
      const barRect = bar.getBoundingClientRect()
      if (barRect.width <= 0) return
      const total = durationOf()
      if (total <= 0) {
        el.hidden = true
        return
      }
      const ratio = Math.min(1, Math.max(0, (event.clientX - barRect.left) / barRect.width))
      const meta = spriteMeta
      const label = el.querySelector(".ol-vjs-sprite-time")
      if (label) label.textContent = formatClock(ratio * total)

      if (meta) {
        const cells = meta.columns * meta.rows
        const index = Math.min(cells - 1, Math.max(0, Math.floor(ratio * cells)))
        const col = index % meta.columns
        const row = Math.floor(index / meta.columns)
        el.classList.remove("is-time-only")
        el.style.setProperty("--ol-sprite-w", `${meta.frame_width}px`)
        el.style.setProperty("--ol-sprite-h", `${meta.frame_height}px`)
        el.style.backgroundImage = `url(${mediaSpriteUrl(props.itemId)})`
        el.style.backgroundSize = `${meta.frame_width * meta.columns}px ${meta.frame_height * meta.rows}px`
        el.style.backgroundPosition = `-${col * meta.frame_width}px -${row * meta.frame_height}px`
      } else {
        // 没有精灵图（例如后端没装 ffmpeg）时退化成「只显示时间」的小标签，
        // 至少不让悬停进度条毫无反馈。
        el.classList.add("is-time-only")
        el.style.removeProperty("--ol-sprite-w")
        el.style.removeProperty("--ol-sprite-h")
        el.style.removeProperty("background-image")
        el.style.removeProperty("background-size")
        el.style.removeProperty("background-position")
      }

      const controlRect = control.getBoundingClientRect()
      const center = barRect.left - controlRect.left + ratio * barRect.width
      // 先显形再量宽度：只显示时间时尺寸由内容决定，隐藏状态下 offsetWidth 是 0。
      el.hidden = false
      const half = (meta ? meta.frame_width : el.offsetWidth) / 2
      el.style.left = `${Math.min(controlRect.width - half, Math.max(half, center))}px`
    }

    function ensureSprite() {
      const p = player
      if (!p || spriteEl) return
      const control = p.el()?.querySelector(".vjs-progress-control") as HTMLElement | null
      if (!control) return
      const el = document.createElement("div")
      el.className = "ol-vjs-sprite is-time-only"
      el.hidden = true
      const label = document.createElement("span")
      label.className = "ol-vjs-sprite-time"
      label.textContent = "0:00"
      el.appendChild(label)
      control.appendChild(el)

      spriteEl = el
      spriteControl = control
      spriteMove = (event) => paintSprite(event)
      spriteLeave = () => {
        if (spriteEl) spriteEl.hidden = true
      }
      control.addEventListener("mousemove", spriteMove)
      control.addEventListener("mouseleave", spriteLeave)
    }

    async function loadSprite() {
      if (spriteRequested || !props.itemId) return
      spriteRequested = true
      const resp = await mediaSpriteMeta(props.itemId)
      if (resp.code === 200 && resp.data) spriteMeta = resp.data
    }

    // ---- 画面旋转 ----
    function techElement(): HTMLElement | null {
      return (player?.el()?.querySelector("video.vjs-tech") as HTMLElement | null) ?? null
    }

    function applyRotation() {
      const root = player?.el()
      const video = techElement()
      if (!root || !video) return
      video.style.removeProperty("width")
      video.style.removeProperty("height")
      video.style.removeProperty("position")
      video.style.removeProperty("left")
      video.style.removeProperty("top")
      video.style.removeProperty("transform")
      video.style.removeProperty("object-fit")
      if (!props.rotation) return
      video.style.objectFit = "contain"
      if (props.rotation % 180 !== 0) {
        // 竖转时画面宽高互换，再居中旋转，避免被播放器容器裁掉。
        const width = root.clientWidth
        const height = root.clientHeight
        if (width > 0 && height > 0) {
          video.style.width = `${height}px`
          video.style.height = `${width}px`
          video.style.position = "absolute"
          video.style.left = "50%"
          video.style.top = "50%"
          video.style.transform = `translate(-50%, -50%) rotate(${props.rotation}deg)`
        }
      } else {
        video.style.transform = `rotate(${props.rotation}deg)`
      }
    }

    let resizeObserver: ResizeObserver | null = null

    // ---- 播放器生命周期 ----
    onMounted(() => {
      const host = hostRef.value
      if (!host) return

      const video = document.createElement("video")
      video.className = "video-js vjs-big-play-centered"
      video.setAttribute("playsinline", "")
      host.appendChild(video)

      player = videojs(video, {
        controls: true,
        preload: "metadata",
        autoplay: props.autoplay,
        poster: props.poster || undefined,
        language: locale.value === "zh" ? "zh-CN" : "en",
        playbackRates: props.rates,
        controlBar: {
          pictureInPictureToggle: true,
          // 进度条悬停提示由本组件的精灵图预览接管（没有精灵图时退化成时间标签），
          // 关掉 Video.js 自带的时间气泡，避免两层提示叠在一起。
          progressControl: {
            seekBar: {
              mouseTimeDisplay: false,
              playProgressBar: { timeTooltip: false },
            },
          },
        },
        sources: [{ src: props.src, type: guessType(props.src) }],
      })
      const p = player

      // Video.js 初始化时会把原生 video 的 className 重置为 `vjs-tech`，
      // 所以 `ol-mediaplayer-video` 这个稳定标记要等它建好之后补回去
      //（e2e 用它判断播放器已挂载，并在该元素上 seek）。
      const markTech = () => {
        p.el()?.querySelector("video.vjs-tech")?.classList.add("ol-mediaplayer-video")
      }
      markTech()

      p.ready(() => {
        if (player !== p) return
        markTech()
        syncTracks()
        ensureSprite()
        applyRotation()
        resizeObserver = new ResizeObserver(() => applyRotation())
        resizeObserver.observe(p.el())
      })

      p.on("loadedmetadata", () => {
        if (player !== p) return
        const length = durationOf()
        if (length > 0) emit("loaded", length)
        if (!startAtConsumed) {
          // 只有「上次看到一半」才续播：太靠前（<5s）或已经接近结尾（<10s）都从头开始。
          if (props.startAt > 5 && length > 0 && props.startAt < length - 10) {
            try {
              p.currentTime(props.startAt)
            } catch {
              // 元数据刚到位时个别浏览器会拒绝 seek，忽略即可
            }
          }
          startAtConsumed = true
        }
        void loadSprite()
        applyRotation()
      })

      p.on("timeupdate", () => {
        if (player !== p) return
        const seconds = p.currentTime() ?? 0
        if (!seconds) return
        emit("progress", seconds, durationOf())
      })

      p.on("seeking", () => {
        if (player === p) emit("seek")
      })
      p.on("ended", () => {
        if (player === p) emit("ended")
      })
      p.on("error", () => {
        if (player === p && p.error()) emit("error")
      })
      p.on("fullscreenchange", applyRotation)
    })

    watch(
      () => props.src,
      (src) => {
        const p = player
        if (!p) return
        startAtConsumed = false
        disposeSprite()
        spriteMeta = null
        spriteRequested = false
        p.src({ src, type: guessType(src) })
        p.poster(props.poster || "")
        syncTracks()
        ensureSprite()
        void loadSprite()
        applyRotation()
      },
    )

    watch(
      () => props.poster,
      (poster) => {
        player?.poster(poster || "")
      },
    )

    watch(
      () => props.tracks,
      () => syncTracks(),
      { deep: true },
    )

    watch(
      () => props.itemId,
      () => {
        disposeSprite()
        spriteMeta = null
        spriteRequested = false
        ensureSprite()
        void loadSprite()
      },
    )

    watch(
      () => props.rotation,
      () => applyRotation(),
    )

    watch(locale, (next) => {
      player?.language(next === "zh" ? "zh-CN" : "en")
    })

    onBeforeUnmount(() => {
      disposeSprite()
      resizeObserver?.disconnect()
      resizeObserver = null
      const p = player
      player = null
      if (!p) return
      // dispose 之后就取不到播放位置了：离开前把最后一秒交给父组件。
      const seconds = p.currentTime() || 0
      const length = durationOf()
      try {
        p.dispose()
      } catch {
        // 已经销毁过（例如父级先卸载了宿主节点）时忽略
      }
      if (seconds > 0) emit("progress", seconds, length)
    })

    return () => <div ref={hostRef} class="ol-vjs-host" />
  },
})

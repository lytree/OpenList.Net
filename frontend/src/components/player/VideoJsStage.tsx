import { usePlaybackTools } from "./usePlaybackTools"
import {
  computed,
  defineComponent,
  onBeforeUnmount,
  onMounted,
  ref,
  watch,
  type PropType,
} from "vue"
import videojs from "video.js"
import "video.js/dist/video-js.css"
import "~/styles/player.scss"
import zhCN from "video.js/dist/lang/zh-CN.json"
import { locale, t } from "~/i18n"
import { hasBlockingOverlay, isTypingTarget } from "~/composables/useShortcuts"
import {
  mediaDanmakuRawUrl,
  mediaFetchBiliDanmaku,
  mediaSaveBiliDanmaku,
  mediaSpriteMeta,
  mediaSpriteUrl,
  type MediaSpriteMeta,
} from "~/api/media"
import { parseDanmaku } from "./danmaku/parse"
import { danmakuSettings, resetDanmakuSettings } from "./danmaku/settings"
import type { DanmakuItem } from "./danmaku/types"
import DanmakuLayer from "./DanmakuLayer"
import { CONTROL_BAR_CHILDREN, installPlayerSkin } from "./skin"
import type { PlayerSubtitleTrack } from "./types"
import { resolveVideo, type VideoQualityOption, type VideoQualitiesData } from "~/api/fs"

/**
 * Video.js 播放舞台。
 *
 * 与 Peach 的做法一致：**本地打包固定版本的 Video.js**（不使用 CDN），
 * 由它接管解码、控制条、字幕与倍速。本组件负责三件事：
 *
 * 1. **外壳**：Vue 拥有 `.ol-vjs-fit`，Video.js 只拥有里面的 `.ol-vjs-mount` ——
 *    两层分开才不会出现「DOM 被两个框架同时改」。
 * 2. **弹幕**：一块盖在画面上的 Canvas（`DanmakuLayer`），与播放内核解耦，
 *    数据来自父组件（本地文件）与组件自己的在线拉取。
 * 3. **全屏归属**：全屏请求发给 `.ol-vjs-host` 而不是 `player.el()` —— 否则弹幕
 *    画布不在全屏元素里，一进全屏就消失。原生 `fullscreenToggle` 因此被移除，
 *    换成本文件注册的 `OlFullscreenToggle`（它只抛事件，真正的调用在这里）。
 *
 * 为什么 `<video>` 仍然命令式创建：Video.js 会原地包一层 `.video-js` 并接管子节点，
 * Vue 的 diff 不认识这层结构；卸载时先 `dispose()` 再移除才安全。
 */

videojs.addLanguage("zh-CN", zhCN)
installPlayerSkin(videojs)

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
    /** 条目 id：取时间轴精灵图；>0 才有「拉取并保存弹幕」的能力。 */
    fileId: { type: Number, default: 0 },
    itemId: { type: Number, default: 0 },
    /** 正在播的文件 VFS 路径：弹幕落盘时按它取名。 */
    filePath: { type: String, default: "" },
    rates: { type: Array as PropType<number[]>, default: () => PLAYBACK_RATES },
    /** 字幕轨道（空数组则不出现字幕按钮）。 */
    tracks: { type: Array as PropType<PlayerSubtitleTrack[]>, default: () => [] },
    /** 父组件解析好的弹幕（本地文件）；在线拉取的结果在组件内部另存一份。 */
    danmaku: { type: Array as PropType<DanmakuItem[]>, default: () => [] },
    /** 是否处于宽屏（剧院）模式：宽屏按钮据此高亮，状态由父组件持有。 */
    theater: { type: Boolean, default: false },
    /**
     * 快捷键是否整页生效。
     * 默认只在鼠标悬停或外壳持有焦点时接管键盘（避免抢页面输入的默认行为）；
     * 文件预览页里播放器独占主内容区，传 true 才能「打开就能用键盘」。
     */
    shortcutsGlobal: { type: Boolean, default: false },
    /** 选集导航：没有上/下一集时对应按钮置灰。 */
    hasPrev: { type: Boolean, default: false },
    hasNext: { type: Boolean, default: false },
    /**
     * 外部触发的一次重新加载（点「重试」时递增）。
     * 用计数器而不是布尔：同一次换源可能连续重试多次，每次都要生效。
     */
    reloadKey: { type: Number, default: 0 },
  },
  emits: {
    /** 元数据加载完，片长已知。 */
    loaded: (_duration: number) => true,
    /** 播放位置变化（未节流，节流由父组件负责）。 */
    progress: (_seconds: number, _duration: number) => true,
    /** 用户拖动 / 跳转。 */
    seek: () => true,
    paused: (_seconds: number) => true,
    progressResume: () => true,
    ended: () => true,
    /** 所有恢复手段都失败：参数是最接近的原因文本（可能为空）。 */
    error: (_reason: string) => true,
    /** 某档清晰度播不了，已自动退回原画（参数是失败的档位 id）。 */
    qualityFallback: (_qualityId: string) => true,
    /** 请求切换宽屏；真正的状态写回由父组件完成。 */
    theaterChange: (_open: boolean) => true,
    /** 弹幕已落盘（参数是 VFS 路径），父组件据此刷新本地弹幕清单。 */
    danmakuSaved: (_path: string) => true,
    /** 控制条里的上一集 / 下一集。 */
    prev: () => true,
    next: () => true,
  },
  setup(props, { emit }) {
    const hostRef = ref<HTMLDivElement | null>(null)
    const mountRef = ref<HTMLDivElement | null>(null)

    let player: VjsPlayer | null = null
    let startAtConsumed = false

    // ---- 清晰度（按需转码）与换源恢复 --------------------------------------
    /** 当前文件可用的转码档位；空数组表示不渲染清晰度入口（云盘 / 挂载关闭 / 无 ffmpeg）。 */
    const probe = ref<VideoQualitiesData["probe"]>()
    const audioIndex = ref(0)
    const burnIndex = ref(-1)
    const suggested = ref("original")
    const qualities = ref<VideoQualityOption[]>([])
    /** 当前播放档位：<c>original</c> 表示直接播原文件。 */
    const qualityId = ref("original")
    const qualityOpen = ref(false)
    /** 请求序号：切集很快时丢弃上一集的迟到响应。 */
    let qualityRequest = 0

    /**
     * 换源重试预算（毫秒）：第一档给网络抖动 / 分片临时 5xx，第二档给「刚才那一下太急」。
     * 两次都失败才认为这一档不可用 —— 而不是让用户看到一个已经死掉的播放器。
     */
    const SWITCH_RETRY_DELAYS = [600, 1800]

    /**
     * 一次换源的上下文。
     *
     * 每次换源 `switchSeq` 递增，之后所有异步回调（loadedmetadata / error / 定时重试）
     * 都先比对序号 —— 连续快速切档、暂停中切档、换集时旧请求迟到，全靠这一条丢弃。
     */
    interface SwitchContext {
      seq: number
      qualityId: string
      /** 换源前的位置（秒）；0 表示从头（切集）。 */
      restore: number
      /** 换源前是否在播；恢复后据此决定要不要自动播。 */
      wasPlaying: boolean
      /** 换源前的倍速：Video.js 换 src 不会保留它。 */
      rate: number
      /** 已重试次数。 */
      attempt: number
    }

    let switchSeq = 0
    let active: SwitchContext = {
      seq: 0,
      qualityId: "original",
      restore: 0,
      wasPlaying: false,
      rate: 1,
      attempt: 0,
    }

    function requestPlay(p: VjsPlayer) {
      void p.play()?.catch((error: unknown) => {
        if ((error as { name?: string })?.name === "NotAllowedError" && !p.muted()) {
          p.muted(true)
          void p.play()?.catch(() => undefined)
        }
      })
    }

    async function loadQualities() {
      const path = props.filePath
      const ticket = ++qualityRequest
      probe.value = undefined
      audioIndex.value = 0
      burnIndex.value = -1
      if (!path || props.src.includes("/api/media/items/")) {
        qualities.value = []
        syncControlStates()
        return
      }
      const resp = await resolveVideo(path, props.itemId, props.fileId)
      if (ticket !== qualityRequest) return
      probe.value = resp.code === 200 ? resp.data?.probe : undefined
      suggested.value = resp.data?.mode ?? "original"
      syncTracks()
      const preferred = localStorage.getItem("media.audioLanguage")
      audioIndex.value = probe.value?.audio.find(a => preferred && a.language === preferred)?.index ?? 0
      qualities.value = resp.code === 200 && resp.data?.enabled ? (resp.data?.qualities ?? []) : []
      syncControlStates()
    }

    /** 当前档位的显示名（原画 / 1080P），用于控制条按钮。 */
    function qualityLabel(): string {
      if (qualityId.value === "audio" || qualityId.value === "remux") return "MP4"
      if (qualityId.value === "auto") return t("media.auto_quality")
      if (qualityId.value === "original") return t("media.quality_original")
      return qualities.value.find((entry) => entry.id === qualityId.value)?.label ?? "HD"
    }

    /** 把原文件地址改写成 HLS 地址（保留签名等全部 query）。 */
    function qualitySrc(id: string): string {
      if (id === "original") return props.src
      const url = new URL(props.src, location.origin)
      if (id === "audio" || id === "remux") {
        url.searchParams.set("type", id)
        url.searchParams.set("track", String(audioIndex.value))
        return url.toString()
      }
      url.searchParams.set("type", "hls")
      url.searchParams.set("q", id)
      url.searchParams.set("audio", String(audioIndex.value))
      if (burnIndex.value >= 0) url.searchParams.set("burn", String(burnIndex.value))
      url.searchParams.delete("seg")
      return url.origin === location.origin ? `${url.pathname}${url.search}` : url.toString()
    }

    /** 第 `attempt` 次尝试的地址：重试时加 nonce，避免浏览器 / 中间层复用上一次的失败结果。 */
    function sourceFor(id: string, attempt: number): string {
      const base = id === "original" ? props.src : qualitySrc(id)
      if (attempt <= 0) return base
      const url = new URL(base, location.origin)
      url.searchParams.set("_r", String(attempt))
      return url.origin === location.origin ? `${url.pathname}${url.search}` : url.toString()
    }

    function typeFor(id: string): string {
      if (id === "audio" || id === "remux") return "video/mp4"
      return id === "original" ? guessType(props.src) : "application/x-mpegURL"
    }

    /**
     * 换源：记住位置 / 播放态 / 倍速 → 换地址 → 元数据到位后恢复。
     *
     * 换源走 Video.js 自己的 `src()`，**不重建播放器外壳**（全屏、宽屏、弹幕画布都保持不变）。
     * `consumeStart` 决定父组件传下来的续播位置要不要消费：手动换档要「保留当前位置」，
     * 切集则要「消费新的 startAt」。
     */
    function switchSource(
      id: string,
      options: { time?: number; play?: boolean; consumeStart?: boolean } = {},
    ) {
      const p = player
      if (!p) return
      const seq = ++switchSeq
      const restore = options.time ?? p.currentTime() ?? 0
      active = {
        seq,
        qualityId: id,
        restore: restore > 0 ? restore : 0,
        wasPlaying: options.play ?? !p.paused(),
        rate: p.playbackRate() ?? 1,
        attempt: 0,
      }
      if (options.consumeStart) startAtConsumed = true
      loadSource(active)
    }

    /** 按当前上下文发一次请求；失败与否交给 `onSourceError` 决定重试还是降级。 */
    function loadSource(context: SwitchContext) {
      const p = player
      if (!p) return
      const seq = context.seq
      p.src({ src: sourceFor(context.qualityId, context.attempt), type: typeFor(context.qualityId) })
      p.one("loadedmetadata", () => {
        if (seq !== switchSeq) return
        if (context.restore > 0) {
          try {
            p.currentTime(context.restore)
          } catch {
            // 元数据刚到位时个别浏览器会拒绝 seek，忽略即可
          }
        }
        p.playbackRate(context.rate)
        if (context.wasPlaying) requestPlay(p)
      })
    }

    /**
     * 源出错：同一档按预算重试 → 仍失败则退回原画（上一可用档）→ 最后才报错。
     * 全程不销毁外壳，用户不会因为一次换源失败被赶出播放器。
     */
    function onSourceError(seq: number) {
      const p = player
      if (!p || seq !== switchSeq) return
      const context = active

      if (context.attempt < SWITCH_RETRY_DELAYS.length) {
        const delay = SWITCH_RETRY_DELAYS[context.attempt] ?? 0
        context.attempt += 1
        // 出错后 tech 可能已经把当前位置重置为 0：保留出错前更靠后的那个位置
        context.restore = Math.max(context.restore, p.currentTime() || 0)
        window.setTimeout(() => {
          if (seq === switchSeq) loadSource(context)
        }, delay)
        return
      }

      if (context.qualityId !== "original") {
        const failed = context.qualityId
        qualityId.value = "original"
        qualityOpen.value = false
        syncControlStates()
        emit("qualityFallback", failed)
        switchSource("original", {
          time: context.restore,
          play: context.wasPlaying,
          consumeStart: true,
        })
        return
      }

      if (context.qualityId === "original" && suggested.value !== "original" && qualities.value.length) {
        const mode = suggested.value
        suggested.value = "original"
        applyQuality(mode)
        return
      }
      emit("error", p.error()?.message ?? "")
    }

    /** 切清晰度：换源后回到同一秒继续播；同档重复点不动作。 */
    function applyQuality(id: string) {
      const p = player
      if (!p) return
      qualityOpen.value = false
      if (id === qualityId.value) return
      qualityId.value = id
      syncControlStates()
      switchSource(id, { consumeStart: true })
    }

    /** 外部「重试」：按当前档位重新加载，位置与播放态保持。 */
    function reloadSource() {
      const p = player
      if (!p) return
      switchSource(qualityId.value, {
        // 出错后 tech 的 currentTime 可能已经是 0：退回父组件给的续播位置，
        // 免得「点重试」变成「从头再看一遍」。
        time: p.currentTime() || props.startAt || 0,
        play: !p.paused(),
        consumeStart: true,
      })
    }

    // ---- 弹幕 ------------------------------------------------------------
    /** 在线拉取到、还没落盘的弹幕（落盘后父组件会用同一份内容刷新 props）。 */
    const onlineDanmaku = ref<DanmakuItem[]>([])
    const panelOpen = ref(false)
    const pullInput = ref("")
    const pullBusy = ref(false)
    const pullMessage = ref("")
    const pullError = ref("")

    /**
     * 合并本地文件与在线拉取两路来源，并按 (时间, 模式, 文本) 去重：
     * 「拉取并保存」之后父组件会把落盘的文件读回来放进 props，与在线那份完全重复，
     * 不去重就会同一句话叠两层。
     */
    const tools = usePlaybackTools(techVideo, () => props.fileId ? "file." + props.fileId : props.filePath,
      () => remoteTracks.map(el => (el as unknown as { track?: TextTrack }).track).filter((track): track is TextTrack => !!track), () => emit("ended"))

    const danmakuItems = computed<DanmakuItem[]>(() => {
      const seen = new Set<string>()
      const merged: DanmakuItem[] = []
      const blocked = tools.blocked.value.split(/[,，]/).map(word => word.trim()).filter(Boolean)
      for (const item of [...props.danmaku, ...onlineDanmaku.value]) {
        if (blocked.some(word => item.text.includes(word))) continue
        const key = `${item.time.toFixed(2)}|${item.mode}|${item.text}`
        if (seen.has(key)) continue
        seen.add(key)
        merged.push(item)
      }
      return merged.sort((a, b) => a.time - b.time)
    })

    /** 当前播放时间：直接读 tech 元素，浏览器逐帧更新，不需要插值。 */
    function techVideo(): HTMLVideoElement | null {
      return (player?.el()?.querySelector("video.vjs-tech") as HTMLVideoElement | null) ?? null
    }

    function currentTimeSeconds(): number {
      return techVideo()?.currentTime ?? 0
    }

    async function pullOnline(save: boolean) {
      const input = pullInput.value.trim()
      if (!input || pullBusy.value) return
      if (save && props.itemId <= 0) {
        pullError.value = t("global.danmaku_need_media")
        return
      }

      pullBusy.value = true
      pullError.value = ""
      pullMessage.value = ""
      try {
        if (save) {
          const saved = await mediaSaveBiliDanmaku(props.itemId, input, 1, props.filePath)
          if (saved.code !== 200 || !saved.data) {
            throw new Error(saved.message || t("global.danmaku_pull_failed"))
          }
          // 服务端已落盘，沿同一条读取路径取回文本 —— 「刚存的」与「下次自动读的」完全一致
          const raw = await fetch(mediaDanmakuRawUrl(props.itemId, saved.data))
          if (!raw.ok) throw new Error(t("global.danmaku_pull_failed"))
          onlineDanmaku.value = parseDanmaku(await raw.text())
          pullMessage.value = t("global.danmaku_saved")
          emit("danmakuSaved", saved.data)
        } else {
          const resp = await mediaFetchBiliDanmaku(input, 1)
          if (resp.code !== 200 || typeof resp.data !== "string") {
            throw new Error(resp.message || t("global.danmaku_pull_failed"))
          }
          onlineDanmaku.value = parseDanmaku(resp.data)
        }

        if (onlineDanmaku.value.length === 0) {
          pullError.value = t("global.danmaku_empty")
          return
        }
        // 拉到东西就打开弹幕，省得用户还要再点一次「弹」
        danmakuSettings.enabled = true
        if (!save) {
          pullMessage.value = t("global.danmaku_pulled", { count: onlineDanmaku.value.length })
          panelOpen.value = false
        }
      } catch (error) {
        pullError.value = error instanceof Error ? error.message : t("global.danmaku_pull_failed")
      } finally {
        pullBusy.value = false
      }
    }

    // ---- 字幕轨道 --------------------------------------------------------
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
      const embedded = (probe.value?.subtitles || []).filter(sub => ["ass", "ssa", "subrip", "webvtt", "mov_text"].includes(sub.codec))
        .map(sub => {
          const url = new URL(props.src, location.origin)
          url.searchParams.set("type", "vtt")
          url.searchParams.set("track", String(sub.index))
          return { src: url.toString(), lang: sub.language, label: sub.title || sub.language || "#" + (sub.index + 1) }
        })
      for (const track of [...props.tracks, ...embedded]) {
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
        el.style.backgroundImage = `url(${mediaSpriteUrl(props.itemId, props.fileId)})`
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
      const { itemId, fileId } = props
      const resp = await mediaSpriteMeta(itemId, fileId)
      if (itemId !== props.itemId || fileId !== props.fileId) return
      if (resp.code === 200 && resp.data) spriteMeta = resp.data
    }

    // ---- 画面旋转 ----
    function applyRotation() {
      const root = player?.el()
      const video = techVideo()
      if (!root || !video) return
      video.style.removeProperty("width")
      video.style.removeProperty("height")
      video.style.removeProperty("position")
      video.style.removeProperty("left")
      video.style.removeProperty("top")
      video.style.removeProperty("transform")
      video.style.objectFit = tools.fit.value
      video.style.scale = tools.mirror.value ? "-1 1" : "1"
      if (!props.rotation) return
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

    watch([tools.fit, tools.mirror], applyRotation)
    let resizeObserver: ResizeObserver | null = null

    // ---- 全屏 / 宽屏 ------------------------------------------------------
    /**
     * 全屏对象是外壳而不是 `player.el()`：弹幕画布是外壳的子节点，只有外壳全屏它才会跟着进。
     * iOS 上普通元素不支持 Fullscreen API（只有 video 元素可以），这时退回 Video.js
     * 自己的实现 —— 宁可没有弹幕也不能没全屏。
     */
    function toggleFullscreen() {
      const shell = hostRef.value
      const p = player
      if (!p) return
      if (document.fullscreenElement) {
        void Promise.resolve(document.exitFullscreen?.()).catch(() => undefined)
        return
      }
      if (shell && typeof shell.requestFullscreen === "function") {
        void shell.requestFullscreen().catch(() => {
          p.requestFullscreen()
        })
        return
      }
      p.requestFullscreen()
    }

    function isShellFullscreen(): boolean {
      return Boolean(hostRef.value) && document.fullscreenElement === hostRef.value
    }

    const controlRefs: {
      danmaku?: { syncState: (on: boolean) => void }
      theater?: { syncActive: (on: boolean) => void }
      fullscreen?: { syncActive: (on: boolean) => void }
      prev?: { syncAvailable: (available: boolean) => void }
      next?: { syncAvailable: (available: boolean) => void }
      quality?: { syncAvailable: (available: boolean) => void; syncLabel: (text: string) => void }
    } = {}

    function syncControlStates() {
      controlRefs.danmaku?.syncState(danmakuSettings.enabled)
      controlRefs.theater?.syncActive(props.theater)
      controlRefs.fullscreen?.syncActive(isShellFullscreen())
      controlRefs.prev?.syncAvailable(props.hasPrev)
      controlRefs.next?.syncAvailable(props.hasNext)
      controlRefs.quality?.syncAvailable(qualities.value.length > 0)
      controlRefs.quality?.syncLabel(qualityLabel())
    }

    function onFullscreenChange() {
      syncControlStates()
      applyRotation()
    }

    // ---- 快捷键 ----------------------------------------------------------
    /** 鼠标是否停在播放器上：只有这时才接管键盘，避免抢页面的输入。 */
    const hovering = ref(false)

    /**
     * 快捷键的生效范围：整页生效（`shortcutsGlobal`）、鼠标停在画面上，
     * 或播放器外壳（点过画面后）仍持有焦点。
     * 焦点一离开就还给页面，`shortcutsGlobal` 的场景没有这条限制。
     */
    function shortcutActive(): boolean {
      if (props.shortcutsGlobal || hovering.value) return true
      const host = hostRef.value
      return Boolean(host && document.activeElement && host.contains(document.activeElement))
    }

    function onKeydown(event: KeyboardEvent) {
      const p = player
      if (!p || !shortcutActive()) return
      // 正在输入 / 弹窗打开时让位（整页生效的场景尤其需要这一条）
      if (isTypingTarget(event.target) || hasBlockingOverlay()) return
      if (!SHORTCUT_KEYS.has(event.key)) return

      switch (event.key) {
        case " ":
        case "Spacebar":
          event.preventDefault()
          if (p.paused()) void p.play()
          else p.pause()
          return
        case "ArrowLeft":
          if (event.shiftKey) {
            // Shift+←/→：上一集 / 下一集（与文件预览、媒体详情页的切集按钮同义）
            event.preventDefault()
            if (props.hasPrev) emit("prev")
            return
          }
          event.preventDefault()
          p.currentTime(Math.max(0, (p.currentTime() ?? 0) - 5))
          return
        case "ArrowRight": {
          if (event.shiftKey) {
            event.preventDefault()
            if (props.hasNext) emit("next")
            return
          }
          event.preventDefault()
          const limit = durationOf() || Number.MAX_SAFE_INTEGER
          p.currentTime(Math.min(limit, (p.currentTime() ?? 0) + 5))
          return
        }
        case "ArrowUp":
          event.preventDefault()
          p.volume(Math.min(1, (p.volume() ?? 1) + 0.1))
          return
        case "ArrowDown":
          event.preventDefault()
          p.volume(Math.max(0, (p.volume() ?? 1) - 0.1))
          return
        case "m":
        case "M":
          event.preventDefault()
          p.muted(!p.muted())
          return
        case "f":
        case "F":
          event.preventDefault()
          toggleFullscreen()
          return
        case "d":
        case "D":
          event.preventDefault()
          danmakuSettings.enabled = !danmakuSettings.enabled
          return
        case "[":
        case "]": {
          // 倍速档位循环（与菜单同一份列表）
          event.preventDefault()
          const rates = props.rates.length > 0 ? props.rates : PLAYBACK_RATES
          const current = p.playbackRate() ?? 1
          const index = rates.indexOf(current)
          const next =
            event.key === "]"
              ? Math.min(rates.length - 1, index + 1)
              : Math.max(0, (index < 0 ? 2 : index) - 1)
          p.playbackRate(rates[next] ?? 1)
          return
        }
        default:
          return
      }
    }

    // ---- 播放器生命周期 ----
    onMounted(() => {
      const mount = mountRef.value
      if (!mount) return

      const video = document.createElement("video")
      video.className = "video-js vjs-big-play-centered"
      video.setAttribute("playsinline", "")
      mount.appendChild(video)

      player = videojs(video, {
        controls: true,
        preload: "metadata",
        autoplay: props.autoplay,
        poster: props.poster || undefined,
        language: locale.value === "zh" ? "zh-CN" : "en",
        playbackRates: props.rates,
        // 3 秒无操作收起控制条（B 站的手感）：Video.js 用 vjs-user-inactive 实现，
        // 默认是 2s，调长一点更像播放器而不是网页控件。
        inactivityTimeout: 3000,
        // 单击/双击都由本组件处理：Video.js 的双击全屏对象是 player.el()，
        // 那里没有弹幕画布；而且它的单击在双击时会触发两次（暂停又播放）。
        userActions: { click: false, doubleClick: false },
        controlBar: {
          children: CONTROL_BAR_CHILDREN,
          // 音量滑杆做成图标上方弹出的竖排浮层（B 站手感），不要横向撑开挤动其他按钮。
          volumePanel: { inline: false },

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

        const bar = p.getChild("controlBar") as unknown as { getChild: (name: string) => unknown } | null
        controlRefs.danmaku = bar?.getChild("OlDanmakuToggle") as typeof controlRefs.danmaku
        controlRefs.theater = bar?.getChild("OlTheaterToggle") as typeof controlRefs.theater
        controlRefs.fullscreen = bar?.getChild("OlFullscreenToggle") as typeof controlRefs.fullscreen
        controlRefs.prev = bar?.getChild("OlPrevToggle") as typeof controlRefs.prev
        controlRefs.next = bar?.getChild("OlNextToggle") as typeof controlRefs.next
        controlRefs.quality = bar?.getChild("OlQualityToggle") as typeof controlRefs.quality
        syncControlStates()

        resizeObserver = new ResizeObserver(() => applyRotation())
        resizeObserver.observe(p.el())
        void loadQualities()
        if (props.autoplay) requestPlay(p)
      })

      // 三个自定义按钮只抛意图，状态全在 Vue 这一侧
      p.on("oldanmaku:toggle", () => {
        danmakuSettings.enabled = !danmakuSettings.enabled
      })
      p.on("oltheater:toggle", () => emit("theaterChange", !props.theater))
      p.on("olfullscreen:toggle", () => toggleFullscreen())
      p.on("olprev:click", () => {
        if (props.hasPrev) emit("prev")
      })
      p.on("olnext:click", () => {
        if (props.hasNext) emit("next")
      })
      p.on("oldanmaku:settings", () => {
        panelOpen.value = !panelOpen.value
      })
      p.on("olquality:toggle", () => {
        if (qualities.value.length > 0) qualityOpen.value = !qualityOpen.value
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

      const volume = localStorage.getItem("media.volume")
      if (volume != null && Number(volume) >= 0 && Number(volume) <= 1) p.volume(Number(volume))
      p.on("volumechange", () => localStorage.setItem("media.volume", String(p.volume() ?? 1)))
      p.on("ratechange", () => {
        if (player === p && !p.error()) localStorage.setItem("ol.playback.rate", String(p.playbackRate()))
      })
      p.on("loadedmetadata", () => {
        const rate = Number(localStorage.getItem("ol.playback.rate"))
        if (rate > 0 && props.rates.includes(rate)) p.playbackRate(rate)
      })
      p.on("timeupdate", () => {
        if (player !== p) return
        tools.tick()
        const seconds = p.currentTime() ?? 0
        if (!seconds) return
        emit("progress", seconds, durationOf())
      })

      p.on("seeking", () => {
        if (player === p) emit("seek")
      })
      p.on("pause", () => {
        if (player === p && !p.ended() && (p.currentTime() || 0) > 0) emit("paused", p.currentTime() || 0)
      })
      p.on("playing", () => emit("progressResume"))
      p.on("ended", () => {
        if (player === p) emit("ended")
      })
      p.on("error", () => {
        // 初次加载产生的 error 也走同一条恢复链路：重试 → 降级 → 报错。
        if (player === p) onSourceError(switchSeq)
      })
      p.on("fullscreenchange", onFullscreenChange)

      document.addEventListener("fullscreenchange", onFullscreenChange)
      document.addEventListener("keydown", onKeydown)
    })

    watch(
      () => props.src,
      () => {
        const p = player
        if (!p) return
        startAtConsumed = false
        const video = techVideo()
        if (video) video.loop = false
        disposeSprite()
        spriteMeta = null
        spriteRequested = false
        // 换片源后旧的在线弹幕不再属于这一集；本地那份由父组件换掉
        onlineDanmaku.value = []
        pullMessage.value = ""
        pullError.value = ""
        // 清晰度跟着片源走：新的一集回到原画，再按新文件重新查询可用档位
        qualityId.value = "original"
        qualityOpen.value = false
        void loadQualities()
        // 切集从 0 开始（续播位置由父组件通过 startAt 给），播放态跟 autoplay 走
        switchSource("original", { time: 0, play: props.autoplay })
        p.poster(props.poster || "")
        syncTracks()
        ensureSprite()
        void loadSprite()
        applyRotation()
      },
    )

    // 外部点了「重试」：按当前档位重新加载，位置与播放态保持。
    watch(
      () => props.reloadKey,
      () => reloadSource(),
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
      () => [props.itemId, props.fileId],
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

    watch(
      () => [props.theater, props.hasPrev, props.hasNext],
      () => syncControlStates(),
    )

    watch(
      () => danmakuSettings.enabled,
      () => syncControlStates(),
    )

    watch(locale, (next) => {
      player?.language(next === "zh" ? "zh-CN" : "en")
    })

    onBeforeUnmount(() => {
      disposeSprite()
      if (clickTimer) {
        clearTimeout(clickTimer)
        clickTimer = null
      }
      resizeObserver?.disconnect()
      resizeObserver = null
      document.removeEventListener("fullscreenchange", onFullscreenChange)
      document.removeEventListener("keydown", onKeydown)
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

    /** 单击延迟 220ms：给双击让路，否则双击会「先暂停再播放」闪一下。 */
    let clickTimer: ReturnType<typeof setTimeout> | null = null

    function onShellClick(event: MouseEvent) {
      if (tools.suppress()) return
      if (tools.open.value) { tools.open.value = false; return }
      const target = event.target as HTMLElement | null
      // 控制条、大播放按钮、设置面板有自己的行为，不算「点画面」
      if (
        target?.closest(".vjs-control-bar, .vjs-big-play-button, .ol-danmaku-panel, .ol-quality-panel, .vjs-menu")
      ) {
        return
      }
      // 面板开着时，第一次点画面只关面板 —— 顺手把播放也暂停掉是误伤
      if (panelOpen.value) {
        panelOpen.value = false
        return
      }
      if (qualityOpen.value) {
        qualityOpen.value = false
        return
      }
      if (clickTimer) clearTimeout(clickTimer)
      clickTimer = setTimeout(() => {
        clickTimer = null
        const p = player
        if (!p) return
        if (p.paused()) void p.play()
        else p.pause()
      }, 220)
    }

    /** 双击全屏：Video.js 的同名行为已关掉（它全屏的是 player.el()）。 */
    function onDoubleClick(event: MouseEvent) {
      if (tools.suppress()) return
      const target = event.target as HTMLElement | null
      // 控制条 / 设置面板上的双击不该触发全屏
      if (target?.closest(".vjs-control-bar, .ol-danmaku-panel, .ol-quality-panel")) return
      if (clickTimer) {
        clearTimeout(clickTimer)
        clickTimer = null
      }
      toggleFullscreen()
    }

    return () => (
      <div
        ref={hostRef}
        class="ol-vjs-host"
        style={{ "--subtitle-size": tools.font.value + "px", touchAction: tools.gestures.value ? "pan-y" : "auto" }}
        onPointermove={tools.move}
        onPointerup={e => { tools.up(e); if (tools.suppress() && clickTimer) clearTimeout(clickTimer) }}
        onPointercancel={tools.up}
        tabindex={0}
        onClick={onShellClick}
        onDblclick={onDoubleClick}
        onMouseenter={() => (hovering.value = true)}
        onMouseleave={() => (hovering.value = false)}
        onPointerdown={(event: PointerEvent) => {
          // 点画面（不含控制条 / 面板）就把焦点交给外壳：鼠标随后移开，
          // 键盘快捷键仍然有效，直到用户把焦点点到别处。
          const target = event.target as HTMLElement | null
          if (
            target?.closest(".vjs-control-bar, .ol-danmaku-panel, .ol-quality-panel, .vjs-menu")
          ) {
            return
          }
          if (target?.closest(".ol-play-tools")) return
          tools.down(event)
          hostRef.value?.focus({ preventScroll: true })
        }}
      >
        <div class="ol-vjs-fit">
          <div ref={mountRef} class="ol-vjs-mount" />
          {tools.render()}
          {danmakuItems.value.length > 0 ? (
            <DanmakuLayer items={danmakuItems.value} getTime={currentTimeSeconds} />
          ) : null}

          {panelOpen.value ? (
            <div class="ol-danmaku-panel">
              <div class="ol-danmaku-panel-head">
                <span>{t("global.danmaku_settings")}</span>
                <button type="button" class="ol-danmaku-close" onClick={() => (panelOpen.value = false)}>
                  ×
                </button>
              </div>

              <label class="ol-danmaku-row">
                <span>{t("global.danmaku_opacity")}</span>
                <input
                  type="range"
                  min="0.1"
                  max="1"
                  step="0.05"
                  value={danmakuSettings.opacity}
                  onInput={(event: Event) =>
                    (danmakuSettings.opacity = Number((event.target as HTMLInputElement).value))
                  }
                />
              </label>
              <label class="ol-danmaku-row">
                <span>{t("global.danmaku_scale")}</span>
                <input
                  type="range"
                  min="0.6"
                  max="1.6"
                  step="0.05"
                  value={danmakuSettings.scale}
                  onInput={(event: Event) =>
                    (danmakuSettings.scale = Number((event.target as HTMLInputElement).value))
                  }
                />
              </label>
              <label class="ol-danmaku-row">
                <span>{t("global.danmaku_speed")}</span>
                <input
                  type="range"
                  min="0.5"
                  max="2"
                  step="0.1"
                  value={danmakuSettings.speed}
                  onInput={(event: Event) =>
                    (danmakuSettings.speed = Number((event.target as HTMLInputElement).value))
                  }
                />
              </label>
              <label class="ol-danmaku-row">
                <span>{t("global.danmaku_area")}</span>
                <input
                  type="range"
                  min="0.25"
                  max="1"
                  step="0.25"
                  value={danmakuSettings.area}
                  onInput={(event: Event) =>
                    (danmakuSettings.area = Number((event.target as HTMLInputElement).value))
                  }
                />
              </label>
              <label class="ol-danmaku-row">
                <span>{t("global.danmaku_blocked")}</span>
                <input
                  type="text"
                  placeholder={t("global.danmaku_blocked_hint")}
                  value={danmakuSettings.blocked.join(" ")}
                  onChange={(event: Event) =>
                    (danmakuSettings.blocked = (event.target as HTMLInputElement).value
                      .split(/\s+/)
                      .filter(Boolean))
                  }
                />
              </label>

              <div class="ol-danmaku-online">
                <div class="ol-danmaku-online-title">{t("global.danmaku_online")}</div>
                <input
                  type="text"
                  placeholder={t("global.danmaku_online_hint")}
                  value={pullInput.value}
                  onInput={(event: Event) => (pullInput.value = (event.target as HTMLInputElement).value)}
                />
                <div class="ol-danmaku-actions">
                  <button type="button" disabled={pullBusy.value} onClick={() => void pullOnline(false)}>
                    {t("global.danmaku_pull_once")}
                  </button>
                  <button
                    type="button"
                    class="is-primary"
                    disabled={pullBusy.value || props.itemId <= 0}
                    onClick={() => void pullOnline(true)}
                  >
                    {t("global.danmaku_pull_save")}
                  </button>
                  <button
                    type="button"
                    class="is-ghost"
                    onClick={() => {
                      onlineDanmaku.value = []
                      pullMessage.value = ""
                      pullError.value = ""
                    }}
                  >
                    {t("global.danmaku_clear")}
                  </button>
                </div>
                {pullError.value ? <div class="ol-danmaku-feedback is-error">{pullError.value}</div> : null}
                {pullMessage.value ? <div class="ol-danmaku-feedback">{pullMessage.value}</div> : null}
                <div class="ol-danmaku-tip">
                  {props.itemId > 0 ? t("global.danmaku_save_hint") : t("global.danmaku_need_media")}
                </div>
              </div>

              <div class="ol-danmaku-panel-foot">
                <span class="ol-danmaku-count">
                  {t("global.danmaku_count", { count: danmakuItems.value.length })}
                </span>
                <button type="button" class="is-ghost" onClick={resetDanmakuSettings}>
                  {t("global.danmaku_reset")}
                </button>
              </div>
            </div>
          ) : null}

          {qualityOpen.value && qualities.value.length > 0 ? (
            <div class="ol-quality-panel">
              <div class="ol-quality-panel-head">{t("media.quality")}</div>
              <div class="ol-quality-list">
                <button
                  type="button"
                  class={["ol-quality-item", qualityId.value === "original" && "is-active"]
                    .filter(Boolean)
                    .join(" ")}
                  onClick={() => applyQuality("original")}
                >
                  {t("media.quality_original")}
                </button>
                <button type="button" class={["ol-quality-item", qualityId.value === "auto" && "is-active"]}
                  onClick={() => applyQuality("auto")}>{t("media.auto_quality")}</button>
                {probe.value?.codec === "h264" && <button type="button" class="ol-quality-item"
                  onClick={() => applyQuality(suggested.value === "audio" ? "audio" : "remux")}>
                  MP4 · {suggested.value === "audio" ? "AAC" : "Remux"}</button>}
                {probe.value && <small>{probe.value.codec} · {probe.value.width}×{probe.value.height} · {probe.value.fps.toFixed(2)} fps</small>}
                {probe.value && probe.value.audio.length > 1 && <select aria-label={t("media.audio_track")} value={audioIndex.value}
                  onChange={e => {
                    audioIndex.value = Number((e.target as HTMLSelectElement).value)
                    const lang = probe.value?.audio[audioIndex.value]?.language
                    localStorage.setItem("media.audioLanguage", lang ?? "")
                    if (qualityId.value === "original") applyQuality("auto")
                    else switchSource(qualityId.value, { consumeStart: true })
                  }}>
                  {probe.value.audio.map(a => <option value={a.index}>{a.index + 1} · {a.language} {a.title} {a.codec}</option>)}
                </select>}
                {probe.value?.subtitles.some(s => s.codec.endsWith("_subtitle")) && <select value={burnIndex.value}
                  onChange={e => {
                    burnIndex.value = Number((e.target as HTMLSelectElement).value)
                    if (qualityId.value !== "auto") applyQuality("auto")
                    else switchSource("auto", { consumeStart: true })
                  }}>
                  <option value="-1">{t("media.subtitles")} —</option>
                  {probe.value.subtitles.filter(s => ["hdmv_pgs_subtitle", "dvd_subtitle", "dvb_subtitle"].includes(s.codec))
                    .map(s => <option value={s.index}>{s.language} · {s.codec}</option>)}
                </select>}
                {probe.value?.chapters.map(ch => <button type="button" class="ol-quality-item"
                  onClick={() => { player?.currentTime(ch.start); qualityOpen.value = false }}>{Math.floor(ch.start)}s · {ch.title}</button>)}
                {qualities.value.map((entry) => (
                  <button
                    key={entry.id}
                    type="button"
                    class={["ol-quality-item", qualityId.value === entry.id && "is-active"]
                      .filter(Boolean)
                      .join(" ")}
                    onClick={() => applyQuality(entry.id)}
                  >
                    {entry.label}
                  </button>
                ))}
              </div>
            </div>
          ) : null}
        </div>
      </div>
    )
  },
})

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
import { danmakuSettings } from "./danmaku/settings"
import type { DanmakuItem } from "./danmaku/types"
import DanmakuLayer from "./DanmakuLayer"
import DanmakuPanel from "./DanmakuPanel"
import QualityPanel from "./QualityPanel"
import { CONTROL_BAR_CHILDREN, installPlayerSkin } from "./skin"
import type { PlayerSubtitleTrack } from "./types"
import { fsPlaybackPlan, resolveVideo, type VideoQualityOption, type VideoQualitiesData } from "~/api/fs"
import { detectPlaybackCapabilities, extractSignFromSource, resolveInitialQuality, resolveOriginalSource, sourceMimeType } from "./playbackPlan"
import { sourceForAttempt, SWITCH_RETRY_DELAYS } from "./playbackSource"
import { useSpritePreview } from "./useSpritePreview"
import { createPlayerShortcuts } from "./usePlayerShortcuts"
import { subtitleCssVars } from "./subtitleStyle"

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
    /** 后端根据编码/容器给出的推荐播放方式（original / audio / remux / auto）。 */
    const qualityMode = ref("original")
    /** 转码不可用原因（not-local / ffmpeg-unavailable / probe-unavailable ...）。 */
    const qualityReason = ref<string | null>(null)
    const qualityOpen = ref(false)
    /** 请求序号：切集很快时丢弃上一集的迟到响应。 */
    let qualityRequest = 0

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

    let plannedStream: { id: string; url: string; container: string } | null = null
    let hlsSource = ""
    let waitingForSource = true

    async function loadQualities(ticket: number) {
      const resp = await resolveVideo(props.filePath, props.itemId, props.fileId).catch(() => null)
      if (ticket !== qualityRequest || resp?.code !== 200 || !resp.data) return
      probe.value = resp.data.probe
      qualityMode.value = resp.data.mode ?? "original"
      qualityReason.value = resp.data.reason ?? null
      suggested.value = resp.data.mode ?? "original"
      const preferred = localStorage.getItem("media.audioLanguage")
      audioIndex.value = probe.value?.audio.find(a => preferred && a.language === preferred)?.index ?? 0
      qualities.value = resp.data.enabled ? (resp.data.qualities ?? []) : []
      syncControlStates()
      syncTracks()
    }

    async function openSource() {
      const p = player
      if (!p) return
      const ticket = ++qualityRequest
      ++switchSeq
      waitingForSource = true
      p.pause()
      plannedStream = null
      hlsSource = props.src
      probe.value = undefined
      qualities.value = []
      audioIndex.value = 0
      burnIndex.value = -1
      qualityMode.value = suggested.value = qualityId.value = "original"
      qualityReason.value = null
      syncControlStates()
      // 游客媒体流沿用媒体库授权，不能改走文件门面的 /p 地址。
      if (props.filePath && !props.src.includes("/api/media/items/")) {
        void loadQualities(ticket)
        const resp = await fsPlaybackPlan(props.filePath, detectPlaybackCapabilities(), {
          sign: extractSignFromSource(props.src),
        }).catch(() => null)
        if (ticket !== qualityRequest) return
        const plan = resp?.code === 200 ? resp.data : null
        if (plan?.ok && plan.available && plan.url) {
          if (plan.mode === "remux" || plan.mode === "audio_transcode") {
            qualityId.value = plan.mode === "remux" ? "remux" : "audio"
            plannedStream = {
              id: qualityId.value,
              url: resolveOriginalSource(props.src, plan),
              container: plan.container?.toUpperCase() || "MP4",
            }
          } else if (plan.mode === "video_transcode") {
            hlsSource = plan.url
            qualityId.value = plan.qualityId ? resolveInitialQuality(plan) : "auto"
          }
        }
      }
      syncControlStates()
      switchSource(qualityId.value, { time: 0, play: props.autoplay })
    }

    /** 当前档位的显示名（原画 / 1080P），用于控制条按钮。 */
    function qualityLabel(): string {
      if (plannedStream?.id === qualityId.value) return plannedStream.container
      if (qualityId.value === "audio" || qualityId.value === "remux") return "MP4"
      if (qualityId.value === "auto") return t("media.auto_quality")
      if (qualityId.value === "original") return t("media.quality_original")
      return qualities.value.find((entry) => entry.id === qualityId.value)?.label ?? "HD"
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
      const id = context.qualityId
      const stream = id === "remux" || id === "audio"
      // 决策地址保留服务端选定的容器和音轨，手动切回原画仍使用原始地址。
      const src = plannedStream?.id === id
        ? sourceForAttempt(plannedStream.url, "original", context.attempt, 0, -1)
        : sourceForAttempt(stream || id === "original" ? props.src : hlsSource, id,
            context.attempt, audioIndex.value, burnIndex.value)
      p.src({ src, type: sourceMimeType(src) })
      p.one("loadedmetadata", () => {
        if (seq !== switchSeq) return
        if (context.restore > 0) {
          try {
            p.currentTime(context.restore)
          } catch {
            // 元数据刚到位时个别浏览器会拒绝 seek，忽略即可
          }
        }
        if (context.restore > 0) p.playbackRate(context.rate)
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
        if (suggested.value === failed) suggested.value = "original"
        qualityId.value = "original"
        qualityOpen.value = false
        syncControlStates()
        emit("qualityFallback", failed)
        switchSource("original", {
          time: context.restore,
          play: context.wasPlaying,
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

    /**
     * 合并本地文件与在线拉取两路来源，并按 (时间, 模式, 文本) 去重：
     * 「拉取并保存」之后父组件会把落盘的文件读回来放进 props，与在线那份完全重复，
     * 不去重就会同一句话叠两层。
     */
    /** 码率格式化：bit/s → kbps / Mbps。 */
    function formatBitrate(bps?: number | null): string {
      if (!bps || bps <= 0) return "—"
      return bps >= 1_000_000 ? (bps / 1_000_000).toFixed(2) + " Mbps" : Math.round(bps / 1000) + " kbps"
    }

    /** 推荐方式 → 原因文案 key。 */
    function modeReasonKey(mode: string): string {
      switch (mode) {
        case "auto": return "media.reason_video"
        case "audio": return "media.reason_audio"
        case "remux": return "media.reason_remux"
        default: return "media.reason_direct"
      }
    }

    function unavailableReasonText(reason: string): string {
      switch (reason) {
        case "not-local": return t("media.unavailable_not_local")
        case "ffmpeg-unavailable": return t("media.unavailable_no_ffmpeg")
        case "probe-unavailable": return t("media.unavailable_probe")
        case "source-too-small": return t("media.unavailable_small")
        case "not-found": return t("media.unavailable_missing")
        default: return reason
      }
    }

    /** 诊断面板的媒体域附加信息：码率、播放方式与转码原因。 */
    function diagnostics(): string[] {
      const info = probe.value
      const current = qualities.value.find((entry) => entry.id === qualityId.value)
      const streamBitrate = current?.videoBitrateKbps ? ` → ${current.videoBitrateKbps} kbps` : ""
      const lines = [t("media.diag_bitrate") + ": " + formatBitrate(info?.bitrate) + streamBitrate]

      const id = qualityId.value
      let modeText: string
      let reasonText: string
      if (id === "original") {
        modeText = t("media.mode_original")
        reasonText = qualityReason.value
          ? t("media.diag_unavailable") + ": " + unavailableReasonText(qualityReason.value)
          : t(modeReasonKey(qualityMode.value))
      } else if (id === "audio") {
        modeText = t("media.mode_audio")
        reasonText = t("media.reason_audio")
      } else if (id === "remux") {
        modeText = t("media.mode_remux")
        reasonText = t("media.reason_remux")
      } else if (id === "auto") {
        modeText = t("media.mode_hls")
        reasonText = qualityMode.value !== "original"
          ? t(modeReasonKey(qualityMode.value))
          : t("media.reason_manual_auto")
      } else {
        modeText = t("media.mode_hls_manual", { quality: current?.label ?? id })
        reasonText = t("media.reason_manual_quality")
      }
      lines.push(t("media.diag_mode") + ": " + modeText)
      lines.push(t("media.diag_reason") + ": " + reasonText)
      return lines
    }

    const tools = usePlaybackTools(techVideo, () => props.fileId ? "file." + props.fileId : props.filePath,
      () => remoteTracks.map(el => (el as unknown as { track?: TextTrack }).track).filter((track): track is TextTrack => !!track), () => emit("ended"),
      () => props.fileId, diagnostics)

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
    function durationOf(): number {
      const value = player?.duration() ?? 0
      return Number.isFinite(value) && value > 0 ? value : 0
    }

    const sprite = useSpritePreview(() => player, () => props.itemId, () => props.fileId)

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

    // 按键 → 意图的映射在 usePlayerShortcuts；这里只把播放器动作包成回调。
    const onKeydown = createPlayerShortcuts({
      active: () => Boolean(player) && shortcutActive(),
      togglePlay: () => {
        const p = player
        if (!p) return
        if (p.paused()) void p.play()
        else p.pause()
      },
      seekBy: (delta) => {
        const p = player
        if (!p) return
        const current = p.currentTime() ?? 0
        const target =
          delta > 0
            ? Math.min(durationOf() || Number.MAX_SAFE_INTEGER, current + delta)
            : Math.max(0, current + delta)
        p.currentTime(target)
      },
      volumeBy: (delta) => {
        const p = player
        if (p) p.volume(Math.min(1, Math.max(0, (p.volume() ?? 1) + delta)))
      },
      toggleMute: () => {
        const p = player
        if (p) p.muted(!p.muted())
      },
      toggleFullscreen,
      toggleDanmaku: () => {
        danmakuSettings.enabled = !danmakuSettings.enabled
      },
      rateStep: (direction) => {
        // 倍速档位循环（与菜单同一份列表）
        const p = player
        if (!p) return
        const rates = props.rates.length > 0 ? props.rates : PLAYBACK_RATES
        const index = rates.indexOf(p.playbackRate() ?? 1)
        const next =
          direction > 0
            ? Math.min(rates.length - 1, index + 1)
            : Math.max(0, (index < 0 ? 2 : index) - 1)
        p.playbackRate(rates[next] ?? 1)
      },
      prev: () => {
        if (props.hasPrev) emit("prev")
      },
      next: () => {
        if (props.hasNext) emit("next")
      },
    })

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
        sprite.ensure()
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
        void openSource()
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
        if (active.seq === switchSeq && qualities.value.length > 0) qualityOpen.value = !qualityOpen.value
      })

      p.on("loadedmetadata", () => {
        if (player !== p || active.seq !== switchSeq) return
        waitingForSource = false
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
            startAtConsumed = true
          } else if (props.startAt > 5) {
            // 明确不续播（太接近结尾 / 片长未知）：标记已消费，免得晚到的 startAt 再触发一次。
            startAtConsumed = true
          }
          // startAt 还是 0 时不消费：资源库预览按路径定位可能晚于元数据到位，
          // 由下面的 startAt watcher 补一次续播。
        }
        void sprite.load()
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
        if (player !== p || waitingForSource) return
        tools.tick()
        const seconds = p.currentTime() ?? 0
        if (!seconds) return
        emit("progress", seconds, durationOf())
      })

      p.on("seeking", () => {
        if (player === p && !waitingForSource) emit("seek")
      })
      p.on("pause", () => {
        if (player === p && !waitingForSource && !p.ended() && (p.currentTime() || 0) > 0) emit("paused", p.currentTime() || 0)
      })
      p.on("playing", () => emit("progressResume"))
      p.on("ended", () => {
        if (player === p && !waitingForSource) emit("ended")
      })
      p.on("error", () => {
        // 初次加载产生的 error 也走同一条恢复链路：重试 → 降级 → 报错。
        if (player === p && active.seq === switchSeq) onSourceError(switchSeq)
      })
      p.on("fullscreenchange", onFullscreenChange)

      document.addEventListener("fullscreenchange", onFullscreenChange)
      document.addEventListener("keydown", onKeydown)
    })

    watch(
      [() => props.src, () => props.filePath],
      () => {
        const p = player
        if (!p) return
        startAtConsumed = false
        const video = techVideo()
        if (video) video.loop = false
        sprite.reset()
        // 换片源后旧的在线弹幕不再属于这一集；本地那份由父组件换掉
        onlineDanmaku.value = []
        qualityOpen.value = false
        void openSource()
        p.poster(props.poster || "")
        syncTracks()
        sprite.ensure()
        void sprite.load()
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
        sprite.reset()
        sprite.ensure()
        void sprite.load()
      },
    )

    // 定位结果可能晚于元数据到位（资源库预览按路径异步定位）：startAt 后到时补一次续播。
    watch(
      () => props.startAt,
      (value) => {
        const p = player
        if (!p || waitingForSource || startAtConsumed || value <= 5) return
        const length = durationOf()
        if (length <= 0 || value >= length - 10) return
        // 用户已经自己开始看了就别抢回续播点
        if ((p.currentTime() ?? 0) > 5) return
        try {
          p.currentTime(value)
        } catch {
          // 元数据刚到位时个别浏览器会拒绝 seek，忽略即可
        }
        startAtConsumed = true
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
      ++qualityRequest
      ++switchSeq
      sprite.dispose()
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
        style={{
          "--subtitle-size": tools.font.value + "px",
          touchAction: tools.gestures.value ? "pan-y" : "auto",
          ...subtitleCssVars(tools.subtitleFont.value, tools.subtitleBg.value),
        }}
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

          <DanmakuPanel
            open={panelOpen.value}
            itemId={props.itemId}
            filePath={props.filePath}
            itemCount={danmakuItems.value.length}
            onClose={() => (panelOpen.value = false)}
            onOnline={(items: DanmakuItem[]) => (onlineDanmaku.value = items)}
            onSaved={(path: string) => emit("danmakuSaved", path)}
          />

          <QualityPanel
            open={qualityOpen.value}
            probe={probe.value}
            qualities={qualities.value}
            qualityId={qualityId.value}
            suggested={suggested.value}
            audioIndex={audioIndex.value}
            burnIndex={burnIndex.value}
            onSelect={applyQuality}
            onAudio={(index: number) => {
              audioIndex.value = index
              const lang = probe.value?.audio[audioIndex.value]?.language
              localStorage.setItem("media.audioLanguage", lang ?? "")
              if (qualityId.value === "original" || plannedStream?.id === qualityId.value) applyQuality("auto")
              else switchSource(qualityId.value, { consumeStart: true })
            }}
            onBurn={(index: number) => {
              burnIndex.value = index
              if (qualityId.value !== "auto") applyQuality("auto")
              else switchSource("auto", { consumeStart: true })
            }}
            onSeek={(seconds: number) => {
              player?.currentTime(seconds)
              qualityOpen.value = false
            }}
          />
        </div>
      </div>
    )
  },
})

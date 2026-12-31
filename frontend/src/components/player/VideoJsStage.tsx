import { preferences } from "~/utils/playerStorage"
import { usePlaybackTools } from "./usePlaybackTools"
import {
  computed,
  defineComponent,
  nextTick,
  onBeforeUnmount,
  onMounted,
  ref,
  watch,
  type PropType,
} from "vue"
import "@videojs/html/i18n"
import "@videojs/html/video/player"
import "./videoSkin"
import { createLazyVideoElement } from "@videojs/html/media/lazy/create"
import { video } from "@videojs/html/media/lazy/video"
import { nativeHlsVideo } from "@videojs/html/media/lazy/native-hls-video"
import { hlsjsVideo } from "@videojs/html/media/lazy/hlsjs-video"
import { dashVideo } from "@videojs/html/media/lazy/dash-video"
import { stageLabels } from "./skin"
import TheaterIcon from "./TheaterIcon"
import "~/styles/player.scss"
import { locale, t } from "~/i18n"
import { danmakuSettings } from "./danmaku/settings"
import type { DanmakuItem } from "./danmaku/types"
import DanmakuLayer from "./DanmakuLayer"
import DanmakuPanel from "./DanmakuPanel"
import QualityPanel from "./QualityPanel"
import type { PlayerSubtitleTrack } from "./types"
import { fsPlaybackPlan, fsReleasePlayback, resolveVideo, type PlaybackPlanData, type VideoQualityOption, type VideoQualitiesData } from "~/api/fs"
import { detectPlaybackCapabilities, extractSignFromSource, resolveInitialQuality, resolveOriginalSource, sourceMimeType } from "./playbackPlan"
import { sourceForAttempt, SWITCH_RETRY_DELAYS } from "./playbackSource"
import PlaybackInfoPanel from "./PlaybackInfoPanel"
import {
  buildPlaybackDiagnosticText,
  buildPlaybackInfo,
  classifyPlaybackFailure,
  type PlaybackFailureCode,
  type PlaybackInfoMetrics,
  type PlaybackInfoSnapshot,
} from "./playbackInfo"
import { loadPlaybackMetrics, recordPlaybackMetric, type PlaybackMetricKind } from "./playbackMetrics"
import { useSpritePreview } from "./useSpritePreview"
import { createPlayerShortcuts } from "./usePlayerShortcuts"
import { subtitleCssVars } from "./subtitleStyle"

// 默认 lazy-video 还会引入第三方站点的嵌入适配器，本站只需要文件、HLS、DASH。
if (!customElements.get("ol-lazy-video")) {
  customElements.define("ol-lazy-video", createLazyVideoElement([video, nativeHlsVideo, hlsjsVideo, dashVideo]))
}

export const PLAYBACK_RATES = [0.5, 0.75, 1, 1.25, 1.5, 2]

export default defineComponent({
  name: "VideoJsStage",
  props: {
    src: { type: String, required: true },
    restrictedSource: Boolean,
    compatibilitySource: { type: String, default: "" },
    publishedSpriteAvailable: Boolean,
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
    webFullscreen: Boolean,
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
    refreshSource: Function as PropType<(seconds: number) => Promise<boolean | void>>,
    reloadKey: { type: Number, default: 0 },
    /** 外部要求执行一次播放信息里的操作（换用备用方案等），`seq` 变化即触发。 */
    command: {
      type: Object as PropType<{ id: string; seq: number } | null>,
      default: null,
    },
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
    /** 所有恢复手段都失败：参数是失败原因码与仍可手动切换的备选方式。 */
    error: (_code: string, _alternatives?: string[]) => true,
    compatibilityError: () => true,
    /** 某档清晰度播不了，已自动退回原画（参数是失败的档位 id）。 */
    qualityFallback: (_qualityId: string) => true,
    /** 请求切换宽屏；真正的状态写回由父组件完成。 */
    theaterChange: (_open: boolean) => true,
    webFullscreenChange: (_open: boolean) => true,
    /** 弹幕已落盘（参数是 VFS 路径），父组件据此刷新本地弹幕清单。 */
    danmakuSaved: (_path: string) => true,
    /** 控制条里的上一集 / 下一集。 */
    prev: () => true,
    next: () => true,
  },
  setup(props, { emit }) {
    const hostRef = ref<HTMLDivElement | null>(null)
    const mountRef = ref<HTMLElement | null>(null)
    let player: HTMLVideoElement | null = null
    let events = new AbortController()
    let observer: MutationObserver | undefined
    let loadTimer: number | undefined
    let startAtConsumed = false
    let compatibilityFailedContext = false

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
      volume?: number
      muted?: boolean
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

    // ---- 播放信息 / 实测指标 / 失败处理 ----------------------------------
    const infoOpen = ref(false)
    /** 最近一次 `/fs/playback_plan` 的决策结果（含编码、音轨、原因码），未成功时为 null。 */
    const planData = ref<PlaybackPlanData | null>(null)
    /** 计划不可用 / 请求失败的原因码。 */
    const planUnavailable = ref<string | null>(null)
    /** 最终失败时的原因与所在档位；成功起播或重新加载后清空。 */
    const failure = ref<{ code: PlaybackFailureCode; qualityId: string } | null>(null)
    /** 本次换源已经自动重试的次数。 */
    const attemptUsed = ref(0)
    const metricsKey = () => props.restrictedSource ? "" : (props.fileId > 0 ? "file." + props.fileId : props.filePath ? "path." + props.filePath : "")
    const metricsSummary = ref<PlaybackInfoMetrics>(loadPlaybackMetrics(metricsKey()))
    let metricsPath = metricsKey()
    /** 本会话是否起过转码（HLS / 转封装 / 仅音频）；退出或换源时要显式释放会话。 */
    const newPlayerId = () => crypto.getRandomValues(new Uint32Array(4)).join("-")
    let playerId = newPlayerId()
    let hadTranscode = false
    let activeFilePath = props.filePath
    let coldStartAt = 0
    let firstFramePending = false
    let resumePending = false
    let resumeTarget = 0
    let seekStartedAt = 0
    const nowMs = () => (typeof performance !== "undefined" ? performance.now() : Date.now())

    function releaseTranscode(path: string) {
      if (!path) return
      void fsReleasePlayback(path, playerId).catch(() => undefined)
      playerId = newPlayerId()
    }

    function noteMetric(kind: PlaybackMetricKind, value: number) {
      if (!metricsPath) return
      metricsSummary.value = recordPlaybackMetric(metricsPath, kind, value)
    }

    /** 首帧到达（只记第一次）：冷启动首帧耗时与续播落点偏差。 */
    function noteFirstFrame() {
      if (!firstFramePending) return
      firstFramePending = false
      noteMetric("first_frame", Math.max(0, nowMs() - coldStartAt))
      if (resumePending) {
        resumePending = false
        const actual = player?.currentTime ?? 0
        noteMetric("resume", Math.abs(actual - resumeTarget))
      }
    }

    function currentSubtitleTrack(): { label: string | null; language: string | null } | null {
      const track = remoteTracks.find((el) => playbackTrack(el).mode === "showing")
      return track ? { label: track.label || null, language: track.srclang || null } : null
    }

    /** 当前状态整理成的播放信息快照（面板与诊断共用，渲染时现算以保证轨道选择最新）。 */
    function infoSnapshot(): PlaybackInfoSnapshot {
      return buildPlaybackInfo({
        plan: planData.value,
        planUnavailable: planUnavailable.value,
        qualityId: qualityId.value,
        qualityMode: qualityMode.value,
        qualityReason: qualityReason.value,
        probe: probe.value,
        qualities: qualities.value,
        audioIndex: audioIndex.value,
        burnIndex: burnIndex.value,
        subtitle: currentSubtitleTrack(),
        failure: failure.value,
        attempts: attemptUsed.value,
        maxAttempts: SWITCH_RETRY_DELAYS.length,
        sessionId: planData.value?.sessionId ?? null,
        metrics: metricsSummary.value,
      })
    }

    /** 失败后仍可手动换用的备选方式（排除当前失败档位，仅列出服务端确认可用的）。 */
    function fallbackActions(failedId: string): string[] {
      const ids: string[] = []
      const plan = planData.value
      const usable = Boolean(plan?.ok && plan.available)
      if (failedId !== "original") ids.push("original")
      if (usable && plan?.mode === "remux" && failedId !== "remux") ids.push("remux")
      if (usable && plan?.mode === "audio_transcode" && failedId !== "audio") ids.push("audio")
      if (qualities.value.length > 0 && failedId !== "auto" && !qualities.value.some((entry) => entry.id === failedId)) {
        ids.push("auto")
      }
      return ids.filter((id, index) => ids.indexOf(id) === index)
    }

    /** 播放信息面板 / 失败横幅触发的操作。 */
    function runInfoAction(id: string) {
      if (props.restrictedSource && id !== "retry" && id !== "original") return
      if (id === "retry") {
        reloadSource()
        return
      }
      if (id === "original" || id === "remux" || id === "audio" || id === "auto" || qualities.value.some((entry) => entry.id === id)) {
        applyQuality(id)
      }
    }

    function requestPlay(p: HTMLVideoElement) {
      void p.play()?.catch((error: unknown) => {
        if ((error as { name?: string })?.name === "NotAllowedError" && !p.muted) {
          p.muted = true
          void p.play()?.catch(() => undefined)
        }
      })
    }

    let plannedStream: { id: string; url: string; container: string } | null = null
    let hlsSource = ""
    let waitingForSource = true

    async function loadQualities(ticket: number) {
      if (props.restrictedSource) return
      const resp = await resolveVideo(props.filePath, props.itemId, props.fileId).catch(() => null)
      if (ticket !== qualityRequest || resp?.code !== 200 || !resp.data) return
      probe.value = resp.data.probe
      qualityMode.value = resp.data.mode ?? "original"
      qualityReason.value = resp.data.reason ?? null
      suggested.value = resp.data.mode ?? "original"
      const preferred = preferences.getItem("media.audioLanguage")
      audioIndex.value = probe.value?.audio.find(a => preferred && a.language === preferred)?.index ?? 0
      qualities.value = resp.data.enabled ? (resp.data.qualities ?? []) : []

      syncTracks()
    }

    async function openSource() {
      if (hadTranscode && activeFilePath) releaseTranscode(activeFilePath)
      hadTranscode = false
      activeFilePath = props.filePath
      const ticket = ++qualityRequest
      ++switchSeq
      waitingForSource = true
      detachMedia()
      selectedSubtitle = undefined
      plannedStream = null
      hlsSource = props.src
      probe.value = undefined
      qualities.value = []
      audioIndex.value = 0
      burnIndex.value = -1
      qualityMode.value = suggested.value = qualityId.value = "original"
      qualityReason.value = null
      planData.value = null
      planUnavailable.value = null
      failure.value = null
      attemptUsed.value = 0
      infoOpen.value = false
      metricsPath = metricsKey()
      metricsSummary.value = loadPlaybackMetrics(metricsPath)
      coldStartAt = nowMs()
      firstFramePending = true
      resumePending = false
      resumeTarget = 0

      // 游客媒体流沿用媒体库授权，不能改走文件门面的 /p 地址。
      if (!props.restrictedSource && props.filePath && !props.src.includes("/api/media/items/")) {
        void loadQualities(ticket)
        const resp = await fsPlaybackPlan(props.filePath, detectPlaybackCapabilities(), {
          sign: extractSignFromSource(props.src),
        }).catch(() => null)
        if (ticket !== qualityRequest) return
        const plan = resp?.code === 200 ? resp.data : null
        if (plan) {
          planData.value = plan
          if (!plan.ok) planUnavailable.value = plan.reason ?? "unavailable"
          else if (!plan.available) {
            planUnavailable.value = plan.reasons?.find((reason) => reason.endsWith("-unavailable")) ?? "unavailable"
          }
        } else {
          planUnavailable.value = "request-failed"
        }
        if (plan?.ok && plan.available && plan.url) {
          if (plan.mode === "remux" || plan.mode === "audio_transcode") {
            qualityId.value = plan.mode === "remux" ? "remux" : "audio"
            hadTranscode = true
            plannedStream = {
              id: qualityId.value,
              url: resolveOriginalSource(props.src, plan),
              container: plan.container?.toUpperCase() || "MP4",
            }
          } else if (plan.mode === "video_transcode") {
            hlsSource = plan.url
            qualityId.value = plan.qualityId ? resolveInitialQuality(plan) : "auto"
            hadTranscode = true
          }
        }
      }

      switchSource(qualityId.value, { time: 0, play: props.autoplay })
    }

    /** 当前档位的显示名（原画 / 1080P），用于设置菜单。 */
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
     * `consumeStart` 决定父组件传下来的续播位置要不要消费：手动换档要「保留当前位置」，
     * 切集则要「消费新的 startAt」。
     */
    function switchSource(
      id: string,
      options: { time?: number; play?: boolean; consumeStart?: boolean } = {},
    ) {
      const p = player
      const seq = ++switchSeq
      const restore = options.time ?? p?.currentTime ?? active.restore
      active = {
        seq,
        qualityId: id,
        restore: restore > 0 ? restore : 0,
        wasPlaying: options.play ?? !(p?.paused ?? true),
        rate: p?.playbackRate ?? active.rate,
        volume: p?.volume ?? active.volume,
        muted: p?.muted ?? active.muted,
        attempt: 0,
      }
      if (options.consumeStart) startAtConsumed = true
      loadSource(active)
    }

    /** 按当前上下文发一次请求；失败与否交给 `onSourceError` 决定重试还是降级。 */
    function loadSource(context: SwitchContext) {
      const id = context.qualityId
      const stream = id === "remux" || id === "audio"
      // 决策地址保留服务端选定的容器和音轨，手动切回原画仍使用原始地址。
      // A protected transcode is exactly one short-lived capability URL.
      // Never append retry nonces, legacy quality options or general JWTs.
      if (props.compatibilitySource && (!props.restrictedSource || id !== "original" ||
        !/^\/api\/media\/playback\/protected\/(?:transcode-stream|hls\/index\.m3u8)\?grant=[a-f0-9]{64}$/.test(props.compatibilitySource))) {
        emit("compatibilityError")
        return
      }
      const src = props.compatibilitySource || (plannedStream?.id === id
        ? sourceForAttempt(plannedStream.url, "original", context.attempt, 0, -1)
        : sourceForAttempt(stream || id === "original" ? props.src : hlsSource, id,
            context.attempt, audioIndex.value, burnIndex.value))
      const mount = mountRef.value
      if (!mount) return
      waitingForSource = true
      detachMedia()
      const lazy = document.createElement("ol-lazy-video")
      lazy.setAttribute("playsinline", "")
      lazy.setAttribute("preload", "metadata")
      if (props.poster) lazy.setAttribute("poster", props.poster)
      lazy.setAttribute("type", props.compatibilitySource
        ? (props.compatibilitySource.includes("/hls/index.m3u8?") ? "application/vnd.apple.mpegurl" : "video/mp4")
        : sourceMimeType(src))
      // dash.js 的 CMCD 模块需要绝对地址才能解析清单 URL。
      const sourceUrl = new URL(src, document.baseURI)
      if (!stream && id !== "original") sourceUrl.searchParams.set("player", playerId)
      lazy.setAttribute("src", sourceUrl.href)
      // lazy-video 异步选择原生 video 或流媒体适配器，事件由实际媒体元素发出。
      observer = new MutationObserver(() => {
        const media = lazy.firstElementChild
        if (!(media instanceof HTMLElement) || !("play" in media) || context.seq !== switchSeq) return
        observer?.disconnect()
        window.clearTimeout(loadTimer)
        bindMedia(media as HTMLVideoElement, context)
      })
      observer.observe(lazy, { childList: true })
      mount.replaceChildren(lazy)
      loadTimer = window.setTimeout(() => onSourceError(context.seq, true), 15000)
    }

    function detachMedia() {
      rememberSubtitle()
      observer?.disconnect()
      window.clearTimeout(loadTimer)
      events.abort()
      player?.pause()
      player = null
      remoteTracks = []
      mountRef.value?.replaceChildren()
    }
    /**
     * 源出错：同一档按预算重试 → 仍失败则退回原画（上一可用档）→ 最后才报错。
     * 全程不销毁外壳，用户不会因为一次换源失败被赶出播放器。
     */
    function onSourceError(seq: number, timedOut = false) {
      const p = player
      if (seq !== switchSeq) return
      const context = active
      if (props.compatibilitySource) {
        // Preserve the last actually observed time even if the failed media
        // element resets its currentTime to zero during the error event.
        context.restore = p?.currentTime || context.restore
        compatibilityFailedContext = true
        ++switchSeq
        emit("compatibilityError")
        return
      }
      const code = classifyPlaybackFailure(timedOut ? null : p?.error ?? null, timedOut)

      if (context.attempt < SWITCH_RETRY_DELAYS.length && code !== "decode" && code !== "aborted") {
        const delay = SWITCH_RETRY_DELAYS[context.attempt] ?? 0
        context.attempt += 1
        attemptUsed.value = context.attempt
        // 出错后 tech 可能已经把当前位置重置为 0：保留出错前更靠后的那个位置
        context.restore = p?.currentTime || context.restore
        window.setTimeout(async () => {
          if (seq !== switchSeq) return
          if (context.attempt === 1 && context.qualityId === "original" && props.refreshSource) {
            const refreshed = await props.refreshSource(context.restore).catch(() => undefined)
            if (seq !== switchSeq) return
            if (refreshed === false) {
              failure.value = { code, qualityId: context.qualityId }
              if (props.restrictedSource) sprite.reset()
              emit("error", code, fallbackActions(context.qualityId))
              return
            }
          }
          if (seq === switchSeq) loadSource(context)
        }, delay)
        return
      }

      if (context.qualityId !== "original") {
        const failed = context.qualityId
        if (suggested.value === failed) suggested.value = "original"
        qualityId.value = "original"
        qualityOpen.value = false

        emit("qualityFallback", failed)
        suggested.value = "original"
        active = { ...context, seq: ++switchSeq, qualityId: "original", attempt: SWITCH_RETRY_DELAYS.length }
        loadSource(active)
        return
      }

      if (context.qualityId === "original" && suggested.value !== "original" && qualities.value.length) {
        const mode = suggested.value
        suggested.value = "original"
        qualityId.value = mode
        hadTranscode = true
        active = { ...context, seq: ++switchSeq, qualityId: mode, attempt: SWITCH_RETRY_DELAYS.length }
        loadSource(active)
        return
      }
      // 重试预算已用完，所有自动降级都失败：记录明确原因与仍可手动换用的备选方式。
      attemptUsed.value = context.attempt
      failure.value = { code, qualityId: context.qualityId }
      if (props.restrictedSource) sprite.reset()
      emit("error", code, fallbackActions(context.qualityId))
    }

    /** 切清晰度：换源后回到同一秒继续播；同档重复点不动作。 */
    function applyQuality(id: string) {
      if (props.restrictedSource && id !== "original") return
      qualityOpen.value = false
      if (id === qualityId.value) return
      if (id === "original") {
        if (hadTranscode && activeFilePath) {
          releaseTranscode(activeFilePath)
          hadTranscode = false
        }
      } else {
        hadTranscode = true
      }
      qualityId.value = id

      switchSource(id, { consumeStart: true })
    }

    /** 外部「重试」：按当前档位重新加载，位置与播放态保持。 */
    function reloadSource() {
      const p = player
      failure.value = null
      attemptUsed.value = 0
      switchSource(qualityId.value, {
        // 出错后 tech 的 currentTime 可能已经是 0：退回父组件给的续播位置，
        // 免得「点重试」变成「从头再看一遍」。
        time: p?.currentTime || active.restore || props.startAt || 0,
        play: active.wasPlaying,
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
      () => remoteTracks.map(playbackTrack), () => emit("ended"),
      () => props.restrictedSource ? 0 : props.fileId, diagnostics, () => !props.restrictedSource)

    const canShowDanmaku = computed(() => !props.restrictedSource || props.danmaku.length > 0)
    function showPanel(panel: "tools" | "quality" | "info" | "danmaku" | null) {
      if (panel === "danmaku" && !canShowDanmaku.value || props.restrictedSource && panel && panel !== "danmaku") return
      tools.open.value = panel === "tools"
      qualityOpen.value = panel === "quality"
      infoOpen.value = panel === "info"
      panelOpen.value = panel === "danmaku"
      if (!panel) void nextTick(() => {
        mountRef.value?.parentElement?.shadowRoot?.querySelector<HTMLButtonElement>(".video-controls-settings-button")?.focus({ preventScroll: true })
      })
    }

    const danmakuItems = computed<DanmakuItem[]>(() => {
      const seen = new Set<string>()
      const merged: DanmakuItem[] = []
      const blocked = tools.blocked.value.split(/[,，]/).map(word => word.trim()).filter(Boolean)
      for (const item of [...props.danmaku, ...(props.restrictedSource ? [] : onlineDanmaku.value)]) {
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
      const media: HTMLElement | null = player
      return media?.querySelector("video") ?? media?.shadowRoot?.querySelector("video") ?? player
    }

    function currentTimeSeconds(): number {
      return techVideo()?.currentTime ?? 0
    }

    // ---- 字幕轨道 --------------------------------------------------------
    let remoteTracks: HTMLTrackElement[] = []
    let selectedSubtitle: string | undefined
    function playbackTrack(el: HTMLTrackElement): TextTrack {
      // HLS/DASH 适配器会把 track 复制到内部 video，原节点的 mode 和 cues 不再反映播放状态。
      const actual = Array.from(player?.textTracks ?? [])
      return actual.find(track => track === el.track)
        ?? actual.find(track => track.kind === el.kind && track.label === el.label && track.language === el.srclang)
        ?? el.track
    }

    function rememberSubtitle() {
      // 重试期间适配器可能在加载元数据前就失败，此时保留上一次正常播放的选择。
      if (!remoteTracks.length || !player?.readyState) return
      selectedSubtitle = remoteTracks.find(el => playbackTrack(el).mode === "showing")?.src
    }

    function restoreSubtitle() {
      const selected = remoteTracks.find(el => el.src === selectedSubtitle)
      if (selected) playbackTrack(selected).mode = "showing"
    }

    function syncTracks() {
      const p = player
      if (!p) return
      rememberSubtitle()
      remoteTracks.forEach(track => track.remove())
      remoteTracks = []
      const embedded = (props.restrictedSource ? [] : probe.value?.subtitles || []).filter(sub => ["ass", "ssa", "subrip", "webvtt", "mov_text"].includes(sub.codec))
        .map(sub => {
          const url = new URL(props.src, location.origin)
          url.searchParams.set("type", "vtt")
          url.searchParams.set("track", String(sub.index))
          return { src: url.toString(), lang: sub.language, label: sub.title || sub.language || "#" + (sub.index + 1) }
        })
      for (const track of [...props.tracks, ...embedded]) {
        const element = document.createElement("track")
        element.kind = "subtitles"
        element.src = track.src
        element.srclang = track.lang || "und"
        element.label = track.label
        p.append(element)
        remoteTracks.push(element)
      }
      restoreSubtitle()
    }
    // ---- 时间轴精灵图预览 ----
    function durationOf(): number {
      const value = player?.duration ?? 0
      return Number.isFinite(value) && value > 0 ? value : 0
    }

    const sprite = useSpritePreview(() => hostRef.value, durationOf,
      () => props.itemId, () => props.fileId, () => props.restrictedSource, () => props.publishedSpriteAvailable)
    // ---- 画面旋转 ----
    function applyRotation() {
      const root = hostRef.value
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
        const width = mountRef.value?.clientWidth ?? root.clientWidth
        const height = mountRef.value?.clientHeight ?? root.clientHeight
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
    function toggleFullscreen() {
      if (document.fullscreenElement) void document.exitFullscreen()
      else {
        const container = hostRef.value?.querySelector("ol-video-skin")?.shadowRoot?.querySelector("media-container")
        const target = container ?? hostRef.value
        if (target?.requestFullscreen) void target.requestFullscreen().catch(() => techVideo()?.requestFullscreen?.())
        else (techVideo() as HTMLVideoElement & { webkitEnterFullscreen?: () => void })?.webkitEnterFullscreen?.()
      }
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
        if (p.paused) void p.play()
        else p.pause()
      },
      seekBy: (delta) => {
        const p = player
        if (!p) return
        const current = p?.currentTime ?? 0
        const target =
          delta > 0
            ? Math.min(durationOf() || Number.MAX_SAFE_INTEGER, current + delta)
            : Math.max(0, current + delta)
        p.currentTime = target
      },
      volumeBy: (delta) => {
        const p = player
        if (p) p.volume = Math.min(1, Math.max(0, p.volume + delta))
      },
      toggleMute: () => {
        const p = player
        if (p) p.muted = !p.muted
      },
      toggleFullscreen,
      toggleDanmaku: () => {
        if (canShowDanmaku.value) danmakuSettings.enabled = !danmakuSettings.enabled
      },
      rateStep: (direction) => {
        // 倍速档位循环（与菜单同一份列表）
        const p = player
        if (!p) return
        const rates = props.rates.length > 0 ? props.rates : PLAYBACK_RATES
        const index = rates.indexOf(p?.playbackRate ?? 1)
        const next =
          direction > 0
            ? Math.min(rates.length - 1, index + 1)
            : Math.max(0, (index < 0 ? 2 : index) - 1)
        p.playbackRate = rates[next] ?? 1
      },
      prev: () => {
        if (props.hasPrev) emit("prev")
      },
      next: () => {
        if (props.hasNext) emit("next")
      },
    })

    function bindMedia(p: HTMLVideoElement, context: SwitchContext) {
      if (props.restrictedSource) {
        p.disableRemotePlayback = true
        p.setAttribute("disableremoteplayback", "")
        p.setAttribute("controlslist", "nodownload noremoteplayback")
      }
      player = p
      events = new AbortController()
      const { signal } = events
      const on = (name: string, handler: () => void) => p.addEventListener(name, handler, { signal })
      techVideo()?.classList.add("ol-mediaplayer-video")
      syncTracks()
      sprite.ensure()
      applyRotation()
      /** 等到下一帧真正呈现（有 rVFC 用 rVFC，否则退回 loadeddata / 立即回调）。 */
      const onFrame = (cb: () => void) => {
        const media = p as HTMLVideoElement & { requestVideoFrameCallback?: (callback: () => void) => number }
        if (typeof media.requestVideoFrameCallback === "function") {
          try {
            media.requestVideoFrameCallback(() => cb())
            return
          } catch {
            // 个别环境注册失败时退回事件
          }
        }
        if (p.readyState >= 2) cb()
        else p.addEventListener("loadeddata", cb, { once: true, signal })
      }
      on("loadedmetadata", () => {
        if (player !== p || active.seq !== switchSeq) return
        waitingForSource = false
        restoreSubtitle()
        const length = durationOf()
        if (length > 0) emit("loaded", length)
        if (!startAtConsumed) {
          // 只有「上次看到一半」才续播：太靠前（<5s）或已经接近结尾（<10s）都从头开始。
          if (props.startAt > 5 && length > 0 && props.startAt < length - 10) {
            resumePending = true
            resumeTarget = props.startAt
            try {
              p.currentTime = props.startAt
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
        const rate = Number(preferences.getItem("ol.playback.rate"))
        if (context.restore > 0) {
          p.currentTime = context.restore
          p.playbackRate = context.rate
        } else if (props.rates.includes(rate)) p.playbackRate = rate
        if (context.wasPlaying) requestPlay(p)
      })
      const volume = preferences.getItem("media.volume")
      if (volume != null && Number(volume) >= 0 && Number(volume) <= 1) p.volume = Number(volume)
      if (context.volume != null) p.volume = context.volume
      if (context.muted != null) p.muted = context.muted
      on("volumechange", () => {
        context.volume = p.volume
        context.muted = p.muted
        preferences.setItem("media.volume", String(p.volume ?? 1))
      })
      on("ratechange", () => {
        if (player === p && !p.error) {
          context.rate = p.playbackRate
          preferences.setItem("ol.playback.rate", String(p.playbackRate))
        }
      })
      on("timeupdate", () => {
        if (player !== p || waitingForSource) return
        tools.tick()
        const seconds = p?.currentTime ?? 0
        if (!seconds) return
        context.restore = seconds
        emit("progress", seconds, durationOf())
      })

      on("seeking", () => {
        if (player !== p || waitingForSource) return
        seekStartedAt = nowMs()
        emit("seek")
      })
      on("seeked", () => {
        if (player !== p || waitingForSource || seekStartedAt <= 0) return
        context.restore = p.currentTime
        emit("progress", p.currentTime, durationOf())
        if (p.paused) emit("paused", p.currentTime)
        const startedAt = seekStartedAt
        seekStartedAt = 0
        onFrame(() => {
          if (player !== p) return
          noteMetric("seek", Math.max(0, nowMs() - startedAt))
        })
      })
      on("pause", () => {
        if (player === p && !waitingForSource && !p.error) context.wasPlaying = false
        if (player === p && !waitingForSource && !p.ended && (p?.currentTime || 0) > 0) emit("paused", p?.currentTime || 0)
      })
      on("loadeddata", () => {
        if (player === p) noteFirstFrame()
      })
      on("playing", () => {
        context.wasPlaying = true
        noteFirstFrame()
        if (failure.value) failure.value = null
        emit("progressResume")
      })
      on("ended", () => {
        if (player === p && !waitingForSource) emit("ended")
      })
      p.addEventListener("error", () => onSourceError(context.seq), { signal, once: true })
      onFrame(() => noteFirstFrame())
    }

    function handleKey(event: KeyboardEvent) {
      if (event.key === "Escape" && !event.defaultPrevented &&
          (tools.open.value || qualityOpen.value || infoOpen.value || panelOpen.value)) {
        event.preventDefault()
        showPanel(null)
        return
      }
      if (!event.defaultPrevented && !(event.composedPath()[0] as HTMLElement)?.closest?.("button,input,select,textarea")) onKeydown(event)
    }

    onMounted(() => {
      const skin = mountRef.value!.parentElement!
      for (const panel of ["quality", "tools", "danmaku", "info"] as const) {
        skin.shadowRoot?.querySelector(`[data-panel="${panel}"]`)?.addEventListener("select", () => showPanel(panel))
      }
      // 仅用 CSS 隐藏时，菜单的方向键仍会选中不可用的清晰度项。
      const qualityItem = skin.shadowRoot?.querySelector<HTMLElement>('[data-panel="quality"]')
      const danmakuItem = skin.shadowRoot?.querySelector<HTMLElement>('[data-panel="danmaku"]')
      // Custom element styles may override the HTML hidden attribute, so
      // remove restricted menu entries from layout as well as keyboard order.
      const forcedHidden = new Map<HTMLElement, {display: string; priority: string; hidden: boolean; disabled: string | null}>()
      function hideControl(control: HTMLElement | null | undefined, hidden: boolean) {
        if (!control) return
        if (hidden) {
          if (!forcedHidden.has(control)) forcedHidden.set(control, {
            display: control.style.getPropertyValue("display"), priority: control.style.getPropertyPriority("display"),
            hidden: control.hasAttribute("hidden"), disabled: control.getAttribute("aria-disabled"),
          })
          control.setAttribute("hidden", "")
          control.setAttribute("aria-disabled", "true")
          control.style.setProperty("display", "none", "important")
        } else {
          const prior = forcedHidden.get(control)
          if (!prior) return
          control.toggleAttribute("hidden", prior.hidden)
          if (prior.disabled === null) control.removeAttribute("aria-disabled")
          else control.setAttribute("aria-disabled", prior.disabled)
          if (prior.display) control.style.setProperty("display", prior.display, prior.priority)
          else control.style.removeProperty("display")
          forcedHidden.delete(control)
        }
      }
      watch(canShowDanmaku, enabled => {
        hideControl(danmakuItem, !enabled)
        if (!enabled) panelOpen.value = false
      }, { immediate: true })
      watch(() => props.restrictedSource, restricted => {
        for (const selector of ['[data-panel="tools"]', '[data-panel="info"]', 'media-cast-button']) {
          const control = skin.shadowRoot?.querySelector<HTMLElement>(selector)
          hideControl(control, restricted)
        }
        if (restricted) { onlineDanmaku.value = []; panelOpen.value = false; tools.open.value = false; infoOpen.value = false; qualityOpen.value = false }
      }, { immediate: true })
      watch([qualities, () => props.restrictedSource], ([options, restricted]) => {
        hideControl(qualityItem, restricted || !options.length)
        if (!restricted && options.length) {
          // Restore the legacy menu when a real quality plan arrives.
          qualityItem?.removeAttribute("hidden")
          qualityItem?.removeAttribute("aria-disabled")
        }
      }, { immediate: true })
      resizeObserver = new ResizeObserver(applyRotation)
      resizeObserver.observe(skin)
      resizeObserver.observe(mountRef.value!)
      resizeObserver.observe(hostRef.value!)
      document.addEventListener("fullscreenchange", applyRotation)
      document.addEventListener("keydown", handleKey)
      void openSource()
    })

    watch(
      [() => props.src, () => props.filePath],
      ([, path], [, oldPath]) => {
        if (props.restrictedSource) {
          sprite.reset()
          sprite.ensure()
        }
        if (path && path === oldPath && active.qualityId === "original" && active.seq === switchSeq) {
          active = { ...active, seq: ++switchSeq }
          hlsSource = props.src
          loadSource(active)
          return
        }
        startAtConsumed = false
        const video = techVideo()
        if (video) video.loop = false
        sprite.reset()
        // 换片源后旧的在线弹幕不再属于这一集；本地那份由父组件换掉
        onlineDanmaku.value = []
        qualityOpen.value = false
        void openSource()
        applyRotation()
      },
    )

    // Explicit protected compatibility switch and return. Preserve the
    // current position, play/pause, rate and volume through the existing engine.
    watch(() => props.compatibilitySource, (next, previous) => {
      if (next === previous || !mountRef.value) return
      if (next && !props.restrictedSource) { emit("compatibilityError"); return }
      qualityId.value = "original"
      const fromFailure = compatibilityFailedContext
      compatibilityFailedContext = false
      switchSource("original", { time: fromFailure ? active.restore : (player?.currentTime ?? active.restore),
        play: fromFailure ? active.wasPlaying : (player ? !player.paused : active.wasPlaying), consumeStart: true })
    })

    // 外部点了「重试」：按当前档位重新加载，位置与播放态保持。
    watch(
      () => props.reloadKey,
      () => reloadSource(),
    )

    // 父组件转发的播放信息操作（失败横幅里的备用方案按钮等）。
    watch(
      () => props.command?.seq,
      () => {
        const id = props.command?.id
        if (id) runInfoAction(id)
      },
    )

    watch(
      () => props.poster,
      (poster) => {
        mountRef.value?.querySelector("ol-lazy-video")?.setAttribute("poster", poster || "")
      },
    )

    watch(
      () => props.tracks,
      () => syncTracks(),
      { deep: true },
    )

    watch(
      () => [props.itemId, props.fileId, props.restrictedSource, props.publishedSpriteAvailable],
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
        if ((p?.currentTime ?? 0) > 5) return
        resumePending = true
        resumeTarget = value
        try {
          p.currentTime = value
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

    onBeforeUnmount(() => {
      ++qualityRequest
      ++switchSeq
      if (hadTranscode && activeFilePath) releaseTranscode(activeFilePath)
      hadTranscode = false
      sprite.dispose()
      resizeObserver?.disconnect()
      resizeObserver = null
      document.removeEventListener("fullscreenchange", applyRotation)
      document.removeEventListener("keydown", handleKey)
      const seconds = player?.currentTime ?? 0
      const length = durationOf()
      detachMedia()
      if (seconds > 0) emit("progress", seconds, length)
    })

    return () => {
      const labels = stageLabels(locale.value)
      const wideLabel = props.theater ? labels.exitTheater : labels.theater
      const webLabel = props.webFullscreen ? labels.exitWeb : labels.web
      return (
      <div
        ref={hostRef}
        class="ol-vjs-host"
        style={{
          "--subtitle-size": tools.font.value + "px",
          touchAction: tools.gestures.value ? "pan-y" : "auto",
          ...subtitleCssVars(tools.subtitleFont.value, tools.subtitleBg.value),
        }}
        onPointermove={tools.move}
        onPointerup={tools.up}
        onPointercancel={tools.up}
        tabindex={0}
        onMouseenter={() => (hovering.value = true)}
        onMouseleave={() => (hovering.value = false)}
        onPointerdown={(event: PointerEvent) => {
          if (event.composedPath().some(el => el instanceof HTMLElement && el.matches("button,input,select,.ol-stage-actions,.ol-danmaku-panel,.ol-quality-panel,.ol-playback-info-panel,.ol-play-tools,media-menu,media-controls-group"))) return
          tools.down(event)
        }}
      >
        <media-i18n lang={locale.value === "zh" ? "zh-CN" : "en"}>
        <video-player>
        <ol-video-skin class={["ol-vjs-fit", "video-skin", tools.open.value && "has-tools"]}>
          <div ref={mountRef} class="ol-vjs-mount" />
          {qualities.value.length > 0 && (
            <span slot="ol-quality" class="ol-quality-trigger">
              <svg viewBox="0 0 24 24" aria-hidden="true"><rect x="2" y="4" width="20" height="14" rx="2"/><path d="M8 21h8"/></svg>
              <span>{t("media.quality")}</span>
              <span>{qualityLabel()} ›</span>
            </span>
          )}
          <span slot="ol-tools" class="ol-settings-item ol-tools-trigger">
            <svg viewBox="0 0 24 24" aria-hidden="true"><path d="M3 7h5m4 0h9M3 17h9m4 0h5"/><circle cx="10" cy="7" r="2"/><circle cx="14" cy="17" r="2"/></svg>
            {t("media.tools_title")}
          </span>
          <span slot="ol-danmaku" class="ol-settings-item">
            <svg viewBox="0 0 24 24" aria-hidden="true"><path d="M4 4h16v13h-8l-5 4v-4H4zM8 9h8m-8 4h4"/></svg>
            {labels.settings}
          </span>
          <span slot="ol-info" class="ol-settings-item">
            <svg viewBox="0 0 24 24" aria-hidden="true"><circle cx="12" cy="12" r="9"/><path d="M12 7v2m0 2v6"/></svg>
            {t("media.playback_info")}
          </span>
          {tools.render(() => showPanel(null))}
          <div class="ol-stage-toolbar" slot="ol-actions">
            <div class="ol-stage-actions">
              <button class="ol-wide" title={wideLabel} aria-label={wideLabel} aria-pressed={props.theater}
                onClick={() => emit("theaterChange", !props.theater)}>
                <TheaterIcon style={{ width: "22px", height: "22px" }} />
              </button>
              <button class="ol-web-fullscreen" title={webLabel} aria-label={webLabel} aria-pressed={props.webFullscreen}
                onClick={() => emit("webFullscreenChange", !props.webFullscreen)}>
                <svg width="20" height="20" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" aria-hidden="true">
                  <rect x="2" y="4" width="20" height="16" rx="2" />
                  <path d="M2 8h20" />
                  {props.webFullscreen && <path d="M8 12h8v5H8z" />}
                </svg>
              </button>
            </div>
          </div>
          {danmakuItems.value.length > 0 ? (
            <DanmakuLayer items={danmakuItems.value} getTime={currentTimeSeconds} />
          ) : null}

          <PlaybackInfoPanel
            open={infoOpen.value}
            info={infoSnapshot()}
            diagnostics={buildPlaybackDiagnosticText(infoSnapshot())}
            onClose={() => showPanel(null)}
            onAction={runInfoAction}
          />

          {!props.restrictedSource && <DanmakuPanel
            key="normal"
            open={panelOpen.value}
            itemId={props.itemId}
            filePath={props.filePath}
            itemCount={danmakuItems.value.length}
            onClose={() => showPanel(null)}
            onOnline={(items: DanmakuItem[]) => { if (!props.restrictedSource) onlineDanmaku.value = items }}
            onSaved={(path: string) => { if (!props.restrictedSource) emit("danmakuSaved", path) }}
          />}

          <QualityPanel
            open={qualityOpen.value && qualities.value.length > 0}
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
              preferences.setItem("media.audioLanguage", lang ?? "")
              if (qualityId.value === "original" || plannedStream?.id === qualityId.value) applyQuality("auto")
              else switchSource(qualityId.value, { consumeStart: true })
            }}
            onBurn={(index: number) => {
              burnIndex.value = index
              if (qualityId.value !== "auto") applyQuality("auto")
              else switchSource("auto", { consumeStart: true })
            }}
            onSeek={(seconds: number) => {
              if (player) player.currentTime = seconds
              qualityOpen.value = false
            }}
          />
        </ol-video-skin>
        </video-player>
        </media-i18n>
        {/* A light-DOM sibling avoids the skin's shadow control/slot hit-testing
            clipping in a short playlist player. Keep only local read-only controls here. */}
        {props.restrictedSource && canShowDanmaku.value && <DanmakuPanel
          key="read-only"
          readOnly
          open={panelOpen.value}
          itemCount={danmakuItems.value.length}
          onClose={() => showPanel(null)}
        />}
      </div>
      )
    }
  },
})

import type { PlaybackPlanData, VideoQualitiesData, VideoQualityOption } from "~/api/fs"

/**
 * 播放器「播放信息」与诊断文本的纯逻辑。
 *
 * 面板显示的是一份从当前播放状态整理出来的快照（实际方式、触发原因、编码、音轨、字幕、
 * 可用操作、失败原因、重试次数与采样指标）；复制诊断时只输出这份快照，并再过一遍
 * {@link sanitizeDiagnostic}，确保签名 URL、凭据与本地绝对路径不会外泄。
 */

export type PlaybackFailureCode = "aborted" | "network" | "decode" | "unsupported" | "timeout" | "unknown"

/** 把 `<video>` 的 MediaError 归类成稳定的失败原因码；加载超时单独成类。 */
export function classifyPlaybackFailure(
  error: { code?: number } | null | undefined,
  timedOut = false,
): PlaybackFailureCode {
  if (timedOut) return "timeout"
  switch (error?.code) {
    case 1:
      return "aborted"
    case 2:
      return "network"
    case 3:
      return "decode"
    case 4:
      return "unsupported"
    default:
      return "unknown"
  }
}

/** 失败原因码对应的文案键（`media.fail_<code>`）。 */
export function failureMessageKey(code: PlaybackFailureCode | string | null | undefined): string {
  switch (code) {
    case "aborted":
    case "network":
    case "decode":
    case "unsupported":
    case "timeout":
      return `media.fail_${code}`
    default:
      return "media.fail_unknown"
  }
}

/** 服务端决策原因码（`container-unsupported` 等）→ 文案键；未知码返回空串，由界面原样显示。 */
export function playbackReasonKey(code: string): string {
  const normalized = (code || "").trim().toLowerCase().replace(/[^a-z0-9]+/g, "_").replace(/^_+|_+$/g, "")
  return normalized ? `media.play_reason_${normalized}` : ""
}

export interface PlaybackInfoFailure {
  code: string
  qualityId?: string
}

export interface PlaybackInfoMetrics {
  firstFrame: number[]
  seek: number[]
  resume: number[]
}

export interface PlaybackInfoInput {
  plan: PlaybackPlanData | null
  /** 计划请求失败 / 不可用的原因码（request-failed / not-found / not-local / ffmpeg-unavailable ...）。 */
  planUnavailable: string | null
  qualityId: string
  qualityMode: string
  qualityReason: string | null
  probe?: VideoQualitiesData["probe"]
  qualities: VideoQualityOption[]
  audioIndex: number
  burnIndex: number
  subtitle: { label?: string | null; language?: string | null } | null
  failure: PlaybackInfoFailure | null
  attempts: number
  maxAttempts: number
  sessionId?: string | null
  metrics?: PlaybackInfoMetrics
}

export interface PlaybackInfoAction {
  id: string
  labelKey: string
}

export interface PlaybackInfoSnapshot {
  mode: "direct" | "remux" | "audio_transcode" | "video_transcode"
  modeLabelKey: string
  qualityId: string
  qualityLabel: string | null
  container: string | null
  /** 决策依据 / 降级原因码（服务端 reasons 与不可用原因合并）。 */
  reasons: string[]
  bitrate: number
  video: { codec: string | null; width: number | null; height: number | null; fps: number | null } | null
  audio: { codec: string | null; label: string | null; channels: number | null; language: string | null } | null
  subtitle: { label: string | null; language: string | null } | null
  actions: PlaybackInfoAction[]
  failure: { code: string; labelKey: string } | null
  retries: { used: number; max: number }
  sessionId: string | null
  metrics: PlaybackInfoMetrics
}

const EMPTY_METRICS: PlaybackInfoMetrics = { firstFrame: [], seek: [], resume: [] }

/** 按当前档位判断实际播放方式：原画=直放，remux/audio 走流式转封装，其余档位走 HLS 视频转码。 */
export function actualPlaybackMode(qualityId: string): PlaybackInfoSnapshot["mode"] {
  if (qualityId === "remux") return "remux"
  if (qualityId === "audio") return "audio_transcode"
  if (qualityId === "original") return "direct"
  return "video_transcode"
}

function modeLabelKey(mode: PlaybackInfoSnapshot["mode"]): string {
  switch (mode) {
    case "remux":
      return "media.playback_mode_remux"
    case "audio_transcode":
      return "media.playback_mode_audio"
    case "video_transcode":
      return "media.playback_mode_hls"
    default:
      return "media.playback_mode_direct"
  }
}

/** 可选操作：重试、切回原画，以及服务端计划 / 分档确认可用的备选方式（排除当前档位）。 */
export function playbackActions(input: PlaybackInfoInput): PlaybackInfoAction[] {
  const actions: PlaybackInfoAction[] = []
  const current = input.qualityId
  const plan = input.plan
  const usable = Boolean(plan?.ok && plan.available)

  if (input.failure) actions.push({ id: "retry", labelKey: "media.playback_action_retry" })
  if (current !== "original") actions.push({ id: "original", labelKey: "media.playback_action_original" })
  if (usable && plan?.mode === "remux" && current !== "remux") {
    actions.push({ id: "remux", labelKey: "media.playback_action_remux" })
  }
  if (usable && plan?.mode === "audio_transcode" && current !== "audio") {
    actions.push({ id: "audio", labelKey: "media.playback_action_audio" })
  }
  if ((input.qualities.length > 0 || (usable && plan?.mode === "video_transcode")) && current !== "auto") {
    actions.push({ id: "auto", labelKey: "media.playback_action_hls" })
  }
  // 去重（例如 original 分支与备选分支同 id 不会重复，但保持结果稳定）
  return actions.filter((action, index) => actions.findIndex((entry) => entry.id === action.id) === index)
}

/** 整理出播放信息快照；组件渲染与诊断文本都以它为准。 */
export function buildPlaybackInfo(input: PlaybackInfoInput): PlaybackInfoSnapshot {
  const mode = actualPlaybackMode(input.qualityId)
  const plan = input.plan
  const probe = input.probe
  const audio = probe?.audio?.[input.audioIndex] ?? probe?.audio?.[0]

  const reasons: string[] = []
  if (plan?.ok) reasons.push(...(plan.reasons ?? []))
  if (input.planUnavailable) reasons.push(input.planUnavailable)
  if (input.qualityReason) reasons.push(input.qualityReason)
  const uniqueReasons = reasons.filter((reason, index) => reason && reasons.indexOf(reason) === index)

  const currentQuality = input.qualities.find((entry) => entry.id === input.qualityId)
  const qualityLabel =
    input.qualityId === "original"
      ? "media.quality_original"
      : input.qualityId === "auto"
        ? "media.auto_quality"
        : null

  const chosenVideo = plan?.video?.[0]
  const video = chosenVideo
    ? {
        codec: chosenVideo.codec ?? null,
        width: chosenVideo.width ?? null,
        height: chosenVideo.height ?? null,
        fps: chosenVideo.fps ?? null,
      }
    : probe
      ? { codec: probe.codec || null, width: probe.width || null, height: probe.height || null, fps: probe.fps || null }
      : null

  const selectedAudio = plan?.audio?.find((entry) => entry.index === audio?.index)
    ?? plan?.audio?.find((entry) => entry.default)
    ?? (audio ? null : plan?.audio?.[0])
    ?? null
  const audioInfo = audio || selectedAudio
    ? {
        codec: audio?.codec ?? selectedAudio?.codec ?? null,
        label: audio?.title || selectedAudio?.title || selectedAudio?.language || null,
        channels: selectedAudio?.channels ?? null,
        language: audio?.language || selectedAudio?.language || null,
      }
    : null

  return {
    mode,
    modeLabelKey: modeLabelKey(mode),
    qualityId: input.qualityId,
    qualityLabel: qualityLabel ?? currentQuality?.label ?? null,
    container: plan?.container ?? null,
    reasons: uniqueReasons,
    bitrate: plan?.bitrate || probe?.bitrate || 0,
    video,
    audio: audioInfo,
    subtitle: input.subtitle ? { label: input.subtitle.label || null, language: input.subtitle.language || null } : null,
    actions: playbackActions(input),
    failure: input.failure
      ? { code: input.failure.code, labelKey: failureMessageKey(input.failure.code) }
      : null,
    retries: { used: Math.max(0, input.attempts), max: Math.max(0, input.maxAttempts) },
    sessionId: input.sessionId ?? plan?.sessionId ?? null,
    metrics: input.metrics ?? EMPTY_METRICS,
  }
}

/**
 * 脱敏：复制诊断前必过一遍。
 *
 * 去掉 URL 里的凭据、敏感 query 参数（签名 / 口令 / 令牌等）、Bearer/JWT、Windows / UNC
 * 路径，以及常见本机根目录下的 POSIX 绝对路径。
 */
export function sanitizeDiagnostic(text: string): string {
  if (!text) return ""
  let out = text
  // URL 用户名口令：scheme://user:pass@host
  out = out.replace(/\b([a-z][a-z0-9+.-]*:\/\/)([^/\s@:]+)(?::[^/\s@]*)?@/gi, "$1***@")
  // 敏感 query 参数（保留参数名，只抹掉值）
  out = out.replace(
    /([?&](?:sign|password|pass|pwd|token|key|secret|auth|authorization|credential|sig|access_token|api_key|apikey)=)[^&#\s'"<>，。；）)]+/gi,
    "$1***",
  )
  // Bearer 令牌与 JWT
  out = out.replace(/\b(Bearer\s+)[A-Za-z0-9._~+/-]+=*/gi, "$1***")
  out = out.replace(/\beyJ[A-Za-z0-9_-]{8,}\.[A-Za-z0-9_-]{8,}\.[A-Za-z0-9_-]{4,}/g, "***")
  // Windows 盘符路径与 UNC 共享路径
  out = out.replace(/\b[A-Za-z]:[\\/][^\s"'<>|，。；）)]*/g, "<local-path>")
  out = out.replace(/\\\\[^\s"'<>|，。；）)]+/g, "<local-path>")
  // 常见本机 POSIX 根目录绝对路径
  out = out.replace(
    /(?:^|(?<=[\s(=:"'，。；]))\/(?:home|Users|root|private|Volumes|mnt|media|var|tmp|opt|srv|data|storage|run)\/[^\s"'<>|，。；）)]*/g,
    "<local-path>",
  )
  return out
}

/** 生成可复制的文本诊断（只来自快照，不含任何 URL；最后统一脱敏）。 */
export function buildPlaybackDiagnosticText(info: PlaybackInfoSnapshot): string {
  const lines: string[] = ["OpenList playback diagnostics"]
  lines.push(`mode: ${info.mode}`)
  lines.push(`quality: ${info.qualityId}${info.qualityLabel ? ` (${info.qualityLabel})` : ""}`)
  if (info.container) lines.push(`container: ${info.container}`)
  if (info.bitrate > 0) lines.push(`bitrate: ${Math.round(info.bitrate / 1000)} kbps`)
  if (info.reasons.length > 0) lines.push(`reasons: ${info.reasons.join(", ")}`)
  if (info.video) {
    const parts = [
      info.video.codec ?? "?",
      info.video.width && info.video.height ? `${info.video.width}x${info.video.height}` : "",
      info.video.fps ? `${Math.round(info.video.fps * 100) / 100}fps` : "",
    ].filter(Boolean)
    lines.push(`video: ${parts.join(" ")}`)
  }
  if (info.audio) {
    const parts = [
      info.audio.codec ?? "?",
      info.audio.label ?? "",
      info.audio.language ?? "",
      info.audio.channels ? `${info.audio.channels}ch` : "",
    ].filter(Boolean)
    lines.push(`audio: ${parts.join(" ")}`)
  }
  lines.push(`subtitle: ${info.subtitle ? [info.subtitle.label, info.subtitle.language].filter(Boolean).join(" ") || "track" : "off"}`)
  if (info.actions.length > 0) lines.push(`actions: ${info.actions.map((action) => action.id).join(", ")}`)
  lines.push(`failure: ${info.failure ? info.failure.code : "none"}`)
  lines.push(`retries: ${info.retries.used}/${info.retries.max}`)
  const metric = (values: number[], unit: string): string =>
    values.length > 0 ? `[${values.join(", ")}] median=${medianValue(values) ?? "-"}${unit}` : "none"
  lines.push(`first_frame: ${metric(info.metrics.firstFrame, "ms")}`)
  lines.push(`seek: ${metric(info.metrics.seek, "ms")}`)
  lines.push(`resume: ${metric(info.metrics.resume, "s")}`)
  if (info.sessionId) lines.push(`session: ${info.sessionId}`)
  return sanitizeDiagnostic(lines.join("\n"))
}

/** 中位数：偶数个取中间两数均值，保留两位小数；空数组返回 null。 */
export function medianValue(values: number[]): number | null {
  const clean = values.filter((value) => Number.isFinite(value)).sort((a, b) => a - b)
  if (clean.length === 0) return null
  const middle = Math.floor(clean.length / 2)
  const raw = clean.length % 2 === 1 ? clean[middle]! : (clean[middle - 1]! + clean[middle]!) / 2
  return Math.round((raw + Number.EPSILON) * 100) / 100
}

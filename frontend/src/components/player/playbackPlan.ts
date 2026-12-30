import type { PlaybackCapabilitiesRequest, PlaybackPlanData } from "~/api/fs"

/**
 * 播放器接入 `/fs/playback_plan` 的纯逻辑辅助：
 * 浏览器能力探测、可播地址的 MIME 推断，以及把计划结果映射成播放源。
 * 放在组件外便于单测，也让 `VideoJsStage` 里的换源逻辑保持简短。
 */

/** 容器探测器：MIME 只用于询问 `canPlayType`，不用于给 `<video>` 赋值。 */
const CONTAINER_PROBES: ReadonlyArray<readonly [string, string]> = [
  ["mp4", "video/mp4"],
  ["webm", "video/webm"],
  ["mkv", "video/x-matroska"],
]

/** 视频编码探测器：附带常见 Profile/Level，尽量贴近真实浏览器支持的编码档。 */
const VIDEO_CODEC_PROBES: ReadonlyArray<readonly [string, string]> = [
  ["h264", 'video/mp4; codecs="avc1.42E01E"'],
  ["hevc", 'video/mp4; codecs="hvc1.1.6.L93.B0"'],
  ["vp8", 'video/webm; codecs="vp8"'],
  ["vp9", 'video/webm; codecs="vp09.00.10.08"'],
  ["av1", 'video/mp4; codecs="av01.0.04M.08"'],
]

/** 音频编码探测器。 */
const AUDIO_CODEC_PROBES: ReadonlyArray<readonly [string, string]> = [
  ["aac", 'audio/mp4; codecs="mp4a.40.2"'],
  ["mp3", "audio/mpeg"],
  ["opus", 'audio/webm; codecs="opus"'],
  ["vorbis", 'audio/webm; codecs="vorbis"'],
  ["flac", "audio/flac"],
]

function originBase(): string {
  return typeof location === "undefined" ? "http://localhost" : location.origin
}

/** 同源地址压成相对路径（与前端其它媒体地址的习惯一致），跨域地址保留绝对地址。 */
function toLocalUrl(url: string): string {
  const base = originBase()
  try {
    const parsed = new URL(url, base)
    return parsed.origin === base ? `${parsed.pathname}${parsed.search}` : parsed.toString()
  } catch {
    return url
  }
}

/**
 * 探测当前浏览器的容器 / 编解码能力，作为 `/fs/playback_plan` 的请求字段。
 * 探测不到的类目直接省略，服务端会回退到常见浏览器默认能力（mp4/webm 等）。
 */
export function detectPlaybackCapabilities(
  video: Pick<HTMLVideoElement, "canPlayType"> | null = typeof document === "undefined"
    ? null
    : document.createElement("video"),
): PlaybackCapabilitiesRequest {
  if (!video) return {}
  const canPlay = (type: string): boolean => {
    try {
      return Boolean(video.canPlayType(type))
    } catch {
      return false
    }
  }

  const containers = CONTAINER_PROBES.filter(([, type]) => canPlay(type)).map(([name]) => name)
  const videoCodecs = VIDEO_CODEC_PROBES.filter(([, type]) => canPlay(type)).map(([name]) => name)
  const audioCodecs = AUDIO_CODEC_PROBES.filter(([, type]) => canPlay(type)).map(([name]) => name)

  const capabilities: PlaybackCapabilitiesRequest = { requires_progressive_video: true }
  if (containers.length > 0) capabilities.containers = containers
  if (videoCodecs.length > 0) capabilities.video_codecs = videoCodecs
  if (audioCodecs.length > 0) capabilities.audio_codecs = audioCodecs
  if (
    typeof window !== "undefined" &&
    typeof window.matchMedia === "function" &&
    window.matchMedia("(dynamic-range: high)").matches
  ) {
    capabilities.supports_hdr = true
  }
  return capabilities
}

/** 从媒体地址的 query 里取签名（`/p/...`、`/d/...` 都带同一个 `sign` 参数）。 */
export function extractSignFromSource(src: string): string | undefined {
  if (!src) return undefined
  try {
    return new URL(src, originBase()).searchParams.get("sign") ?? undefined
  } catch {
    return undefined
  }
}

/**
 * 推断媒体地址的 MIME。
 *
 * `/p/{path}` 的转码地址没有扩展名，必须优先看 `type` / `fmt` query：
 * - `type=hls` → HLS 清单；
 * - `type=remux|audio` → 按 `fmt` 决定 mp4 / webm / mkv 的 MIME；
 * - 其余仍按路径扩展名推断，默认按 MP4（兼容签名代理地址）。
 */
export function sourceMimeType(src: string): string {
  let url: URL
  try {
    url = new URL(src, originBase())
  } catch {
    return "video/mp4"
  }
  const type = url.searchParams.get("type")?.toLowerCase()
  if (type === "hls") return "application/x-mpegURL"
  if (type === "remux" || type === "audio") {
    const container = url.searchParams.get("fmt")?.toLowerCase()
    if (container === "webm") return "video/webm"
    if (container === "mkv") return "video/x-matroska"
    return "video/mp4"
  }

  const path = (url.pathname.endsWith("/stream") && url.searchParams.get("file") || url.pathname).toLowerCase()
  if (path.endsWith(".m3u8")) return "application/x-mpegURL"
  if (path.endsWith(".mpd")) return "application/dash+xml"
  if (path.endsWith(".webm")) return "video/webm"
  if (path.endsWith(".ogv") || path.endsWith(".ogg")) return "video/ogg"
  return "video/mp4"
}

/**
 * 「原画」对应的播放地址。
 *
 * - Direct Play：保持父组件给的原地址（可能是驱动直链或签名原片源）；
 * - Remux / 仅音频转码：用计划给出的 `/p?...&type=remux|audio` 流式地址；
 * - 视频转码：有建议档位时交给清晰度切换（`qualityId`）走 HLS，没有档位时才直接用计划地址。
 * 计划不可用（远端盘、未装 ffmpeg、请求失败、服务端资源关闭）时一律退回原地址，
 * 保持接入计划之前的行为。
 */
export function resolveOriginalSource(originalSrc: string, plan: PlaybackPlanData | null): string {
  if (!plan || !plan.ok || !plan.available || !plan.url) return originalSrc
  const mode = plan.mode ?? ""
  if (mode === "remux" || mode === "audio_transcode") return toLocalUrl(plan.url)
  if (mode === "video_transcode" && !plan.qualityId) return toLocalUrl(plan.url)
  return originalSrc
}

/** 新文件起播时的默认档位：需要视频转码且计划给出了建议档位时直接用该档 HLS，否则用原画。 */
export function resolveInitialQuality(plan: PlaybackPlanData | null): string {
  if (!plan || !plan.ok || !plan.available) return "original"
  if (plan.mode !== "video_transcode") return "original"
  return plan.qualityId || "original"
}

import type { PlaybackInfoMetrics } from "./playbackInfo"

/**
 * 播放实测指标：冷启动首帧、拖动到恢复画面、续播偏差。
 *
 * 每个条件（设备 / 浏览器 / 文件）保留最近 3 次原始值并给出中位数 ——
 * 单次冷启动受磁盘缓存、网络波动影响很大，中位数更能反映常见体验。
 * 纯函数与 localStorage 读写分开，便于单测。
 */

export type PlaybackMetricKind = "first_frame" | "seek" | "resume"

export interface PlaybackMetricEntry {
  kind: PlaybackMetricKind
  value: number
  at: string
}

/** 每类指标保留的原始采样数（相同条件跑 3 次）。 */
export const PLAYBACK_METRIC_SAMPLES = 3

/** 追加一次采样：非有限值 / 负数直接忽略，每类只留最近 N 条。 */
export function appendMetric(
  entries: PlaybackMetricEntry[],
  kind: PlaybackMetricKind,
  value: number,
  at: string = new Date().toISOString(),
): PlaybackMetricEntry[] {
  if (!Number.isFinite(value) || value < 0) return entries
  const rounded = Math.round(value * 100) / 100
  const next = [...entries, { kind, value: rounded, at }]
  return (["first_frame", "seek", "resume"] as PlaybackMetricKind[]).flatMap((entryKind) =>
    next.filter((entry) => entry.kind === entryKind).slice(-PLAYBACK_METRIC_SAMPLES),
  )
}

function valuesOf(entries: PlaybackMetricEntry[], kind: PlaybackMetricKind): number[] {
  return entries
    .filter((entry) => entry.kind === kind)
    .slice(-PLAYBACK_METRIC_SAMPLES)
    .map((entry) => entry.value)
}

/** 把原始采样整理成面板使用的三类数组（保持采样顺序）。 */
export function summarizePlaybackMetrics(entries: PlaybackMetricEntry[]): PlaybackInfoMetrics {
  return {
    firstFrame: valuesOf(entries, "first_frame"),
    seek: valuesOf(entries, "seek"),
    resume: valuesOf(entries, "resume"),
  }
}

export function metricStorageKey(key: string): string {
  return `ol.playback.metrics.${key}`
}

/** 读取某条件的采样；存储不可用或内容损坏时返回空摘要。 */
export function loadPlaybackMetrics(key: string): PlaybackInfoMetrics {
  const empty: PlaybackInfoMetrics = { firstFrame: [], seek: [], resume: [] }
  if (typeof localStorage === "undefined" || !key) return empty
  try {
    const raw = localStorage.getItem(metricStorageKey(key))
    if (!raw) return empty
    const parsed: unknown = JSON.parse(raw)
    if (!Array.isArray(parsed)) return empty
    const entries = parsed.filter(
      (entry): entry is PlaybackMetricEntry =>
        Boolean(entry) &&
        typeof entry === "object" &&
        typeof (entry as PlaybackMetricEntry).value === "number" &&
        Number.isFinite((entry as PlaybackMetricEntry).value) &&
        ["first_frame", "seek", "resume"].includes((entry as PlaybackMetricEntry).kind),
    )
    return summarizePlaybackMetrics(entries)
  } catch {
    return empty
  }
}

/** 记录一次采样并返回最新摘要（写入失败不影响播放）。 */
export function recordPlaybackMetric(key: string, kind: PlaybackMetricKind, value: number): PlaybackInfoMetrics {
  const current = loadPlaybackMetrics(key)
  const entries: PlaybackMetricEntry[] = [
    ...current.firstFrame.map((value) => ({ kind: "first_frame" as const, value, at: "" })),
    ...current.seek.map((value) => ({ kind: "seek" as const, value, at: "" })),
    ...current.resume.map((value) => ({ kind: "resume" as const, value, at: "" })),
  ]
  const next = appendMetric(entries, kind, value)
  const summary = summarizePlaybackMetrics(next)
  if (typeof localStorage !== "undefined" && key) {
    try {
      localStorage.setItem(metricStorageKey(key), JSON.stringify(next))
    } catch {
      // 隐私模式 / 存储满：只影响下次打开面板的历史采样，忽略
    }
  }
  return summary
}

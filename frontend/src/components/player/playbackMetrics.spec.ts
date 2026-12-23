import { afterEach, beforeEach, describe, expect, it, vi } from "vitest"
import {
  appendMetric,
  loadPlaybackMetrics,
  metricStorageKey,
  PLAYBACK_METRIC_SAMPLES,
  recordPlaybackMetric,
  summarizePlaybackMetrics,
  type PlaybackMetricEntry,
} from "./playbackMetrics"

const KEY = "file.42"

beforeEach(() => {
  localStorage.clear()
})
afterEach(() => {
  localStorage.clear()
})

describe("appendMetric", () => {
  it("同类指标只保留最近 3 次，数值四舍五入到两位小数", () => {
    let entries: PlaybackMetricEntry[] = []
    for (const value of [100, 120.456, 90, 80.2]) entries = appendMetric(entries, "first_frame", value, "t")
    expect(entries.filter((entry) => entry.kind === "first_frame").map((entry) => entry.value)).toEqual([120.46, 90, 80.2])
    expect(PLAYBACK_METRIC_SAMPLES).toBe(3)
  })

  it("忽略负数与非有限值", () => {
    const base = appendMetric([], "seek", 50, "t")
    expect(appendMetric(base, "seek", -1, "t")).toEqual(base)
    expect(appendMetric(base, "seek", Number.NaN, "t")).toEqual(base)
    expect(appendMetric(base, "seek", Number.POSITIVE_INFINITY, "t")).toEqual(base)
  })

  it("三类指标互不覆盖", () => {
    let entries = appendMetric([], "first_frame", 1000, "t")
    entries = appendMetric(entries, "seek", 250, "t")
    entries = appendMetric(entries, "resume", 0.5, "t")
    expect(summarizePlaybackMetrics(entries)).toEqual({
      firstFrame: [1000],
      seek: [250],
      resume: [0.5],
    })
  })
})

describe("loadPlaybackMetrics / recordPlaybackMetric", () => {
  it("没有记录或记录损坏时返回空摘要", () => {
    expect(loadPlaybackMetrics(KEY)).toEqual({ firstFrame: [], seek: [], resume: [] })
    localStorage.setItem(metricStorageKey(KEY), "{not json")
    expect(loadPlaybackMetrics(KEY)).toEqual({ firstFrame: [], seek: [], resume: [] })
    localStorage.setItem(metricStorageKey(KEY), JSON.stringify({ firstFrame: [100] }))
    expect(loadPlaybackMetrics(KEY)).toEqual({ firstFrame: [], seek: [], resume: [] })
    expect(loadPlaybackMetrics("")).toEqual({ firstFrame: [], seek: [], resume: [] })
  })

  it("只接受合法指标条目，并按类别限制数量", () => {
    localStorage.setItem(metricStorageKey(KEY), JSON.stringify([
      { kind: "first_frame", value: 900, at: "" },
      { kind: "first_frame", value: "900", at: "" },
      { kind: "unknown", value: 10, at: "" },
      { kind: "seek", value: 200, at: "" },
      { kind: "first_frame", value: 700, at: "" },
      { kind: "first_frame", value: 500, at: "" },
      { kind: "first_frame", value: 600, at: "" },
    ]))
    const metrics = loadPlaybackMetrics(KEY)
    expect(metrics.firstFrame).toEqual([700, 500, 600])
    expect(metrics.seek).toEqual([200])
  })

  it("记录后立即返回累计摘要，并按条件隔离存储", () => {
    expect(recordPlaybackMetric(KEY, "first_frame", 1100.555)).toEqual({
      firstFrame: [1100.56],
      seek: [],
      resume: [],
    })
    recordPlaybackMetric(KEY, "seek", 320)
    recordPlaybackMetric(KEY, "first_frame", 900)
    recordPlaybackMetric(KEY, "first_frame", 800)
    recordPlaybackMetric(KEY, "first_frame", 700)

    const metrics = loadPlaybackMetrics(KEY)
    expect(metrics.firstFrame).toEqual([900, 800, 700])
    expect(metrics.seek).toEqual([320])
    expect(metrics.resume).toEqual([])
    expect(localStorage.getItem(metricStorageKey("file.43"))).toBeNull()
    expect(JSON.parse(localStorage.getItem(metricStorageKey(KEY))!).length).toBe(4)
  })

  it("存储写入失败不影响返回值", () => {
    const spy = vi.spyOn(Storage.prototype, "setItem").mockImplementation(() => {
      throw new Error("quota exceeded")
    })
    try {
      expect(recordPlaybackMetric(KEY, "resume", 1.25).resume).toEqual([1.25])
    } finally {
      spy.mockRestore()
    }
  })
})

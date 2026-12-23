import { describe, expect, it } from "vitest"
import type { PlaybackPlanData } from "~/api/fs"
import {
  actualPlaybackMode,
  buildPlaybackDiagnosticText,
  buildPlaybackInfo,
  classifyPlaybackFailure,
  failureMessageKey,
  medianValue,
  playbackActions,
  playbackReasonKey,
  sanitizeDiagnostic,
  type PlaybackInfoInput,
} from "./playbackInfo"

function planData(overrides: Partial<PlaybackPlanData> = {}): PlaybackPlanData {
  return {
    ok: true,
    available: true,
    mode: "direct",
    container: "mp4",
    sessionId: "sess-1",
    reasons: ["container-unsupported", "audio-codec-unsupported"],
    bitrate: 2_400_000,
    video: [{ index: 0, codec: "h264", width: 1920, height: 1080, fps: 23.976 }],
    audio: [
      { index: 1, codec: "aac", channels: 2, language: "jpn", title: "Japanese", default: true },
      { index: 2, codec: "ac3", channels: 6, language: "eng", title: "English" },
    ],
    ...overrides,
  }
}

function input(overrides: Partial<PlaybackInfoInput> = {}): PlaybackInfoInput {
  return {
    plan: planData(),
    planUnavailable: null,
    qualityId: "original",
    qualityMode: "original",
    qualityReason: null,
    qualities: [],
    audioIndex: 1,
    burnIndex: -1,
    subtitle: { label: "简体", language: "chi" },
    failure: null,
    attempts: 0,
    maxAttempts: 3,
    metrics: { firstFrame: [1200, 800, 900], seek: [300], resume: [0.4] },
    ...overrides,
  }
}

describe("actualPlaybackMode", () => {
  it("按档位映射实际播放方式", () => {
    expect(actualPlaybackMode("original")).toBe("direct")
    expect(actualPlaybackMode("remux")).toBe("remux")
    expect(actualPlaybackMode("audio")).toBe("audio_transcode")
    expect(actualPlaybackMode("720p")).toBe("video_transcode")
    expect(actualPlaybackMode("auto")).toBe("video_transcode")
  })
})

describe("classifyPlaybackFailure / failureMessageKey", () => {
  it("把 MediaError 归类为稳定原因码", () => {
    expect(classifyPlaybackFailure({ code: 1 })).toBe("aborted")
    expect(classifyPlaybackFailure({ code: 2 })).toBe("network")
    expect(classifyPlaybackFailure({ code: 3 })).toBe("decode")
    expect(classifyPlaybackFailure({ code: 4 })).toBe("unsupported")
    expect(classifyPlaybackFailure({ code: 99 })).toBe("unknown")
    expect(classifyPlaybackFailure(null)).toBe("unknown")
    expect(classifyPlaybackFailure({ code: 2 }, true)).toBe("timeout")
  })

  it("每个原因码都有对应文案键，未知码回落 unknown", () => {
    expect(failureMessageKey("network")).toBe("media.fail_network")
    expect(failureMessageKey("timeout")).toBe("media.fail_timeout")
    expect(failureMessageKey("something")).toBe("media.fail_unknown")
    expect(failureMessageKey(null)).toBe("media.fail_unknown")
  })
})

describe("playbackReasonKey", () => {
  it("把服务端原因码转成词典键并规范化", () => {
    expect(playbackReasonKey("container-unsupported")).toBe("media.play_reason_container_unsupported")
    expect(playbackReasonKey(" Audio-Codec_Unsupported ")).toBe("media.play_reason_audio_codec_unsupported")
    expect(playbackReasonKey("")).toBe("")
    expect(playbackReasonKey("---")).toBe("")
  })
})

describe("playbackActions", () => {
  it("失败时给重试，非原画给切回原画", () => {
    const actions = playbackActions(input({ failure: { code: "network" }, qualityId: "720p" }))
    expect(actions.map((entry) => entry.id)).toEqual(["retry", "original"])
  })

  it("只在服务端确认可用时提供转封装 / 音频 / HLS 备选，且排除当前档位", () => {
    const remux = playbackActions(input({ plan: planData({ mode: "remux" }) }))
    expect(remux.map((entry) => entry.id)).toEqual(["remux"])

    const remuxWithQualities = playbackActions(input({
      plan: planData({ mode: "remux" }),
      qualities: [{ id: "1080p", label: "1080P", height: 1080 }],
    }))
    expect(remuxWithQualities.map((entry) => entry.id)).toEqual(["remux", "auto"])

    const audio = playbackActions(input({ plan: planData({ mode: "audio_transcode" }), qualityId: "audio" }))
    expect(audio.map((entry) => entry.id)).toEqual(["original"])

    const unavailable = playbackActions(input({ plan: planData({ mode: "remux", available: false }) }))
    expect(unavailable).toEqual([])

    const hls = playbackActions(input({
      plan: planData({ mode: "video_transcode" }),
      qualityId: "720p",
      qualities: [{ id: "1080p", label: "1080P", height: 1080 }, { id: "720p", label: "720P", height: 720 }],
    }))
    expect(hls.map((entry) => entry.id)).toEqual(["original", "auto"])
  })
})

describe("buildPlaybackInfo", () => {
  it("整理方式、原因、编码、音轨与字幕", () => {
    const info = buildPlaybackInfo(input({ qualityReason: "manual_quality", attempts: 2 }))
    expect(info.mode).toBe("direct")
    expect(info.modeLabelKey).toBe("media.playback_mode_direct")
    expect(info.qualityLabel).toBe("media.quality_original")
    expect(info.container).toBe("mp4")
    expect(info.reasons).toEqual(["container-unsupported", "audio-codec-unsupported", "manual_quality"])
    expect(info.video).toEqual({ codec: "h264", width: 1920, height: 1080, fps: 23.976 })
    expect(info.audio).toEqual({ codec: "aac", label: "Japanese", channels: 2, language: "jpn" })
    expect(info.subtitle).toEqual({ label: "简体", language: "chi" })
    expect(info.retries).toEqual({ used: 2, max: 3 })
    expect(info.sessionId).toBe("sess-1")
    expect(info.metrics.firstFrame).toEqual([1200, 800, 900])
  })

  it("计划失败时用不可用原因与探测信息兜底", () => {
    const info = buildPlaybackInfo(input({
      plan: null,
      planUnavailable: "not-local",
      qualityId: "720p",
      qualities: [{ id: "720p", label: "720P", height: 720 }],
      probe: {
        codec: "hevc",
        width: 3840,
        height: 2160,
        fps: 24,
        bitrate: 5_000_000,
        audio: [{ index: 0, codec: "ac3", language: "eng", title: "English" }],
        subtitles: [],
        chapters: [],
      },
      audioIndex: 0,
      failure: { code: "decode", qualityId: "720p" },
    }))
    expect(info.mode).toBe("video_transcode")
    expect(info.qualityLabel).toBe("720P")
    expect(info.reasons).toEqual(["not-local"])
    expect(info.video).toEqual({ codec: "hevc", width: 3840, height: 2160, fps: 24 })
    expect(info.audio).toEqual({ codec: "ac3", label: "English", channels: null, language: "eng" })
    expect(info.failure).toEqual({ code: "decode", labelKey: "media.fail_decode" })
    expect(info.bitrate).toBe(5_000_000)
  })

  it("重复原因去重但保持首次出现顺序", () => {
    const info = buildPlaybackInfo(input({
      plan: planData({ reasons: ["container-unsupported", "container-unsupported"] }),
      planUnavailable: "container-unsupported",
      qualityReason: "manual_auto",
    }))
    expect(info.reasons).toEqual(["container-unsupported", "manual_auto"])
  })
})

describe("buildPlaybackDiagnosticText / sanitizeDiagnostic", () => {
  it("导出的诊断只含快照字段，不含 URL", () => {
    const info = buildPlaybackInfo(input({ failure: { code: "network" }, attempts: 1 }))
    const text = buildPlaybackDiagnosticText(info)
    expect(text).toContain("mode: direct")
    expect(text).toContain("quality: original (media.quality_original)")
    expect(text).toContain("reasons: container-unsupported, audio-codec-unsupported")
    expect(text).toContain("failure: network")
    expect(text).toContain("retries: 1/3")
    expect(text).toContain("first_frame: [1200, 800, 900] median=900ms")
    expect(text).toContain("seek: [300] median=300ms")
    expect(text).toContain("resume: [0.4] median=0.4s")
    expect(text).not.toContain("http")
    expect(text).not.toContain("/p/")
  })

  it("脱敏签名、凭据、令牌与本地绝对路径", () => {
    const raw = [
      "url: https://user:secret@example.com/p/movie.mp4?type=remux&sign=abc123&password=pw&token=tok",
      "origin: http://localhost:5244/p/a.mkv?sign=xyz",
      "Authorization: Bearer eyJhbGciOi.payload.sig",
      "jwt eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiIxMjM0NTY3ODkwIn0.abcDEF123",
      "win: C:\\Users\\alice\\Videos\\secret.mkv",
      "unc: \\\\nas\\share\\movie.mp4",
      "posix: /home/alice/videos/movie.mp4",
      "mac: /Users/bob/Movies/a.mov",
      "relative: videos/sub/a.mp4",
    ].join("\n")
    const clean = sanitizeDiagnostic(raw)
    expect(clean).not.toContain("secret@")
    expect(clean).not.toContain("abc123")
    expect(clean).not.toContain("password=pw")
    expect(clean).not.toContain("token=tok")
    expect(clean).not.toContain("xyz")
    expect(clean).not.toContain("eyJhbGciOi")
    expect(clean).not.toContain("alice")
    expect(clean).not.toContain("bob")
    expect(clean).not.toContain("\\\\nas")
    expect(clean).toContain("https://***@example.com/p/movie.mp4?type=remux&sign=***&password=***&token=***")
    expect(clean).toContain("<local-path>")
    expect(clean).toContain("relative: videos/sub/a.mp4")
    expect(sanitizeDiagnostic("")).toBe("")
  })
})

describe("medianValue", () => {
  it("奇数取中间、偶数取均值、忽略非有限值并保留两位小数", () => {
    expect(medianValue([])).toBeNull()
    expect(medianValue([Number.NaN, Number.POSITIVE_INFINITY])).toBeNull()
    expect(medianValue([300, 100, 200])).toBe(200)
    expect(medianValue([100, 201])).toBe(150.5)
    expect(medianValue([1, 2, 2])).toBe(2)
    expect(medianValue([1.234, 1.236])).toBe(1.24)
  })
})

import { describe, expect, it } from "vitest"
import type { PlaybackPlanData } from "~/api/fs"
import {
  detectPlaybackCapabilities,
  extractSignFromSource,
  resolveInitialQuality,
  resolveOriginalSource,
  sourceMimeType,
} from "./playbackPlan"

function plan(overrides: Partial<PlaybackPlanData> = {}): PlaybackPlanData {
  return { ok: true, available: true, ...overrides }
}

describe("detectPlaybackCapabilities", () => {
  it("只上报浏览器 canPlayType 认可的容器与编解码", () => {
    const fake = {
      canPlayType: (type: string) => {
        if (type === "video/mp4") return "probably"
        if (type.includes("avc1")) return "probably"
        if (type === "audio/mpeg") return "maybe"
        return ""
      },
    }
    const caps = detectPlaybackCapabilities(fake)
    expect(caps.containers).toEqual(["mp4"])
    expect(caps.video_codecs).toEqual(["h264"])
    expect(caps.audio_codecs).toEqual(["mp3"])
    expect(caps.requires_progressive_video).toBe(true)
    // 没有任何探测结果时省略该字段，让服务端回退默认能力
    expect(detectPlaybackCapabilities(null)).toEqual({})
  })
})

describe("extractSignFromSource", () => {
  it("取 query 里的 sign，没有时返回 undefined", () => {
    expect(extractSignFromSource("/p/movies/a.mkv?sign=abc%2B")).toBe("abc+")
    expect(extractSignFromSource("/p/movies/a.mkv")).toBeUndefined()
    expect(extractSignFromSource("")).toBeUndefined()
  })
})

describe("sourceMimeType", () => {
  it("按附加源站内流的 file 参数识别真实容器而非查询令牌", () => {
    expect(sourceMimeType("/api/media/items/42/stream?file=%2Froot%2Fvideo.webm&access_token=abc")).toBe("video/webm")
    expect(sourceMimeType("/api/media/items/42/stream?file=%2Froot%2Fvideo.ogv&access_token=abc")).toBe("video/ogg")
    expect(sourceMimeType("/api/media/items/42/stream?file=%2Froot%2Fvideo.mp4")).toBe("video/mp4")
  })
  it("按 type/fmt query 识别计划地址，其次按扩展名判断", () => {
    expect(sourceMimeType("/p/a.mkv?type=hls&q=720p")).toBe("application/x-mpegURL")
    expect(sourceMimeType("/p/a.mkv?type=remux&fmt=mp4")).toBe("video/mp4")
    expect(sourceMimeType("/p/a.mkv?type=remux&fmt=webm")).toBe("video/webm")
    expect(sourceMimeType("/p/a.mkv?type=audio&fmt=mkv")).toBe("video/x-matroska")
    expect(sourceMimeType("/p/a.m3u8")).toBe("application/x-mpegURL")
    expect(sourceMimeType("/p/a.webm")).toBe("video/webm")
    // 签名代理地址可能没有扩展名，默认按 MP4
    expect(sourceMimeType("/p/abc123")).toBe("video/mp4")
  })
})

describe("resolveOriginalSource", () => {
  const original = "/p/movies/a.mkv?sign=abc"

  it("计划不可用或 Direct Play 时保持原地址", () => {
    expect(resolveOriginalSource(original, null)).toBe(original)
    expect(resolveOriginalSource(original, plan({ ok: false }))).toBe(original)
    expect(resolveOriginalSource(original, plan({ mode: "direct" }))).toBe(original)
    expect(
      resolveOriginalSource(original, plan({ available: false, mode: "remux", url: "/p/a?type=remux" })),
    ).toBe(original)
  })

  it("Remux / 仅音频转码改用计划给的流式地址", () => {
    expect(
      resolveOriginalSource(original, plan({ mode: "remux", url: "/p/movies/a.mkv?type=remux&fmt=mp4" })),
    ).toBe("/p/movies/a.mkv?type=remux&fmt=mp4")
    expect(
      resolveOriginalSource(original, plan({ mode: "audio_transcode", url: "/p/a?type=audio&fmt=mp4" })),
    ).toBe("/p/a?type=audio&fmt=mp4")
  })

  it("视频转码有建议档位时交给档位，没有档位时才直接用计划地址", () => {
    expect(
      resolveOriginalSource(
        original,
        plan({ mode: "video_transcode", qualityId: "720p", url: "/p/a?type=hls&q=720p" }),
      ),
    ).toBe(original)
    expect(
      resolveOriginalSource(original, plan({ mode: "video_transcode", url: "/p/a?type=hls" })),
    ).toBe("/p/a?type=hls")
  })
})

describe("resolveInitialQuality", () => {
  it("仅在需要视频转码且有建议档位时默认切到该档", () => {
    expect(resolveInitialQuality(null)).toBe("original")
    expect(resolveInitialQuality(plan({ mode: "direct" }))).toBe("original")
    expect(resolveInitialQuality(plan({ mode: "remux" }))).toBe("original")
    expect(
      resolveInitialQuality(plan({ mode: "video_transcode", qualityId: "720p" })),
    ).toBe("720p")
    expect(resolveInitialQuality(plan({ mode: "video_transcode", qualityId: null }))).toBe(
      "original",
    )
    expect(
      resolveInitialQuality(plan({ available: false, mode: "video_transcode", qualityId: "720p" })),
    ).toBe("original")
  })
})

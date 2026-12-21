import { describe, expect, it } from "vitest"
import { sourceForAttempt } from "./playbackSource"

describe("MP4 原画播放", () => {
  it("保留签名，重试仍使用播放地址", () => {
    expect(sourceForAttempt("/p/a.MP4?sign=a%2Bb", "original", 0, 0, -1))
      .toBe("/p/a.MP4?sign=a%2Bb&type=play")
    expect(sourceForAttempt("/d/a.mp4", "original", 1, 0, -1)).toBe("/d/a.mp4?type=play&_r=1")
  })

  it("不改写外部、媒体库、转封装及非 MP4 地址", () => {
    for (const src of ["https://example.org/p/a.mp4", "/api/media/items/1/stream?file=a.mp4",
      "/p/a.mp4?type=remux", "/p/a.mkv"]) {
      expect(sourceForAttempt(src, "original", 0, 0, -1)).toBe(src)
    }
  })
})

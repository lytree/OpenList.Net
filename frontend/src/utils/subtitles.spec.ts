import { describe, expect, it } from "vitest"
import { assToVtt, srtToVtt, subtitleToVtt } from "./subtitles"

describe("subtitles", () => {
  it("converts SRT timestamps to WebVTT", () => {
    const srt = "1\r\n00:00:01,500 --> 00:00:04,000\r\nHello\r\n\r\n2\r\n00:00:05,000 --> 00:00:06,250\r\nWorld\r\n"
    const vtt = srtToVtt(srt)

    expect(vtt.startsWith("WEBVTT")).toBe(true)
    expect(vtt).toContain("00:00:01.500 --> 00:00:04.000")
    expect(vtt).toContain("00:00:05.000 --> 00:00:06.250")
    expect(vtt).not.toContain("\r")
  })

  it("keeps an existing WEBVTT header untouched", () => {
    const input = "WEBVTT\n\n00:00:01.000 --> 00:00:02.000\nHi\n"
    expect(srtToVtt(input)).toBe(input.trim())
  })

  it("converts ASS dialogue lines and strips style tags", () => {
    const ass = [
      "[Script Info]",
      "Title: demo",
      "[Events]",
      "Format: Layer, Start, End, Style, Name, MarginL, MarginR, MarginV, Effect, Text",
      "Dialogue: 0,0:00:01.00,0:00:04.50,Default,,0,0,0,,{\\pos(10,20)}Hello, world\\Nsecond line",
    ].join("\n")

    const vtt = assToVtt(ass)
    expect(vtt).toContain("00:00:01.000 --> 00:00:04.500")
    expect(vtt).toContain("Hello, world")
    expect(vtt).toContain("second line")
    expect(vtt).not.toContain("pos(")
  })

  it("returns null for unsupported formats", () => {
    expect(subtitleToVtt("x", "sub")).toBeNull()
  })
})

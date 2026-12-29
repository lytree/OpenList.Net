import { it,expect } from "vitest"
import { siblingSubtitle } from "./siblingSubtitle"
it("matches language suffixes only on the exact episode",()=>{
  for (const sub of ["E1.srt","E1.zh-CN.ass","E1.en.forced.vtt"]) expect(siblingSubtitle("E1.mp4",sub)).toBe(true)
  for (const sub of ["E10.srt","E1.2.srt","E1.mp4","../E1.srt","E2.en.srt"]) expect(siblingSubtitle("E1.mp4",sub)).toBe(false)
})

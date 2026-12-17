import { expect, it } from "vitest"
import { resumeIndex, resumeSeconds } from "./mediaResume"

const files = [{ id: 1 }, { id: 2 }, { id: 3 }]
const done = { watched: true, position_seconds: 88 }
const partial = { watched: false, position_seconds: 10, last_played_at: "2026-01-01" }

it("resumes the latest unfinished episode and skips completed files", () => {
  expect(resumeIndex(files, { 1: done, 2: partial, 3: { ...partial, last_played_at: "2026-02-01" } })).toBe(2)
  expect(resumeIndex(files, { 1: done })).toBe(1)
  expect(resumeIndex(files, { 1: done, 2: done, 3: done })).toBe(0)
  expect(resumeSeconds(1, true, { 1: done }, 99)).toBe(0)
})

it("only uses legacy progress for the first file without any per-file state", () => {
  expect(resumeSeconds(1, true, {}, 99)).toBe(99)
  expect(resumeSeconds(2, false, {}, 99)).toBe(0)
  expect(resumeSeconds(1, true, { 2: partial }, 99)).toBe(0)
  expect(resumeSeconds(2, false, { 2: partial }, 99)).toBe(10)
})

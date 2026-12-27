import { describe, expect, it, vi } from "vitest"
vi.mock("~/api/fs", () => ({ fsGet: vi.fn() }))
vi.mock("~/utils/link", () => ({ rawLink: vi.fn() }))
import { adjacent } from "./mediaPlayback"

describe("episode navigation", () => {
  it("skips nonadjacent alternatives without merging seasons or parts", () => {
    const files = ["S01E01.mkv","S01E02.mkv","S01E01.4K.mkv","S02E01.part1.mkv","S02E01.part2.mkv"]
      .map((path,id) => ({path,id}))
    expect(adjacent(files, 2, 1)).toBe(1)
    expect(adjacent(files, 1, 1)).toBe(3)
    expect(adjacent(files, 4, -1)).toBe(3)
    expect(adjacent(files, 4, 1)).toBe(-1)
  })
})

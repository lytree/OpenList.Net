import { describe, expect, it } from "vitest"
import { hasMediaArtwork } from "./mediaArtwork"

describe("media artwork presentation", () => {
  it("honors explicit proof hints without paths and refuses fallback when denied", () => {
    expect(hasMediaArtwork({ poster_available: true, poster_path: null })).toBe(true)
    expect(hasMediaArtwork({ poster_available: false, poster_path: "/untrusted" })).toBe(false)
    expect(hasMediaArtwork({ backdrop_available: true, backdrop_path: null }, "backdrop")).toBe(true)
    expect(hasMediaArtwork({ backdrop_available: false, backdrop_path: "/untrusted" }, "backdrop")).toBe(false)
  })

  it("retains legacy path semantics and handles absent items", () => {
    expect(hasMediaArtwork({ poster_path: "/legacy" })).toBe(true)
    expect(hasMediaArtwork({ backdrop_path: "https://example.invalid/p.jpg" }, "backdrop")).toBe(true)
    expect(hasMediaArtwork({ poster_path: null })).toBe(false)
    expect(hasMediaArtwork(null)).toBe(false)
  })
})

// @vitest-environment jsdom
import { afterEach, describe, expect, it } from "vitest"
import { setToken } from "../client"
import { mediaItemStreamLink } from "./links"

afterEach(() => setToken(null))
describe("mediaItemStreamLink", () => {
  it("只为显式站内私有媒体源携带当前认证，而非普通游客链接", () => {
    setToken("qa-token+")
    const plain = new URL(mediaItemStreamLink(12, "/a folder/clip.mp4"))
    const owned = new URL(mediaItemStreamLink(12, "/a folder/clip.mp4", true))
    expect(plain.origin).toBe(location.origin)
    expect(owned.origin).toBe(location.origin)
    expect(plain.searchParams.has("access_token")).toBe(false)
    expect(owned.searchParams.get("access_token")).toBe("qa-token+")
    expect(owned.searchParams.get("file")).toBe("/a folder/clip.mp4")
  })
})
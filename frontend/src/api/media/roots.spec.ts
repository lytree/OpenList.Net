import { describe, expect, it, vi } from "vitest"
import { http } from "../client"
import { mediaListRootDrafts, mediaPreviewRootDrafts, mediaConfirmRootDrafts, mediaPreviewRootPilot } from "./roots"

vi.mock("../client", () => ({ http: { get: vi.fn(), post: vi.fn() } }))

describe("additional storage root drafts", () => {
  it("binds the combined refresh explicitly into the preview body", async () => {
    vi.mocked(http.post).mockClear()
    const signal = new AbortController().signal
    await mediaPreviewRootPilot(7, 8, signal, true)
    expect(http.post).toHaveBeenCalledWith("/media/manage/library/libraries/7/roots/8/pilot/preview", {syncCanonical:true}, {signal})
    vi.mocked(http.post).mockClear()
  })
  it("uses admin-only preview and confirmation, never an activation call", async () => {
    const root = "/media/manage/library/libraries/7/roots"
    await mediaListRootDrafts(7)
    await mediaPreviewRootDrafts(7, ["/synthetic/one", "/synthetic/two"])
    await mediaConfirmRootDrafts(7, "preview", "request")
    expect(vi.mocked(http.get).mock.calls).toEqual([[root]])
    expect(vi.mocked(http.post).mock.calls).toEqual([
      [root + "/preview", { paths: ["/synthetic/one", "/synthetic/two"] }],
      [root + "/confirm", { previewId: "preview", requestId: "request" }],
    ])
  })
})

import { describe, expect, it, vi } from "vitest"
import { http } from "../client"
import { mediaListRootDrafts, mediaPreviewRootDrafts, mediaConfirmRootDrafts, mediaPreviewRootPilot, mediaRootBatchCandidates, mediaPreviewRootBatch, mediaConfirmRootBatch, mediaLatestRootBatch, mediaRootBatchReceipt, mediaRootOperations } from "./roots"

vi.mock("../client", () => ({ http: { get: vi.fn(), post: vi.fn() } }))

describe("additional storage root drafts", () => {
  it("uses only explicit preview/confirm and read-only receipt routes for a batch", async () => {
    vi.mocked(http.get).mockClear(); vi.mocked(http.post).mockClear()
    const signal=new AbortController().signal
    await mediaRootBatchCandidates(7,signal)
    await mediaPreviewRootBatch(7,[8,9],signal)
    await mediaConfirmRootBatch(7,"preview","request",signal)
    await mediaLatestRootBatch(7,signal)
    await mediaRootBatchReceipt(7,"request",signal)
    const base="/media/manage/library/libraries/7/roots/batch"
    expect(vi.mocked(http.get).mock.calls).toEqual([[base+"/candidates",{signal}],[base+"/latest",{signal}],[base+"/receipts/request",{signal}]])
    expect(vi.mocked(http.post).mock.calls).toEqual([[base+"/preview",{draftIds:[8,9]},{signal}],[base+"/confirm",{previewId:"preview",requestId:"request"},{signal}]])
    vi.mocked(http.get).mockClear();vi.mocked(http.post).mockClear()
  })
  it("binds the combined refresh explicitly into the preview body", async () => {
    vi.mocked(http.post).mockClear()
    const signal = new AbortController().signal
    await mediaPreviewRootPilot(7, 8, signal, true)
    expect(http.post).toHaveBeenCalledWith("/media/manage/library/libraries/7/roots/8/pilot/preview", {syncCanonical:true}, {signal})
    vi.mocked(http.post).mockClear()
  })
  it("supports an abortable root summary and a read-only operation report", async () => {
    vi.mocked(http.get).mockClear()
    const signal = new AbortController().signal
    await mediaListRootDrafts(7, signal)
    await mediaRootOperations(7, 8, signal)
    const root = "/media/manage/library/libraries/7/roots"
    expect(vi.mocked(http.get).mock.calls).toEqual([[root,{signal}],[root+"/8/operations",{signal}]])
    vi.mocked(http.get).mockClear()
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

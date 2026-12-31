import { describe, it, expect, vi, beforeEach } from "vitest"
import { mediaConfirmSelection, mediaListRelinkCandidates, mediaPreviewSelection, mediaQueryFileLinks, mediaSetFileDisplay } from "./association"
import { http } from "../client"
vi.mock("../client", () => ({ http: { get: vi.fn(async () => ({ code: 200 })), post: vi.fn(async () => ({ code: 200 })) } }))
describe("media association API module", () => {
  beforeEach(() => vi.clearAllMocks())
  it("passes cancellation only to preview and candidate reads", async () => {
    const signal=new AbortController().signal
    await mediaPreviewSelection(3,["/test/a.mp4"],undefined,true,signal)
    await mediaListRelinkCandidates(5,signal)
    expect(http.post).toHaveBeenCalledWith("/media/manage/association/libraries/3/selection/preview",{paths:["/test/a.mp4"],fileId:undefined,filesOnly:true},{signal})
    expect(http.get).toHaveBeenCalledWith("/media/manage/association/files/5/relink/candidates",{signal})
  })
  it("keeps management endpoints in one canonical namespace", async () => {
    await mediaQueryFileLinks(["/test/a.mp4"])
    await mediaPreviewSelection(3, ["/test/a.mp4"])
    await mediaConfirmSelection(3, { previewId:"p", requestId:"r", paths:["/test/a.mp4"] })
    await mediaListRelinkCandidates(5)
    await mediaSetFileDisplay(5,{ libraryId:3,itemId:2,path:"/test/a.mp4",revision:1,hidden:true,requestId:"r2" })
    expect(http.post).toHaveBeenNthCalledWith(1,"/media/manage/association/files/links",{paths:["/test/a.mp4"]})
    expect(http.post).toHaveBeenNthCalledWith(2,"/media/manage/association/libraries/3/selection/preview",{paths:["/test/a.mp4"],fileId:undefined,filesOnly:true})
    expect(http.post).toHaveBeenNthCalledWith(3,"/media/manage/association/libraries/3/selection/confirm",{previewId:"p",requestId:"r",paths:["/test/a.mp4"]})
    expect(http.get).toHaveBeenCalledWith("/media/manage/association/files/5/relink/candidates")
    expect(http.post).toHaveBeenNthCalledWith(4,"/media/manage/association/files/5/display",expect.objectContaining({revision:1,hidden:true}))
  })
})

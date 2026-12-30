import { describe, it, expect, vi } from "vitest"
import { http } from "../client"
import { mediaGetLibraryProfile, mediaStartExtraction, mediaListExtractionIssues, mediaListExtractionChanges, mediaReviewExtractionIssue, mediaControlExtraction, mediaListPublicItemFields, mediaUpdateItemField } from "./profiles"
vi.mock("../client", () => ({ http: { get: vi.fn(async () => ({ code: 200 })), post: vi.fn(async () => ({ code: 200 })) } }))
describe("library profile management contract", () => {
  it("uses a dedicated canonical namespace for profile, run and review calls", async () => {
    await mediaGetLibraryProfile(7)
    await mediaStartExtraction(7)
    await mediaListExtractionIssues(4,50)
    await mediaListExtractionChanges(4,0)
    await mediaReviewExtractionIssue(6,"keep")
    await mediaControlExtraction(4,"rollback")
    await mediaListPublicItemFields(9)
    await mediaUpdateItemField(9,{key:"episode",value:"99",locked:true})
    expect(http.get).toHaveBeenNthCalledWith(1,"/media/manage/profile/libraries/7/profile")
    expect(http.post).toHaveBeenNthCalledWith(1,"/media/manage/profile/libraries/7/extract/run")
    expect(http.get).toHaveBeenNthCalledWith(2,"/media/manage/profile/extract/runs/4/issues",{params:{offset:50}})
    expect(http.get).toHaveBeenNthCalledWith(3,"/media/manage/profile/extract/runs/4/changes",{params:{offset:0}})
    expect(http.post).toHaveBeenNthCalledWith(2,"/media/manage/profile/extract/issues/6/keep",{})
    expect(http.post).toHaveBeenNthCalledWith(3,"/media/manage/profile/extract/runs/4/rollback")
    expect(http.get).toHaveBeenNthCalledWith(4,"/media/items/9/fields")
    expect(http.post).toHaveBeenNthCalledWith(4,"/media/manage/profile/items/9/fields",{key:"episode",value:"99",locked:true})
  })
})

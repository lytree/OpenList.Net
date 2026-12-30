import { describe, it, expect, vi } from "vitest"
import { http } from "../client"
import { mediaListMissing, mediaPreviewMissing, mediaConfirmMissing, mediaListOrphans, mediaPreviewDuplicate } from "./cleanup"
import { mediaListReview, mediaCorrectItem, mediaBatchCorrectItems } from "./review"
import { mediaListTags, mediaCreateTag, mediaSetItemTags } from "./tags"
vi.mock("../client", () => ({ http: { get: vi.fn(async () => ({ code: 200 })), post: vi.fn(async () => ({ code: 200 })) } }))
describe("migrated media management paths", () => {
  it("keeps read/preview/confirm typed and routes administrator calls to canonical modules", async () => {
    const input = { libraryId: 3, action: "keep", targets: [{ targetType:"file", targetId:8, revision:1 }] }
    await mediaListMissing(3,"review",2,20)
    await mediaPreviewMissing(input)
    await mediaConfirmMissing({ ...input, previewId:"p",requestId:"r" })
    await mediaListOrphans(3)
    await mediaPreviewDuplicate({keep:3,remove:4})
    await mediaListReview()
    await mediaCorrectItem(3,{title:"manual"})
    await mediaBatchCorrectItems([3],{year:2026})
    await mediaListTags()
    await mediaCreateTag("fixture")
    await mediaSetItemTags(3,["fixture"])
    expect(http.get).toHaveBeenCalledWith("/media/manage/cleanup/missing",{params:{libraryId:3,disposition:"review",page:2,perPage:20}})
    expect(http.post).toHaveBeenCalledWith("/media/manage/cleanup/missing/preview",input)
    expect(http.post).toHaveBeenCalledWith("/media/manage/cleanup/missing/confirm",{...input,previewId:"p",requestId:"r"})
    expect(http.get).toHaveBeenCalledWith("/media/manage/cleanup/orphans",{params:{library_id:3}})
    expect(http.post).toHaveBeenCalledWith("/media/manage/cleanup/duplicates/review",{keep:3,remove:4})
    expect(http.get).toHaveBeenCalledWith("/media/manage/review/queue",{params:{threshold:0.75,page:1,per_page:30}})
    expect(http.post).toHaveBeenCalledWith("/media/manage/review/items/3/correct",{title:"manual"})
    expect(http.post).toHaveBeenCalledWith("/media/manage/review/items/correct/batch",{item_ids:[3],patch:{year:2026}})
    expect(http.get).toHaveBeenCalledWith("/media/tags")
    expect(http.post).toHaveBeenCalledWith("/media/manage/tagging/tags",{name:"fixture"})
    expect(http.post).toHaveBeenCalledWith("/media/manage/tagging/items/3/tags",{tags:["fixture"]})
  })
})

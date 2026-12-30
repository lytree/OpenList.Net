import { describe, it, expect, vi } from "vitest"
import { http } from "../client"
import { mediaListMissing, mediaPreviewMissing, mediaConfirmMissing, mediaListOrphans, mediaPreviewDuplicate } from "./cleanup"
import { mediaListReview, mediaCorrectItem, mediaBatchCorrectItems } from "./review"
import { mediaListTags, mediaCreateTag, mediaSetItemTags } from "./tags"
import { mediaListOperations, mediaPreviewOrganize, mediaControlOperation, mediaGetTrash, mediaSetTrashDirectory, mediaPlanOrganize, mediaListOrganizeBatches, mediaGetOrganizeBatch, mediaConfirmOrganize, mediaCancelOrganize, mediaUndoOrganize } from "./organize"
import { mediaListScanTasks, mediaListScrapeTasks, mediaCancelTask, mediaRetryTask } from "./tasks"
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
  it("uses all 15 canonical organize/task methods and preserves plan and revision payloads", async () => {
    vi.clearAllMocks()
    await mediaListOperations(3)
    await mediaPreviewOrganize(3, { fileId: 7, name: "New" })
    await mediaControlOperation(5, "apply")
    await mediaGetTrash(3)
    await mediaSetTrashDirectory(3, "/trash")
    await mediaPlanOrganize(3, { preset: "movie", fileIds: [7] })
    await mediaListOrganizeBatches(3)
    await mediaGetOrganizeBatch(6)
    await mediaConfirmOrganize(6, 1, [2])
    await mediaCancelOrganize(6, 1)
    await mediaUndoOrganize(6, 2)
    await mediaListScanTasks()
    await mediaListScrapeTasks()
    await mediaCancelTask("scan:3")
    await mediaRetryTask("scrape:3")
    expect(vi.mocked(http.get).mock.calls.map(c => c[0])).toEqual([
      "/media/manage/organize/libraries/3/operations",
      "/media/manage/organize/libraries/3/trash",
      "/media/manage/organize/libraries/3/batches",
      "/media/manage/organize/batches/6",
      "/media/manage/tasks/scan",
      "/media/manage/tasks/scrape",
    ])
    expect(vi.mocked(http.post).mock.calls).toEqual([
      ["/media/manage/organize/libraries/3/preview", { fileId: 7, name: "New" }],
      ["/media/manage/organize/operations/5/apply", {}],
      ["/media/manage/organize/libraries/3/trash", { directory: "/trash" }],
      ["/media/manage/organize/libraries/3/plan", { preset: "movie", fileIds: [7] }],
      ["/media/manage/organize/batches/6/confirm", { revision: 1, groupIds: [2] }],
      ["/media/manage/organize/batches/6/cancel", { revision: 1 }],
      ["/media/manage/organize/batches/6/undo", { revision: 2 }],
      ["/media/manage/tasks/scan%3A3/cancel", {}],
      ["/media/manage/tasks/scrape%3A3/retry", {}],
    ])
  })
})

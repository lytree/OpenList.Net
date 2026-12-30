import { describe, it, expect, vi } from "vitest"
import { http } from "../client"
import { mediaListGaps, mediaListEpisodeJobs, mediaGetEpisodeJob, mediaFindEpisodeResources, mediaSubmitEpisodeJob, mediaRetryEpisodeJob, mediaFillGap } from "./episode"
import { mediaListGovernanceIssues, mediaApplySuggestedTag } from "./governance"
import { mediaPreviewCatalogBatch, mediaApplyCatalogBatch, mediaRebuildSearchIndex, mediaSetPersonAliases, mediaMergePersons } from "./catalogAdmin"

vi.mock("../client", () => ({ http: { get: vi.fn(), post: vi.fn() } }))

describe("governance, catalog and episode management transport", () => {
  it("uses all 14 canonical methods, preserving paging, confirmation and evidence", async () => {
    const gap = { season: 2, episode: 3, state: "download", candidateId: 9 }
    const submit = { resourceRef: "opaque", requestId: "request", tool: "test" }
    const retry = { stage: "scan_failed", requestId: "retry" }
    const suggestion = { name: "Fixture", undoEvidenceId: 5, confirmedLabel: true }
    const plan = { ids: [7], field: "studio", name: "Fixture", create: true }
    await mediaListGaps(7, 2, 2)
    await mediaListEpisodeJobs(7)
    await mediaGetEpisodeJob(8)
    await mediaFindEpisodeResources(7, 2, 3, "test 空格")
    await mediaSubmitEpisodeJob(7, submit)
    await mediaRetryEpisodeJob(8, retry)
    await mediaFillGap(7, gap)
    await mediaListGovernanceIssues(1, 2)
    await mediaApplySuggestedTag(7, suggestion)
    await mediaPreviewCatalogBatch(plan)
    await mediaApplyCatalogBatch("token", "confirm")
    await mediaApplyCatalogBatch("token", "undo")
    await mediaRebuildSearchIndex()
    await mediaSetPersonAliases(1, ["alias"])
    await mediaMergePersons(1, 2)
    expect(vi.mocked(http.get).mock.calls).toEqual([
      ["/media/manage/episode/items/7/gaps", { params: { page: 2, perPage: 25, season: 2 } }],
      ["/media/manage/episode/items/7/episode-downloads"],
      ["/media/manage/episode/episode-downloads/8"],
      ["/media/manage/episode/items/7/episode-resources", { params: { season: 2, episode: 3, q: "test 空格" } }],
      ["/media/manage/governance/libraries/1/issues", { params: { page: 2 } }],
    ])
    expect(vi.mocked(http.post).mock.calls).toEqual([
      ["/media/manage/episode/items/7/episode-downloads", submit],
      ["/media/manage/episode/episode-downloads/8/retry", retry],
      ["/media/manage/episode/items/7/gaps", gap],
      ["/media/manage/governance/items/7/suggested-tag", suggestion],
      ["/media/manage/catalog/batch/preview", plan],
      ["/media/manage/catalog/batch/token/confirm", {}],
      ["/media/manage/catalog/batch/token/undo", {}],
      ["/media/manage/catalog/search/rebuild", {}],
      ["/media/manage/catalog/persons/1/aliases", { aliases: ["alias"] }],
      ["/media/manage/catalog/persons/1/merge", { source_id: 2 }],
    ])
  })
})

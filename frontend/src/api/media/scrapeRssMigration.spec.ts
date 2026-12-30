import { describe, expect, it, vi, beforeEach } from "vitest"
import { http } from "../client"
import {
  mediaListScrapeSources, mediaSetFileScrape, mediaScrapeItem, mediaScrapeItems,
  mediaGetScrapeRun, mediaMatchItem, mediaScrapeLibrary, mediaCancelScrape,
} from "./scrape"
import {
  mediaRssPreview, mediaListRssSubscriptions, mediaGetRssSubscription, mediaCreateRssSubscription,
  mediaUpdateRssSubscription, mediaDeleteRssSubscription, mediaCheckRssSubscription,
  mediaListRssCandidates, mediaConfirmRssCandidate, mediaDownloadRssCandidate, mediaRetryRssCandidate,
} from "./rss"

vi.mock("../client", () => ({
  http: { get: vi.fn(async () => ({ code: 200 })), post: vi.fn(async () => ({ code: 200 })),
    put: vi.fn(async () => ({ code: 200 })), delete: vi.fn(async () => ({ code: 200 })) },
}))

describe("canonical scrape / RSS administrator API", () => {
  beforeEach(() => vi.clearAllMocks())

  it("keeps item, file, batch, explicit matching and library scrape contracts distinct", async () => {
    await mediaListScrapeSources()
    await mediaSetFileScrape(3, 7, false)
    await mediaScrapeItem(3, "tmdb")
    await mediaScrapeItem(3, "provider abc", 7)
    await mediaScrapeItems([3, 4], "code")
    await mediaGetScrapeRun("x/y")
    await mediaMatchItem(3, "42")
    await mediaScrapeLibrary(8)
    await mediaCancelScrape(8)
    expect(vi.mocked(http.get).mock.calls).toEqual([
      ["/media/manage/scrape/providers"],
      ["/media/manage/scrape/runs/x%2Fy"],
    ])
    expect(vi.mocked(http.post).mock.calls).toEqual([
      ["/media/manage/scrape/items/3/files/7/enabled?enabled=false", {}],
      ["/media/manage/scrape/items/3/run?provider=tmdb", {}],
      ["/media/manage/scrape/items/3/files/7/run?provider=provider%20abc", {}],
      ["/media/manage/scrape/items", { item_ids: [3, 4], provider: "code" }],
      ["/media/manage/scrape/items/3/match", {}, { params: { provider_id: "42" } }],
      ["/media/manage/library/libraries/8/scrape", {}],
      ["/media/manage/library/libraries/8/scrape/cancel", {}],
    ])
  })

  it("preserves RSS preview/check distinction and all CRUD verbs and candidate actions", async () => {
    const input = { name: "Synthetic", url: "https://feed.example/rss", enabled: false, auto_download: false }
    const root = "/media/manage/rss"
    await mediaRssPreview({ url: input.url })
    await mediaListRssSubscriptions()
    await mediaGetRssSubscription(5)
    await mediaCreateRssSubscription(input)
    await mediaUpdateRssSubscription(5, input)
    await mediaDeleteRssSubscription(5)
    await mediaCheckRssSubscription(5, false)
    await mediaCheckRssSubscription(5, true)
    await mediaListRssCandidates(5, 2, 30, "pending")
    await mediaConfirmRssCandidate(9)
    await mediaDownloadRssCandidate(9)
    await mediaRetryRssCandidate(9)
    expect(vi.mocked(http.get).mock.calls).toEqual([
      [root + "/subscriptions"],
      [root + "/subscriptions/5"],
      [root + "/subscriptions/5/candidates", { params: { page: 2, per_page: 30, state: "pending" } }],
    ])
    expect(vi.mocked(http.post).mock.calls).toEqual([
      [root + "/preview", { url: input.url }],
      [root + "/subscriptions", input],
      [root + "/subscriptions/5/check", undefined, { params: { apply: false } }],
      [root + "/subscriptions/5/check", undefined, { params: { apply: true } }],
      [root + "/candidates/9/confirm", {}],
      [root + "/candidates/9/download", {}],
      [root + "/candidates/9/retry", {}],
    ])
    expect(http.put).toHaveBeenCalledWith(root + "/subscriptions/5", input)
    expect(http.delete).toHaveBeenCalledWith(root + "/subscriptions/5")
  })
})

import { afterEach, beforeEach, describe, expect, it, vi } from "vitest"
import { enableAutoUnmount, flushPromises, mount } from "@vue/test-utils"
import { nextTick } from "vue"
import { createPinia, setActivePinia } from "pinia"
import { setLocale } from "~/i18n"
import { toast } from "~/ui"
import type { RssCandidateView, RssSubscriptionView } from "~/api/media"
import RssSubscriptions from "~/pages/media/RssSubscriptions"

enableAutoUnmount(afterEach)

/**
 * RSS 订阅页签组件测试：
 * 列表展示脱敏地址、试读只调用预览接口、检查并应用刷新列表、候选按状态给出确认 / 下载 /
 * 重试动作与状态筛选、新增订阅默认关闭自动下载 / 整理并提交正确载荷。
 */

const api = vi.hoisted(() => ({
  listSubs: vi.fn(),
  preview: vi.fn(),
  check: vi.fn(),
  create: vi.fn(),
  update: vi.fn(),
  remove: vi.fn(),
  listCandidates: vi.fn(),
  confirm: vi.fn(),
  download: vi.fn(),
  retry: vi.fn(),
  libraries: vi.fn(),
  tools: vi.fn(),
}))

const routerPush = vi.hoisted(() => vi.fn())

vi.mock("vue-router", () => ({
  useRouter: () => ({ push: routerPush }),
}))

vi.mock("~/api/media", async (importOriginal) => {
  const actual = await importOriginal<typeof import("~/api/media")>()
  return {
    ...actual,
    mediaListRssSubscriptions: (...args: unknown[]) => api.listSubs(...args),
    mediaRssPreview: (...args: unknown[]) => api.preview(...args),
    mediaCheckRssSubscription: (...args: unknown[]) => api.check(...args),
    mediaCreateRssSubscription: (...args: unknown[]) => api.create(...args),
    mediaUpdateRssSubscription: (...args: unknown[]) => api.update(...args),
    mediaDeleteRssSubscription: (...args: unknown[]) => api.remove(...args),
    mediaListRssCandidates: (...args: unknown[]) => api.listCandidates(...args),
    mediaConfirmRssCandidate: (...args: unknown[]) => api.confirm(...args),
    mediaDownloadRssCandidate: (...args: unknown[]) => api.download(...args),
    mediaRetryRssCandidate: (...args: unknown[]) => api.retry(...args),
    mediaListLibraries: (...args: unknown[]) => api.libraries(...args),
  }
})

vi.mock("~/api/fs", () => ({
  fetchOfflineDownloadTools: (...args: unknown[]) => api.tools(...args),
}))

const ok = <T,>(data: T) => ({ code: 200, message: "success", data })

const sub = (): RssSubscriptionView => ({
  id: 1,
  name: "Demo Feed",
  url: "https://feed.example/rss?passkey=SECRET",
  masked_url: "https://feed.example/rss?***",
  enabled: true,
  check_interval_minutes: 60,
  include_keywords: null,
  exclude_keywords: null,
  auto_download: false,
  download_tool: "aria2",
  staging_directory: "/staging",
  auto_organize: false,
  library_id: null,
  library_name: null,
  preset: "movie",
  pattern: null,
  cursor_key: "guid:g-1",
  cursor_published_at: null,
  last_checked_at: "2026-03-01T08:00:00Z",
  last_error: null,
  next_check_at: "2026-03-01T09:00:00Z",
  created_at: "2026-03-01T07:00:00Z",
  updated_at: "2026-03-01T08:00:00Z",
  candidate_count: 2,
  pending_count: 0,
  ingested_count: 0,
  excluded_count: 0,
  duplicate_count: 0,
  awaiting_count: 1,
  in_progress_count: 0,
  failed_count: 1,
})

const previewResult = () => ({
  feed_title: "Demo Feed",
  total: 3,
  hits: 1,
  duplicates: 0,
  ingested: 1,
  excluded: 1,
  awaiting: 0,
  entries: [
    {
      title: "Show.Name.S01E02.1080p.WEB-DL",
      guid: "g-1",
      status: "hit",
      media_title: "Show Name",
      season: 1,
      episode: 2,
      version: "1080p",
      reason: null,
    },
    {
      title: "Other.Movie.2024.1080p.WEB-DL",
      guid: "g-2",
      status: "ingested",
      reason: "library_duplicate",
      item_id: 9,
    },
    {
      title: "Other.Movie.2024.Trailer.1080p.WEB-DL",
      guid: "g-3",
      status: "excluded",
      reason: "filtered_out",
    },
  ],
})

const candidateRows = (): RssCandidateView[] => [
  {
    id: 2,
    subscription_id: 1,
    entry_guid: "g-2",
    title: "Other.Movie.2024.1080p.WEB-DL",
    state: "failed",
    reason: "submit_unknown",
    error: "submission result unknown; check the task center before retrying",
    media_title: "Other Movie",
    version: "1080p",
    created_at: "2026-03-01T08:00:00Z",
    updated_at: "2026-03-01T08:00:00Z",
  },
  {
    id: 3,
    subscription_id: 1,
    entry_guid: "g-3",
    title: "Show.Name.S01E02.German.DL",
    state: "awaiting_confirmation",
    reason: "ambiguous_match",
    media_title: "Show Name",
    season: 1,
    episode: 2,
    created_at: "2026-03-01T08:00:00Z",
    updated_at: "2026-03-01T08:00:00Z",
  },
]

async function flush(times = 3): Promise<void> {
  for (let i = 0; i < times; i += 1) {
    await flushPromises()
    await nextTick()
  }
}

function findButton(root: ParentNode, label: string): HTMLButtonElement | undefined {
  return Array.from(root.querySelectorAll<HTMLButtonElement>("button")).find(
    (b) => (b.textContent ?? "").trim() === label,
  )
}

function findButtonPrefix(root: ParentNode, prefix: string): HTMLButtonElement | undefined {
  return Array.from(root.querySelectorAll<HTMLButtonElement>("button")).find((b) =>
    (b.textContent ?? "").trim().startsWith(prefix),
  )
}

async function mountPage() {
  const wrapper = mount(RssSubscriptions, { attachTo: document.body })
  await flush()
  return wrapper
}

describe("RSS 订阅页签", () => {
  beforeEach(() => {
    setActivePinia(createPinia())
    setLocale("en")
    for (const fn of Object.values(api)) fn.mockReset()
    routerPush.mockReset()
    // These tests exercise RSS state/API transitions, not the global toast host.
    // Isolate toast timers from the jsdom teardown (overlay.spec exercises rendering).
    for (const method of ["success", "error", "warning", "info"] as const)
      vi.spyOn(toast, method).mockReturnValue(0)

    api.listSubs.mockResolvedValue(ok([sub()]))
    api.libraries.mockResolvedValue(ok([{ id: 5, name: "Movies", path: "/lib" }]))
    api.tools.mockResolvedValue(ok(["aria2", "qbit"]))
    api.preview.mockResolvedValue(ok(previewResult()))
    api.check.mockResolvedValue(
      ok({
        subscription_id: 1,
        applied: true,
        feed_title: "Demo Feed",
        total: 3,
        hits: 1,
        duplicates: 0,
        ingested: 1,
        excluded: 1,
        awaiting: 0,
        downloads_submitted: 1,
        entries: previewResult().entries,
      }),
    )
    api.listCandidates.mockResolvedValue(ok({ total: 2, content: candidateRows() }))
    api.update.mockResolvedValue(ok({ ...sub(), enabled: false }))
    api.create.mockResolvedValue(ok(sub()))
    api.retry.mockResolvedValue(ok({ ...candidateRows()[0], state: "downloading" }))
  })

  afterEach(() => {
    vi.restoreAllMocks()
    document.querySelectorAll('[data-slot="dialog-layer"]').forEach((el) => el.remove())
    document.body.innerHTML = ""
  })

  it("列表展示脱敏地址，试读只调用预览接口并展示分类与原因", async () => {
    const wrapper = await mountPage()

    expect(wrapper.find(".ol-rss-sub-name").text()).toBe("Demo Feed")
    const url = wrapper.find(".ol-rss-sub-url").text()
    expect(url).toBe("https://feed.example/rss?***")
    expect(url).not.toContain("SECRET")
    const cardText = wrapper.find(".ol-rss-sub").text()
    expect(cardText).toContain("Every 60 min")
    expect(cardText).toContain("Enabled")
    expect(cardText).toContain("Awaiting confirmation 1")
    expect(cardText).toContain("Failed 1")

    const previewBtn = findButton(wrapper.element, "Preview")!
    expect(previewBtn).toBeTruthy()
    previewBtn.click()
    await flush()

    expect(api.preview).toHaveBeenCalledTimes(1)
    expect(api.preview).toHaveBeenCalledWith(
      expect.objectContaining({
        url: "https://feed.example/rss?passkey=SECRET",
        subscription_id: 1,
      }),
    )
    expect(api.check).not.toHaveBeenCalled()
    expect(api.create).not.toHaveBeenCalled()

    const panel = wrapper.find(".ol-rss-panel")
    expect(panel.exists()).toBe(true)
    expect(panel.text()).toContain("Preview (3 entries)")
    expect(panel.findAll(".ol-rss-entry")).toHaveLength(3)
    expect(panel.text()).toContain("Show Name")
    expect(panel.text()).toContain("S01E02")
    expect(panel.text()).toContain("Same version already in library")
    expect(panel.text()).toContain("Filtered out by keywords")
  })

  it("检查并应用调用 apply=true，刷新订阅并展示结果面板", async () => {
    const wrapper = await mountPage()
    const callsBefore = api.listSubs.mock.calls.length

    findButton(wrapper.element, "Check & apply")!.click()
    await flush()

    expect(api.check).toHaveBeenCalledWith(1, true)
    expect(api.listSubs.mock.calls.length).toBeGreaterThan(callsBefore)
    const panel = wrapper.find(".ol-rss-panel")
    expect(panel.text()).toContain("Check result (3 entries, 1 downloads submitted)")
    expect(panel.findAll(".ol-rss-entry")).toHaveLength(3)
  })

  it("候选列表按状态给出确认 / 下载 / 重试动作，并支持状态筛选", async () => {
    const wrapper = await mountPage()

    findButtonPrefix(wrapper.element, "Candidates")!.click()
    await flush()

    expect(api.listCandidates).toHaveBeenCalledWith(1, 1, 20, undefined)
    const rows = wrapper.findAll(".ol-rss-candidate")
    expect(rows).toHaveLength(2)

    // 提交结果不明：仅允许重试对账，不显示新下载或确认。
    const failedRow = rows[0]!
    expect(failedRow.text()).toContain("Failed")
    expect(failedRow.text()).toContain("Submission result unknown; check Task Center first")
    expect(findButton(failedRow.element, "Retry")).toBeTruthy()
    expect(findButton(failedRow.element, "Download")).toBeFalsy()
    expect(findButton(failedRow.element, "Confirm")).toBeFalsy()

    // 等待确认候选：显示确认与手动下载。
    const awaitingRow = rows[1]!
    expect(awaitingRow.text()).toContain("Awaiting confirmation")
    expect(awaitingRow.text()).toContain("Ambiguous library match")
    expect(findButton(awaitingRow.element, "Confirm")).toBeTruthy()
    expect(findButton(awaitingRow.element, "Download")).toBeTruthy()
    expect(findButton(awaitingRow.element, "Retry")).toBeFalsy()

    // 点击重试只调用重试接口，并重新拉取订阅与候选。
    const candidateCalls = api.listCandidates.mock.calls.length
    findButton(failedRow.element, "Retry")!.click()
    await flush()
    expect(api.retry).toHaveBeenCalledWith(2)
    expect(api.download).not.toHaveBeenCalled()
    expect(api.listCandidates.mock.calls.length).toBeGreaterThan(candidateCalls)

    // 状态筛选把 state 传给候选接口。
    const filter = wrapper
      .findAll(".ol-rss-candidate-filters .ol-media-chip-tag")
      .find((node) => node.text() === "Awaiting")!
    await filter.trigger("click")
    await flush()
    expect(api.listCandidates).toHaveBeenLastCalledWith(1, 1, 20, "awaiting_confirmation")
  })

  it("missing transfer receipt shows only original-target recheck, never another download", async () => {
    api.listCandidates.mockResolvedValue(ok({ total: 1, content: [
      { ...candidateRows()[0], reason: "transfer_evidence_missing", error: "" },
    ] }))
    const wrapper = await mountPage()
    findButtonPrefix(wrapper.element, "Candidates")!.click()
    await flush()
    const row = wrapper.find(".ol-rss-candidate")
    expect(row.text()).toContain("Transfer receipt missing or inconsistent")
    expect(findButton(row.element, "Download")).toBeFalsy()
    const recheck = findButton(row.element, "Recheck original target")!
    expect(recheck).toBeTruthy()
    recheck.click()
    await flush()
    expect(api.retry).toHaveBeenCalledWith(2)
    expect(api.download).not.toHaveBeenCalled()
  })

  it("新增订阅表单默认关闭自动下载与整理，校验地址并提交正确载荷", async () => {
    const warn = vi.spyOn(toast, "warning")
    const wrapper = await mountPage()

    findButton(wrapper.element, "Add feed")!.click()
    await flush()

    const popup = document.body.querySelector<HTMLElement>('[data-slot="dialog-popup"]')!
    expect(popup).toBeTruthy()

    // 未填地址就试读：提示且不调用接口。
    findButton(popup, "Preview")!.click()
    await flush()
    expect(warn).toHaveBeenCalled()
    expect(api.preview).not.toHaveBeenCalled()

    // 未填地址就保存：提示且不创建。
    findButton(popup, "Save")!.click()
    await flush()
    expect(api.create).not.toHaveBeenCalled()

    const urlInput = popup.querySelector<HTMLInputElement>(
      'input[placeholder="https://example.org/feed.xml"]',
    )!
    expect(urlInput).toBeTruthy()
    urlInput.value = "https://feed.example/rss"
    urlInput.dispatchEvent(new Event("input"))
    await flush()

    // 弹层内试读：请求带 url 且编辑态没有 subscription_id。
    const previewBtn = popup.querySelector<HTMLButtonElement>(".ol-rss-url-row button")!
    previewBtn.click()
    await flush()
    expect(api.preview).toHaveBeenCalledTimes(1)
    expect(api.preview.mock.calls[0]![0]).toMatchObject({
      url: "https://feed.example/rss",
    })
    expect((api.preview.mock.calls[0]![0] as Record<string, unknown>).subscription_id).toBeUndefined()
    expect(popup.querySelector(".ol-rss-panel.is-inline")).toBeTruthy()

    findButton(popup, "Save")!.click()
    await flush()

    expect(api.create).toHaveBeenCalledTimes(1)
    const payload = api.create.mock.calls[0]![0] as Record<string, unknown>
    expect(payload).toMatchObject({
      url: "https://feed.example/rss",
      enabled: true,
      check_interval_minutes: 60,
      auto_download: false,
      auto_organize: false,
      preset: "movie",
    })
    expect(payload.name).toBeUndefined()
    expect(payload.library_id).toBeUndefined()
    expect(payload.download_tool).toBeUndefined()
    // 弹层已开始退场；慢机器可能已完成 150ms 卸载，两种均是关闭。
    const exitingPopup = document.body.querySelector('[data-slot="dialog-popup"]')
    expect(exitingPopup === null || exitingPopup.getAttribute("data-state") === "closed").toBe(true)
    // 保存后重新加载订阅列表。
    expect(api.listSubs.mock.calls.length).toBeGreaterThan(1)
  })

  it("暂停订阅时更新接口保留原配置并翻转 enabled", async () => {
    const wrapper = await mountPage()

    findButton(wrapper.element, "Pause")!.click()
    await flush()

    expect(api.update).toHaveBeenCalledTimes(1)
    expect(api.update.mock.calls[0]![0]).toBe(1)
    expect(api.update.mock.calls[0]![1]).toMatchObject({
      url: "https://feed.example/rss?passkey=SECRET",
      enabled: false,
      check_interval_minutes: 60,
      auto_download: false,
      auto_organize: false,
      download_tool: "aria2",
      staging_directory: "/staging",
    })
    expect(api.listSubs.mock.calls.length).toBeGreaterThan(1)
  })
})

import { afterEach, beforeEach, describe, expect, it, vi } from "vitest"
import { flushPromises, mount, type VueWrapper } from "@vue/test-utils"
import { createPinia, setActivePinia } from "pinia"
import { setToken } from "~/api/client"
import TaskCenterPopover, { summarizeMediaTasks } from "~/components/TaskCenterPopover"
import type { MediaScanTask, MediaScrapeStatus } from "~/api/media"

function scan(over: Partial<MediaScanTask> = {}): MediaScanTask {
  return {
    library_id: 1,
    library_name: "Movies",
    path: "/movies",
    state: "idle",
    is_running: false,
    found: 0,
    added: 0,
    updated: 0,
    removed: 0,
    current_path: "",
    error: "",
    ...over,
  }
}

function scrape(over: Partial<MediaScrapeStatus> = {}): MediaScrapeStatus {
  return {
    library_id: 1,
    library_name: "Movies",
    pending: 0,
    unmatched: 0,
    matched: 0,
    running: false,
    batch_done: 0,
    batch_size: 0,
    failed: 0,
    ...over,
  }
}

const taskApi = vi.hoisted(() => ({ scans: vi.fn(), scrapes: vi.fn(), pending: vi.fn(), push: vi.fn() }))
vi.mock("~/api/media", async (importOriginal) => {
  const actual = await importOriginal<typeof import("~/api/media")>()
  return {
    ...actual,
    mediaListScanTasks: taskApi.scans,
    mediaListScrapeTasks: taskApi.scrapes,
  }
})
vi.mock("~/api/tasks", async (importOriginal) => {
  const actual = await importOriginal<typeof import("~/api/tasks")>()
  return { ...actual, taskPending: taskApi.pending }
})
vi.mock("vue-router", () => ({ useRouter: () => ({ push: taskApi.push }) }))

describe("媒体任务摘要", () => {
  it("忽略空闲与成功完成的任务", () => {
    const summary = summarizeMediaTasks(
      [scan(), scan({ state: "done", is_running: false })],
      [scrape({ matched: 10 })],
    )
    expect(summary.rows).toHaveLength(0)
    expect(summary.running).toBe(0)
    expect(summary.failed).toBe(0)
  })

  it("汇总运行中的扫描/刮削任务并优先展示运行项", () => {
    const summary = summarizeMediaTasks(
      [scan({ state: "failed", error: "boom" }), scan({ library_id: 2, is_running: true, current_path: "/movies" })],
      [scrape({ library_id: 3, running: true, batch_done: 2, batch_size: 8 })],
    )
    expect(summary.running).toBe(2)
    expect(summary.failed).toBe(1)
    expect(summary.rows[0]?.running).toBe(true)
    expect(summary.rows.map((row) => row.kind)).toContain("scan")
    expect(summary.rows.map((row) => row.kind)).toContain("scrape")
  })

  it("保留失败摘要，且最多返回五条避免顶栏弹层过长", () => {
    const summary = summarizeMediaTasks(
      Array.from({ length: 7 }, (_, index) =>
        scan({ library_id: index, state: "failed", error: `error ${index}` }),
      ),
      [],
    )
    expect(summary.failed).toBe(7)
    expect(summary.rows).toHaveLength(5)
    expect(summary.rows.every((row) => row.failed)).toBe(true)
  })
})

describe("媒体任务顶栏轮询", () => {
  let wrapper: VueWrapper | undefined

  beforeEach(() => {
    setActivePinia(createPinia())
    setToken("test-token")
    taskApi.scans.mockReset().mockResolvedValue({ code: 200, data: [] })
    taskApi.scrapes.mockReset().mockResolvedValue({ code: 200, data: [] })
    taskApi.pending.mockReset().mockResolvedValue({ code: 200, data: [] })
    taskApi.push.mockReset()
    vi.useFakeTimers()
  })

  afterEach(() => {
    wrapper?.unmount()
    wrapper = undefined
    document.body.innerHTML = ""
    setToken(null)
    vi.useRealTimers()
  })

  it("游客挂载不请求任务接口", async () => {
    setToken(null)
    wrapper = mount(TaskCenterPopover)
    await Promise.resolve()
    expect(taskApi.scans).not.toHaveBeenCalled()
    expect(taskApi.scrapes).not.toHaveBeenCalled()
    wrapper.unmount()
  })

  it("卸载后停止周期轮询", async () => {
    wrapper = mount(TaskCenterPopover)
    await vi.runAllTicks()
    await Promise.resolve()
    expect(taskApi.scans).toHaveBeenCalledTimes(1)
    await vi.advanceTimersByTimeAsync(16_000)
    expect(taskApi.scans).toHaveBeenCalledTimes(1)

    // 有运行任务时才建立 4 秒轮询。
    taskApi.scans.mockResolvedValue({
      code: 200,
      data: [scan({ is_running: true })],
    })
    wrapper.unmount()

    const running = (wrapper = mount(TaskCenterPopover))
    await Promise.resolve()
    await vi.advanceTimersByTimeAsync(8_000)
    expect(taskApi.scans.mock.calls.length).toBeGreaterThanOrEqual(3)
    running.unmount()
    const callsAfterUnmount = taskApi.scans.mock.calls.length
    await vi.advanceTimersByTimeAsync(16_000)
    expect(taskApi.scans.mock.calls.length).toBe(callsAfterUnmount)
  })

  async function mountAndOpen() {
    wrapper = mount(TaskCenterPopover, { attachTo: document.body })
    await flushPromises()
    await wrapper.find(".olm-task-trigger").trigger("click")
    await flushPromises()
  }

  it("空任务显示空态，查看全部进入管理台任务页", async () => {
    await mountAndOpen()
    expect(document.querySelector(".olm-task-empty")?.textContent).toContain("No task records")
    const all = [...document.querySelectorAll<HTMLElement>('[role="menuitem"]')].find((node) =>
      node.textContent?.includes("Open in admin"),
    )
    all!.click()
    await flushPromises()
    expect(taskApi.push).toHaveBeenCalledWith("/@manage/tasks")
  })

  it("接口失败显示非阻断的不可用文案", async () => {
    taskApi.scans.mockRejectedValue(new Error("network down"))
    await mountAndOpen()
    expect(document.querySelector(".olm-task-empty")?.textContent).toContain(
      "temporarily unavailable",
    )
  })

  it("运行与失败任务在摘要中可见，运行数显示到徽标", async () => {
    taskApi.scans.mockResolvedValue({
      code: 200,
      data: [scan({ library_id: 1, is_running: true }), scan({ library_id: 2, state: "failed", error: "boom" })],
    })
    taskApi.scrapes.mockResolvedValue({
      code: 200,
      data: [scrape({ library_id: 3, failed: 4, error: "scrape failed" })],
    })
    await mountAndOpen()
    expect(wrapper!.find(".olm-task-badge").text()).toBe("1")
    expect(document.querySelectorAll(".olm-task-row")).toHaveLength(3)
    expect(document.querySelectorAll(".olm-task-state.is-running")).toHaveLength(1)
    expect(document.querySelectorAll(".olm-task-state.is-failed")).toHaveLength(2)
    expect(document.querySelector(".olm-task-panel")?.textContent).toContain("Movies")
  })

  it("待确认任务计入徽标并可从弹层进入任务页待确认视图", async () => {
    taskApi.pending.mockResolvedValue({
      code: 200,
      data: [{ type: "copy", tasks: [{ id: "copy-1" }, { id: "copy-2" }] }],
    })
    await mountAndOpen()
    expect(wrapper!.find(".olm-task-badge").text()).toBe("2")
    const pending = [...document.querySelectorAll<HTMLElement>('[role="menuitem"]')].find((node) =>
      node.textContent?.includes("Needs confirmation"),
    )
    expect(pending).toBeTruthy()
    pending!.click()
    await flushPromises()
    expect(taskApi.push).toHaveBeenCalledWith({ path: "/@manage/tasks", query: { pending: "1" } })
  })
})

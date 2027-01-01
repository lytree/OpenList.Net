import { beforeEach, describe, expect, it, vi } from "vitest"
import { flushPromises, mount } from "@vue/test-utils"
import { createPinia, setActivePinia } from "pinia"
import { createMemoryHistory, createRouter } from "vue-router"
import TasksPage from "~/pages/manage/tasks/Tasks"
import type { TaskInfo } from "~/api/types"
import { setToken } from "~/api/client"

const api = vi.hoisted(() => ({
  listTasks: vi.fn(),
  taskPending: vi.fn(),
  candidate: vi.fn(),
  taskAction: vi.fn(),
  taskBulkAction: vi.fn(),
  taskConfirm: vi.fn(),
  taskRecheck: vi.fn(),
  mediaScans: vi.fn(),
  mediaScrapes: vi.fn(),
}))
const ui = vi.hoisted(() => ({ confirm: vi.fn() }))
vi.mock("~/ui", async (importOriginal) => {
  const actual = await importOriginal<typeof import("~/ui")>()
  return { ...actual, confirm: ui.confirm }
})
vi.mock("~/api/tasks", async (importOriginal) => {
  const actual = await importOriginal<typeof import("~/api/tasks")>()
  return {
    ...actual,
    listTasks: api.listTasks,
    taskPending: api.taskPending,
    pluginDownloadCandidate: api.candidate,
    pluginBusinessDispatchAvailability:()=>Promise.resolve({code:200,data:{notification:false,event:false}}),
    taskAction: api.taskAction,
    taskBulkAction: api.taskBulkAction,
    taskConfirm: api.taskConfirm,
    taskRecheck: api.taskRecheck,
  }
})
vi.mock("~/api/media", async (importOriginal) => {
  const actual = await importOriginal<typeof import("~/api/media")>()
  return {
    ...actual,
    mediaListScanTasks: api.mediaScans,
    mediaListScrapeTasks: api.mediaScrapes,
  }
})

function task(over: Partial<TaskInfo> = {}): TaskInfo {
  return {
    id: "copy-1",
    type: 0,
    name: "copy a",
    state: 3,
    status: "errored",
    recovery: 2,
    recovery_message: "destination already exists",
    progress: 0,
    total_bytes: 0,
    start_time: null,
    end_time: null,
    error: "destination already exists",
    creator: "admin",
    ...over,
  }
}

async function mountPending(path = "/@manage/tasks?pending=1") {
  const router = createRouter({
    history: createMemoryHistory(),
    routes: [
      { path: "/@manage/tasks", component: TasksPage },
      { path: "/:pathMatch(.*)*", component: { render: () => null } },
    ],
  })
  await router.push(path)
  await router.isReady()
  const wrapper = mount(TasksPage, { global: { plugins: [router] } })
  await flushPromises()
  return { wrapper, router }
}

function button(wrapper: ReturnType<typeof mount>, text: string) {
  return wrapper.findAll("button").find(node => node.text().includes(text))
}

describe("任务中心待确认视图", () => {
  beforeEach(() => {
    setActivePinia(createPinia())
    api.listTasks.mockReset().mockResolvedValue({ code: 200, data: [] })
    api.taskPending.mockReset().mockResolvedValue({
      code: 200,
      data: [
        { type: "copy", tasks: [task()] },
        { type: "move", tasks: [task({ id: "move-1", type: 6, name: "move a" })] },
      ],
    })
    api.taskAction.mockReset().mockResolvedValue({ code: 200 })
    api.taskBulkAction.mockReset().mockResolvedValue({ code: 200 })
    api.taskConfirm.mockReset().mockImplementation((_type: string, tid: string) =>
      Promise.resolve({
        code: 200,
        data: task({ id: tid, state: 2, recovery: 1, error: null }),
      }))
    ui.confirm.mockReset().mockResolvedValue(true)
    api.taskRecheck.mockReset()
    api.mediaScans.mockReset().mockResolvedValue({ code: 200, data: [] })
    api.mediaScrapes.mockReset().mockResolvedValue({ code: 200, data: [] })
  })

  it("?pending=1 直接进入跨类型待确认视图并按类型分组", async () => {
    const { wrapper } = await mountPending()
    expect(api.taskPending).toHaveBeenCalled()
    const text = wrapper.text()
    expect(text).toContain("Needs confirmation")
    expect(text).toContain("copy a")
    expect(text).toContain("move a")
    expect(text).toContain("Pending confirmation (2)")
    // Only move tasks offer deleting the verified source files.
    const deleteSourceButtons = wrapper
      .findAll("button")
      .filter(node => node.text().includes("Delete source files"))
    expect(deleteSourceButtons).toHaveLength(1)
    wrapper.unmount()
  })

  it("标记已完成使用行类型调用接口，并按返回的任务就地移除该行", async () => {
    const { wrapper } = await mountPending()
    const row = wrapper.findAll("tr").find(node => node.text().includes("copy a"))
    expect(row).toBeTruthy()
    const complete = row!.findAll("button").find(node => node.text().includes("Mark completed"))
    await complete!.trigger("click")
    await flushPromises()
    expect(api.taskConfirm).toHaveBeenCalledWith("copy", "copy-1", "complete")
    expect(wrapper.text()).not.toContain("copy a")
    expect(wrapper.text()).toContain("move a")
    wrapper.unmount()
  })

  it("一键重确认按各自类型批量标记已完成并移除全部待确认行", async () => {
    const { wrapper } = await mountPending()
    const confirmAll = button(wrapper, "Re-confirm all")
    expect(confirmAll).toBeTruthy()
    await confirmAll!.trigger("click")
    await flushPromises()
    expect(ui.confirm).toHaveBeenCalledTimes(1)
    expect(api.taskConfirm).toHaveBeenCalledWith("copy", "copy-1", "complete")
    expect(api.taskConfirm).toHaveBeenCalledWith("move", "move-1", "complete")
    expect(wrapper.text()).not.toContain("copy a")
    expect(wrapper.text()).not.toContain("move a")
    expect(wrapper.text()).toContain("Pending confirmation (0)")
    wrapper.unmount()
  })

  it("opens the actual plugin download receipt only for the selected task and closes on tab switch", async () => {
    setToken("synthetic-session")
    api.listTasks.mockResolvedValue({ code: 200, data: [task({ id: "plugin-1", name: "Synthetic staged download", state: 2, recovery: 1 })] })
    api.candidate.mockReset().mockResolvedValue({ code: 200, data: {
      taskId: "plugin-1", candidates: [{ artifact: { relativePath: "synthetic-candidate.mp4", size: 42, sha256: "A".repeat(64) }, verified: true }],
    }})
    const { wrapper, router } = await mountPending("/@manage/tasks?type=plugin_download&done=1")
    try {
      expect(api.listTasks).toHaveBeenCalledWith("plugin_download", "done")
      expect(api.candidate).not.toHaveBeenCalled()
      await button(wrapper, "Staged candidates")!.trigger("click")
      await flushPromises()
      expect(api.candidate).toHaveBeenCalledWith("plugin-1")
      expect(wrapper.text()).toContain("synthetic-candidate.mp4")
      await router.push("/@manage/tasks?type=copy&done=1")
      await flushPromises()
      expect(wrapper.text()).not.toContain("synthetic-candidate.mp4")
    } finally {
      wrapper.unmount()
      setToken(null)
    }
  })
})

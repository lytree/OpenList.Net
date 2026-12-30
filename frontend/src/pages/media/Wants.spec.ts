import { afterEach, beforeEach, describe, expect, it, vi } from "vitest"
import { enableAutoUnmount, flushPromises, mount } from "@vue/test-utils"
import { createPinia, setActivePinia } from "pinia"
import { setLocale } from "~/i18n"
import Wants from "~/pages/media/Wants"
import { MediaDownloadStatus, type MediaDownload } from "~/api/media"

enableAutoUnmount(afterEach)
const api = vi.hoisted(() => ({
  wants: vi.fn(), downloads: vi.fn(), libraries: vi.fn(), tools: vi.fn(),
  submit: vi.fn(), cancel: vi.fn(), push: vi.fn(), search: vi.fn(),
}))
vi.mock("vue-router", () => ({ useRouter: () => ({ push: api.push }) }))
vi.mock("~/api/media", async (original) => ({
  ...await original<typeof import("~/api/media")>(),
  mediaListWants: (...args: unknown[]) => api.wants(...args),
  mediaListDownloads: (...args: unknown[]) => api.downloads(...args),
  mediaListLibraries: (...args: unknown[]) => api.libraries(...args),
  mediaSubmitDownload: (...args: unknown[]) => api.submit(...args),
  mediaCancelDownload: (...args: unknown[]) => api.cancel(...args),
  mediaSearchResources: (...args: unknown[]) => api.search(...args),
}))
vi.mock("~/api/fs", () => ({ fetchOfflineDownloadTools: (...args: unknown[]) => api.tools(...args) }))
const ok = <T,>(data: T) => ({ code: 200, message: "ok", data })
const dates = { created_at: "2026-12-30T00:00:00Z", updated_at: "2026-12-30T00:00:00Z" }
function download(phase: string, can_cancel = false): MediaDownload {
  return { id: 11, want_id: 1, library_id: 3, tool: "aria2", task_id: "parent",
    transfer_task_id: "child", title: "Synthetic", url: "https://example.invalid/file",
    target_directory: "/qa/media", status: MediaDownloadStatus.Completed, progress: 100, phase, can_cancel, ...dates }
}
describe("download phases", () => {
  beforeEach(() => {
    setActivePinia(createPinia())
    setLocale("en")
    Object.values(api).forEach(fn => fn.mockReset())
    api.wants.mockResolvedValue(ok({ total: 1, content: [{ id: 1, external_id: "1", media_type: "movie", title: "Synthetic", ...dates }] }))
    api.libraries.mockResolvedValue(ok([]))
    api.tools.mockResolvedValue(ok([]))
  })
  it("renders transfer distinctly and permits cancellation of the active stage", async () => {
    api.downloads.mockResolvedValue(ok([download("transferring", true)]))
    const wrapper = mount(Wants)
    await flushPromises()
    expect(wrapper.text()).toContain("Transferring")
    expect(wrapper.text()).not.toContain("Downloaded, awaiting scan")
    expect(wrapper.findAll("button").map(b => b.text())).toContain("Cancel download")
    expect(api.submit).not.toHaveBeenCalled()
  })
  it("opens task center rather than submitting a new download when proof is missing", async () => {
    api.downloads.mockResolvedValue(ok([download("review_task")]))
    const wrapper = mount(Wants)
    await flushPromises()
    expect(wrapper.text()).toContain("Task needs review")
    const button = wrapper.findAll("button").find(b => b.text() === "Task center")!
    expect(button).toBeTruthy()
    await button.trigger("click")
    expect(api.push).toHaveBeenCalledWith("/@manage/tasks")
    expect(api.submit).not.toHaveBeenCalled()
    expect(api.search).not.toHaveBeenCalled()
  })
})

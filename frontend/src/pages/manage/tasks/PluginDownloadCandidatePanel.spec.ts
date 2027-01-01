import { afterEach, beforeEach, describe, expect, it, vi } from "vitest"
import { flushPromises, mount } from "@vue/test-utils"
import { setToken } from "~/api/client"
import { setLocale } from "~/i18n"
import PluginDownloadCandidatePanel from "./PluginDownloadCandidatePanel"

const api = vi.hoisted(() => ({ detail: vi.fn() }))
vi.mock("~/api/tasks", () => ({ pluginDownloadCandidate: (...args: unknown[]) => api.detail(...args), pluginBusinessDispatchAvailability:()=>Promise.resolve({code:200,data:{notification:false,event:false}}) }))
vi.mock("~/api/media/resourceIntake", () => ({ pluginLandingStatus: vi.fn(async()=>({code:200,data:{enabled:false,targets:[],transferEnabled:false}})), pluginLandingPreview:vi.fn(),pluginLandingConfirm:vi.fn(),pluginLandingReviewStatus:vi.fn(async()=>({code:200,data:{enabled:false,readOnly:true,transferEnabled:false,reviewEnabled:false,rows:[]}})) }))
const data = {
  taskId: "task-1",
  candidates: [{ artifact: { relativePath: "synthetic.mp4", size: 42, sha256: "A".repeat(64) }, verified: true }],
}
let wrapper: ReturnType<typeof mount> | undefined

beforeEach(() => {
  setLocale("en")
  setToken("fixture-session")
  api.detail.mockReset().mockResolvedValue({ code: 200, data })
})
afterEach(() => {
  wrapper?.unmount()
  wrapper = undefined
  setToken(null)
})

describe("verified plugin download candidate receipt", () => {
  it("only displays immutable relative artifact evidence, never an import link", async () => {
    wrapper = mount(PluginDownloadCandidatePanel, { props: { taskId: "task-1" } })
    await flushPromises()
    expect(api.detail).toHaveBeenCalledWith("task-1")
    expect(wrapper.text()).toContain("Verified")
    expect(wrapper.text()).toContain("synthetic.mp4")
    expect(wrapper.text()).toContain("Nothing has been copied")
    expect(wrapper.findAll("a")).toHaveLength(0)
    expect(wrapper.text()).toContain("A".repeat(64))
  })

  it("hides previous evidence when refresh fails or the receipt is mismatched", async () => {
    wrapper = mount(PluginDownloadCandidatePanel, { props: { taskId: "task-1" } })
    await flushPromises()
    api.detail.mockResolvedValueOnce({ code: 404 }).mockResolvedValueOnce({ code: 200, data: { ...data, taskId: "other" } })
    const refresh = () => wrapper!.findAll("button").find(b => b.text() === "Refresh")!.trigger("click")
    await refresh(); await flushPromises()
    expect(wrapper.text()).toContain("No verified receipt")
    expect(wrapper.text()).not.toContain("synthetic.mp4")
    await refresh(); await flushPromises()
    expect(wrapper.text()).not.toContain("synthetic.mp4")
    expect(wrapper.text()).toContain("No verified receipt")
  })

  it("drops delayed results after account change and closes without another request", async () => {
    let resolve!: (value: unknown) => void
    api.detail.mockReturnValueOnce(new Promise(ok => { resolve = ok }))
    wrapper = mount(PluginDownloadCandidatePanel, { props: { taskId: "task-1" } })
    setToken("different-session")
    await flushPromises()
    resolve({ code: 200, data })
    await flushPromises()
    expect(wrapper.emitted("close")).toHaveLength(1)
    expect(wrapper.text()).not.toContain("synthetic.mp4")
    expect(api.detail).toHaveBeenCalledTimes(1)
  })
})
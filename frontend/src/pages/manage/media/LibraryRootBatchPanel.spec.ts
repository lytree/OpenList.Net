import { afterEach, beforeEach, describe, expect, it, vi } from "vitest"
import { flushPromises, mount } from "@vue/test-utils"
import { createPinia, setActivePinia } from "pinia"
import { setLocale } from "~/i18n"
import LibraryRootBatchPanel from "~/pages/manage/media/LibraryRootBatchPanel"

const api = vi.hoisted(() => ({ candidates: vi.fn(), preview: vi.fn(), confirm: vi.fn(), latest: vi.fn(), receipt: vi.fn() }))
vi.mock("~/api/media/roots", () => ({
  mediaRootBatchCandidates: (...args: unknown[]) => api.candidates(...args),
  mediaPreviewRootBatch: (...args: unknown[]) => api.preview(...args),
  mediaConfirmRootBatch: (...args: unknown[]) => api.confirm(...args),
  mediaLatestRootBatch: (...args: unknown[]) => api.latest(...args),
  mediaRootBatchReceipt: (...args: unknown[]) => api.receipt(...args),
}))
const roots = [{draftId:2,path:"/qa/first",generation:"old1",fileCount:1},
  {draftId:3,path:"/qa/second",generation:"old2",fileCount:2}]
const result={libraryId:1,requestId:"request",startedAt:"2026-12-31T00:00:00Z",status:"partial_or_review",perRootAtomic:true,
  roots:[{...roots[0],status:"completed",generation:"new1"},{...roots[1],status:"failed",message:"source changed"}]}
const resp = (data:unknown) => ({code:200,message:"",data})
describe("batch refresh additional roots", () => {
  beforeEach(() => {
    setActivePinia(createPinia());setLocale("en");Object.values(api).forEach(mock=>mock.mockReset())
    api.candidates.mockResolvedValue(resp({maxRoots:4,roots,readOnly:true}))
    api.preview.mockResolvedValue(resp({previewId:"batch",libraryId:1,roots,perRootAtomic:true}))
    api.confirm.mockResolvedValue(resp(result))
    api.latest.mockResolvedValue(resp(result)); api.receipt.mockResolvedValue(resp(result))
  })
  afterEach(() => document.body.innerHTML="")
  it("requires an explicit preview, supports cancellation, and presents independent outcomes", async () => {
    const wrapper=mount(LibraryRootBatchPanel,{props:{libraryId:1},attachTo:document.body})
    const button=(name:string)=>wrapper.findAll("button").find(b=>b.text().trim()===name)!
    await flushPromises()
    expect(button("Preview batch refresh").attributes("disabled")).toBeDefined()
    const checks=wrapper.findAll('[role="checkbox"]')
    expect(checks).toHaveLength(2)
    await checks[0].trigger("click");await checks[1].trigger("click");await flushPromises()
    await button("Preview batch refresh").trigger("click");await flushPromises()
    expect(api.preview).toHaveBeenCalledWith(1,[2,3],expect.any(AbortSignal))
    expect(api.confirm).not.toHaveBeenCalled()
    expect(wrapper.text()).toContain("Completed roots are retained")
    await button("Cancel batch preview").trigger("click");await flushPromises()
    expect(api.confirm).not.toHaveBeenCalled()
    await button("Preview batch refresh").trigger("click");await flushPromises()
    await button("Confirm batch refresh").trigger("click");await flushPromises()
    expect(api.confirm).toHaveBeenCalledWith(1,"batch",expect.any(String),expect.any(AbortSignal))
    expect(wrapper.text()).toContain("Partial batch or review required")
    expect(wrapper.text()).toContain("Completed")
    expect(wrapper.text()).toContain("source changed")
    expect(wrapper.text()).not.toContain("Confirm batch refresh")
    await button("View latest batch receipt").trigger("click");await flushPromises()
    expect(api.latest).toHaveBeenCalledWith(1,expect.any(AbortSignal))
    expect(api.confirm).toHaveBeenCalledTimes(1)
    wrapper.unmount()
  })
  it("only stops waiting, keeps the review action, and never auto-confirms again", async () => {
    api.confirm.mockImplementation((_id,_preview,_request,signal:AbortSignal)=>new Promise(resolve=>{
      signal.addEventListener("abort",()=>resolve({code:-1,message:"aborted"}))
    }))
    const wrapper=mount(LibraryRootBatchPanel,{props:{libraryId:1},attachTo:document.body})
    const button=(name:string)=>wrapper.findAll("button").find(b=>b.text().trim()===name)!
    await flushPromises()
    await wrapper.findAll('[role="checkbox"]')[0].trigger("click");await flushPromises()
    await button("Preview batch refresh").trigger("click");await flushPromises()
    await button("Confirm batch refresh").trigger("click");await flushPromises()
    await button("Stop remaining roots").trigger("click");await flushPromises()
    expect((api.confirm.mock.calls[0][3] as AbortSignal).aborted).toBe(true)
    expect(wrapper.text()).toContain("Stopped waiting")
    expect(button("View latest batch receipt")).toBeTruthy()
    await button("Review this attempt").trigger("click");await flushPromises()
    expect(api.receipt).toHaveBeenCalledWith(1,api.confirm.mock.calls[0][2],expect.any(AbortSignal))
    expect(api.confirm).toHaveBeenCalledTimes(1)
    wrapper.unmount()
  })
})

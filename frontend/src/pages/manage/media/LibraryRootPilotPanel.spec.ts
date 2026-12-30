import { afterEach, beforeEach, describe, expect, it, vi } from "vitest"
import { flushPromises, mount } from "@vue/test-utils"
import { createPinia, setActivePinia } from "pinia"
import { setLocale } from "~/i18n"
import LibraryRootPilotPanel from "~/pages/manage/media/LibraryRootPilotPanel"

const api = vi.hoisted(() => ({ status: vi.fn(), preview: vi.fn(), confirm: vi.fn(), disable: vi.fn(), files: vi.fn() }))
vi.mock("~/api/media/roots", () => ({
  mediaRootPilotStatus: (...args: unknown[]) => api.status(...args),
  mediaPreviewRootPilot: (...args: unknown[]) => api.preview(...args),
  mediaConfirmRootPilot: (...args: unknown[]) => api.confirm(...args),
  mediaDisableRootPilot: (...args: unknown[]) => api.disable(...args),
  mediaListRootPilotFiles: (...args: unknown[]) => api.files(...args),
}))
const resp = (data: unknown) => ({ code: 200, message: "", data })
const dormant = { status: "not_indexed", enabled: false, canonical: false, readOnly: true }
const ready = { status: "ready", enabled: true, generation: "indexed", fileCount: 31, bytes: 100, canonical: false, readOnly: true }
const props = { libraryId: 1, draftId: 2, path: "/test/extra", eligible: true }
describe("private root pilot", () => {
  beforeEach(() => {
    setActivePinia(createPinia()); setLocale("en");
    Object.values(api).forEach(mock => mock.mockReset())
  })
  afterEach(() => document.body.innerHTML = "")
  it("explicitly previews and indexes, pages real source metadata, and clears on disable", async () => {
    api.status.mockResolvedValue(resp(dormant))
    api.preview.mockResolvedValue(resp({previewId:"preview", path:props.path, maxFiles:10000, readOnly:true, canonical:false}))
    api.confirm.mockResolvedValue(resp(ready))
    api.files.mockImplementation((_id,_draft,_generation,page) => Promise.resolve(resp({page,perPage:30,total:31,generation:"indexed",content:[
      {ordinal:page,relativePath:page===1?"one.mp4":"last.mp4",path:props.path+"/"+(page===1?"one.mp4":"last.mp4"),size:5}
    ]})))
    api.disable.mockResolvedValue(resp({...dormant,status:"disabled"}))
    const wrapper=mount(LibraryRootPilotPanel,{props,attachTo:document.body})
    const button=(name:string)=>wrapper.findAll("button").find(b=>b.text().trim()===name)!
    await flushPromises()
    await button("Preview read-only index").trigger("click"); await flushPromises()
    expect(api.preview).toHaveBeenCalledWith(1,2,expect.any(AbortSignal),false)
    expect(api.confirm).not.toHaveBeenCalled()
    await button("Confirm read-only indexing").trigger("click"); await flushPromises()
    expect(api.confirm).toHaveBeenCalledWith(1,2,"preview",expect.any(String),expect.any(AbortSignal))
    expect(wrapper.text()).toContain("Read-only enabled")
    expect(wrapper.text()).toContain("one.mp4")
    expect(wrapper.find("a").attributes("href")).toBe("/files?path=%2Ftest%2Fextra%2Fone.mp4&preview=video")
    await button("Next").trigger("click"); await flushPromises()
    expect(api.files).toHaveBeenLastCalledWith(1,2,"indexed",2,30,expect.any(AbortSignal))
    expect(wrapper.text()).toContain("last.mp4")
    await button("Disable read-only index").trigger("click"); await flushPromises()
    expect(wrapper.text()).not.toContain("last.mp4")
    expect(wrapper.text()).toContain("Disabled")
    wrapper.unmount()
  })
  it("uses a distinct explicit combined refresh with a cancel path", async () => {
    api.status.mockResolvedValue(resp({...ready,canonical:true,canSyncCanonical:true}))
    api.files.mockImplementation((_id,_draft,generation,page) => Promise.resolve(resp({page,perPage:30,total:0,generation,content:[]})))
    api.preview.mockResolvedValue(resp({previewId:"combined",path:props.path,maxFiles:10000,readOnly:true,canonical:true}))
    api.confirm.mockResolvedValue(resp({...ready,generation:"new",canonical:true,canSyncCanonical:true}))
    const wrapper=mount(LibraryRootPilotPanel,{props,attachTo:document.body})
    const button=(name:string)=>wrapper.findAll("button").find(b=>b.text().trim()===name)!
    await flushPromises()
    await button("Refresh index and media catalog").trigger("click"); await flushPromises()
    expect(api.preview).toHaveBeenCalledWith(1,2,expect.any(AbortSignal),true)
    expect(wrapper.text()).toContain("one transaction")
    await button("Cancel index preview").trigger("click"); await flushPromises()
    expect(api.confirm).not.toHaveBeenCalled()
    await button("Refresh index and media catalog").trigger("click"); await flushPromises()
    await button("Confirm combined refresh").trigger("click"); await flushPromises()
    expect(api.confirm).toHaveBeenCalledWith(1,2,"combined",expect.any(String),expect.any(AbortSignal))
    expect(api.files).toHaveBeenLastCalledWith(1,2,"new",1,30,expect.any(AbortSignal))
    expect(wrapper.text()).toContain("In media catalog")
    wrapper.unmount()
  })
  it("does not reveal another administrator's catalog; stale responses are removed", async () => {
    api.status.mockResolvedValue(resp({ ...ready, status: "restricted", generation: null, fileCount:null }))
    const wrapper=mount(LibraryRootPilotPanel,{props,attachTo:document.body})
    await flushPromises()
    expect(wrapper.text()).toContain("Owned by another administrator")
    expect(wrapper.text()).not.toContain("Preview reindex")
    expect(api.files).not.toHaveBeenCalled()
    wrapper.unmount()
    api.status.mockResolvedValue(resp(ready))
    api.files.mockResolvedValue({code:409,message:"stale"})
    const stale=mount(LibraryRootPilotPanel,{props,attachTo:document.body})
    await flushPromises()
    expect(stale.text()).toContain("Reindex required")
    expect(stale.findAll("a")).toHaveLength(0)
    stale.unmount()
  })
})

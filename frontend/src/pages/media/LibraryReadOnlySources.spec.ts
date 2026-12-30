import { afterEach,beforeEach,describe,expect,it,vi } from "vitest"
import { flushPromises,mount } from "@vue/test-utils"
import { setLocale } from "~/i18n"
import LibraryReadOnlySources from "~/pages/media/LibraryReadOnlySources"
const api=vi.hoisted(()=>({sources:vi.fn(),files:vi.fn()}))
vi.mock("~/api/media/additionalSources",()=>({mediaAdditionalSources:(...args:unknown[])=>api.sources(...args),mediaAdditionalSourceFiles:(...args:unknown[])=>api.files(...args)}))
const source={draftId:2,generation:"g",path:"/qa/additional",fileCount:31,bytes:50,indexedAt:"2026-12-31T00:00:00Z",readOnly:true,canonical:false}
describe("private additional source browsing",()=>{
 beforeEach(()=>{setLocale("en");Object.values(api).forEach(m=>m.mockReset())})
 afterEach(()=>{document.body.innerHTML=""})
 it("does not show management controls and only loads files when expanded",async()=>{
  api.sources.mockResolvedValue({code:200,data:[source]})
  api.files.mockImplementation((_i,_d,_generation,page)=>Promise.resolve({code:200,data:{page,perPage:30,total:31,generation:"g",content:[{ordinal:1,relativePath:page===1?"one.mp4":"last.mp4",path:"/qa/additional/one.mp4",size:5}]}}))
  const w=mount(LibraryReadOnlySources,{props:{libraryId:1}})
  await flushPromises()
  expect(w.text()).toContain("Additional read-only sources")
  expect(api.files).not.toHaveBeenCalled()
  await w.find("button").trigger("click");await flushPromises()
  expect(api.files).toHaveBeenCalledWith(1,2,"g",1,30,expect.any(AbortSignal))
  expect(w.text()).toContain("one.mp4")
  expect(w.find("a").attributes("href")).toBe("/files?path=%2Fqa%2Fadditional%2Fone.mp4&preview=video")
  const find=(name:string)=>w.findAll("button").find(b=>b.text().trim()===name)!
  await find("Next").trigger("click");await flushPromises()
  expect(w.text()).toContain("last.mp4")
  expect(w.text()).not.toContain("Confirm read-only indexing")
  expect(w.text()).not.toContain("Disable read-only index")
  w.unmount()
 })
 it("hides ungranted sources and clears stale results",async()=>{
  api.sources.mockResolvedValue({code:200,data:[]})
  const empty=mount(LibraryReadOnlySources,{props:{libraryId:1}});await flushPromises()
  expect(empty.find("section").exists()).toBe(false);empty.unmount()
  api.sources.mockResolvedValue({code:200,data:[source]})
  api.files.mockResolvedValue({code:409,message:"stale"})
  const stale=mount(LibraryReadOnlySources,{props:{libraryId:1}});await flushPromises();await stale.find("button").trigger("click");await flushPromises()
  expect(stale.text()).toContain("Source unavailable")
  expect(stale.findAll("a")).toHaveLength(0)
  stale.unmount()
 })
})

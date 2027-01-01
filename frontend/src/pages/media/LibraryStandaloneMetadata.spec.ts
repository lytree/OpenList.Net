import { afterEach,beforeEach,describe,expect,it,vi } from "vitest"
import { flushPromises,mount } from "@vue/test-utils"
import { setToken } from "~/api/client"
import { setLocale } from "~/i18n"
import LibraryStandaloneMetadata from "./LibraryStandaloneMetadata"

const api=vi.hoisted(()=>({list:vi.fn(),detail:vi.fn()}))
vi.mock("~/api/media/standaloneMetadata",()=>({standaloneMetadataList:(...a:unknown[])=>api.list(...a),standaloneMetadataDetail:(...a:unknown[])=>api.detail(...a)}))
const work={itemId:42,libraryId:7,revision:1,title:"Synthetic metadata title",type:0 as const,originalTitle:"Original title",year:2026,overview:"Only metadata",fileCount:0 as const,hasSource:false as const}
const page={works:[work],nextAfterId:null}
const response={work,files:[],fileCount:0,sourceGrant:false}
let wrapper:ReturnType<typeof mount>|undefined
const button=(label:string)=>wrapper!.findAll("button").find(b=>b.text().trim()===label)!
beforeEach(()=>{setLocale("en");setToken("synthetic-reader");vi.resetAllMocks()})
afterEach(()=>{wrapper?.unmount();wrapper=undefined;setToken(null)})
describe("standalone metadata-only library panel",()=>{
  it("never probes anonymous or all-library context",async()=>{
    setToken(null);wrapper=mount(LibraryStandaloneMetadata,{props:{libraryId:7}});await flushPromises()
    expect(api.list).not.toHaveBeenCalled();expect(wrapper.find("[data-standalone-metadata-panel]").exists()).toBe(false)
    wrapper.unmount()
    setToken("synthetic-reader");wrapper=mount(LibraryStandaloneMetadata,{props:{libraryId:0}});await flushPromises()
    expect(api.list).not.toHaveBeenCalled()
  })
  it.each([403,404,409,503])("closed or unavailable scope %s hides the entire panel",async(code)=>{
    api.list.mockResolvedValue({code});wrapper=mount(LibraryStandaloneMetadata,{props:{libraryId:7}});await flushPromises()
    expect(api.list).toHaveBeenCalledTimes(1);expect(wrapper.find("[data-standalone-metadata-panel]").exists()).toBe(false)
    expect(api.detail).not.toHaveBeenCalled()
  })
  it("hides empty, malformed and cross-library payloads rather than showing or guessing metadata",async()=>{
    for(const data of [
      {works:[],nextAfterId:null},
      {works:[{...work,libraryId:8}],nextAfterId:null},
      {works:[{...work,hasSource:true}],nextAfterId:null},
      {works:[{...work,directoryPath:"/private/path"}],nextAfterId:null},
      {works:[work],nextAfterId:42},
    ]){
      api.list.mockResolvedValueOnce({code:200,data})
      wrapper=mount(LibraryStandaloneMetadata,{props:{libraryId:7}});await flushPromises()
      expect(wrapper.find("[data-standalone-metadata-panel]").exists()).toBe(false)
      expect(wrapper.text()).not.toContain(work.title)
      wrapper.unmount();wrapper=undefined
    }
  })
  it("uses a fresh same-library list only after opening, then exact detail; no file, image, link or playback control",async()=>{
    api.list.mockResolvedValue({code:200,data:page});api.detail.mockResolvedValue({code:200,data:response})
    wrapper=mount(LibraryStandaloneMetadata,{props:{libraryId:7}});await flushPromises()
    expect(wrapper.text()).toContain("Metadata-only works");expect(wrapper.text()).not.toContain(work.title)
    expect(api.list).toHaveBeenCalledTimes(1);expect(api.detail).not.toHaveBeenCalled()
    await button("Metadata-only works").trigger("click");await flushPromises()
    expect(api.list).toHaveBeenCalledTimes(2);expect(wrapper.findAll("[data-standalone-metadata-row]")).toHaveLength(1)
    await button(work.title).trigger("click");await flushPromises()
    expect(api.detail).toHaveBeenCalledWith(7,42,expect.any(AbortSignal))
    expect(wrapper.find("[data-standalone-metadata-detail]").text()).toContain("Only metadata")
    expect(wrapper.findAll("[data-standalone-metadata-row]")).toHaveLength(0)
    expect(wrapper.findAll("a,video,img,audio")).toHaveLength(0)
    await button("Back to metadata list").trigger("click");await flushPromises()
    expect(api.list).toHaveBeenCalledTimes(3);expect(wrapper.find("[data-standalone-metadata-detail]").exists()).toBe(false)
    await button("Metadata-only works").trigger("click");await flushPromises()
    expect(wrapper.text()).not.toContain(work.title);expect(wrapper.find("[data-standalone-metadata-body]").exists()).toBe(false)
  })
  it("drops the panel and every private row when detail is denied, stale or has a source field",async()=>{
    for(const value of [
      {code:404},
      {code:200,data:{...response,work:{...work,revision:2}}},
      {code:200,data:{...response,files:[{fileId:99}]}},
      {code:200,data:{...response,sourceGrant:true}},
      {code:200,data:{...response,work:{...work,libraryId:8}}},
    ]){
      api.list.mockResolvedValue({code:200,data:page});api.detail.mockResolvedValueOnce(value)
      wrapper=mount(LibraryStandaloneMetadata,{props:{libraryId:7}});await flushPromises()
      await button("Metadata-only works").trigger("click");await flushPromises()
      await button(work.title).trigger("click");await flushPromises()
      expect(wrapper.find("[data-standalone-metadata-panel]").exists()).toBe(false)
      expect(wrapper.text()).not.toContain(work.title)
      wrapper.unmount();wrapper=undefined
    }
  })
  it("discards delayed old-account data, never probes stale library on token switch, and requires a new selected library",async()=>{
    let finish!:(v:unknown)=>void;api.list.mockReturnValueOnce(new Promise(r=>finish=r))
    wrapper=mount(LibraryStandaloneMetadata,{props:{libraryId:7}});await flushPromises()
    setToken("synthetic-other");await flushPromises();finish({code:200,data:page});await flushPromises()
    expect(api.list).toHaveBeenCalledTimes(1);expect(wrapper.find("[data-standalone-metadata-panel]").exists()).toBe(false)
    const second={...work,libraryId:8,itemId:43,title:"Other library metadata"}
    api.list.mockResolvedValue({code:200,data:{works:[second],nextAfterId:null}})
    await wrapper.setProps({libraryId:8});await flushPromises()
    expect(api.list.mock.calls[1][0]).toBe(8)
    await button("Metadata-only works").trigger("click");await flushPromises()
    expect(wrapper.text()).toContain(second.title);expect(wrapper.text()).not.toContain(work.title)
    setToken(null);await flushPromises()
    expect(wrapper.find("[data-standalone-metadata-panel]").exists()).toBe(false)
  })
  it("does not display late detail after exit or library switch; pages use exact visible cursor",async()=>{
    const rows=Array.from({length:100},(_,i)=>({...work,itemId:i+1,title:"Visible row "+(i+1)}))
    const many={works:rows,nextAfterId:100}
    const last={...work,itemId:101,title:"Next page metadata"}
    api.list.mockResolvedValueOnce({code:200,data:many}).mockResolvedValueOnce({code:200,data:many}).mockResolvedValueOnce({code:200,data:{works:[last],nextAfterId:null}})
    let finish!:(v:unknown)=>void;api.detail.mockReturnValueOnce(new Promise(r=>finish=r))
    wrapper=mount(LibraryStandaloneMetadata,{props:{libraryId:7}});await flushPromises()
    await button("Metadata-only works").trigger("click");await flushPromises()
    await button("Next").trigger("click");await flushPromises()
    expect(api.list).toHaveBeenLastCalledWith(7,100,expect.any(AbortSignal));expect(wrapper.text()).toContain(last.title);expect(wrapper.text()).not.toContain("Visible row 1")
    await button(last.title).trigger("click");await flushPromises()
    await button("Metadata-only works").trigger("click");await flushPromises()
    finish({code:200,data:{...response,work:last}});await flushPromises()
    expect(wrapper.find("[data-standalone-metadata-detail]").exists()).toBe(false)
    expect(wrapper.text()).not.toContain(last.title)
  })
})

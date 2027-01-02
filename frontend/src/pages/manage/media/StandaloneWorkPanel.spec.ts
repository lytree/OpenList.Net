import { afterEach,beforeEach,describe,expect,it,vi } from "vitest"
import { flushPromises,mount } from "@vue/test-utils"
import { setToken } from "~/api/client"
import { setLocale } from "~/i18n"
import { UiInput,UiSelect } from "~/ui"
import StandaloneWorkPanel from "./StandaloneWorkPanel"

const api=vi.hoisted(()=>({capability:vi.fn(),libraries:vi.fn(),works:vi.fn(),preview:vi.fn(),confirm:vi.fn(),manualHistory:vi.fn(),manualPreview:vi.fn(),manualConfirm:vi.fn()}))
vi.mock("~/api/media/standaloneWorks",()=>({standaloneCapability:(...a:unknown[])=>api.capability(...a),standaloneLibraries:(...a:unknown[])=>api.libraries(...a),standaloneWorks:(...a:unknown[])=>api.works(...a),previewStandalone:(...a:unknown[])=>api.preview(...a),confirmStandalone:(...a:unknown[])=>api.confirm(...a)}))
vi.mock("~/api/media/standaloneManualMetadata",()=>({standaloneManualHistory:(...a:unknown[])=>api.manualHistory(...a),previewStandaloneManual:(...a:unknown[])=>api.manualPreview(...a),confirmStandaloneManual:(...a:unknown[])=>api.manualConfirm(...a)}))
const poster=vi.hoisted(()=>({capability:vi.fn()}))
vi.mock("~/api/media/standalonePosterRead",async(importOriginal)=>({...await importOriginal<typeof import("~/api/media/standalonePosterRead")>(),posterReadCapability:(...a:unknown[])=>poster.capability(...a)}))
let wrapper:ReturnType<typeof mount>|undefined
const button=(text:string)=>[...document.querySelectorAll<HTMLButtonElement>("button")].find(b=>b.textContent?.trim()===text)!
const metadata={title:"Synthetic work",type:0,originalTitle:null,year:null,overview:null}
const evidence={origin:"standalone",directoryPath:null,fileCount:0,playbackGrant:false}
beforeEach(()=>{setLocale("en");setToken("synthetic-admin");vi.resetAllMocks();poster.capability.mockResolvedValue(false)})
afterEach(()=>{wrapper?.unmount();wrapper=undefined;setToken(null)})
describe("standalone metadata management panel",()=>{
  it("does not read private library data or show controls with the gate closed",async()=>{
    api.capability.mockResolvedValue({code:200,data:{enabled:false,isolatedOnly:true}})
    wrapper=mount(StandaloneWorkPanel,{attachTo:document.body});await flushPromises()
    expect(wrapper.text()).not.toContain("Standalone works (no files)");expect(api.libraries).not.toHaveBeenCalled();expect(api.confirm).not.toHaveBeenCalled()
  })
  it("requires explicit library/type/preview and replays identical pending command after unknown response",async()=>{
    api.capability.mockResolvedValue({code:200,data:{enabled:true,isolatedOnly:true}})
    api.libraries.mockResolvedValue({code:200,data:{libraries:[{id:7,name:"Synthetic private",type:2}],nextAfterId:null}})
    api.works.mockResolvedValue({code:200,data:{works:[],nextAfterId:null}})
    api.preview.mockResolvedValue({code:200,data:{...evidence,previewId:"preview",expiresAt:"2027-01-01T00:00Z",libraryId:7,libraryName:"Synthetic private",metadata}})
    api.confirm.mockResolvedValueOnce({code:503,message:"unknown"}).mockResolvedValueOnce({code:200,data:{...evidence,result:{...metadata,itemId:42,libraryId:7,revision:1,createdAt:"2027-01-01T00:00Z"}}})
    wrapper=mount(StandaloneWorkPanel,{attachTo:document.body});await flushPromises();button("Standalone works (no files)").click();await flushPromises()
    expect(api.works).not.toHaveBeenCalled();expect(button("Create work").disabled).toBe(true)
    wrapper.findAllComponents(UiSelect)[0].vm.$emit("update:modelValue",7);await flushPromises()
    wrapper.findAllComponents(UiSelect)[1].vm.$emit("update:modelValue",0);wrapper.findAllComponents(UiInput)[0].vm.$emit("update:modelValue","Synthetic work");await flushPromises()
    expect(api.confirm).not.toHaveBeenCalled();button("Preview creation").click();await flushPromises()
    expect(api.preview).toHaveBeenCalledWith(7,metadata);expect(api.confirm).not.toHaveBeenCalled()
    button("Create work").click();await flushPromises();expect(api.confirm).toHaveBeenCalledTimes(1)
    expect(button("Close").disabled).toBe(true);expect(button("Retry same request")).toBeTruthy()
    button("Retry same request").click();await flushPromises()
    expect(api.confirm).toHaveBeenCalledTimes(2);expect(api.confirm.mock.calls[1]).toEqual(api.confirm.mock.calls[0]);expect(api.confirm.mock.calls[0][0]).toBe(7)
    expect(document.body.textContent).toContain("Standalone work created #42")
  })
  it("renders manual edit only with its explicit capability and reads history after selection",async()=>{
    api.capability.mockResolvedValue({code:200,data:{enabled:true,isolatedOnly:true,manualMetadataEnabled:true}})
    api.libraries.mockResolvedValue({code:200,data:{libraries:[{id:7,name:"Synthetic private",type:2}],nextAfterId:null}})
    const work={...metadata,itemId:42,libraryId:7,revision:1,createdAt:"2027-01-01T00:00:00Z"}
    api.works.mockResolvedValue({code:200,data:{works:[work],nextAfterId:null}})
    api.manualHistory.mockResolvedValue({code:200,data:{current:work,creation:work,fields:{title:"manual"},revisions:[],nextAfterRevision:null,fileCount:0,sourceGrant:false}})
    wrapper=mount(StandaloneWorkPanel,{attachTo:document.body});await flushPromises();button("Standalone works (no files)").click();await flushPromises()
    wrapper.findAllComponents(UiSelect)[0].vm.$emit("update:modelValue",7);await flushPromises()
    expect(api.manualHistory).not.toHaveBeenCalled();button("Edit metadata and history").click();await flushPromises()
    expect(api.manualHistory).toHaveBeenCalledWith(7,42,undefined)
    expect(document.body.textContent).toContain("Original creation snapshot")
    expect(button("Create work")).toBeUndefined()
    expect(api.manualConfirm).not.toHaveBeenCalled()
  })
  it("drops late library data on account change, never starts a confirmation",async()=>{
    api.capability.mockResolvedValueOnce({code:200,data:{enabled:true,isolatedOnly:true}}).mockResolvedValue({code:200,data:{enabled:false,isolatedOnly:true}})
    let finish!:(x:unknown)=>void;api.libraries.mockReturnValue(new Promise(r=>finish=r))
    wrapper=mount(StandaloneWorkPanel,{attachTo:document.body});await flushPromises();button("Standalone works (no files)").click();await flushPromises()
    setToken("changed");await flushPromises();finish({code:200,data:{libraries:[{id:7,name:"Private prior account",type:2}],nextAfterId:null}});await flushPromises()
    expect(document.body.textContent).not.toContain("Private prior account");expect(api.confirm).not.toHaveBeenCalled()
  })
  it("shows a separate poster entry only with exact capability and eligible work revision",async()=>{
    api.capability.mockResolvedValue({code:200,data:{enabled:true,isolatedOnly:true,manualMetadataEnabled:true}})
    api.libraries.mockResolvedValue({code:200,data:{libraries:[{id:7,name:"Synthetic private",type:2}],nextAfterId:null}})
    const work={...metadata,itemId:42,libraryId:7,revision:3,createdAt:"2027-01-01T00:00:00Z"}
    api.works.mockResolvedValue({code:200,data:{works:[work,{...work,itemId:43,revision:1}],nextAfterId:null}})
    wrapper=mount(StandaloneWorkPanel,{attachTo:document.body});await flushPromises();button("Standalone works (no files)").click();await flushPromises()
    wrapper.findAllComponents(UiSelect)[0].vm.$emit("update:modelValue",7);await flushPromises()
    expect(button("Poster")).toBeUndefined();expect(button("Edit metadata and history")).toBeTruthy()
    button("Close").click();await flushPromises();poster.capability.mockResolvedValue(true)
    button("Standalone works (no files)").click();await flushPromises();wrapper.findAllComponents(UiSelect)[0].vm.$emit("update:modelValue",7);await flushPromises()
    expect([...document.querySelectorAll<HTMLButtonElement>("button")].filter(b=>b.textContent?.trim()==="Poster")).toHaveLength(1)
    button("Poster").click();await flushPromises();expect(button("Prepare poster read")).toBeTruthy();expect(button("Allow one read")).toBeUndefined()
    expect(api.manualHistory).not.toHaveBeenCalled();expect(api.confirm).not.toHaveBeenCalled()
    setToken("changed");await flushPromises();expect(document.querySelector("[data-standalone-poster-reader]")).toBeNull()
  })
})

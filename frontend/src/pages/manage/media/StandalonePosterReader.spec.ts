import { afterEach,beforeEach,describe,expect,it,vi } from "vitest"
import { flushPromises,mount } from "@vue/test-utils"
import { setToken } from "~/api/client"
import { setLocale } from "~/i18n"
import StandalonePosterReader from "./StandalonePosterReader"
const api=vi.hoisted(()=>({prepare:vi.fn(),confirm:vi.fn()}))
vi.mock("~/api/media/standalonePosterRead",async(importOriginal)=>({...await importOriginal<typeof import("~/api/media/standalonePosterRead")>(),preparePosterRead:(...a:unknown[])=>api.prepare(...a),confirmPosterRead:(...a:unknown[])=>api.confirm(...a)}))
const work={title:"Synthetic",type:0 as const,originalTitle:null,year:null,overview:null,itemId:42,libraryId:7,revision:3,createdAt:"2027-01-01T00:00:00Z"}
const proposal=()=>({libraryId:7,itemId:42,textRevision:3,assetRevision:1,kind:"poster",nonce:"12345678-1234-1234-1234-123456789012",expiresAt:new Date(Date.now()+30_000).toISOString()})
const makeUrl=vi.fn(),revoke=vi.fn()
let wrapper:ReturnType<typeof mount>|undefined
const click=async(text:string)=>{const b=wrapper!.findAll("button").find(x=>x.text()===text);expect(b).toBeTruthy();await b!.trigger("click");await flushPromises()}
beforeEach(()=>{setLocale("en");setToken("synthetic-admin");api.prepare.mockReset();api.confirm.mockReset();makeUrl.mockReset();makeUrl.mockReturnValue("blob:synthetic-poster");revoke.mockReset();vi.stubGlobal("URL",class extends URL { static createObjectURL=makeUrl;static revokeObjectURL=revoke });api.prepare.mockImplementation(async()=>proposal());api.confirm.mockResolvedValue(new Blob([new Uint8Array([137,80,78,71,13,10,26,10])],{type:"image/png"}))})
afterEach(()=>{wrapper?.unmount();wrapper=undefined;setToken(null);vi.unstubAllGlobals();vi.useRealTimers()})
describe("explicit temporary standalone poster UI",()=>{
  it("prepares only after click and confirms once, revoking blob on explicit refresh",async()=>{
    wrapper=mount(StandalonePosterReader,{props:{work,enabled:true}});expect(api.prepare).not.toHaveBeenCalled();expect(api.confirm).not.toHaveBeenCalled()
    await click("Prepare poster read");expect(api.prepare).toHaveBeenCalledTimes(1);expect(api.confirm).not.toHaveBeenCalled()
    await click("Allow one read");expect(api.confirm).toHaveBeenCalledTimes(1);expect(wrapper.find("img").attributes("src")).toBe("blob:synthetic-poster")
    expect(makeUrl).toHaveBeenCalledTimes(1);await click("Clear and prepare again");expect(revoke).toHaveBeenCalledWith("blob:synthetic-poster");expect(wrapper.find("img").exists()).toBe(false)
    expect(api.prepare).toHaveBeenCalledTimes(1);expect(api.confirm).toHaveBeenCalledTimes(1)
  })
  it("aborts and discards a late result on revision or account switch",async()=>{
    let finish!:(value:Blob)=>void;api.confirm.mockReturnValue(new Promise(r=>finish=r))
    wrapper=mount(StandalonePosterReader,{props:{work,enabled:true}});await click("Prepare poster read");await click("Allow one read")
    const signal=api.confirm.mock.calls[0]![2] as AbortSignal;await wrapper.setProps({work:{...work,revision:4}});expect(signal.aborted).toBe(true)
    finish(new Blob(["synthetic"],{type:"image/png"}));await flushPromises();expect(makeUrl).not.toHaveBeenCalled();expect(wrapper.find("img").exists()).toBe(false)
    setToken("changed");await flushPromises();expect(api.confirm).toHaveBeenCalledTimes(1)
  })
  it("clears the approved image when token or gate is lost",async()=>{
    wrapper=mount(StandalonePosterReader,{props:{work,enabled:true}});await click("Prepare poster read");await click("Allow one read")
    setToken("new-token");await flushPromises();expect(revoke).toHaveBeenCalledTimes(1);expect(wrapper.find("img").exists()).toBe(false)
    await click("Prepare poster read");await click("Allow one read");await wrapper.setProps({enabled:false})
    expect(revoke).toHaveBeenCalledTimes(2);expect(wrapper.find("img").exists()).toBe(false)
  })
  it("expires the metadata proposal without automatically confirming or preparing again",async()=>{
    vi.useFakeTimers();wrapper=mount(StandalonePosterReader,{props:{work,enabled:true}});await click("Prepare poster read")
    await vi.advanceTimersByTimeAsync(31_000);expect(wrapper.text()).toContain("approval expired");expect(api.confirm).not.toHaveBeenCalled();expect(api.prepare).toHaveBeenCalledTimes(1)
  })
})

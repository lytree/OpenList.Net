import {afterEach,beforeEach,describe,expect,it,vi} from "vitest"
import {flushPromises,mount} from "@vue/test-utils"
import {getToken,setToken} from "~/api/client"
import {setLocale} from "~/i18n"
import {type IsolatedProviderTextGateway,type ProviderConfirmation,type ProviderPreview,type ProviderScope,type ProviderSearch} from "~/api/media/standaloneProviderText"
import StandaloneProviderEditor from "./StandaloneProviderEditor"
const work={title:"Synthetic",type:0 as const,originalTitle:null,year:null,overview:"Manually owned",itemId:42,libraryId:7,revision:3,createdAt:"2027-01-01T00:00:00Z"}
const scope:ProviderScope={libraryId:7,itemId:42,itemRevision:3,policyRevision:2}
const current={title:work.title,original_title:null,year:null,overview:work.overview}
const candidateId="11111111-1111-4111-8111-111111111111",searchId="22222222-2222-4222-8222-222222222222",operationId="33333333-3333-4333-8333-333333333333"
const proposed={...current,original_title:"Original",year:2024}
let expiry:string
const searchData=():ProviderSearch=>({scope,source:"tmdb",searchId,expiresAt:expiry,candidates:[{...proposed,candidateId}]})
const previewData=():ProviderPreview=>({scope,source:"tmdb",searchId,candidateId,operationId,expiresAt:expiry,current,proposed,availableFields:["original_title","year"],protectedFields:["title","overview"]})
const ok=(data:unknown)=>({code:200,data})
function makeGateway(){
  return {
    mode:"isolatedSynthetic" as const,
    capability:vi.fn<IsolatedProviderTextGateway["capability"]>(),search:vi.fn<IsolatedProviderTextGateway["search"]>(),
    preview:vi.fn<IsolatedProviderTextGateway["preview"]>(),confirm:vi.fn<IsolatedProviderTextGateway["confirm"]>(),
    readback:vi.fn<IsolatedProviderTextGateway["readback"]>(),history:vi.fn<IsolatedProviderTextGateway["history"]>(),
  }
}
let gateway:ReturnType<typeof makeGateway>,wrapper:ReturnType<typeof mount>|undefined
const applied=(c:ProviderConfirmation)=>({...c,outcome:"applied",work:{...current,year:2024},resultItemRevision:4,historyRevision:3,fileCount:0,sourceGrant:false})
async function click(s:string){const b=wrapper!.findAll("button").find(x=>x.text()===s);expect(b, s).toBeTruthy();await b!.trigger("click");await flushPromises()}
async function open(){wrapper=mount(StandaloneProviderEditor,{props:{work,policyRevision:2,gateway,enabled:true}});await flushPromises()}
async function compare(){await click("Search candidates");await click("Compare")}
async function selectYear(){await wrapper!.findAll('input[type="checkbox"]')[2].setValue(true)}
beforeEach(()=>{
  setLocale("en");setToken("isolated-admin");expiry=new Date(Date.now()+60_000).toISOString();gateway=makeGateway()
  gateway.capability.mockResolvedValue(ok({scope,mode:"isolatedSynthetic",enabled:true,sources:[{source:"tmdb",state:"configured"}]}))
  gateway.search.mockImplementation(async()=>ok(searchData()));gateway.preview.mockImplementation(async()=>ok(previewData()))
  gateway.confirm.mockImplementation(async c=>ok(applied(c)));gateway.readback.mockImplementation(async c=>ok(applied(c)))
  gateway.history.mockResolvedValue(ok({scope,rows:[],nextAfterRevision:null,fileCount:0,sourceGrant:false}))
})
afterEach(()=>{wrapper?.unmount();wrapper=undefined;setToken(null);vi.useRealTimers();vi.restoreAllMocks()})
describe("P3 explicit isolated standalone provider editor",()=>{
  it("makes no request unless explicitly enabled with a synthetic gateway",async()=>{
    wrapper=mount(StandaloneProviderEditor,{props:{work,policyRevision:2,gateway}});await flushPromises()
    expect(wrapper.find("[data-standalone-provider-editor]").exists()).toBe(false);expect(gateway.capability).not.toHaveBeenCalled()
    await wrapper.setProps({enabled:true,gateway:undefined});await flushPromises();expect(gateway.capability).not.toHaveBeenCalled()
    await wrapper.setProps({gateway});await flushPromises();expect(gateway.capability).toHaveBeenCalledTimes(1)
    expect(wrapper.text()).toContain("Isolated synthetic mode");expect(gateway.search).not.toHaveBeenCalled();expect(gateway.history).not.toHaveBeenCalled()
  })
  it("drops queued stale generations and never requests after synchronous unmount",async()=>{
    wrapper=mount(StandaloneProviderEditor,{props:{work,policyRevision:2,gateway,enabled:true}})
    wrapper.unmount();wrapper=undefined;await flushPromises();expect(gateway.capability).not.toHaveBeenCalled()
    const observed:string[]=[]
    gateway.capability.mockImplementation(async()=>{observed.push(getToken());return ok({scope,mode:"isolatedSynthetic",enabled:true,sources:[{source:"tmdb",state:"configured"}]})})
    wrapper=mount(StandaloneProviderEditor,{props:{work,policyRevision:2,gateway,enabled:true}})
    setToken("next-account");setToken("final-account");await flushPromises()
    expect(gateway.capability).toHaveBeenCalledTimes(1);expect(observed).toEqual(["final-account"])
  })
  it("hides the editor for a denied or non-synthetic capability",async()=>{
    gateway.capability.mockResolvedValueOnce(ok({scope,mode:"production",enabled:true,sources:[]}));await open()
    expect(wrapper!.find("[data-standalone-provider-editor]").exists()).toBe(false);expect(gateway.search).not.toHaveBeenCalled()
    await wrapper!.setProps({enabled:false});gateway.capability.mockResolvedValueOnce({code:404});await wrapper!.setProps({enabled:true});await flushPromises()
    expect(wrapper!.find("[data-standalone-provider-editor]").exists()).toBe(false)
  })
  it("searches only on click, protects current fields and commits a selected field once",async()=>{
    await open();expect(gateway.search).not.toHaveBeenCalled();await compare()
    expect(gateway.search).toHaveBeenCalledTimes(1);expect(gateway.preview).toHaveBeenCalledTimes(1)
    const boxes=wrapper!.findAll('input[type="checkbox"]')
    expect((boxes[0].element as HTMLInputElement).disabled).toBe(true)
    expect((boxes[3].element as HTMLInputElement).disabled).toBe(true)
    expect(gateway.confirm).not.toHaveBeenCalled();await selectYear();await click("Confirm selected fields")
    expect(gateway.confirm).toHaveBeenCalledTimes(1);expect(gateway.confirm.mock.calls[0][0]).toMatchObject({scope,source:"tmdb",operationId,selectedFields:["year"]})
    expect(wrapper!.text()).toContain("Confirmed result read back.");expect(wrapper!.emitted("saved")).toHaveLength(1)
    expect(gateway.readback).not.toHaveBeenCalled()
  })
  it("does not send when source is not configured and handles empty candidates",async()=>{
    gateway.capability.mockResolvedValueOnce(ok({scope,mode:"isolatedSynthetic",enabled:true,sources:[{source:"tmdb",state:"notConfigured"}]}))
    await open();await click("Search candidates");expect(gateway.search).not.toHaveBeenCalled()
    await wrapper!.setProps({enabled:false});await wrapper!.setProps({enabled:true});await flushPromises()
    gateway.search.mockResolvedValueOnce(ok({...searchData(),candidates:[]}));await click("Search candidates")
    expect(wrapper!.text()).toContain("No candidates found");expect(gateway.preview).not.toHaveBeenCalled()
  })
  it("rejects malformed/cross-scope candidates and compares only eligible fields",async()=>{
    await open();gateway.search.mockResolvedValueOnce(ok({...searchData(),scope:{...scope,itemId:99}}));await click("Search candidates")
    expect(wrapper!.text()).toContain("Invalid response");expect(gateway.preview).not.toHaveBeenCalled()
    await click("Search candidates");gateway.preview.mockResolvedValueOnce(ok({...previewData(),availableFields:["title"]}));await click("Compare")
    expect(wrapper!.text()).toContain("Invalid response");expect(gateway.confirm).not.toHaveBeenCalled()
  })
  it("cancels selection and expires without a confirm or automatic search",async()=>{
    vi.useFakeTimers();await open();await compare();await click("Cancel selection")
    expect(wrapper!.findAll('input[type="checkbox"]')).toHaveLength(0)
    await compare();await vi.advanceTimersByTimeAsync(60_001);await flushPromises()
    expect(wrapper!.text()).toContain("Selection expired");expect(gateway.confirm).not.toHaveBeenCalled();expect(gateway.search).toHaveBeenCalledTimes(2)
  })
  it("invalidates a late search on account change and rejects old result",async()=>{
    let resolve!:(r:{code:number;data:unknown})=>void
    gateway.search.mockReturnValueOnce(new Promise(r=>resolve=r));await open();await click("Search candidates")
    const signal=gateway.search.mock.calls[0][2];setToken("second-account");await flushPromises();expect(signal.aborted).toBe(true)
    resolve(ok(searchData()));await flushPromises();expect(wrapper!.findAll("button").some(b=>b.text()==="Compare")).toBe(false)
    expect(gateway.preview).not.toHaveBeenCalled()
  })
  it("never repeats a dispatched unknown confirmation; exact readback only",async()=>{
    gateway.confirm.mockResolvedValueOnce({code:503});await open();await compare();await selectYear();await click("Confirm selected fields")
    const command=gateway.confirm.mock.calls[0][0]
    expect(wrapper!.text()).toContain("Outcome unknown");expect(gateway.confirm).toHaveBeenCalledTimes(1)
    gateway.readback.mockResolvedValueOnce(ok({...command,outcome:"notFound"}))
    await click("Check receipt");expect(gateway.readback.mock.calls[0][0]).toEqual(command);expect(wrapper!.text()).toContain("still uncertain")
    expect(gateway.confirm).toHaveBeenCalledTimes(1);await click("Check receipt")
    expect(gateway.readback.mock.calls[1][0]).toEqual(command);expect(wrapper!.emitted("saved")).toHaveLength(1);expect(gateway.confirm).toHaveBeenCalledTimes(1)
  })
  it("malformed success remains uncertain and a late confirmation after scope switch is discarded",async()=>{
    gateway.confirm.mockResolvedValueOnce(ok({outcome:"applied"}));await open();await compare();await selectYear();await click("Confirm selected fields")
    expect(wrapper!.text()).toContain("Outcome unknown");expect(wrapper!.emitted("saved")).toBeUndefined()
    const cmd=gateway.confirm.mock.calls[0][0];gateway.readback.mockResolvedValueOnce(ok({...applied(cmd),requestId:candidateId}))
    await click("Check receipt");expect(wrapper!.emitted("saved")).toBeUndefined();expect(gateway.confirm).toHaveBeenCalledTimes(1)
    await wrapper!.setProps({enabled:false});await wrapper!.setProps({enabled:true});await flushPromises()
    let resolve!:(r:{code:number;data:unknown})=>void;gateway.confirm.mockReturnValueOnce(new Promise(r=>resolve=r))
    await compare();await selectYear();await click("Confirm selected fields")
    const next=gateway.confirm.mock.calls[1];await wrapper!.setProps({work:{...work,itemId:43}});expect(next[1].aborted).toBe(true)
    resolve(ok(applied(next[0])));await flushPromises();expect(wrapper!.emitted("saved")).toBeUndefined();expect(gateway.confirm).toHaveBeenCalledTimes(2)
  })
  it("timeout burns confirmation; a 404 readback remains unknown and no resubmit is possible",async()=>{
    vi.useFakeTimers();let resolve!:(r:{code:number;data:unknown})=>void
    gateway.confirm.mockReturnValueOnce(new Promise(r=>resolve=r));await open();await compare();await selectYear();await click("Confirm selected fields")
    const [command,signal]=gateway.confirm.mock.calls[0];await vi.advanceTimersByTimeAsync(15_001);await flushPromises()
    expect(signal.aborted).toBe(true);expect(wrapper!.text()).toContain("Outcome unknown")
    resolve(ok(applied(command)));await flushPromises();expect(wrapper!.emitted("saved")).toBeUndefined()
    gateway.readback.mockResolvedValueOnce({code:404});await click("Check receipt")
    expect(wrapper!.text()).toContain("Outcome unknown");expect(gateway.confirm).toHaveBeenCalledTimes(1)
    expect(gateway.readback.mock.calls[0][0]).toEqual(command)
  })
  it("uses paged read-only history; rejects wrong scope and permission loss",async()=>{
    const row={historyRevision:1,itemRevision:2,kind:"provider",source:"tmdb",changedFields:["year"],recordedAt:expiry}
    gateway.history.mockResolvedValueOnce(ok({scope,rows:[row],nextAfterRevision:1,fileCount:0,sourceGrant:false}))
    await open();await click("Load history");expect(wrapper!.text()).toContain("Revision 1")
    await click("Next");expect(gateway.history.mock.calls[1][1]).toBe(1);expect(gateway.confirm).not.toHaveBeenCalled()
    gateway.history.mockResolvedValueOnce(ok({scope:{...scope,itemId:99},rows:[],nextAfterRevision:null,fileCount:0,sourceGrant:false}))
    await click("Load history");expect(wrapper!.text()).toContain("Invalid response")
    gateway.history.mockResolvedValueOnce({code:403});await click("Load history");expect(wrapper!.find("[data-standalone-provider-editor]").exists()).toBe(false)
  })
})

import { afterEach,beforeEach,describe,expect,it,vi } from "vitest"
import { flushPromises,mount } from "@vue/test-utils"
import { setToken } from "~/api/client"
import { setLocale } from "~/i18n"
import PluginLandingReviewStatusPanel from "./PluginLandingReviewStatusPanel"
const api=vi.hoisted(()=>({status:vi.fn(),preview:vi.fn(),confirm:vi.fn()}))
vi.mock("~/api/media/resourceIntake",()=>({pluginLandingReviewStatus:(...args:unknown[])=>api.status(...args),pluginLandingAdmissionPreview:(...args:unknown[])=>api.preview(...args),pluginLandingAdmissionConfirm:(...args:unknown[])=>api.confirm(...args)}))
const disabled={enabled:false,readOnly:true,transferEnabled:false,reviewEnabled:false,rows:[]}
const rows=[{attemptId:"fixture",libraryId:1,libraryName:"Private QA",state:"isolated_pending_review",currentVerified:true,isolatedPending:true,recordedAt:"2027-01-01T00:00:00Z",targetPath:"/not-exposed",sha256:"hidden-sha"}]
let wrapper:ReturnType<typeof mount>|undefined
beforeEach(()=>{setLocale("en");setToken("jwt-fixture");api.status.mockReset().mockResolvedValue({code:200,data:disabled});api.preview.mockReset();api.confirm.mockReset()})
afterEach(()=>{wrapper?.unmount();wrapper=undefined;setToken(null)})
describe("isolated landing read-only status",()=>{
  it("shows disabled clearly without any execution action",async()=>{
    wrapper=mount(PluginLandingReviewStatusPanel,{props:{taskId:"fixture-task"}});await flushPromises()
    expect(api.status).toHaveBeenCalledWith("fixture-task");expect(wrapper.text()).toContain("Landing review is unavailable.")
    expect(wrapper.findAll("button,a")).toHaveLength(0)
  })
  it("shows verified isolated status, never raw paths or execution links",async()=>{
    api.status.mockResolvedValue({code:200,data:{...disabled,enabled:true,rows}})
    wrapper=mount(PluginLandingReviewStatusPanel,{props:{taskId:"fixture-task"}});await flushPromises()
    expect(wrapper.text()).toContain("Private QA");expect(wrapper.text()).toContain("Isolated pending candidate");expect(wrapper.text()).toContain("Read-only audit")
    expect(wrapper.text()).not.toContain("/not-exposed");expect(wrapper.text()).not.toContain("hidden-sha");expect(wrapper.findAll("a")).toHaveLength(0)
    expect(wrapper.findAll("button").map(b=>b.text())).toEqual(["Refresh"]);await wrapper.get("button").trigger("click");await flushPromises();expect(api.status).toHaveBeenCalledTimes(2)
  })
  it("discards old-account status and rejects untrusted execution flags",async()=>{
    let resolve!:(v:unknown)=>void;api.status.mockReturnValue(new Promise(r=>{resolve=r}))
    wrapper=mount(PluginLandingReviewStatusPanel,{props:{taskId:"fixture-task"}});setToken("another-session")
    resolve({code:200,data:{...disabled,enabled:true,rows}});await flushPromises();expect(wrapper.text()).not.toContain("Private QA")
    api.status.mockResolvedValue({code:200,data:{...disabled,enabled:true,transferEnabled:true,rows}})
    await wrapper.setProps({taskId:"other-task"});await flushPromises();expect(wrapper.text()).not.toContain("Private QA");expect(wrapper.text()).toContain("Unable to verify review status")
  })
})
describe("explicit isolated resource candidate admission",()=>{
  const attempt="11111111-1111-4111-8111-111111111111",resource="22222222-2222-4222-8222-222222222222"
  const pending={...rows[0]!,attemptId:attempt}
  const capability={...disabled,enabled:true,candidateAdmissionEnabled:true,rows:[pending]}
  const recorded={...capability,rows:[{...pending,state:"isolated_resource_candidate",currentVerified:false,isolatedPending:false}]}
  function prepare(){
    api.status.mockResolvedValue({code:200,data:capability})
    api.preview.mockImplementation((libraryId:number,attemptId:string,requestId:string)=>Promise.resolve({code:200,data:{previewId:requestId,libraryId,attemptId,size:4,expiresAt:"2027-01-01T00:05:00Z",state:"isolated_candidate_admission_review",workAssociated:false,playbackGrant:false,transfer:false}}))
  }
  it("requires two explicit actions and shows only historical non-playable state",async()=>{
    prepare();api.confirm.mockImplementation((libraryId:number,previewId:string,requestId:string)=>{api.status.mockResolvedValue({code:200,data:recorded});return Promise.resolve({code:200,data:{libraryId,previewId,requestId,attemptId:attempt,resourceId:resource,state:"isolated_resource_candidate",replay:false,createdNow:true,currentVerified:true,workAssociated:false,playbackGrant:false,transfer:false}})})
    wrapper=mount(PluginLandingReviewStatusPanel,{props:{taskId:"fixture-task"}});await flushPromises()
    expect(wrapper.findAll("button").map(b=>b.text())).toEqual(["Refresh","Review isolated resource candidate"]);expect(api.confirm).not.toHaveBeenCalled()
    await wrapper.findAll("button")[1]!.trigger("click");await flushPromises()
    expect(api.preview).toHaveBeenCalledWith(1,attempt,expect.any(String));expect(api.confirm).not.toHaveBeenCalled()
    expect(wrapper.text()).toContain("Keep quarantine")
    const confirm=wrapper.findAll("button").find(b=>b.text()==="Record isolated resource candidate only")!
    await confirm.trigger("click");await flushPromises()
    expect(api.confirm).toHaveBeenCalledWith(1,api.preview.mock.calls[0]![2],expect.any(String));expect(api.confirm).toHaveBeenCalledTimes(1)
    expect(wrapper.text()).toContain("Isolated resource candidate recorded");expect(wrapper.text()).toContain("not a media work or playable source")
    expect(wrapper.text()).not.toContain(resource);expect(wrapper.findAll("button").map(b=>b.text())).toEqual(["Refresh"])
  })
  it("older server or unverified pending never exposes a candidate action",async()=>{
    api.status.mockResolvedValue({code:200,data:{...disabled,enabled:true,rows:[pending]}})
    wrapper=mount(PluginLandingReviewStatusPanel,{props:{taskId:"fixture-task"}});await flushPromises()
    expect(wrapper.findAll("button").map(b=>b.text())).toEqual(["Refresh"])
    api.status.mockResolvedValue({code:200,data:{...capability,rows:[{...pending,currentVerified:false}]}})
    await wrapper.get("button").trigger("click");await flushPromises();expect(wrapper.findAll("button").map(b=>b.text())).toEqual(["Refresh"])
  })
  it("discards a stale preview when the account changes",async()=>{
    prepare();let resolve!:(v:unknown)=>void;api.preview.mockReturnValue(new Promise(r=>{resolve=r}))
    wrapper=mount(PluginLandingReviewStatusPanel,{props:{taskId:"fixture-task"}});await flushPromises();await wrapper.findAll("button")[1]!.trigger("click")
    setToken("another-session");resolve({code:200,data:{previewId:"old"}});await flushPromises()
    expect(wrapper.text()).not.toContain("Record isolated resource candidate only");expect(api.confirm).not.toHaveBeenCalled()
  })
  it("unknown confirmation stays unexecuted locally and requires a refresh",async()=>{
    prepare();api.confirm.mockRejectedValue(new Error("unknown"));wrapper=mount(PluginLandingReviewStatusPanel,{props:{taskId:"fixture-task"}});await flushPromises()
    await wrapper.findAll("button")[1]!.trigger("click");await flushPromises();await wrapper.findAll("button").find(b=>b.text()==="Record isolated resource candidate only")!.trigger("click");await flushPromises()
    expect(api.confirm).toHaveBeenCalledTimes(1);expect(wrapper.text()).toContain("no automatic retry");expect(wrapper.findAll("button").map(b=>b.text())).toEqual(["Refresh"])
  })
})
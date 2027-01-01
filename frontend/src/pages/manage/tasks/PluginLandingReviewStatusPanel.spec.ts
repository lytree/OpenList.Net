import { afterEach,beforeEach,describe,expect,it,vi } from "vitest"
import { flushPromises,mount } from "@vue/test-utils"
import { setToken } from "~/api/client"
import { setLocale } from "~/i18n"
import PluginLandingReviewStatusPanel from "./PluginLandingReviewStatusPanel"
const api=vi.hoisted(()=>({status:vi.fn()}))
vi.mock("~/api/media/resourceIntake",()=>({pluginLandingReviewStatus:(...args:unknown[])=>api.status(...args)}))
const disabled={enabled:false,readOnly:true,transferEnabled:false,reviewEnabled:false,rows:[]}
const rows=[{attemptId:"fixture",libraryId:1,libraryName:"Private QA",state:"isolated_pending_review",currentVerified:true,isolatedPending:true,recordedAt:"2027-01-01T00:00:00Z",targetPath:"/not-exposed",sha256:"hidden-sha"}]
let wrapper:ReturnType<typeof mount>|undefined
beforeEach(()=>{setLocale("en");setToken("jwt-fixture");api.status.mockReset().mockResolvedValue({code:200,data:disabled})})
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
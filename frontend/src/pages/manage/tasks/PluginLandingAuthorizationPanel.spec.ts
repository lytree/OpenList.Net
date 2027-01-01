import { afterEach, beforeEach, describe, expect, it, vi } from "vitest"
import { flushPromises, mount } from "@vue/test-utils"
import { setToken } from "~/api/client"
import { setLocale } from "~/i18n"
import { UiSelect, UiInput } from "~/ui"
import PluginLandingAuthorizationPanel from "./PluginLandingAuthorizationPanel"

const api=vi.hoisted(()=>({status:vi.fn(),preview:vi.fn(),confirm:vi.fn()}))
vi.mock("~/api/media/resourceIntake",()=>({pluginLandingStatus:api.status,pluginLandingPreview:api.preview,pluginLandingConfirm:api.confirm}))
const receipt={taskId:"task-1",candidates:[{artifact:{relativePath:"fixture.mp4",size:4,sha256:"A".repeat(64)},verified:true}]}
let wrapper:ReturnType<typeof mount>|undefined
beforeEach(()=>{
  setToken("synthetic-session");setLocale("en")
  api.status.mockReset().mockResolvedValue({code:200,data:{enabled:true,transferEnabled:false,targets:[{libraryId:2,name:"Private fixture",root:"/test/landing"}]}})
  api.preview.mockReset().mockImplementation(async(id,input)=>({code:200,data:{previewId:input.requestId,libraryId:id,taskId:input.taskId,artifact:input.artifact,
    size:4,sha256:"A".repeat(64),targetPath:input.targetDirectory+"/"+input.artifact,transfer:false,state:"awaiting_authorization"}}))
  api.confirm.mockReset().mockImplementation(async(id,previewId,requestId)=>({code:200,data:{requestId,previewId,libraryId:id,taskId:receipt.taskId,
    artifact:"fixture.mp4",targetPath:"/test/landing/fixture.mp4",state:"authorized_not_transferred",replay:false,transfer:false,candidateCreated:false}}))
})
afterEach(()=>{wrapper?.unmount();wrapper=undefined;setToken(null)})
const button=(label:string)=>wrapper!.findAll("button").find(x=>x.text()===label)!
async function show(){wrapper=mount(PluginLandingAuthorizationPanel,{props:{receipt}});await flushPromises()}
async function select(){wrapper!.findAllComponents(UiSelect)[0]!.vm.$emit("update:modelValue","2");await flushPromises()}

describe("plugin staged landing authorization",()=>{
  it("is hidden when the independent gate is closed",async()=>{
    api.status.mockResolvedValueOnce({code:200,data:{enabled:false,targets:[],transferEnabled:false}})
    await show();expect(wrapper!.text()).toBe("");expect(api.preview).not.toHaveBeenCalled()
  })
  it("explicitly previews the current private target, then records authorization without transfer",async()=>{
    await show();await select()
    expect(wrapper!.findComponent(UiInput).props("modelValue")).toBe("/test/landing")
    expect(api.confirm).not.toHaveBeenCalled()
    await button("Review landing authorization").trigger("click");await flushPromises()
    expect(api.preview.mock.calls[0]![0]).toBe(2)
    expect(wrapper!.text()).toContain("/test/landing/fixture.mp4")
    expect(api.confirm).not.toHaveBeenCalled()
    await button("Record authorization only").trigger("click");await flushPromises()
    expect(api.confirm).toHaveBeenCalledTimes(1)
    expect(wrapper!.text()).toContain("no file transferred")
  })
  it("retains the exact confirmation key when the result is unknown and drops stale account results",async()=>{
    await show();await select();await button("Review landing authorization").trigger("click");await flushPromises()
    api.confirm.mockRejectedValueOnce(new Error("synthetic timeout"))
    await button("Record authorization only").trigger("click");await flushPromises()
    expect(wrapper!.text()).toContain("Retry the exact confirmation")
    const first=api.confirm.mock.calls[0]
    await button("Record authorization only").trigger("click");await flushPromises()
    expect(api.confirm.mock.calls[1]).toEqual(first)
    setToken("different-session");await flushPromises()
    expect(wrapper!.text()).not.toContain("fixture.mp4")
  })
})
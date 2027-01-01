import { afterEach, beforeEach, describe, expect, it, vi } from "vitest"
import { flushPromises, mount } from "@vue/test-utils"
import { setToken } from "~/api/client"
import { setLocale } from "~/i18n"
import { UiInput } from "~/ui"
import StandaloneManualEditor from "./StandaloneManualEditor"

const api=vi.hoisted(()=>({history:vi.fn(),preview:vi.fn(),confirm:vi.fn()}))
vi.mock("~/api/media/standaloneManualMetadata",()=>({
  standaloneManualHistory:(...a:unknown[])=>api.history(...a),
  previewStandaloneManual:(...a:unknown[])=>api.preview(...a),
  confirmStandaloneManual:(...a:unknown[])=>api.confirm(...a),
}))
const work={itemId:42,libraryId:7,revision:1,title:"Synthetic title",type:0 as const,originalTitle:null,year:2025,overview:"Original overview",createdAt:"2027-01-01T00:00:00.000Z"}
const saved={...work,revision:2,title:"Edited title",year:null}
const proposed={title:saved.title,type:saved.type,originalTitle:saved.originalTitle,year:saved.year,overview:saved.overview}
const scope={fileCount:0,sourceGrant:false}
const initial={...scope,current:work,creation:work,fields:{title:"manual",year:"manual",overview:"manual"},revisions:[],nextAfterRevision:null}
const current={...initial,current:saved,revisions:[{...proposed,revision:1,itemRevision:2,previousItemRevision:1,recordedAt:"2027-01-01T00:01:00Z",fieldOwners:{title:"manual",year:"manual",overview:"manual"}}]}
const preview={...scope,current:work,proposed,previewId:"preview-uuid",expiresAt:"2027-01-01T00:05:00Z"}
let wrapper:ReturnType<typeof mount>|undefined
function btn(text:string){return wrapper!.findAll("button").find(b=>b.text().trim()===text)!}
beforeEach(()=>{setLocale("en");setToken("synthetic-admin");vi.resetAllMocks()})
afterEach(()=>{wrapper?.unmount();wrapper=undefined;setToken(null)})
describe("standalone manual metadata editor",()=>{
  it("loads initial creation, requires review, and retries exactly the unknown request without losing history",async()=>{
    api.history.mockResolvedValueOnce({code:200,data:initial}).mockResolvedValueOnce({code:200,data:current})
    api.preview.mockResolvedValue({code:200,data:preview})
    api.confirm.mockResolvedValueOnce({code:503}).mockResolvedValueOnce({code:200,data:{...scope,work:saved,historyRevision:1}})
    wrapper=mount(StandaloneManualEditor,{props:{work},attachTo:document.body});await flushPromises()
    expect(api.history).toHaveBeenCalledWith(7,42,undefined)
    expect(wrapper.text()).toContain("Original creation snapshot")
    expect(wrapper.text()).toContain("Synthetic title")
    expect(api.confirm).not.toHaveBeenCalled()
    const inputs=wrapper.findAllComponents(UiInput)
    inputs[0].vm.$emit("update:modelValue","Edited title");inputs[2].vm.$emit("update:modelValue","");await flushPromises()
    btn("Preview changes").element.click();await flushPromises()
    expect(api.preview).toHaveBeenCalledWith(7,42,{expectedRevision:1,title:"Edited title",originalTitle:null,year:null,overview:"Original overview"})
    expect(wrapper.find("[data-manual-preview]").text()).toContain("Edited title")
    expect(api.confirm).not.toHaveBeenCalled()
    btn("Confirm manual edit").element.click();await flushPromises()
    expect(api.confirm).toHaveBeenCalledTimes(1)
    expect((btn("Back to works").element as HTMLButtonElement).disabled).toBe(true)
    expect(wrapper.emitted("locked")?.some(x=>x[0]===true)).toBe(true)
    btn("Retry same request").element.click();await flushPromises()
    expect(api.confirm).toHaveBeenCalledTimes(2);expect(api.confirm.mock.calls[1]).toEqual(api.confirm.mock.calls[0])
    expect(wrapper.emitted("saved")?.[0]).toEqual([saved])
    expect(wrapper.find("[data-manual-history]").text()).toContain("Synthetic title")
    expect(wrapper.find("[data-manual-history]").text()).toContain("Edited title")
    expect(wrapper.text()).toContain("Manual edit saved, history revision #1")
  })
  it("rejects a preview with changed target or any source grant",async()=>{
    api.history.mockResolvedValue({code:200,data:initial})
    api.preview.mockResolvedValue({code:200,data:{...preview,sourceGrant:true}})
    wrapper=mount(StandaloneManualEditor,{props:{work},attachTo:document.body});await flushPromises()
    wrapper.findAllComponents(UiInput)[0].vm.$emit("update:modelValue","Edited title");wrapper.findAllComponents(UiInput)[2].vm.$emit("update:modelValue","");await flushPromises()
    btn("Preview changes").element.click();await flushPromises()
    expect(wrapper.find("[data-manual-preview]").exists()).toBe(false)
    expect(wrapper.text()).toContain("Preview rejected")
    expect(api.confirm).not.toHaveBeenCalled()
  })
  it("clears old-account data and discards late history",async()=>{
    let finish!:(v:unknown)=>void
    api.history.mockReturnValueOnce(new Promise(r=>finish=r)).mockResolvedValueOnce({code:403})
    wrapper=mount(StandaloneManualEditor,{props:{work},attachTo:document.body});await flushPromises()
    setToken("changed-account");await flushPromises()
    finish({code:200,data:initial});await flushPromises()
    expect(wrapper.text()).not.toContain("Synthetic title")
    expect(api.confirm).not.toHaveBeenCalled()
  })
})

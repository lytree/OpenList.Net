import { afterEach, beforeEach, describe, expect, it, vi } from "vitest"
import { flushPromises, mount } from "@vue/test-utils"
import { createPinia, setActivePinia } from "pinia"
import { setLocale } from "~/i18n"
import { UiSelect } from "~/ui"
import MediaContentGradeWorkbench from "./MediaContentGradeWorkbench"

const api=vi.hoisted(()=>({libraries:vi.fn(),status:vi.fn(),files:vi.fn(),preview:vi.fn(),confirm:vi.fn()}))
vi.mock("vue-router",()=>({useRoute:()=>({query:{library:"1"}})}))
vi.mock("~/api/media",()=>({mediaListLibraries:(...a:unknown[])=>api.libraries(...a)}))
vi.mock("~/api/media/contentGrade",()=>({
  mediaContentGradeStatus:(...a:unknown[])=>api.status(...a),mediaContentGradeFiles:(...a:unknown[])=>api.files(...a),
  mediaPreviewContentGrade:(...a:unknown[])=>api.preview(...a),mediaConfirmContentGrade:(...a:unknown[])=>api.confirm(...a),
}))
const resp=(data:unknown)=>({code:200,message:"",data})
const base={libraryId:1,revision:0,isDraft:true,enforced:false,stale:false,incomplete:false,maxFiles:10000,
  roots:[{draftId:0,path:"/qa/primary"},{draftId:2,path:"/qa/extra"}],rules:[],hasUnverifiedRules:false}
const effective={category:null,grade:"ungraded",visibility:"private",review:"pending",publicCandidate:false,needsReview:true}
const plan={previewId:"preview",libraryId:1,revision:0,indexedFiles:1,changedFiles:1,historicalFiles:0,proposedPublicCandidates:0,
  samples:[{fileId:5,path:"/qa/primary/a.mp4",before:effective,after:{...effective,grade:"restricted"}}],isDraft:true,enforced:false}
describe("content grade draft workspace",()=>{
  beforeEach(()=>{
    setLocale("en");setActivePinia(createPinia());Object.values(api).forEach(a=>a.mockReset())
    api.libraries.mockResolvedValue(resp([{id:1,name:"QA",path:"/qa/primary"}]))
    api.status.mockResolvedValue(resp(base))
    api.preview.mockResolvedValue(resp(plan))
    api.confirm.mockResolvedValue(resp({libraryId:1,revision:1,changedFiles:1,isDraft:true,enforced:false}))
    api.files.mockResolvedValue(resp({page:1,perPage:50,total:1,isDraft:true,enforced:false,content:[{fileId:5,path:"/qa/extra/a.mp4",relativePath:"a.mp4",size:6,effective}]}))
  })
  afterEach(()=>{document.body.innerHTML=""})
  it("shows unapplied policy, cancels preview without saving, and confirms only a draft",async()=>{
    const wrapper=mount(MediaContentGradeWorkbench,{attachTo:document.body})
    const button=(label:string)=>wrapper.findAll("button").find(b=>b.text().trim()===label)!
    await flushPromises()
    expect(wrapper.text()).toContain("Draft only")
    expect(wrapper.text()).toContain("Not applied")
    expect(button("Preview draft").attributes("disabled")).toBeDefined()
    wrapper.findAllComponents(UiSelect)[2].vm.$emit("update:modelValue","restricted")
    await flushPromises()
    await button("Preview draft").trigger("click");await flushPromises()
    expect(api.preview).toHaveBeenCalledWith(1,expect.objectContaining({scope:"library",grade:"restricted",expectedRevision:0}),expect.any(AbortSignal))
    expect(api.confirm).not.toHaveBeenCalled()
    expect(wrapper.text()).toContain("not actual permission")
    await button("Cancel preview").trigger("click");await flushPromises()
    expect(api.confirm).not.toHaveBeenCalled()
    await button("Preview draft").trigger("click");await flushPromises()
    await button("Save draft only").trigger("click");await flushPromises()
    expect(api.confirm).toHaveBeenCalledWith(1,"preview",expect.any(String),expect.any(AbortSignal))
    expect(wrapper.text()).toContain("current access remains unchanged")
    wrapper.unmount()
  })
  it("chooses a verified additional root and explicit indexed file, never guesses a file",async()=>{
    const wrapper=mount(MediaContentGradeWorkbench,{attachTo:document.body})
    const button=(label:string)=>wrapper.findAll("button").find(b=>b.text().trim()===label)!
    await flushPromises()
    wrapper.findAllComponents(UiSelect)[1].vm.$emit("update:modelValue","file")
    await flushPromises()
    wrapper.findAllComponents(UiSelect)[2].vm.$emit("update:modelValue",2)
    await flushPromises()
    await button("Find files").trigger("click");await flushPromises()
    expect(api.files).toHaveBeenCalledWith(1,2,1,"",expect.any(AbortSignal))
    expect(button("Preview draft").attributes("disabled")).toBeDefined()
    await button("a.mp4").trigger("click");await flushPromises()
    wrapper.findAllComponents(UiSelect)[3].vm.$emit("update:modelValue","ordinary")
    await flushPromises()
    await button("Preview draft").trigger("click");await flushPromises()
    expect(api.preview).toHaveBeenCalledWith(1,expect.objectContaining({scope:"file",rootDraftId:2,fileId:5,grade:"ordinary"}),expect.any(AbortSignal))
    expect(api.confirm).not.toHaveBeenCalled()
    wrapper.unmount()
  })
})

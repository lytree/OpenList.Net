import { afterEach, beforeEach, describe, expect, it, vi } from "vitest"
import { enableAutoUnmount, flushPromises, mount } from "@vue/test-utils"
import { createPinia, setActivePinia } from "pinia"
import { setLocale } from "~/i18n"
import { UiCheckbox, UiSelect } from "~/ui"
import { stageMediaManagement, clearMediaManagement } from "~/composables/mediaManagementIntent"
import MediaImportWorkbench from "./MediaImportWorkbench"

const api=vi.hoisted(()=>({list:vi.fn(),preview:vi.fn(),confirm:vi.fn(),relink:vi.fn(),display:vi.fn(),push:vi.fn(),intakeStatus:vi.fn()}))
vi.mock("~/api/media/resourceIntake", () => ({resourceIntakeStatus:(...args:unknown[])=>api.intakeStatus(...args),resourceIntakeDownloads:vi.fn(),resourceIntakePreview:vi.fn(),resourceIntakeReview:vi.fn(),resourceIntakeQueue:vi.fn(),resourceIntakeEnqueue:vi.fn(),resourceIntakeDecisionTargets:vi.fn(),resourceIntakeDecisionPreview:vi.fn(),resourceIntakeDecisionConfirm:vi.fn()}))
vi.mock("vue-router",()=>({useRouter:()=>({push:api.push})}))
vi.mock("~/api/media",()=>({mediaListLibraries:(...args:unknown[])=>api.list(...args)}))
vi.mock("~/api/media/association",()=>({
 mediaPreviewSelection:(...args:unknown[])=>api.preview(...args),
 mediaConfirmSelection:(...args:unknown[])=>api.confirm(...args),
 mediaListRelinkCandidates:(...args:unknown[])=>api.relink(...args),
 mediaSetFileDisplay:(...args:unknown[])=>api.display(...args),
}))
const resp=(data:unknown)=>({code:200,message:"",data})
const a="/qa/a.mp4",b="/qa-other/b.mp4",c="/qa/changed.mp4"
const plan={previewId:"preview-1",expiresAt:"2027-01-01T02:00:00Z",rows:[{path:a,size:5,stamp:1},{path:b,size:0,stamp:0,reason:"outside_or_filtered"}]}
const button=(label:string)=>[...document.querySelectorAll<HTMLButtonElement>("button")].find(b=>b.textContent?.trim()===label)!
enableAutoUnmount(afterEach)
beforeEach(()=>{
 setActivePinia(createPinia());setLocale("en");vi.resetAllMocks();clearMediaManagement();localStorage.clear()
 api.intakeStatus.mockResolvedValue(resp({enabled:false,readOnly:true,associationAllowed:false}));
 api.list.mockResolvedValue(resp([{id:7,name:"QA",path:"/qa"},{id:8,name:"Sibling",path:"/other"}]))
 api.preview.mockResolvedValue(resp(plan));api.confirm.mockResolvedValue(resp({applied:[a],skipped:[]}))
})
afterEach(()=>clearMediaManagement())
async function begin(paths=[a,b]){
 stageMediaManagement({kind:"import",paths,returnTo:"/files"})
 const w=mount(MediaImportWorkbench,{attachTo:document.body});await flushPromises()
 w.findComponent(UiSelect).vm.$emit("update:modelValue",7);await flushPromises()
 button("Preview intake").click();await flushPromises()
 return w
}
describe("media import workbench receipts",()=>{
 it("requires explicit selection, shows real eligibility and partial receipts",async()=>{
   api.preview.mockResolvedValueOnce(resp({...plan,rows:[...plan.rows,{path:c,size:5,stamp:1}]}))
   const w=await begin([a,b,c])
   expect(api.preview).toHaveBeenCalledWith(7,[a,b,c],undefined,true,expect.any(AbortSignal))
   expect(document.body.textContent).toContain("2 of 3 eligible")
   expect(document.body.textContent).toContain("Outside library or filtered")
   expect(api.confirm).not.toHaveBeenCalled()
   const checks=w.findAllComponents(UiCheckbox)
   expect(checks.length).toBe(3)
   expect(checks[1].props("disabled")).toBe(true)
   checks[1].vm.$emit("update:modelValue",true);checks[0].vm.$emit("update:modelValue",true);checks[2].vm.$emit("update:modelValue",true)
   await flushPromises()
   expect(api.confirm).not.toHaveBeenCalled()
   api.confirm.mockResolvedValueOnce(resp({applied:[a],skipped:[c]}))
   button("Add to library · 2").click();await flushPromises()
   expect(api.confirm.mock.calls[0][1].paths).toEqual([a,c])
   expect(w.text()).toContain("Applied 1");expect(w.text()).toContain("Skipped 1")
   expect(w.text()).toContain("/qa/changed.mp4")
   expect(localStorage.getItem("files.showMedia")).toBe("1")
 })
 it("preserves request ID and path set after uncertain confirmation",async()=>{
   const w=await begin()
   w.findAllComponents(UiCheckbox)[0].vm.$emit("update:modelValue",true);await flushPromises()
   api.confirm.mockResolvedValueOnce({code:undefined,message:"Network Error"})
   button("Add to library · 1").click();await flushPromises()
   expect(document.body.textContent).toContain("confirmation result is not verified")
   expect(w.findAllComponents(UiCheckbox)[0].props("disabled")).toBe(true)
   const first=api.confirm.mock.calls[0][1]
   button("Retry same confirmation").click();await flushPromises()
   expect(api.confirm.mock.calls[1][1]).toEqual(first)
   expect(w.text()).toContain("Applied 1")
 })
 it("does not claim success when a confirmed receipt applies nothing",async()=>{
   const w=await begin()
   w.findAllComponents(UiCheckbox)[0].vm.$emit("update:modelValue",true);await flushPromises()
   api.confirm.mockResolvedValueOnce(resp({applied:[],skipped:[a]}))
   button("Add to library · 1").click();await flushPromises()
   expect(w.text()).toContain("No new associations were confirmed")
   expect(localStorage.getItem("files.showMedia")).toBeNull()
 })
 it("shows initial failure and refreshes without manufacturing a target",async()=>{
   api.list.mockRejectedValueOnce(new Error("offline"))
   const w=mount(MediaImportWorkbench,{attachTo:document.body});await flushPromises()
   expect(w.text()).toContain("Could not load or preview")
   expect(button("Preview intake").disabled).toBe(true)
   button("Refresh").click();await flushPromises()
   expect(w.text()).not.toContain("Could not load or preview")
   expect(api.preview).not.toHaveBeenCalled()
 })
 it("validates display receipt and uses the same request for retry",async()=>{
   stageMediaManagement({kind:"display",returnTo:"/files",link:{fileId:2,itemId:3,libraryId:7,revision:4,path:a,title:"QA",hidden:false,missing:false}})
   const w=mount(MediaImportWorkbench,{attachTo:document.body});await flushPromises()
   api.display.mockResolvedValueOnce(resp({fileId:2,hidden:false}))
   const action=w.findAll("button").find(b=>b.text().trim()!=="Return to source")!
   await action.trigger("click");await flushPromises()
   expect(w.text()).toContain("confirmation result is not verified")
   expect(localStorage.getItem("files.showMedia")).toBeNull()
   api.display.mockResolvedValueOnce(resp({fileId:2,hidden:true}))
   button("Retry same display change").click();await flushPromises()
   expect(api.display.mock.calls[1][1]).toEqual(api.display.mock.calls[0][1])
   expect(w.text()).toContain("Operation confirmed")
 })

 it("reuses a resource-library selection in the same read-only workbench without invoking standard import",async()=>{
   api.intakeStatus.mockResolvedValue(resp({enabled:true,readOnly:true,associationAllowed:false}))
   stageMediaManagement({kind:"import",paths:[a],returnTo:"/files"})
   const w=mount(MediaImportWorkbench,{attachTo:document.body});await flushPromises()
   button("Read-only intake candidates").click();await flushPromises()
   expect(w.find(".ol-resource-intake textarea").element).toHaveProperty("value",a)
   expect(button("Preview intake")).toBeUndefined()
   expect(api.confirm).not.toHaveBeenCalled()
   button("Standard import").click();await flushPromises()
   expect(button("Preview intake")).toBeDefined()
   expect(w.find("textarea").element).toHaveProperty("value",a)
   expect(api.confirm).not.toHaveBeenCalled()
 })
})

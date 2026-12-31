import { afterEach, beforeEach, describe, expect, it, vi } from "vitest"
import { enableAutoUnmount, flushPromises, mount } from "@vue/test-utils"
import { createPinia, setActivePinia } from "pinia"
import { setLocale } from "~/i18n"
import { UiSelect } from "~/ui"
import { makeField, defaultPreferences, type LibraryProfile } from "./libraryProfile"
import LibraryProfileEditor from "./LibraryProfileEditor"
import MediaPolicyWorkbench from "./MediaPolicyWorkbench"

const api=vi.hoisted(()=>({get:vi.fn(),save:vi.fn(),preview:vi.fn(),history:vi.fn(),runs:vi.fn(),start:vi.fn(),control:vi.fn(),issues:vi.fn(),changes:vi.fn(),review:vi.fn(),importValues:vi.fn(),discard:vi.fn(),libs:vi.fn()}))
vi.mock("vue-router",()=>({useRoute:()=>({query:{library:"1"}}),onBeforeRouteLeave:vi.fn()}))
vi.mock("~/api/media",()=>({mediaListLibraries:(...a:unknown[])=>api.libs(...a)}))
vi.mock("~/api/media/profiles",()=>({
 mediaGetLibraryProfile:(...a:unknown[])=>api.get(...a),mediaSaveLibraryProfile:(...a:unknown[])=>api.save(...a),mediaPreviewProfile:(...a:unknown[])=>api.preview(...a),
 mediaListProfileRevisions:(...a:unknown[])=>api.history(...a),mediaListExtractionRuns:(...a:unknown[])=>api.runs(...a),
 mediaStartExtraction:(...a:unknown[])=>api.start(...a),mediaControlExtraction:(...a:unknown[])=>api.control(...a),
 mediaListExtractionChanges:(...a:unknown[])=>api.changes(...a),mediaListExtractionIssues:(...a:unknown[])=>api.issues(...a),
 mediaReviewExtractionIssue:(...a:unknown[])=>api.review(...a),mediaImportProfileFields:(...a:unknown[])=>api.importValues(...a),
}))
vi.mock("~/ui",async importOriginal=>({...await importOriginal<typeof import("~/ui")>(),confirm:api.discard}))
const resp=(data:unknown)=>({code:200,message:"",data})
const clone=<T>(p:T):T=>JSON.parse(JSON.stringify(p))
let saved:LibraryProfile
enableAutoUnmount(afterEach)
beforeEach(()=>{
 setActivePinia(createPinia());setLocale("en");vi.resetAllMocks()
 saved={revision:1,offline:true,fields:[makeField({key:"topic",label:"Topic",source:"filename"})],preferences:defaultPreferences()}
 api.get.mockImplementation(async()=>resp(clone(saved)));api.runs.mockResolvedValue(resp([]));api.discard.mockResolvedValue(true)
 api.save.mockImplementation(async (_id:number,p:LibraryProfile)=>{saved={...clone(p),revision:p.revision+1};return resp(saved.revision)})
 api.preview.mockResolvedValue(resp([{path:"/qa/demo.mp4",fields:[{key:"topic",before:"old",after:"new",source:"filename"}]}]))
 api.libs.mockResolvedValue(resp([{id:1,name:"QA Alpha",path:"/qa"},{id:2,name:"QA Beta",path:"/other"}]))
})
async function editor(){const w=mount(LibraryProfileEditor,{props:{id:1,name:"QA",embedded:true},attachTo:document.body});await flushPromises();return w}
const button=(w:ReturnType<typeof mount>,label:string)=>w.findAll("button").find(b=>b.text().trim()===label)!
describe("library processing profile",()=>{
 it("preserves each selected field and previews without saving, locks task launch while dirty",async()=>{
  const w=await editor()
  expect(w.text()).toContain("Field rules")
  await w.get('input[aria-label="Display name"]').setValue("Edited Topic")
  expect(w.text()).toContain("Unsaved draft")
  expect(button(w,"Run saved rules").attributes("disabled")).toBeDefined()
  await button(w,"Preview extraction").trigger("click");await flushPromises()
  expect(api.preview).toHaveBeenCalledWith(1,expect.objectContaining({fields:[expect.objectContaining({label:"Edited Topic"})],offline:true,itemId:null,sampleCount:1}))
  expect(api.save).not.toHaveBeenCalled()
  expect(w.text()).toContain("/qa/demo.mp4")
  await button(w,"Save").trigger("click");await flushPromises()
  expect(api.save).toHaveBeenCalledTimes(1)
  expect(w.text()).toContain("Current saved configuration matches the submitted fields")
  expect(w.text()).toContain("v2")
  expect(w.text()).not.toContain("Unsaved draft")
 })
 it("reads actual outcome from an unknown save response, never sends the save twice",async()=>{
  const w=await editor()
  await w.get('input[aria-label="Display name"]').setValue("Verified name")
  api.save.mockImplementationOnce(async (_id:number,p:LibraryProfile)=>{saved={...clone(p),revision:p.revision+1};return {code:undefined,message:"Network Error"}})
  await button(w,"Save").trigger("click");await flushPromises()
  expect(api.save).toHaveBeenCalledTimes(1);expect(w.text()).toContain("Current saved configuration matches the submitted fields")
  expect(w.text()).toContain("v2")
 })
 it("blocks writes when save readback fails and verifies only by reload",async()=>{
  const w=await editor()
  await w.get('input[aria-label="Display name"]').setValue("Readback name")
  api.save.mockImplementationOnce(async (_id:number,p:LibraryProfile)=>{saved={...clone(p),revision:p.revision+1};api.get.mockRejectedValueOnce(new Error("network"));return resp(saved.revision)})
  await button(w,"Save").trigger("click");await flushPromises()
  expect(w.text()).toContain("Save acknowledged; current saved configuration could not be verified")
  expect(button(w,"Save").attributes("disabled")).toBeDefined()
  await button(w,"Verify saved state").trigger("click");await flushPromises()
  expect(api.save).toHaveBeenCalledTimes(1);expect(w.text()).toContain("Current saved configuration matches the submitted fields")
 })
 it("refuses to overwrite externally changed profile and retains local draft",async()=>{
  const w=await editor()
  await w.get('input[aria-label="Display name"]').setValue("Unsaved name")
  saved={...saved,revision:2,fields:[makeField({key:"topic",label:"Remote name",source:"filename"})]}
  await button(w,"Save").trigger("click");await flushPromises()
  expect(api.save).not.toHaveBeenCalled();expect(w.text()).toContain("Saved profile changed elsewhere")
  expect((w.get('input[aria-label="Display name"]').element as HTMLInputElement).value).toBe("Unsaved name")
  api.discard.mockResolvedValueOnce(false)
  await button(w,"Reload saved profile").trigger("click");await flushPromises()
  expect((w.get('input[aria-label="Display name"]').element as HTMLInputElement).value).toBe("Unsaved name")
  await button(w,"Reload saved profile").trigger("click");await flushPromises()
  expect((w.get('input[aria-label="Display name"]').element as HTMLInputElement).value).toBe("Remote name")
  expect(w.text()).toContain("v2")
 })
 it("switching library requires explicit discard of field edits",async()=>{
  const w=mount(MediaPolicyWorkbench,{attachTo:document.body});await flushPromises()
  await w.get('input[aria-label="Display name"]').setValue("Unsaved local")
  api.discard.mockResolvedValueOnce(false)
  w.findAllComponents(UiSelect)[0].vm.$emit("update:modelValue",2);await flushPromises()
  expect(api.get).not.toHaveBeenCalledWith(2)
  expect((w.get('input[aria-label="Display name"]').element as HTMLInputElement).value).toBe("Unsaved local")
  api.discard.mockResolvedValueOnce(true)
  w.findAllComponents(UiSelect)[0].vm.$emit("update:modelValue",2);await flushPromises()
  expect(api.get).toHaveBeenCalledWith(2)
  expect((w.get('input[aria-label="Display name"]').element as HTMLInputElement).value).toBe("Topic")
 })
})

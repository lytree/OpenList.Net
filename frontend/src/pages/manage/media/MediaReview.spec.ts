import { afterEach,beforeEach,describe,expect,it,vi } from "vitest"
import { enableAutoUnmount,flushPromises,mount } from "@vue/test-utils"
import { setLocale } from "~/i18n"
import { UiCheckbox } from "~/ui"
import MediaReview from "./MediaReview"
const api=vi.hoisted(()=>({list:vi.fn(),correct:vi.fn(),approve:vi.fn(),reject:vi.fn(),confirm:vi.fn()}))
vi.mock("vue-router",()=>({useRouter:()=>({push:vi.fn()}),onBeforeRouteLeave:vi.fn()}))
vi.mock("~/api/media",()=>({mediaListReview:(...a:unknown[])=>api.list(...a),mediaCorrectItem:(...a:unknown[])=>api.correct(...a),mediaApproveCandidate:(...a:unknown[])=>api.approve(...a),mediaRejectCandidate:(...a:unknown[])=>api.reject(...a)}))
vi.mock("~/ui",async importOriginal=>({...await importOriginal<typeof import("~/ui")>(),confirm:api.confirm}))
const row=(id=1)=>({id,library_id:1,title:"Fixture "+id,year:2020,rating:6,overview:"Original",status:4,match_confidence:.4,updatedAt:"2026-01-01",directory_path:"/qa/"+id,field_owners:'{"title":"manual"}',candidate:{provider:"fixture",metadata:{id:"c1",title:"Candidate title",year:2022,rating:8,overview:"Candidate summary"}}})
const response=(rows:unknown[])=>({code:200,data:{content:rows,total:rows.length}})
enableAutoUnmount(afterEach)
beforeEach(()=>{vi.resetAllMocks();setLocale("en");api.list.mockResolvedValue(response([row(),row(2)]));api.confirm.mockResolvedValue(true);api.correct.mockResolvedValue({code:200,data:row()});api.approve.mockResolvedValue({code:200,data:row()});api.reject.mockResolvedValue({code:200,data:row()})})
async function page(){const w=mount(MediaReview,{attachTo:document.body});await flushPromises();return w}
const button=(w:ReturnType<typeof mount>,label:string)=>w.findAll("button").find(b=>b.text().trim()===label)!
describe("metadata review workbench",()=>{
 it("uses exact selected candidate fields without passing other manually locked values",async()=>{
  const w=await page();expect(w.text()).toContain("Candidate title")
  await w.findAll("button").filter(b=>b.text().trim()==="Use this value")[1]!.trigger("click")
  expect(button(w,"Approve").attributes("disabled")).toBeDefined()
  await button(w,"Correct").trigger("click");await flushPromises()
  expect(api.correct).toHaveBeenCalledWith(1,{year:2022});expect(api.approve).not.toHaveBeenCalled()
 })
 it("does not submit a stale changed candidate after confirmation",async()=>{
  const w=await page();api.list.mockResolvedValueOnce(response([{...row(),candidate:{provider:"new",metadata:{id:"c2",title:"Other"}}}]))
  await button(w,"Approve").trigger("click");await flushPromises()
  expect(api.approve).not.toHaveBeenCalled();expect(w.text()).toContain("changed or could not be re-read")
  expect(button(w,"Reject").attributes("disabled")).toBeDefined()
 })
 it("preserves explicit draft when switching is cancelled",async()=>{
  const w=await page();await w.findAllComponents(UiCheckbox)[0]!.trigger("click");await w.get('input[aria-label="Title"]').setValue("Local draft")
  api.confirm.mockResolvedValueOnce(false);await w.findAll(".ol-review-option")[1]!.trigger("click");await flushPromises()
  expect((w.get('input[aria-label="Title"]').element as HTMLInputElement).value).toBe("Local draft")
  expect(api.correct).not.toHaveBeenCalled()
 })
 it("unknown POST locks actions, refresh performs reads only",async()=>{
  const w=await page();api.reject.mockResolvedValueOnce({code:undefined,message:"network"})
  await button(w,"Reject").trigger("click");await flushPromises()
  expect(api.reject).toHaveBeenCalledTimes(1);expect(w.text()).toContain("Write outcome could not be verified")
  expect(button(w,"Reject").attributes("disabled")).toBeDefined()
  await button(w,"Refresh").trigger("click");await flushPromises();expect(api.reject).toHaveBeenCalledTimes(1)
 })
})

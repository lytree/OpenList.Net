import { afterEach,beforeEach,describe,expect,it,vi } from "vitest"
import { enableAutoUnmount,flushPromises,mount } from "@vue/test-utils"
import { setLocale } from "~/i18n"
import { UiCheckbox } from "~/ui"
import MissingReview from "./MissingReview"
const api=vi.hoisted(()=>({list:vi.fn(),preview:vi.fn(),apply:vi.fn(),problems:vi.fn(),confirm:vi.fn(),retry:vi.fn()}))
vi.mock("vue-router",()=>({useRouter:()=>({push:vi.fn()})}))
vi.mock("~/api/media/cleanup",()=>({mediaListMissing:(...a:unknown[])=>api.list(...a),mediaPreviewMissing:(...a:unknown[])=>api.preview(...a),mediaConfirmMissing:(...a:unknown[])=>api.apply(...a)}))
vi.mock("~/api/media/governance",()=>({mediaListGovernanceIssues:(...a:unknown[])=>api.problems(...a)}))
vi.mock("~/api/media/episode",()=>({mediaRetryEpisodeJob:api.retry}))
vi.mock("~/api/media",()=>({mediaScanLibrary:api.retry,mediaScrapeItem:api.retry,mediaRetryRssCandidate:api.retry,mediaControlOperation:api.retry}))
vi.mock("~/ui",async importOriginal=>({...await importOriginal<typeof import("~/ui")>(),confirm:api.confirm}))
const row=(id:number,allowedActions=["keep","remove"])=>({targetType:"file",targetId:id,revision:4,path:"/qa/"+id,fileCount:1,reasons:[],allowedActions})
const resp=(data:unknown)=>({code:200,data})
enableAutoUnmount(afterEach)
beforeEach(()=>{vi.resetAllMocks();setLocale("en");api.list.mockResolvedValue(resp({content:[row(1),row(2,[])],total:2}));api.preview.mockResolvedValue(resp({previewId:"p1",rows:[row(1)],executable:1}));api.apply.mockResolvedValue(resp({kept:1,removed:0,skipped:0,rows:[{targetId:1,status:"kept"}]}));api.confirm.mockResolvedValue(true);api.problems.mockResolvedValue(resp([]))})
async function page(){const w=mount(MissingReview,{props:{library:1},attachTo:document.body});await flushPromises();return w}
const button=(w:ReturnType<typeof mount>,label:string)=>w.findAll("button").find(b=>b.text().trim()===label)!
describe("missing review workbench",()=>{
 it("only selects executable records; confirms exact target and presents verified receipt",async()=>{
  const w=await page();expect(w.findAllComponents(UiCheckbox)[1]!.attributes("disabled")).toBeDefined()
  await w.findAllComponents(UiCheckbox)[0]!.trigger("click");await button(w,"Keep").trigger("click");await flushPromises()
  expect(api.apply).toHaveBeenCalledWith(expect.objectContaining({libraryId:1,action:"keep",previewId:"p1",targets:[{targetType:"file",targetId:1,revision:4}]}))
  expect(w.text()).toContain("Kept")
 })
 it("does not apply a stale or mismatched preview",async()=>{
  const w=await page();await w.findAllComponents(UiCheckbox)[0]!.trigger("click")
  api.preview.mockResolvedValueOnce(resp({previewId:"p1",rows:[row(2)],executable:1}))
  await button(w,"Keep").trigger("click");await flushPromises()
  expect(api.apply).not.toHaveBeenCalled();expect(w.text()).toContain("returned preview does not cover")
 })
 it("replays only the exact previous request after a lost response",async()=>{
  const w=await page();api.apply.mockResolvedValueOnce({code:undefined,message:"network"})
  await w.findAllComponents(UiCheckbox)[0]!.trigger("click");await button(w,"Keep").trigger("click");await flushPromises()
  const input=api.apply.mock.calls[0]![0];expect(button(w,"Keep").attributes("disabled")).toBeDefined()
  await button(w,"Retry original request").trigger("click");await flushPromises()
  expect(api.apply).toHaveBeenCalledTimes(2);expect(api.apply.mock.calls[1]![0]).toEqual(input)
  expect(w.text()).toContain("Kept")
 })
 it("clears stale results on library switch and rejects a malformed receipt",async()=>{
  const w=await page();api.apply.mockResolvedValueOnce(resp({kept:1,removed:0,skipped:0,rows:[{targetId:999,status:"kept"}]}))
  await w.findAllComponents(UiCheckbox)[0]!.trigger("click");await button(w,"Keep").trigger("click");await flushPromises()
  expect(w.text()).toContain("Confirmation result is unknown");api.list.mockResolvedValueOnce(resp({content:[],total:0}))
  await w.setProps({library:2});await flushPromises()
  expect(w.text()).not.toContain("/qa/1");expect(button(w,"Retry original request").attributes("disabled")).toBeDefined()
 })
})

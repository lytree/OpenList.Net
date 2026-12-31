import { afterEach, beforeEach, describe, expect, it, vi } from "vitest"
import { enableAutoUnmount, flushPromises, mount } from "@vue/test-utils"
import { createPinia, setActivePinia } from "pinia"
import { setLocale } from "~/i18n"
import MediaContentProjectionPanel from "./MediaContentProjectionPanel"

const api=vi.hoisted(()=>({status:vi.fn(),preview:vi.fn(),confirm:vi.fn(),rows:vi.fn(),discard:vi.fn()}))
vi.mock("~/api/media/contentGrade",()=>({
 mediaProjectionStatus:(...a:unknown[])=>api.status(...a),mediaPreviewProjection:(...a:unknown[])=>api.preview(...a),
 mediaConfirmProjection:(...a:unknown[])=>api.confirm(...a),mediaProjectionRows:(...a:unknown[])=>api.rows(...a),
}))
vi.mock("~/ui",async importOriginal=>({...await importOriginal<typeof import("~/ui")>(),confirm:api.discard}))
const resp=(data:unknown)=>({code:200,message:"",data})
const counts={draftRevision:3,itemCount:2,fileCount:3,publicItems:0,authenticatedItems:1,blockedItems:1,isCandidate:true,enforced:false}
const status={...counts,projectionId:"matrix1",current:true,createdAt:"2027-01-01T00:00:00Z"}
const row={itemId:1,fileId:0,itemRevision:2,candidate:"blocked",reason:"constituent_blocked",path:null}
const plan={...counts,previewId:"plan1",samples:[row]}
const find=(w:ReturnType<typeof mount>,label:string)=>w.findAll("button").find(b=>b.text().trim()===label)!
enableAutoUnmount(afterEach)
beforeEach(()=>{
 setActivePinia(createPinia());setLocale("en");vi.resetAllMocks()
 api.status.mockResolvedValue(resp({projectionId:null,isCandidate:true,enforced:false}))
 api.preview.mockResolvedValue(resp(plan));api.confirm.mockResolvedValue(resp(status));api.discard.mockResolvedValue(true)
 api.rows.mockResolvedValue(resp({projectionId:"matrix1",page:1,perPage:50,total:1,content:[row],isCandidate:true,enforced:false}))
})
describe("visibility candidate matrix",()=>{
 it("reports candidate only and verifies latest after idempotent historical response",async()=>{
  const w=mount(MediaContentProjectionPanel,{props:{libraryId:1,revision:3}});await flushPromises()
  expect(w.text()).toContain("Candidate analysis only, not applied")
  await find(w,"Preview all candidates").trigger("click");await flushPromises()
  expect(api.preview).toHaveBeenCalledWith(1,3,null,expect.any(AbortSignal))
  api.confirm.mockResolvedValueOnce({code:undefined,message:"Network Error"})
  await find(w,"Save candidate matrix only").trigger("click");await flushPromises()
  expect(w.text()).toContain("confirmation result is not verified")
  expect(w.emitted("lockChange")?.at(-1)).toEqual([true])
  const first=api.confirm.mock.calls[0].slice(0,3)
  api.confirm.mockResolvedValueOnce({code:409,message:"library busy"})
  await find(w,"Retry same confirmation").trigger("click");await flushPromises()
  expect(api.confirm.mock.calls[1].slice(0,3)).toEqual(first)
  expect(w.text()).toContain("confirmation result is not verified")
  api.confirm.mockResolvedValueOnce(resp({...status,current:false}));api.status.mockResolvedValueOnce(resp(status))
  await find(w,"Retry same confirmation").trigger("click");await flushPromises()
  expect(api.confirm.mock.calls[2].slice(0,3)).toEqual(first)
  expect(w.text()).toContain("actual access is unchanged")
  expect(w.text()).toContain("Candidate evidence matches")
  expect(w.emitted("lockChange")?.at(-1)).toEqual([false])
  await find(w,"View candidate evidence").trigger("click");await flushPromises()
  expect(api.rows).toHaveBeenCalledWith(1,"matrix1",1,expect.any(AbortSignal))
  expect(w.text()).toContain("Contains blocked file")
 })
 it("clears previous projection and rows when parent revision changes or status fails",async()=>{
  api.status.mockResolvedValueOnce(resp(status))
  const w=mount(MediaContentProjectionPanel,{props:{libraryId:1,revision:3}});await flushPromises()
  await find(w,"View candidate evidence").trigger("click");await flushPromises()
  expect(w.text()).toContain("Contains blocked file")
  api.status.mockResolvedValueOnce({code:503,message:"offline"})
  await w.setProps({revision:4});await flushPromises()
  expect(w.text()).not.toContain("Contains blocked file")
  expect(w.text()).not.toContain("Candidate evidence matches")
  expect(find(w,"Preview all candidates").attributes("disabled")).toBeDefined()
  api.status.mockResolvedValueOnce(resp({...status,current:true}))
  await find(w,"Refresh").trigger("click");await flushPromises()
  expect(w.text()).toContain("Evidence changed; preview again")
  expect(find(w,"View candidate evidence").attributes("disabled")).toBeDefined()
 })
 it("abandons an uncertain candidate receipt only after explicit confirmation and refresh",async()=>{
  const w=mount(MediaContentProjectionPanel,{props:{libraryId:1,revision:3}});await flushPromises()
  await find(w,"Preview all candidates").trigger("click");await flushPromises()
  api.confirm.mockResolvedValueOnce({code:undefined,message:"lost"})
  await find(w,"Save candidate matrix only").trigger("click");await flushPromises()
  api.discard.mockResolvedValueOnce(false)
  await find(w,"Abandon receipt and reload").trigger("click");await flushPromises()
  expect(find(w,"Retry same confirmation")).toBeDefined()
  api.discard.mockResolvedValueOnce(true);api.status.mockResolvedValueOnce(resp(status))
  await find(w,"Abandon receipt and reload").trigger("click");await flushPromises()
  expect(api.confirm).toHaveBeenCalledTimes(1)
  expect(w.text()).toContain("Previous confirmation was not verified")
  expect(w.text()).toContain("Candidate evidence matches")
 })
 it("rejects a proposal that claims enforcement and does not enable confirmation",async()=>{
  const w=mount(MediaContentProjectionPanel,{props:{libraryId:1,revision:3}});await flushPromises()
  api.preview.mockResolvedValueOnce(resp({...plan,enforced:true}))
  await find(w,"Preview all candidates").trigger("click");await flushPromises()
  expect(find(w,"Save candidate matrix only")).toBeUndefined()
  expect(api.confirm).not.toHaveBeenCalled()
 })
})

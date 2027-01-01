import { afterEach, beforeEach, describe, expect, it, vi } from "vitest"
import { flushPromises, mount } from "@vue/test-utils"
import { setToken } from "~/api/client"
import { setLocale } from "~/i18n"
import PluginBusinessDispatchPanel from "./PluginBusinessDispatchPanel"

const api=vi.hoisted(()=>({availability:vi.fn(),preview:vi.fn(),confirm:vi.fn()}))
vi.mock("~/api/tasks",()=>({pluginBusinessDispatchAvailability:(...a:unknown[])=>api.availability(...a),pluginBusinessDispatchPreview:(...a:unknown[])=>api.preview(...a),pluginBusinessDispatchConfirm:(...a:unknown[])=>api.confirm(...a)}))
const exact={taskId:"plugin-download-1",completionId:"A".repeat(64),candidateDigest:"B".repeat(64),count:1,occurredAt:"2027-01-01T00:00:00Z",target:{kind:"notification",pluginId:"sample.offline",providerId:"offline",version:"1.0.0",instanceId:"default",configurationRevision:1}}
let w:ReturnType<typeof mount>|undefined
beforeEach(()=>{setLocale("en");setToken("fixture");api.availability.mockReset().mockResolvedValue({code:200,data:{notification:true,event:true}});api.preview.mockReset().mockResolvedValue({code:200,data:exact});api.confirm.mockReset().mockResolvedValue({code:200,data:{state:"Completed",attempts:1,proposalCount:0}})})
afterEach(()=>{w?.unmount();w=undefined;setToken(null)})
async function press(text:string){await flushPromises();await w!.findAll("button").find(b=>b.text()===text)!.trigger("click");await flushPromises()}
describe("business dispatch review",()=>{
 it("hides all dispatch controls while capabilities are closed",async()=>{
  api.availability.mockResolvedValueOnce({code:200,data:{notification:false,event:false}})
  w=mount(PluginBusinessDispatchPanel,{props:{taskId:exact.taskId}});await flushPromises()
  expect(w.find("[data-testid=plugin-business-dispatch]").exists()).toBe(false)
  expect(api.preview).not.toHaveBeenCalled();expect(api.confirm).not.toHaveBeenCalled()
 })
 it("shows a captured review event without any dispatch actions when channels remain closed",async()=>{
  api.availability.mockResolvedValueOnce({code:200,data:{notification:false,event:false,reviewEventRecorded:true}})
  w=mount(PluginBusinessDispatchPanel,{props:{taskId:exact.taskId}});await flushPromises()
  expect(w.text()).toContain("Completion event recorded once")
  expect(w.findAll("button")).toHaveLength(0)
  expect(api.preview).not.toHaveBeenCalled();expect(api.confirm).not.toHaveBeenCalled()
 })
 it("never sends on initial mount or preview; confirms exactly the reviewed evidence",async()=>{
  w=mount(PluginBusinessDispatchPanel,{props:{taskId:exact.taskId}});await flushPromises()
  expect(api.preview).not.toHaveBeenCalled();expect(api.confirm).not.toHaveBeenCalled()
  await press("Review notification summary")
  expect(api.preview).toHaveBeenCalledWith(exact.taskId,"notification");expect(api.confirm).not.toHaveBeenCalled()
  expect(w.text()).toContain("1.0.0")
  await press("Confirm send summary")
  expect(api.confirm).toHaveBeenCalledWith(exact);expect(w.text()).toContain("Completed")
 })
 it("unknown delivery only rechecks with exactly the same review",async()=>{
  api.confirm.mockResolvedValueOnce({code:undefined})
  w=mount(PluginBusinessDispatchPanel,{props:{taskId:exact.taskId}})
  await press("Review notification summary");await press("Confirm send summary")
  expect(w.text()).toContain("Delivery is unconfirmed")
  expect(w.findAll("button").find(b=>b.text()==="Review automation event")?.attributes("disabled")).toBeDefined()
  await press("Recheck original receipt")
  expect(api.confirm).toHaveBeenCalledTimes(2);expect(api.confirm.mock.calls[1]![0]).toEqual(exact)
 })
 it("discloses automatic retry only for the exact opted-in policy review",async()=>{
  const optedIn={...exact,retryPolicyEpoch:"12345678123456781234567812345678"}
  api.preview.mockResolvedValueOnce({code:200,data:optedIn})
  api.confirm.mockResolvedValueOnce({code:200,data:{state:"RetryLater",attempts:1,proposalCount:0,nextAttemptAt:"2027-01-01T00:00:04Z"}})
  w=mount(PluginBusinessDispatchPanel,{props:{taskId:exact.taskId}})
  await press("Review notification summary")
  expect(w.text()).toContain("up to 3 total attempts within 15 minutes")
  expect(api.confirm).not.toHaveBeenCalled()
  await press("Confirm send summary")
  expect(api.confirm).toHaveBeenCalledWith(optedIn)
  await press("Recheck original receipt")
  expect(api.confirm.mock.calls[1]![0]).toEqual(optedIn)
 })
 it("a changed account invalidates pending preview",async()=>{
  let resolve!:(v:unknown)=>void
  api.preview.mockReturnValueOnce(new Promise(r=>{resolve=r}))
  w=mount(PluginBusinessDispatchPanel,{props:{taskId:exact.taskId}})
  await flushPromises();await w.findAll("button").find(b=>b.text()==="Review notification summary")!.trigger("click")
  setToken("other");await flushPromises()
  resolve({code:200,data:exact});await flushPromises()
  expect(w.text()).not.toContain("1.0.0");expect(api.confirm).not.toHaveBeenCalled()
 })
})

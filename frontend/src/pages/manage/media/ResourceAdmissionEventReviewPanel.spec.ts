import { afterEach,beforeEach,describe,expect,it,vi } from "vitest"
import { enableAutoUnmount,flushPromises,mount } from "@vue/test-utils"
import { createPinia,setActivePinia } from "pinia"
import { setToken } from "~/api/client"
import { setLocale } from "~/i18n"
import Panel from "./ResourceAdmissionEventReviewPanel"

const api=vi.hoisted(()=>({list:vi.fn(),preview:vi.fn(),confirm:vi.fn(),history:vi.fn()}))
vi.mock("~/api/media/resourceIntake",()=>({admissionEventList:api.list,admissionEventPreview:api.preview,admissionEventConfirm:api.confirm,admissionEventHistory:api.history}))
const eventId="B".repeat(64),row={queueId:42,eventId,occurredAt:"2027-01-01T00:00:00Z",reviewable:true}
const plan={previewId:"3416a0f1-2faa-42e2-a211-3abef1a0eb84",eventId,correlationId:eventId,target:{kind:"event",pluginId:"sample.offline",providerId:"offline",version:"1.0.0",instanceId:"default",configurationRevision:1},state:"preview-only",library:1,work:1,unit:1,file:5,proposalCount:0,dispatchAllowed:false,executionAllowed:false}
const response=(data:unknown)=>({code:200,data})
const button=(w:ReturnType<typeof mount>,text:string)=>w.findAll("button").find(x=>x.text()===text)!
enableAutoUnmount(afterEach)
beforeEach(()=>{vi.resetAllMocks();setActivePinia(createPinia());setLocale("en");setToken("synthetic-jwt");api.list.mockResolvedValue(response({enabled:true,rows:[row],next:null,dispatchAllowed:false}));api.preview.mockResolvedValue(response(plan));api.confirm.mockResolvedValue(response({...plan,state:"recorded-review-only"}));api.history.mockResolvedValue(response({...plan,state:"historical-review-only"}))})
afterEach(()=>setToken(null))
describe("Non-executable resource event review",()=>{
  it("hides closed or malformed availability",async()=>{
    api.list.mockResolvedValueOnce(response({enabled:false,rows:[row],next:null,dispatchAllowed:false}))
    const w=mount(Panel,{props:{libraryId:7}});await flushPromises();expect(w.find("[data-testid=admission-event-review]").exists()).toBe(false)
    expect(api.preview).not.toHaveBeenCalled()
  })
  it("waits for the parent queue lease before first list and never repeats a completed first read",async()=>{
    const w=mount(Panel,{props:{libraryId:7,locked:true}});await flushPromises();expect(api.list).not.toHaveBeenCalled()
    await w.setProps({locked:false});await flushPromises();expect(api.list).toHaveBeenCalledTimes(1)
    await w.setProps({locked:true});await w.setProps({locked:false});await flushPromises()
    expect(api.list).toHaveBeenCalledTimes(1);expect(api.confirm).not.toHaveBeenCalled()
    await w.setProps({locked:true,libraryId:8});await flushPromises();expect(api.list).toHaveBeenCalledTimes(1)
    await w.setProps({locked:false});await flushPromises();expect(api.list).toHaveBeenLastCalledWith(8,undefined)
  })
  it("paginates exact opaque cursor through the real More button and retains only returned event rows",async()=>{
    const cursor="a".repeat(32),second={...row,eventId:"C".repeat(64),queueId:43}
    api.list.mockResolvedValueOnce(response({enabled:true,rows:[row],next:cursor,dispatchAllowed:false}))
      .mockResolvedValueOnce(response({enabled:true,rows:[second,row],next:null,dispatchAllowed:false}))
    const w=mount(Panel,{props:{libraryId:7}});await flushPromises()
    expect(button(w,"More verified events")).toBeDefined()
    await button(w,"More verified events").trigger("click");await flushPromises()
    expect(api.list).toHaveBeenLastCalledWith(7,cursor)
    expect(w.findAll("[data-testid=admission-event-row]")).toHaveLength(2)
    expect(w.text()).toContain("CCCCCCCCCCCCCCCC");expect(button(w,"More verified events")).toBeUndefined()
    expect(api.confirm).not.toHaveBeenCalled()
  })
  it("requires preview and explicit confirmation then checks history without retry",async()=>{
    const w=mount(Panel,{props:{libraryId:7}});await flushPromises()
    expect(w.text()).toContain("does not dispatch");expect(api.confirm).not.toHaveBeenCalled()
    await button(w,"Review event").trigger("click");await flushPromises()
    expect(w.text()).toContain("1 / 1 / 1 / 5");expect(api.confirm).not.toHaveBeenCalled()
    await button(w,"Record review only").trigger("click");await flushPromises()
    const exact=api.confirm.mock.calls[0][2];expect(exact.eventId).toBe(eventId)
    expect(w.text()).toContain("Review recorded");expect(button(w,"Record review only")).toBeUndefined()
    await button(w,"Read original review receipt").trigger("click");await flushPromises()
    expect(api.history).toHaveBeenCalledWith(7,42,exact);expect(api.confirm).toHaveBeenCalledTimes(1);expect(w.text()).toContain("Historical review only")
  })
  it("never re-submits an ambiguous confirmation",async()=>{
    api.confirm.mockResolvedValueOnce({code:undefined});api.history.mockResolvedValueOnce({code:404})
    const w=mount(Panel,{props:{libraryId:7}});await flushPromises();await button(w,"Review event").trigger("click");await flushPromises()
    await button(w,"Record review only").trigger("click");await flushPromises();expect(w.text()).toContain("result is unknown")
    expect(button(w,"Record review only")).toBeUndefined();await button(w,"Read original review receipt").trigger("click");await flushPromises()
    expect(api.confirm).toHaveBeenCalledTimes(1);expect(w.text()).toContain("created nothing")
  })
  it("invalidates stale results when JWT changes",async()=>{
    let complete:(value:unknown)=>void=()=>{};api.preview.mockReturnValueOnce(new Promise(resolve=>{complete=resolve}))
    const w=mount(Panel,{props:{libraryId:7}});await flushPromises();await button(w,"Review event").trigger("click")
    setToken("another-synthetic-jwt");await flushPromises();complete(response(plan));await flushPromises()
    expect(w.find("[data-testid=admission-event-review]").exists()).toBe(false);expect(api.confirm).not.toHaveBeenCalled()
  })
  it("removes changed review on definitive ACL rejection",async()=>{
    api.confirm.mockResolvedValueOnce({code:409})
    const w=mount(Panel,{props:{libraryId:7}});await flushPromises();await button(w,"Review event").trigger("click");await flushPromises()
    await button(w,"Record review only").trigger("click");await flushPromises();expect(w.text()).toContain("evidence changed")
    expect(w.find("[data-testid=admission-event-detail]").exists()).toBe(false);expect(button(w,"Read original review receipt")).toBeUndefined()
  })
})

import { afterEach, beforeEach, describe, expect, it, vi } from "vitest"
import { flushPromises, mount } from "@vue/test-utils"
import { setToken } from "~/api/client"
import { setLocale } from "~/i18n"
import { UiSelect } from "~/ui"
import ReaderGrantPanel from "./ReaderGrantPanel"
import type { GraphStatus } from "~/api/media/resourceGraph"
import type { ReaderGrantRequest } from "~/api/media/readerGrants"

const api=vi.hoisted(()=>({read:vi.fn(),write:vi.fn(),users:vi.fn(),confirm:vi.fn()}))
vi.mock("~/api/admin",()=>({listUsers:(...a:unknown[])=>api.users(...a)}))
vi.mock("~/api/media/readerGrants",async imported=>({
  ...await imported<typeof import("~/api/media/readerGrants")>(),
  readReaderGrants:(...a:unknown[])=>api.read(...a),writeReaderGrant:(...a:unknown[])=>api.write(...a)
}))
vi.mock("~/ui",async imported=>({...await imported<typeof import("~/ui")>(),confirm:(...a:unknown[])=>api.confirm(...a)}))
const uid="aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa"
const base:GraphStatus={itemId:9,title:"Synthetic work",enabled:true,visibility:"shadow_only",readerGrantsEnabled:true,
  memberships:[{libraryId:5,libraryName:"Target A",status:"included",plannedFileIds:[8]}],
  units:[{unitId:uid,versionLabel:"Edition 1"}],
  files:[{fileId:8,path:"/qa/one.mp4",size:4,availability:"Available",resourceId:"r",unitId:uid},
    {fileId:12,path:"/qa/hidden.mp4",size:4,availability:"Available",resourceId:"r2",unitId:uid}]}
const result=(data:unknown)=>({code:200,message:"",data})
let wrapper:ReturnType<typeof mount>|undefined
beforeEach(()=>{setLocale("en");setToken("token-a");vi.clearAllMocks();api.read.mockResolvedValue(result([]));api.users.mockResolvedValue(result({content:[{id:7,username:"Synthetic reader",disabled:false},{id:0,username:"Anonymous",disabled:false}]}));api.confirm.mockResolvedValue(true)})
afterEach(()=>{wrapper?.unmount();wrapper=undefined;setToken(null)})
function open(status=base){wrapper=mount(ReaderGrantPanel,{props:{status},attachTo:document.body});return wrapper}
async function select(index:number,v:string|number){wrapper!.findAllComponents(UiSelect)[index].vm.$emit("update:modelValue",v);await flushPromises()}
function button(text:string){const b=wrapper!.findAll("button").find(b=>b.text()===text);if(!b)throw Error(text);return b}
describe("reader grant manager",()=>{
  it("does not query grants or accounts when formally closed or before explicit library",async()=>{
    open({...base,readerGrantsEnabled:false});await flushPromises();expect(api.read).not.toHaveBeenCalled();expect(api.users).not.toHaveBeenCalled()
    await wrapper!.setProps({status:base});await flushPromises();expect(api.read).not.toHaveBeenCalled();expect(api.users).not.toHaveBeenCalled()
    api.read.mockResolvedValue({code:403,message:"closed"});await select(0,5)
    expect(api.read).toHaveBeenCalledWith(5);expect(api.users).not.toHaveBeenCalled()
  })
  it("selects an exact named source and replays the same unknown request",async()=>{
    open();await select(0,5);await select(1,7);await select(2,"source");await select(3,uid);await select(4,12)
    expect(button("Grant selected scope").attributes("disabled")).toBeDefined()
    await select(4,8)
    api.write.mockResolvedValueOnce({code:undefined,message:"network"}).mockImplementationOnce((r:ReaderGrantRequest)=>Promise.resolve(result({...r,revision:1,changedBy:1,changedAt:"2027-01-01T00:00:00Z"})))
    await button("Grant selected scope").trigger("click");await flushPromises()
    expect(api.write).toHaveBeenCalledTimes(1);expect(api.write.mock.calls[0][0]).toMatchObject({userId:7,libraryId:5,itemId:9,unitId:uid,fileId:8,allowed:true,expectedRevision:null})
    await button("Retry same permission request").trigger("click");await flushPromises()
    expect(api.write.mock.calls[1][0]).toEqual(api.write.mock.calls[0][0])
    expect(wrapper!.text()).toContain("Permission change recorded")
  })
  it("clears pending request and ignores late response when token changes",async()=>{
    open();await select(0,5);await select(1,7);await select(2,"library")
    let release:(data:unknown)=>void=()=>{}
    api.write.mockImplementation(()=>new Promise(resolve=>{release=resolve}))
    await button("Grant selected scope").trigger("click");await flushPromises()
    const req=api.write.mock.calls[0][0]
    setToken("token-b");await flushPromises();release(result({...req,revision:1,changedBy:1,changedAt:"2027-01-01T00:00:00Z"}));await flushPromises()
    expect(wrapper!.text()).not.toContain("Permission change recorded")
    expect(wrapper!.text()).not.toContain("Retry same permission request")
    expect(api.write).toHaveBeenCalledTimes(1)
  })
  it("requires a separate explicit confirmation and uses retained revision for revocation",async()=>{
    const row={userId:7,libraryId:5,itemId:9,unitId:uid,fileId:8,allowed:true,revision:4,changedBy:1,changedAt:"2027-01-01T00:00:00Z"}
    api.read.mockResolvedValue(result([row]));open();await select(0,5)
    api.confirm.mockResolvedValueOnce(false)
    await button("Revoke").trigger("click");await flushPromises()
    expect(api.write).not.toHaveBeenCalled()
    api.write.mockResolvedValueOnce(result({...row,allowed:false,revision:5}))
    api.read.mockResolvedValue(result([{...row,allowed:false,revision:5}]))
    await button("Revoke").trigger("click");await flushPromises()
    expect(api.write.mock.calls[0][0]).toMatchObject({fileId:8,unitId:uid,expectedRevision:4,allowed:false})
    expect(wrapper!.text()).toContain("Revoked")
  })
})

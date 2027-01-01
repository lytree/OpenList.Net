import { afterEach, beforeEach, describe, expect, it, vi } from "vitest"
import { flushPromises, mount } from "@vue/test-utils"
import { setToken } from "~/api/client"
import { setLocale } from "~/i18n"
import PrimaryMetadataHistoryPanel from "./PrimaryMetadataHistoryPanel"
import PrimaryMetadataPanel from "./PrimaryMetadataPanel"
import type { PrimaryHistory, PrimaryPreview } from "~/api/media/primaryMetadata"

const api = vi.hoisted(() => ({ history: vi.fn(), asset: vi.fn(), policy: vi.fn(), sync: vi.fn(), preview: vi.fn(), apply: vi.fn(), save:vi.fn() }))
vi.mock("~/api/media/primaryMetadata", () => ({
  readPrimaryHistory: (...a:unknown[])=>api.history(...a), readPrimaryAsset:(...a:unknown[])=>api.asset(...a),
  readPrimaryPolicy:(...a:unknown[])=>api.policy(...a), readPrimarySync:(...a:unknown[])=>api.sync(...a),
  previewPrimary:(...a:unknown[])=>api.preview(...a), applyPrimary:(...a:unknown[])=>api.apply(...a),
  savePrimaryPolicy:(...a:unknown[])=>api.save(...a), refreshPrimary:vi.fn(), addPrimaryTarget:vi.fn(), resolvePrimary:vi.fn(),
}))
const response = (data: unknown) => ({code:200,message:"",data})
const noHistory: PrimaryHistory = {revisions:[],images:[],operations:[]}
const populated: PrimaryHistory = {
  revisions:[{revision:2,provider:"fixture",createdAt:"2027-01-01T00:00:00Z",metadataJson:JSON.stringify({Title:"Accepted synthetic title",Year:2024,FieldOwners:{title:"secret-owner"},PosterPath:"https://secret.example/art"})}],
  images:[{revision:1,kind:"poster",contentType:"image/png",source:"fixture"},{revision:2,kind:"poster",contentType:"image/png",source:"fixture"}],
  operations:[{id:"synthetic-id",state:"applied",source:"fixture",appliedRevision:2,createdAt:"2027-01-01T00:00:00Z"}],
}
function pending<T>() { let resolve!:(value:T)=>void;const promise=new Promise<T>(r=>{resolve=r});return {promise,resolve} }
let wrapper: ReturnType<typeof mount>|undefined
let originalCreate: PropertyDescriptor|undefined, originalRevoke: PropertyDescriptor|undefined
const create=vi.fn(()=>"blob:synthetic-current")
const revoke=vi.fn()
beforeEach(()=>{
  setLocale("en");setToken("synthetic-auth");vi.clearAllMocks();api.history.mockResolvedValue(response(noHistory));api.asset.mockResolvedValue(null)
  originalCreate=Object.getOwnPropertyDescriptor(URL,"createObjectURL");originalRevoke=Object.getOwnPropertyDescriptor(URL,"revokeObjectURL")
  Object.defineProperty(URL,"createObjectURL",{configurable:true,value:create});Object.defineProperty(URL,"revokeObjectURL",{configurable:true,value:revoke})
})
afterEach(()=>{
  wrapper?.unmount();wrapper=undefined;setToken(null)
  if(originalCreate)Object.defineProperty(URL,"createObjectURL",originalCreate);else Reflect.deleteProperty(URL,"createObjectURL")
  if(originalRevoke)Object.defineProperty(URL,"revokeObjectURL",originalRevoke);else Reflect.deleteProperty(URL,"revokeObjectURL")
})
const button=(label:string)=>wrapper!.findAll("button").find(b=>b.text().trim()===label)!

describe("primary metadata history panel",()=>{
  it("renders allowlisted revision fields, latest accepted independent image only, and revokes object URL",async()=>{
    api.history.mockResolvedValue(response(populated));api.asset.mockImplementation((_id,kind)=>Promise.resolve(kind==="poster"?new Blob(["synthetic"],{type:"image/png"}):null))
    wrapper=mount(PrimaryMetadataHistoryPanel,{props:{itemId:10}});await flushPromises()
    expect(wrapper.text()).toContain("Accepted synthetic title");expect(wrapper.text()).toContain("v2");expect(wrapper.text()).toContain("No stored image")
    expect(wrapper.text()).not.toContain("secret-owner");expect(wrapper.html()).not.toContain("secret.example")
    expect(api.asset).toHaveBeenCalledTimes(2);expect(api.asset.mock.calls[0].slice(0,3)).toEqual([10,"poster","synthetic-auth"])
    expect(wrapper.find('img[alt="Poster"]').attributes("src")).toBe("blob:synthetic-current")
    wrapper.unmount();wrapper=undefined;expect(revoke).toHaveBeenCalledWith("blob:synthetic-current")
  })
  it("shows empty and error states and reloads without exposing a raw response error",async()=>{
    api.history.mockResolvedValueOnce({code:409,message:"private upstream address"}).mockResolvedValueOnce(response(noHistory))
    wrapper=mount(PrimaryMetadataHistoryPanel,{props:{itemId:10}});await flushPromises()
    expect(wrapper.text()).toContain("Metadata history is unavailable");expect(wrapper.text()).not.toContain("private upstream address")
    await button("Reload history").trigger("click");await flushPromises()
    expect(wrapper.text()).toContain("No metadata revisions yet");expect(wrapper.text()).toContain("No metadata operations yet");expect(api.asset).toHaveBeenCalledTimes(2)
  })
  it("cancels loading and ignores a late account or item response",async()=>{
    const old=pending<unknown>();api.history.mockReturnValueOnce(old.promise).mockResolvedValue(response(noHistory))
    wrapper=mount(PrimaryMetadataHistoryPanel,{props:{itemId:10}});expect(wrapper.text()).toContain("Loading")
    const signal=api.history.mock.calls[0][1] as AbortSignal
    setToken("replacement-auth");await flushPromises();expect(signal.aborted).toBe(true)
    old.resolve(response(populated));await flushPromises();expect(wrapper.text()).not.toContain("Accepted synthetic title");expect(api.asset).toHaveBeenCalledTimes(2);expect(api.asset.mock.calls.every(call=>call[2]==="replacement-auth")).toBe(true)
    const delayed=pending<unknown>();api.history.mockReturnValueOnce(delayed.promise)
    await wrapper.setProps({itemId:11});await button("Cancel loading").trigger("click");expect(wrapper.text()).toContain("Loading cancelled")
    delayed.resolve(response(populated));await flushPromises();expect(wrapper.text()).not.toContain("Accepted synthetic title")
  })
  it("cancels an in-flight independent image and drops late bytes",async()=>{
    const delayed=pending<Blob|null>();api.history.mockResolvedValue(response(populated));api.asset.mockReturnValue(delayed.promise)
    wrapper=mount(PrimaryMetadataHistoryPanel,{props:{itemId:10}});await flushPromises()
    const signal=api.asset.mock.calls[0][3] as AbortSignal;await button("Cancel loading").trigger("click");expect(signal.aborted).toBe(true)
    delayed.resolve(new Blob(["synthetic"],{type:"image/png"}));await flushPromises();expect(create).not.toHaveBeenCalled();expect(wrapper.find("img").exists()).toBe(false)
  })
  it("labels missing and failed independent images from their real result contract",async()=>{
    api.history.mockResolvedValue(response({...populated,images:[...populated.images,{revision:2,kind:"backdrop",contentType:"image/jpeg",source:"fixture"}]}));api.asset.mockImplementation((_id,kind)=>kind==="poster"?Promise.resolve(null):Promise.reject(new Error("internal location")))
    wrapper=mount(PrimaryMetadataHistoryPanel,{props:{itemId:10}});await flushPromises()
    expect(wrapper.find('[data-primary-asset="poster"]').text()).toContain("No stored image");expect(wrapper.find('[data-primary-asset="backdrop"]').text()).toContain("Preview unavailable");expect(wrapper.text()).not.toContain("internal location")
  })
  it("keeps saved order separate from explicit draft changes and saves exact order",async()=>{
    const base={libraryId:1,revision:3,mode:"manual",language:"en",sources:["fixture"],sourceCatalog:[{source:"fixture",status:"configured"},{source:"spare",status:"unconfigured"}]}
    api.policy.mockResolvedValue(response(base));api.save.mockResolvedValue(response({}))
    wrapper=mount(PrimaryMetadataPanel,{props:{libraryId:1}});await flushPromises()
    await wrapper.find('button[aria-label="Add spare"]').trigger("click")
    await wrapper.find('button[aria-label="Move up spare"]').trigger("click")
    expect(wrapper.findAll("[data-primary-source]").map(x=>x.attributes("data-primary-source"))).toEqual(["spare","fixture"])
    expect(api.save).not.toHaveBeenCalled()
    await button("Save policy").trigger("click");await flushPromises()
    expect(api.save).toHaveBeenCalledWith(1,{...base,sources:["spare","fixture"]})
  })
  it("keeps unknown saved sources and prevents writes until explicitly corrected",async()=>{
    const base={libraryId:1,revision:3,mode:"manual",language:"en",sources:["missing","fixture"],sourceCatalog:[{source:"fixture",status:"configured"}]}
    api.policy.mockResolvedValue(response(base))
    wrapper=mount(PrimaryMetadataPanel,{props:{libraryId:1}});await flushPromises()
    expect(wrapper.find('[data-primary-source="missing"]').text()).toContain("Unknown source")
    expect(button("Save policy").attributes("disabled")).toBeDefined()
    expect(api.save).not.toHaveBeenCalled()
    await wrapper.find('button[aria-label="Remove missing"]').trigger("click")
    expect(button("Save policy").attributes("disabled")).toBeUndefined()
    expect(api.save).not.toHaveBeenCalled()
  })
  it("shows older server source order read-only with no guessed provider",async()=>{
    api.policy.mockResolvedValue(response({libraryId:1,revision:3,mode:"manual",language:"en",sources:["fixture"]}))
    wrapper=mount(PrimaryMetadataPanel,{props:{libraryId:1}});await flushPromises()
    expect(wrapper.text()).toContain("Existing priority is shown read-only")
    expect(wrapper.find('[data-primary-source="fixture"]').exists()).toBe(true)
    expect(wrapper.find('[data-primary-sources] button').exists()).toBe(false)
    expect(wrapper.find("input").attributes("disabled")).toBeDefined()
    expect(button("Save policy").attributes("disabled")).toBeDefined()
    expect(api.save).not.toHaveBeenCalled()
  })
  it("compares only current and candidate business fields and labels protected and unknown fields",async()=>{
    api.policy.mockResolvedValue(response({libraryId:1,revision:1,mode:"manual",sources:["fixture"],language:"en"}));api.sync.mockResolvedValue(response({targets:[],receipts:[]}))
    const data:PrimaryPreview={source:"fixture",operationId:"op",candidate:{id:"candidate",title:"Provider title",year:2024},current:{title:"Manual title",year:2020},protectedFields:["title"]}
    api.preview.mockResolvedValue(response(data))
    wrapper=mount(PrimaryMetadataPanel,{props:{itemId:10,libraryId:1}});await flushPromises();await button("Search and preview").trigger("click");await flushPromises()
    const title=wrapper.find('[data-primary-field="title"]');expect(title.text()).toContain("Manual title");expect(title.text()).toContain("Provider title");expect(title.text()).toContain("Protected")
    expect(wrapper.find('[data-primary-field="overview"]').text()).toContain("Not provided");expect(button("Apply candidate").exists()).toBe(true)
  })
})
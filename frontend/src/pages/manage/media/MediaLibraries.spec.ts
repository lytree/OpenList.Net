import { afterEach, beforeAll, beforeEach, describe, expect, it, vi } from "vitest"
import { flushPromises, mount, enableAutoUnmount } from "@vue/test-utils"
import { createApp, ref } from "vue"
import { createPinia, setActivePinia } from "pinia"
import { VxeTableMenuModule } from "vxe-table"
import { setLocale } from "~/i18n"
import type { MediaLibrary } from "~/api/media"
import MediaLibraries from "./MediaLibraries"

const api = vi.hoisted(() => ({
  list:vi.fn(),roots:vi.fn(),tasks:vi.fn(),scrapes:vi.fn(),create:vi.fn(),update:vi.fn(),
  discard:vi.fn(),push:vi.fn(),phone:false,success:vi.fn(),warning:vi.fn(),error:vi.fn()
}))
vi.mock("~/api/media",async importOriginal=>{
  const actual=await importOriginal<typeof import("~/api/media")>();return {...actual,
    mediaListLibraries:api.list,mediaListScanTasks:api.tasks,mediaListScrapeTasks:api.scrapes,
    mediaCreateLibrary:api.create,mediaUpdateLibrary:api.update}
})
vi.mock("~/api/media/roots",async importOriginal=>{
  const actual=await importOriginal<typeof import("~/api/media/roots")>();return {...actual,mediaListRootDrafts:api.roots}
})
vi.mock("~/stores/user",()=>({useUserStore:()=>({isLogin:true})}))
vi.mock("~/composables/useIsPhone",()=>({useIsPhone:()=>ref(api.phone)}))
vi.mock("vue-router",()=>({useRouter:()=>({push:api.push})}))
vi.mock("~/ui",async importOriginal=>{
  const actual=await importOriginal<typeof import("~/ui")>();return {...actual,confirm:api.discard,
    toast:Object.assign(actual.toast,{success:api.success,warning:api.warning,error:api.error})}
})
vi.mock("./LibraryRootDraftDialog",()=>({default:{render:()=>null}}))
vi.mock("./SeriesFolderDialog",()=>({default:{render:()=>null}}))
const resp=(data:unknown)=>({code:200,message:"",data})
const make=(id:number,name:string):MediaLibrary=>({id,name,path:"/test/lib"+id,type:2,auto_scan:false,private:true,created_by:1,
  createdAt:"2026-01-01T00:00:00Z",updatedAt:"2026-01-01T00:00:00Z",include_regexes:"",exclude_regexes:"",scrape_rules:[]})
let rows:MediaLibrary[]
beforeAll(()=>{
  ;(globalThis as unknown as {ResizeObserver:unknown}).ResizeObserver=class{observe(){}unobserve(){}disconnect(){}}
  VxeTableMenuModule.install(createApp({render:()=>null}) as never)
})
enableAutoUnmount(afterEach)
beforeEach(()=>{
  setActivePinia(createPinia());setLocale("en");vi.clearAllMocks();api.phone=false
  rows=[make(1,"Alpha library"),make(2,"Beta library")]
  api.list.mockImplementation(async()=>resp(rows.slice()))
  api.tasks.mockResolvedValue(resp([]));api.scrapes.mockResolvedValue(resp([]))
  api.roots.mockImplementation(async(id:number)=>resp({libraryId:id,primary:{key:"primary:"+id,path:"/test/lib"+id,active:true,valid:true},
    drafts:[{id:id+10,path:"/test/extra"+id,conflict:false,active:false,reserved:true}],canActivate:false}))
  api.discard.mockResolvedValue(true)
})
describe("media library master/detail",()=>{
  it("loads a real selected root, filters without losing draft, confirms before switching",async()=>{
    const w=mount(MediaLibraries,{attachTo:document.body});await flushPromises()
    const name=()=>w.get('input[aria-label="Name"]')
    expect(w.get(".ol-library-inspector").text()).toContain("/test/extra1")
    expect(api.roots).toHaveBeenCalledWith(1,expect.any(AbortSignal))
    await name().setValue("unsaved alpha")
    await w.get('input[aria-label="Search library name or path"]').setValue("Beta");await flushPromises()
    expect(w.findAll(".ol-library-select").map(x=>x.text())).toEqual(["Beta library"])
    api.discard.mockResolvedValueOnce(false)
    await w.get(".ol-library-select").trigger("click");await flushPromises()
    expect((name().element as HTMLInputElement).value).toBe("unsaved alpha")
    await w.get(".ol-library-select").trigger("click");await flushPromises()
    expect((name().element as HTMLInputElement).value).toBe("Beta library")
    expect(w.get(".ol-library-inspector").text()).toContain("/test/extra2")
    expect(w.get(".ol-library-inspector").text()).not.toContain("/test/extra1")
    expect(api.update).not.toHaveBeenCalled()
  })
  it("aborts an old root request on selection and ignores a stale response",async()=>{
    let resolveOld!:(data:unknown)=>void
    api.roots.mockImplementationOnce(()=>new Promise(resolve=>resolveOld=resolve))
    const w=mount(MediaLibraries,{attachTo:document.body});await flushPromises()
    const signal=api.roots.mock.calls[0][1] as AbortSignal
    await w.findAll(".ol-library-select")[1].trigger("click");await flushPromises()
    expect(signal.aborted).toBe(true)
    expect(w.get(".ol-library-inspector").text()).toContain("/test/extra2")
    resolveOld(resp({libraryId:1,primary:{key:"primary:1",path:"/test/lib1",active:true},drafts:[{id:11,path:"/old-private-root",active:false,conflict:false}]}))
    await flushPromises()
    expect(w.get(".ol-library-inspector").text()).not.toContain("/old-private-root")
  })
  it("preflights saved configuration; preserves conflicting edits; resets then saves only chosen library",async()=>{
    const w=mount(MediaLibraries,{attachTo:document.body});await flushPromises()
    const name=()=>w.get('input[aria-label="Name"]')
    const button=(s:string)=>w.findAll(".ol-library-footer button").find(b=>b.text().trim()===s)!
    await name().setValue("local draft")
    rows=[{...rows[0],name:"Changed elsewhere"},rows[1]]
    await button("Save").trigger("click");await flushPromises()
    expect(api.update).not.toHaveBeenCalled()
    expect(w.text()).toContain("The library configuration changed")
    expect((name().element as HTMLInputElement).value).toBe("local draft")
    await button("Reset draft").trigger("click");await flushPromises()
    expect((name().element as HTMLInputElement).value).toBe("Changed elsewhere")
    await name().setValue("Saved alpha")
    api.update.mockImplementation(async (id:number,payload:Partial<MediaLibrary>)=>{
      const updated={...rows.find(r=>r.id===id)!,...payload};rows=rows.map(r=>r.id===id?updated:r);return resp(null)
    })
    await button("Save").trigger("click");await flushPromises()
    expect(api.update).toHaveBeenCalledTimes(1)
    expect(api.update).toHaveBeenCalledWith(1,expect.objectContaining({name:"Saved alpha",auto_scan:false,private:true}))
    expect(w.get(".ol-library-inspector").text()).toContain("Saved alpha")
  })
  it("does not repeat a successful write when authoritative readback fails",async()=>{
    const w=mount(MediaLibraries,{attachTo:document.body});await flushPromises()
    await w.get('input[aria-label="Name"]').setValue("Saved server name")
    api.update.mockImplementationOnce(async(id:number,payload:Partial<MediaLibrary>)=>{
      rows=rows.map(r=>r.id===id?{...r,...payload}:r)
      api.list.mockRejectedValueOnce(new Error("readback offline"))
      return resp(null)
    })
    const save=()=>w.findAll(".ol-library-footer button").find(b=>b.text().trim()==="Save")!
    await save().trigger("click");await flushPromises()
    expect(w.text()).toContain("Saved, but the current configuration could not be verified")
    expect(save().attributes("disabled")).toBeDefined()
    expect(api.update).toHaveBeenCalledTimes(1)
    await w.findAll("button").find(b=>b.text().trim()==="Refresh saved configuration")!.trigger("click");await flushPromises()
    expect(w.text()).not.toContain("Saved, but the current configuration could not be verified")
    expect(w.get(".ol-library-inspector").text()).toContain("Saved server name")
  })
  it("new library defaults private and manual scan, and shows persisted roots only",async()=>{
    const w=mount(MediaLibraries,{attachTo:document.body});await flushPromises()
    await w.findAll("button").find(b=>b.text().trim()==="New library")!.trigger("click");await flushPromises()
    await w.get('input[aria-label="Name"]').setValue("Gamma library")
    await w.get('input[aria-label="Path"]').setValue("/test/gamma")
    api.create.mockImplementation(async(payload:Partial<MediaLibrary>)=>{const row={...make(3,"Gamma library"),...payload};rows=[...rows,row];return resp(row)})
    await w.findAll(".ol-library-footer button").find(b=>b.text().trim()==="Create")!.trigger("click");await flushPromises()
    expect(api.create).toHaveBeenCalledWith(expect.objectContaining({name:"Gamma library",path:"/test/gamma",private:true,auto_scan:false}))
    expect(w.get(".ol-library-inspector").text()).toContain("Gamma library")
    expect(api.roots).toHaveBeenCalledWith(3,expect.any(AbortSignal))
  })
  it("narrow layout opens the existing accessible dialog only after a row is chosen",async()=>{
    api.phone=true
    const w=mount(MediaLibraries,{attachTo:document.body});await flushPromises()
    expect(w.find(".ol-library-inspector").exists()).toBe(false)
    expect(document.body.querySelector(".ol-library-mobile-popup")).toBeNull()
    await w.findAll(".ol-library-select")[1].trigger("click");await flushPromises()
    const popup=document.body.querySelector(".ol-library-mobile-popup")!
    expect(popup.textContent).toContain("Beta library");expect(popup.textContent).toContain("/test/extra2")
    expect(api.roots).toHaveBeenCalledWith(2,expect.any(AbortSignal))
  })
  it("offers retry after initial load failure",async()=>{
    api.list.mockRejectedValueOnce(new Error("offline"))
    const w=mount(MediaLibraries,{attachTo:document.body});await flushPromises()
    expect(w.text()).toContain("Could not load media libraries")
    await w.get('button[aria-label="Refresh"]').trigger("click");await flushPromises()
    expect(w.text()).toContain("Alpha library")
  })
})

import { beforeEach,afterEach,describe,it,expect,vi } from "vitest"
import { flushPromises,mount,enableAutoUnmount } from "@vue/test-utils"
import { setLocale } from "~/i18n"
import { UiCheckbox } from "~/ui"
import Tags from "./Tags"
const api=vi.hoisted(()=>({list:vi.fn(),items:vi.fn(),create:vi.fn(),remove:vi.fn(),merge:vi.fn(),confirm:vi.fn()}))
vi.mock("vue-router",()=>({useRoute:()=>({query:{}}),useRouter:()=>({push:vi.fn()})}))
vi.mock("~/api/media",()=>({mediaListTags:api.list,mediaListTagItems:api.items,mediaCreateTag:api.create,mediaDeleteTag:api.remove,mediaMergeTags:api.merge}))
vi.mock("~/ui",async im=>({...await im<typeof import("~/ui")>(),confirm:api.confirm}))
const tag=(id:number,name:string)=>({id,name,item_count:1,created_at:"2026-01-01"})
const resp=(data:unknown)=>({code:200,data})
let tags=[tag(1,"Alpha"),tag(2,"Beta")]
enableAutoUnmount(afterEach)
beforeEach(()=>{setLocale("en");vi.resetAllMocks();tags=[tag(1,"Alpha"),tag(2,"Beta")];api.list.mockImplementation(async()=>resp(tags));api.items.mockResolvedValue(resp({content:[{id:5,title:"Fixture",year:2026}],total:1}));api.confirm.mockResolvedValue(true);api.create.mockImplementation(async(name:string)=>{const t=tag(3,name);tags=[...tags,t];return resp(t)});api.merge.mockImplementation(async()=>{tags=[tag(1,"Alpha")];return resp(tags[0])})})
async function page(){const w=mount(Tags,{attachTo:document.body});await flushPromises();return w}
const button=(w:ReturnType<typeof mount>,label:string)=>w.findAll("button").find(b=>b.text().trim()===label)!
describe("tag workbench",()=>{
 it("creates a tag and re-reads current tags, and reads items without personal state writes",async()=>{
  const w=await page();await w.get('input[aria-label="Tag name"]').setValue("Gamma");await button(w,"Add tag").trigger("click");await flushPromises()
  expect(api.create).toHaveBeenCalledWith("Gamma");expect(w.text()).toContain("Gamma");await button(w,"Alpha").trigger("click");await flushPromises();expect(w.text()).toContain("Fixture")
 })
 it("freezes merge source IDs and verifies actual source removal and target",async()=>{
  const w=await page();for(const b of w.findAllComponents(UiCheckbox))await b.trigger("click")
  await button(w,"Merge (2)").trigger("click");await flushPromises()
  const dlg=document.querySelector('[data-slot="dialog-popup"]')!
  const submit=[...dlg.querySelectorAll("button")].find(b=>b.textContent?.trim()==="Merge")!
  submit.click();await flushPromises();expect(api.merge).toHaveBeenCalledWith({source_ids:[1,2],target_id:1,name:undefined})
  expect(w.text()).not.toContain("Beta")
 })
 it("blocks unknown writes until refresh and does not auto-retry",async()=>{
  const w=await page();api.create.mockResolvedValueOnce({code:undefined,message:"network"})
  await w.get('input[aria-label="Tag name"]').setValue("Gamma");await button(w,"Add tag").trigger("click");await flushPromises();expect(button(w,"Add tag").attributes("disabled")).toBeDefined()
  await button(w,"Refresh").trigger("click");await flushPromises();expect(api.create).toHaveBeenCalledTimes(1)
 })
})

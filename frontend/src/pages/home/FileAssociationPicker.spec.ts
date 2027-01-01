import { afterEach, beforeEach, describe, expect, it } from "vitest"
import { flushPromises, mount } from "@vue/test-utils"
import { setLocale } from "~/i18n"
import type { MediaAssociationLink as Link } from "~/api/media/association"
import FileAssociationPicker from "./FileAssociationPicker"
const a: Link = {libraryId:1,itemId:2,fileId:3,path:"/fixture/a.mp4",title:"Work A",revision:4,hidden:false,missing:false}
const b: Link = {...a,libraryId:5,itemId:6,fileId:7,title:"Work B",revision:8,hidden:true}
let wrapper: ReturnType<typeof mount> | undefined
beforeEach(()=>setLocale("en"))
afterEach(()=>{wrapper?.unmount();wrapper=undefined})
const panel = () => document.querySelector('[data-testid="file-association-picker"]')!
const button = (label: string) => Array.from(panel().querySelectorAll("button")).find(x=>x.textContent?.trim()===label)!
describe("explicit association picker", () => {
  it("shows both ownership summaries and only emits the explicitly chosen row",async()=>{
    wrapper=mount(FileAssociationPicker,{attachTo:document.body,props:{links:[a,b],mode:"open",canDisplay:true}})
    await flushPromises()
    expect(panel().textContent).toContain("Library #1")
    expect(panel().textContent).toContain("Library #5")
    expect(wrapper.emitted("choose")).toBeUndefined()
    button("Show in media library").click(); await flushPromises()
    expect(wrapper.emitted("choose")).toEqual([[b]])
  })
  it("keeps open available but hides display action when not writable",async()=>{
    wrapper=mount(FileAssociationPicker,{attachTo:document.body,props:{links:[a,b],mode:"open",canDisplay:false}})
    await flushPromises()
    expect(button("Show in media library").disabled).toBe(true)
    button("Open work").click();await flushPromises()
    expect(wrapper.emitted("choose")).toEqual([[a]])
  })
  it("display mode chooses the exact visible library without auto-applying",async()=>{
    wrapper=mount(FileAssociationPicker,{attachTo:document.body,props:{links:[a,b],mode:"display",canDisplay:true}})
    await flushPromises()
    expect(wrapper.emitted("choose")).toBeUndefined()
    button("Hide in media library").click();await flushPromises()
    expect(wrapper.emitted("choose")).toEqual([[a]])
  })
})
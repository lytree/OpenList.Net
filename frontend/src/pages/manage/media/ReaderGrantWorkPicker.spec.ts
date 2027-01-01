import { afterEach, beforeEach, describe, expect, it, vi } from "vitest"
import { flushPromises, mount } from "@vue/test-utils"
import { setToken } from "~/api/client"
import { setLocale } from "~/i18n"
import { UiSelect } from "~/ui"
import ReaderGrantWorkPicker from "./ReaderGrantWorkPicker"

const api=vi.hoisted(()=>({works:vi.fn()}))
vi.mock("~/api/media/readerGrants",()=>({readReaderGrantWorks:(...a:unknown[])=>api.works(...a)}))
let wrapper:ReturnType<typeof mount>|undefined
beforeEach(()=>{setLocale("en");setToken("synthetic");vi.clearAllMocks()})
afterEach(()=>{wrapper?.unmount();wrapper=undefined;setToken(null)})
describe("reader grant admin work picker",()=>{
  it("is absent when the isolated gate denies",async()=>{
    api.works.mockResolvedValue({code:403,message:"closed"})
    wrapper=mount(ReaderGrantWorkPicker,{props:{onOpenWork:vi.fn()},attachTo:document.body})
    await flushPromises();expect(wrapper.text()).not.toContain("Reader permissions")
  })
  it("opens an explicit minimal work without any consumer grant request",async()=>{
    api.works.mockResolvedValue({code:200,message:"",data:{works:[{itemId:42,title:"Synthetic work"}],nextAfterId:null}})
    const opened=vi.fn();wrapper=mount(ReaderGrantWorkPicker,{props:{onOpenWork:opened},attachTo:document.body});await flushPromises()
    await wrapper.get("button").trigger("click");await flushPromises()
    const choose=[...document.querySelectorAll<HTMLButtonElement>("button")].find(b=>b.textContent?.trim()==="Open permissions")!
    expect(choose.disabled).toBe(true)
    wrapper.findComponent(UiSelect).vm.$emit("update:modelValue",42);await flushPromises();choose.click();await flushPromises()
    expect(opened).toHaveBeenCalledWith(42)
  })
})

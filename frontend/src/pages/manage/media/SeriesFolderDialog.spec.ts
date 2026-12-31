import { flushPromises, mount } from "@vue/test-utils"
import { expect, it, vi } from "vitest"
import { setLocale } from "~/i18n"
import SeriesFolderDialog from "./SeriesFolderDialog"

const api = vi.hoisted(() => ({ get: vi.fn(), post: vi.fn() }))
vi.mock("~/api/client", () => ({ http: api }))
vi.mock("~/api/fs", () => ({ fsDirs: vi.fn() }))

it("预览后修改目录必须重新预览，保存携带对应版本", async () => {
  setLocale("zh")
  vi.clearAllMocks()
  api.get.mockResolvedValueOnce({ code: 200, data: ["/TV/旧剧"] }).mockResolvedValue({code:200,data:["/TV/旧剧","/TV/新剧"]})
  api.post.mockResolvedValue({ code: 200, data: {
    total: 1, unnumbered: 0, version: "v1",
    rows: [{ path: "/TV/新剧/01.mp4", destination: "/TV/新剧", season: 1, episode: 1 }],
  } })
  const wrapper = mount(SeriesFolderDialog, { props: { id: 2, root: "/TV", name: "TV" }, attachTo: document.body })
  const click = async (label: string) => {
    const button = Array.from(document.querySelectorAll("button")).find(b => b.textContent?.trim() === label)
    expect(button).toBeDefined()
    button!.click()
    await flushPromises()
  }
  try {
    await flushPromises()
    await click("预览撤销")
    expect(api.post).toHaveBeenCalledWith("/media/manage/library/libraries/2/series-folders", { path: "/TV/旧剧", enabled: false })
    const input = document.querySelector("input")!
    input.value = "/TV/新剧"
    input.dispatchEvent(new Event("input", { bubbles: true }))
    await flushPromises()
    await click("预览归类")
    expect(document.body.textContent).toContain("S1E1")
    await click("归为一部剧")
    expect(api.post).toHaveBeenLastCalledWith("/media/manage/library/libraries/2/series-folders", { path: "/TV/新剧", enabled: true, version: "v1" })
    expect(wrapper.emitted("changed")).toHaveLength(1)
  } finally {
    wrapper.unmount()
  }
})

it("根归属变化后拒绝提交并清除过期预览", async () => {
  vi.clearAllMocks()
  setLocale("zh")
  api.get.mockResolvedValue({ code: 200, data: [] })
  api.post.mockResolvedValueOnce({ code: 200, data: {
    total: 1, unnumbered: 0, version: "before-root-change",
    rows: [{ path: "/TV/剧/01.mp4", destination: "/TV/剧", season: 1, episode: 1 }],
  } }).mockResolvedValueOnce({ code: 409, message: "root_conflict" })
  const wrapper = mount(SeriesFolderDialog, { props: { id: 2, root: "/TV", name: "TV" }, attachTo: document.body })
  const click = async (label: string) => {
    const button = Array.from(document.querySelectorAll("button")).find(b => b.textContent?.trim() === label)
    expect(button).toBeDefined()
    button!.click()
    await flushPromises()
  }
  try {
    await flushPromises()
    const input = document.querySelector("input")!
    input.value = "/TV/剧"
    input.dispatchEvent(new Event("input", { bubbles: true }))
    await flushPromises()
    await click("预览归类")
    expect(document.body.textContent).toContain("S1E1")
    await click("归为一部剧")
    expect(wrapper.emitted("changed")).toBeUndefined()
    expect(api.get).toHaveBeenCalledTimes(2)
    expect(document.body.textContent).not.toContain("S1E1")
    expect(Array.from(document.querySelectorAll("button")).some(b => b.textContent?.trim() === "预览归类")).toBe(true)
  } finally {
    wrapper.unmount()
  }
})

it("读回失败后不重复提交已确认的目录规则", async () => {
  vi.clearAllMocks()
  setLocale("en")
  api.get.mockResolvedValueOnce({code:200,data:[]}).mockResolvedValueOnce({code:500,message:"read lost"}).mockResolvedValue({code:200,data:["/TV/QA"]})
  api.post.mockResolvedValueOnce({code:200,data:{total:1,unnumbered:0,version:"bound",rows:[{path:"/TV/QA/01.mp4",destination:"/TV/QA"}]}}).mockResolvedValueOnce({code:200,data:{}})
  const w=mount(SeriesFolderDialog,{props:{id:2,root:"/TV",name:"TV"},attachTo:document.body})
  const click=async(label:string)=>{const b=Array.from(document.querySelectorAll("button")).find(b=>b.textContent?.trim()===label)!;expect(b).toBeDefined();b.click();await flushPromises()}
  try{
    await flushPromises()
    const input=document.querySelector("input")!;input.value="/TV/QA";input.dispatchEvent(new Event("input",{bubbles:true}));await flushPromises()
    await click("Preview grouping");await click("Group as one show")
    expect(document.body.textContent).toContain("write outcome is unverified")
    expect(api.post).toHaveBeenCalledTimes(2)
    await click("Refresh rules")
    expect(document.body.textContent).toContain("matches the requested state")
    expect(api.post).toHaveBeenCalledTimes(2)
  }finally{w.unmount()}
})
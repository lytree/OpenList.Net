import { expect, it, vi } from "vitest"
import { mount, flushPromises } from "@vue/test-utils"
import { ObjType, type FsGetData } from "~/api/types"
import PreviewHost from "./PreviewHost"

const { list, replace } = vi.hoisted(() => ({ list: vi.fn(), replace: vi.fn() }))
vi.mock("~/api/fs", () => ({ fsList: list }))
vi.mock("~/stores/settings", () => ({ useSettingsStore: () => ({ get: () => "", getBool: () => false }) }))
vi.mock("vue-router", () => ({ useRoute: () => ({ path: "/files", query: { preview: "image" } }), useRouter: () => ({ replace }) }))
vi.mock("~/utils/link", () => ({ rawLink: () => "/a.png", downloadLink: () => "/a.png" }))

it("单文件不显示目录切换面板", async () => {
  const obj = { name: "a.png", size: 1, type: ObjType.IMAGE } as FsGetData
  list.mockResolvedValue({ code: 200, data: { content: [obj] } })
  const wrapper = mount(PreviewHost, { props: { obj, path: "/dir/a.png" } })
  await flushPromises()
  expect(wrapper.find(".ol-directory-tools").exists()).toBe(false)
  expect(wrapper.find(".ol-directory-panel").exists()).toBe(false)
  wrapper.unmount()
  list.mockClear()
})

it("同目录混合文件不分页，排除目录，可切换与折叠", async ({ onTestFinished }) => {
  vi.stubGlobal("innerWidth", 1440)
  onTestFinished(() => { vi.unstubAllGlobals() })
  const obj = { name: "a.png", size: 1, type: ObjType.IMAGE, modified: "2026-01-01" } as FsGetData
  list.mockResolvedValue({ code: 200, data: { content: [obj, { name: "b.mp4", size: 2 }, { name: "c.txt", size: 3 }, { name: "sub", is_dir: true }] } })
  const wrapper = mount(PreviewHost, { props: { obj, path: "/dir/a.png" } })
  await flushPromises()
  expect(list).toHaveBeenCalledWith("/dir", "", 1, 0)
  const toggle = wrapper.get(".ol-directory-tools button")
  if (toggle.attributes("aria-expanded") === "false") await toggle.trigger("click")
  expect(wrapper.findAll(".ol-directory-list button")).toHaveLength(3)
  await wrapper.get(".ol-directory-filter button").trigger("click")
  expect(wrapper.findAll(".ol-directory-list button")[0]!.attributes("title")).toBe("c.txt")
  await wrapper.get(".ol-directory-filter input").setValue("MP4")
  expect(wrapper.findAll(".ol-directory-list button")).toHaveLength(1)
  expect(wrapper.get(".ol-directory-list button").attributes("title")).toBe("b.mp4")
  await wrapper.get(".ol-directory-filter input").setValue("")
  await wrapper.get(".ol-directory-filter button").trigger("click")
  expect(wrapper.get("[aria-current]").text()).toContain("a.png")
  const directory = wrapper.get(".ol-directory-list").element
  directory.scrollTop = 120
  await wrapper.setProps({ obj: { ...obj, name: "d.png" }, path: "/dir/d.png" })
  await flushPromises()
  expect(list).toHaveBeenCalledTimes(1)
  expect(wrapper.get(".ol-directory-list").element).toBe(directory)
  expect(directory.scrollTop).toBe(120)
  await wrapper.get('[title="c.txt"]').trigger("click")
  expect(replace).toHaveBeenCalledWith({ path: "/files", query: { path: "/dir/c.txt", preview: undefined } })
  await toggle.trigger("click")
  expect(wrapper.find(".ol-directory-list").exists()).toBe(false)
  vi.stubGlobal("innerWidth", 390)
  window.dispatchEvent(new Event("resize"))
  await flushPromises()
  if (toggle.attributes("aria-expanded") === "false") await toggle.trigger("click")
  await wrapper.get(".ol-directory-head button").trigger("click")
  expect(wrapper.find(".ol-directory-panel").exists()).toBe(false)
  await toggle.trigger("click")
  await wrapper.get('[title="c.txt"]').trigger("click")
  expect(wrapper.find(".ol-directory-panel").exists()).toBe(false)
  wrapper.unmount()
})

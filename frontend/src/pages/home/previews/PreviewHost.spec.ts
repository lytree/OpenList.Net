import { expect, it, vi } from "vitest"
import { mount, flushPromises } from "@vue/test-utils"
import { ObjType, type FsGetData } from "~/api/types"
import PreviewHost from "./PreviewHost"
import { t } from "~/i18n"

const { list, replace, confirmation } = vi.hoisted(() => ({ list: vi.fn(), replace: vi.fn(), confirmation: vi.fn() }))
vi.mock("~/ui", async (importOriginal) => ({ ...await importOriginal<typeof import("~/ui")>(), confirm: confirmation }))
vi.mock("~/api/fs", () => ({ fsList: list }))
vi.mock("~/stores/settings", () => ({ useSettingsStore: () => ({ get: () => "", getBool: () => false }) }))
vi.mock("vue-router", () => ({ useRoute: () => ({ path: "/files", query: { preview: "image" } }), useRouter: () => ({ replace }) }))
vi.mock("~/utils/link", () => ({ rawLink: () => "/a.png", downloadLink: () => "/a.png" }))
vi.mock("~/components/player/VideoJsStage", () => ({
  default: { name: "VideoJsStage", props: ["autoplay", "hasNext"], render: () => null },
}))

it("图片与视频共用固定按钮和旋转插槽；图片不轮播", async ({ onTestFinished }) => {
  await Promise.all([import("./ImagePreview"), import("./VideoPreview")])
  replace.mockClear()
  const obj = { name: "a.png", size: 1, type: ObjType.IMAGE } as FsGetData
  const video = { ...obj, name: "b.mp4", type: ObjType.VIDEO }
  list.mockResolvedValue({ code: 200, data: { content: [video, obj] } })
  const wrapper = mount(PreviewHost, { props: { obj, path: "/dir/a.png" } })
  onTestFinished(() => { wrapper.unmount(); vi.useRealTimers(); list.mockClear() })
  await flushPromises()
  const quick = wrapper.get(".ol-preview-quick").element
  const nav = wrapper.get(".ol-preview-actions").element
  const labels = () => wrapper.findAll(".ol-preview-quick button").map(b => b.attributes("aria-label"))
  const common = [t("media.rotate"), t("global.refresh"), t("home.preview.open_in_new_window"), t("home.toolbar.download"), t("home.preview.fullscreen")]
  expect(labels()).toEqual(common)
  expect(wrapper.find('input[type="number"]').exists()).toBe(false)
  vi.useFakeTimers()
  await wrapper.get(".ol-image-canvas").trigger("load")
  vi.advanceTimersByTime(60_000)
  expect(replace).not.toHaveBeenCalled()
  await wrapper.setProps({ obj: video, path: "/dir/b.mp4" }); await flushPromises()
  expect(wrapper.get(".ol-preview-quick").element).toBe(quick)
  expect(wrapper.get(".ol-preview-actions").element).toBe(nav)
  expect(labels()).toEqual(common)
  const stage = wrapper.getComponent({ name: "VideoJsStage" })
  expect(stage.props("autoplay")).toBe(false)
  await wrapper.get(".ol-preview-rotate button").trigger("click")
  await wrapper.setProps({ obj, path: "/dir/a.png" }); await flushPromises()
  expect(labels()).toEqual(common)
  await wrapper.get(".ol-preview-rotate button").trigger("click")
  expect(wrapper.get(".ol-image-canvas").attributes("style")).toContain("rotate(90deg)")
})
it("根目录仅单文件不显示目录切换面板", async () => {
  const obj = { name: "a.png", size: 1, type: ObjType.IMAGE } as FsGetData
  list.mockResolvedValue({ code: 200, data: { content: [obj] } })
  const wrapper = mount(PreviewHost, { props: { obj, path: "/a.png" } })
  await flushPromises()
  expect(wrapper.find(".ol-directory-tools").exists()).toBe(false)
  expect(wrapper.find(".ol-directory-panel").exists()).toBe(false)
  wrapper.unmount()
  list.mockClear()
})

it("同目录混合文件不分页，显示文件夹，可切换与折叠", async ({ onTestFinished }) => {
  vi.stubGlobal("innerWidth", 1440)
  onTestFinished(() => { vi.unstubAllGlobals() })
  const obj = { name: "a.png", size: 1, type: ObjType.IMAGE, modified: "2026-01-01" } as FsGetData
  list.mockResolvedValue({ code: 200, data: { content: [obj, { name: "b.mp4", size: 2 }, { name: "c.txt", size: 3 }, { name: "sub", is_dir: true }] } })
  const wrapper = mount(PreviewHost, { props: { obj, path: "/dir/a.png" } })
  await flushPromises()
  expect(list).toHaveBeenCalledWith("/dir", "", 1, 0)
  const toggle = wrapper.get(".ol-directory-tools button")
  if (toggle.attributes("aria-expanded") === "false") await toggle.trigger("click")
  expect(wrapper.findAll(".ol-directory-list button")).toHaveLength(4)
  await wrapper.get(".ol-directory-filter button").trigger("click")
  expect(wrapper.findAll(".ol-directory-list button").map(button => button.attributes("title"))).toEqual(["sub", "c.txt", "b.mp4", "a.png"])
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

const file = (name: string, type = ObjType.IMAGE) => ({ name, size: 1, type, is_dir: false }) as FsGetData
const folder = (name: string) => ({ ...file(name), is_dir: true })
const response = (content: FsGetData[]) => ({ code: 200, data: { content } })

it("单文件也可上一级，查看同级文件夹、下钻及返回根目录，不切换当前预览", async ({ onTestFinished }) => {
  vi.stubGlobal("innerWidth", 1440)
  list.mockReset(); replace.mockClear(); confirmation.mockReset()
  list.mockImplementation(async (path: string) => ({
    "/parent/chapter": response([file("a.png")]),
    "/parent": response([folder("chapter"), folder("other"), file("a.png")]),
    "/parent/other": response([file("other.png")]),
    "/": response([folder("parent")]),
  } as Record<string, unknown>)[path])
  const wrapper = mount(PreviewHost, { props: { obj: file("a.png"), path: "/parent/chapter/a.png", password: "pw" } })
  onTestFinished(() => { wrapper.unmount(); vi.unstubAllGlobals(); list.mockReset(); replace.mockClear() })
  await flushPromises()
  const toggle = wrapper.get(".ol-directory-tools button")
  if (toggle.attributes("aria-expanded") === "false") await toggle.trigger("click")
  const up = () => wrapper.get(".ol-directory-parent")
  expect(wrapper.get(".ol-directory-path").text()).toBe("/parent/chapter")
  await up().trigger("click"); await flushPromises()
  expect(list).toHaveBeenLastCalledWith("/parent", "pw", 1, 0)
  expect(wrapper.get(".ol-directory-path").text()).toBe("/parent")
  expect(wrapper.findAll(".ol-directory-list button")).toHaveLength(3)
  expect(wrapper.find("[aria-current=true]").exists()).toBe(false)
  expect(replace).not.toHaveBeenCalled()
  await wrapper.get(".ol-directory-list button[title=other]").trigger("click"); await flushPromises()
  expect(wrapper.get(".ol-directory-path").text()).toBe("/parent/other")
  await wrapper.get(".ol-directory-list button[title=\"other.png\"]").trigger("click")
  expect(replace).toHaveBeenLastCalledWith({ path: "/files", query: { path: "/parent/other/other.png", preview: undefined } })
  await up().trigger("click"); await flushPromises(); await up().trigger("click"); await flushPromises()
  expect(wrapper.get(".ol-directory-path").text()).toBe("/")
  expect(up().attributes("disabled")).toBeDefined()
  expect(confirmation).not.toHaveBeenCalled()
})

it("手动边界提示：否不加载目标或切换，是仅切换相邻同级目录并按自然顺序打开", async ({ onTestFinished }) => {
  vi.stubGlobal("innerWidth", 1440)
  list.mockReset(); replace.mockClear(); confirmation.mockReset()
  list.mockImplementation(async (path: string) => ({
    "/chapters/02": response([file("1.png"), file("2.png")]),
    "/chapters": response([folder("10"), folder("02"), folder("01"), file("03.png")]),
    "/chapters/10": response([file("10.png"), file("2.png"), folder("nested")]),
    "/chapters/01": response([file("10.png"), file("2.png")]),
  } as Record<string, unknown>)[path])
  const wrapper = mount(PreviewHost, { props: { obj: file("2.png"), path: "/chapters/02/2.png" } })
  onTestFinished(() => { wrapper.unmount(); vi.unstubAllGlobals(); list.mockReset(); confirmation.mockReset(); replace.mockClear() })
  await flushPromises()
  const step = (key: "prev" | "next") => wrapper.findAll(".ol-preview-actions button").find(b => b.text() === t("home.preview."+key))!
  confirmation.mockResolvedValueOnce(false)
  await step("next").trigger("click"); await flushPromises()
  expect(confirmation).toHaveBeenCalledTimes(1)
  expect(confirmation.mock.calls[0]![0].description).toContain("/chapters/10")
  expect(list.mock.calls.some(c => c[0] === "/chapters/10")).toBe(false)
  expect(replace).not.toHaveBeenCalled()
  confirmation.mockResolvedValueOnce(true)
  await step("next").trigger("click"); await flushPromises()
  expect(replace).toHaveBeenLastCalledWith({ path: "/files", query: { path: "/chapters/10/2.png", preview: "image" } })
  await wrapper.setProps({ obj: file("1.png"), path: "/chapters/02/1.png" }); await flushPromises()
  confirmation.mockResolvedValueOnce(true)
  await step("prev").trigger("click"); await flushPromises()
  expect(replace).toHaveBeenLastCalledWith({ path: "/files", query: { path: "/chapters/01/10.png", preview: "image" } })
  confirmation.mockClear(); replace.mockClear()
  await step("next").trigger("click"); await flushPromises()
  expect(confirmation).not.toHaveBeenCalled()
  expect(replace).toHaveBeenLastCalledWith({ path: "/files", query: { path: "/chapters/02/2.png", preview: "image" } })
})

it("上级请求迟到不覆盖根目录列表，失败可重试", async ({ onTestFinished }) => {
  vi.stubGlobal("innerWidth", 1440); list.mockReset(); replace.mockClear()
  let late!: (r: unknown) => void; let roots = 0
  list.mockImplementation((path: string) => {
    if (path === "/a/b") return Promise.resolve(response([file("x.png")]))
    if (path === "/a") return new Promise(resolve => { late = resolve })
    return Promise.resolve(++roots === 1 ? { code: 403, data: {} } : response([folder("a")]))
  })
  const wrapper = mount(PreviewHost, { props: { obj: file("x.png"), path: "/a/b/x.png" } })
  onTestFinished(() => { wrapper.unmount(); vi.unstubAllGlobals(); list.mockReset() })
  await flushPromises()
  if (wrapper.get(".ol-directory-tools button").attributes("aria-expanded") === "false") await wrapper.get(".ol-directory-tools button").trigger("click")
  await wrapper.get(".ol-directory-parent").trigger("click"); await flushPromises()
  await wrapper.get(".ol-directory-parent").trigger("click"); await flushPromises()
  expect(wrapper.get(".ol-directory-path").text()).toBe("/")
  expect(wrapper.find(".ol-directory-retry").exists()).toBe(true)
  late(response([folder("stale")])); await flushPromises()
  expect(wrapper.find("[title=stale]").exists()).toBe(false)
  await wrapper.get(".ol-directory-retry").trigger("click"); await flushPromises()
  expect(wrapper.find(".ol-directory-list button[title=a]").exists()).toBe(true)
  expect(replace).not.toHaveBeenCalled()
})

it("普通文件上一个、下一个与 PDF 内部翻页独立，目录边界禁用", async ({ onTestFinished }) => {
  const obj = { name: "b.bin", size: 1, type: ObjType.UNKNOWN } as FsGetData
  const first = { ...obj, name: "a.bin" }, last = { ...obj, name: "c.bin" }
  replace.mockClear()
  list.mockResolvedValue({ code: 200, data: { content: [last, obj, { name: "sub", is_dir: true }, first] } })
  const wrapper = mount(PreviewHost, { props: { obj, path: "/dir/b.bin" } })
  onTestFinished(() => { wrapper.unmount(); list.mockClear(); replace.mockClear() })
  await flushPromises()
  const prev = () => wrapper.get('[aria-label="' + t("home.preview.prev") + '"]')
  const next = () => wrapper.get('[aria-label="' + t("home.preview.next") + '"]')
  expect(wrapper.get(".ol-preview-position").text()).toBe("2 / 3")
  await prev().trigger("click")
  expect(replace).toHaveBeenLastCalledWith({ path: "/files", query: { path: "/dir/a.bin", preview: undefined } })
  await wrapper.setProps({ obj: last, path: "/dir/c.bin" })
  await flushPromises()
  expect(next().attributes("disabled")).toBeDefined()
  expect(prev().attributes("disabled")).toBeUndefined()
})

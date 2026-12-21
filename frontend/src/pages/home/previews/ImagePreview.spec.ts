import { afterEach, describe, expect, it, vi } from "vitest"
import { nextTick } from "vue"
import { mount, type VueWrapper } from "@vue/test-utils"
import { ObjType, type FsGetData, type Obj } from "~/api/types"
import ImagePreview from "~/pages/home/previews/ImagePreview"

/**
 * 图片预览的「上一张 / 下一张」契约。
 *
 * 播放列表由宿主注入（同目录图片），组件只负责按 index 回调 `playlistPlay`，
 * 路径拼接与保持预览器都在宿主里做 —— 这里守的是「点按钮回的下标对不对」，
 * 以及列表里找不到当前文件时不冒出一堆无效按钮。
 *
 * 键盘快捷键（←/→ 切图、+/- 缩放、0 复位、r/R 旋转）也在这里守：
 * 它们挂在 window 上，必须随组件卸载一起摘掉，输入态与弹窗里则要让位。
 */

function image(name: string): Obj {
  return {
    name,
    size: 1024,
    is_dir: false,
    created: "2026-01-01T00:00:00Z",
    modified: "2026-01-01T00:00:00Z",
    thumb: "",
    type: ObjType.IMAGE,
  }
}

function fsGet(name: string): FsGetData {
  return { ...image(name), raw_url: `/p/${name}`, readme: "", header: "", provider: "", related: [] }
}

const playlist = [image("a.png"), image("b.png"), image("c.png")]

let wrappers: VueWrapper[] = []

function mountPreview(props: Record<string, unknown> = {}) {
  const wrapper = mount(ImagePreview, {
    props: { obj: fsGet("b.png"), src: "/p/b.png", playlist, ...props },
  })
  wrappers.push(wrapper)
  return wrapper
}

afterEach(() => {
  // window 上的 keydown 随卸载摘掉，避免给后续用例留下串台的监听
  for (const wrapper of wrappers) wrapper.unmount()
  wrappers = []
})

/** 工具栏第二组按钮就是切图组（第一组是缩放/旋转/复位）；工具栏用 UiSpace 分组。 */
function toolbarGroups(wrapper: ReturnType<typeof mountPreview>) {
  return wrapper.findAll(".ol-preview-toolbar .ui-space")
}

function navButtons(wrapper: ReturnType<typeof mountPreview>) {
  return toolbarGroups(wrapper)[1]!.findAll("button")
}

describe("ImagePreview", () => {
  it("图片加载后按自定义秒数轮播，暂停后继续剩余时间", async ({ onTestFinished }) => {
    vi.useFakeTimers()
    onTestFinished(() => {
      vi.useRealTimers()
      localStorage.removeItem("preview.slideSeconds")
    })
    const playlistPlay = vi.fn()
    const wrapper = mountPreview({ playing: true, playlistPlay })
    const input = wrapper.get('input[type="number"]')
    await input.setValue("3")
    await input.trigger("change")
    expect(localStorage.getItem("preview.slideSeconds")).toBe("3")
    vi.advanceTimersByTime(5000)
    expect(playlistPlay).not.toHaveBeenCalled()
    await wrapper.get("img").trigger("load")
    vi.advanceTimersByTime(1000)
    await wrapper.setProps({ playing: false })
    vi.advanceTimersByTime(5000)
    await wrapper.setProps({ playing: true })
    vi.advanceTimersByTime(1999)
    expect(playlistPlay).not.toHaveBeenCalled()
    vi.advanceTimersByTime(1)
    expect(playlistPlay).toHaveBeenCalledWith(2)
  })

  it("下一张按列表下标回调，结尾回卷到第一张", async () => {
    const calls: number[] = []
    const wrapper = mountPreview({ playlistPlay: (index: number) => calls.push(index) })

    await navButtons(wrapper)[1]!.trigger("click")
    expect(calls).toEqual([2])

    // 当前是最后一张时再点下一张，回到第一张
    await wrapper.setProps({ obj: fsGet("c.png") })
    await navButtons(wrapper)[1]!.trigger("click")
    expect(calls).toEqual([2, 0])
  })

  it("上一张按列表下标回调，第一张回卷到最后一张", async () => {
    const calls: number[] = []
    const wrapper = mountPreview({ playlistPlay: (index: number) => calls.push(index) })

    await navButtons(wrapper)[0]!.trigger("click")
    expect(calls).toEqual([0])

    await wrapper.setProps({ obj: fsGet("a.png") })
    await navButtons(wrapper)[0]!.trigger("click")
    expect(calls).toEqual([0, 2])
  })

  it("显示当前位置", () => {
    const wrapper = mountPreview()
    expect(wrapper.text()).toContain("2 / 3")
  })

  it("播放列表只有一张（或没有当前文件）时不渲染切图按钮", () => {
    const single = mountPreview({ obj: fsGet("b.png"), playlist: [image("b.png")] })
    expect(toolbarGroups(single)).toHaveLength(1)

    const missing = mountPreview({ obj: fsGet("d.png") })
    expect(toolbarGroups(missing)).toHaveLength(1)
  })
})

describe("ImagePreview 键盘快捷键", () => {
  /** 快捷键监听挂在 window 上，直接在 window 上派发。 */
  function press(key: string) {
    window.dispatchEvent(new KeyboardEvent("keydown", { key }))
  }

  it("←/→ 按列表下标切上一张 / 下一张", () => {
    const calls: number[] = []
    mountPreview({ playlistPlay: (index: number) => calls.push(index) })

    press("ArrowRight")
    press("ArrowLeft")
    expect(calls).toEqual([2, 0])
  })

  it("+/- 缩放，0 复位", async () => {
    const wrapper = mountPreview()

    press("=")
    await nextTick()
    expect(wrapper.text()).toContain("120%")

    press("-")
    await nextTick()
    expect(wrapper.text()).toContain("100%")

    press("+")
    press("+")
    await nextTick()
    expect(wrapper.text()).toContain("144%")

    press("0")
    await nextTick()
    expect(wrapper.text()).toContain("100%")
  })

  it("r 顺时针旋转，R 逆时针转回来", async () => {
    const wrapper = mountPreview()

    press("r")
    await nextTick()
    expect(wrapper.find(".ol-image-canvas").attributes("style")).toContain("rotate(90deg)")

    press("R")
    await nextTick()
    expect(wrapper.find(".ol-image-canvas").attributes("style")).toContain("rotate(0deg)")
  })

  it("输入框里与弹窗打开时让位", () => {
    const calls: number[] = []
    mountPreview({ playlistPlay: (index: number) => calls.push(index) })

    const input = document.createElement("input")
    document.body.appendChild(input)
    // 事件从输入框冒泡到 window：光标移动不能顺手切图
    input.dispatchEvent(new KeyboardEvent("keydown", { key: "ArrowRight", bubbles: true }))
    expect(calls).toEqual([])
    input.remove()

    const dialog = document.createElement("div")
    dialog.className = "ui-dialog__popup"
    document.body.appendChild(dialog)
    press("ArrowRight")
    expect(calls).toEqual([])
    dialog.remove()
  })

  it("只有一张图时不切图", () => {
    const calls: number[] = []
    mountPreview({
      obj: fsGet("b.png"),
      playlist: [image("b.png")],
      playlistPlay: (index: number) => calls.push(index),
    })

    press("ArrowRight")
    expect(calls).toEqual([])
  })
})

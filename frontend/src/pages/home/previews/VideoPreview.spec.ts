// @vitest-environment jsdom
import { afterEach, describe, expect, it, vi } from "vitest"
import { mount, type VueWrapper } from "@vue/test-utils"
import { ObjType, type FsGetData, type Obj } from "~/api/types"
import { setLocale } from "~/i18n"
import VideoPreview from "~/pages/home/previews/VideoPreview"

/**
 * 视频预览的两条契约：
 *
 * 1. **播放列表是竖向列表**：每行按列表下标回调 `playlistPlay`，当前集有 `is-active` 标记
 *    （旧实现是一排标签，集数一多就折行，也看不出当前第几集）；
 * 2. **剧院模式是受控的**：状态在宿主（`PreviewHost`），组件只 `emit("theaterChange")`，
 *    并在 `theater` 为真时渲染铺满视口的排布与退出按钮 —— Esc 也要能退出。
 *
 * Video.js 会接管 `<video>` 并依赖真实布局，这里整块桩掉，只测本组件的排布与事件。
 */

vi.mock("vue-router", () => ({
  useRoute: () => ({ path: "/d/media", query: {} }),
  useRouter: () => ({ replace: vi.fn() }),
}))

vi.mock("~/stores/settings", () => ({
  useSettingsStore: () => ({ getBool: () => false, get: () => "" }),
}))

vi.mock("~/components/player/VideoJsStage", () => ({
  default: {
    name: "VideoJsStage",
    props: ["src", "autoplay", "filePath", "theater", "shortcutsGlobal", "hasPrev", "hasNext"],
    render: () => null,
  },
}))

function video(name: string, size = 1024): Obj {
  return {
    name,
    size,
    is_dir: false,
    created: "2026-01-01T00:00:00Z",
    modified: "2026-01-01T00:00:00Z",
    thumb: "",
    type: ObjType.VIDEO,
  }
}

function fsGet(name: string): FsGetData {
  return { ...video(name), raw_url: `/p/${name}`, readme: "", header: "", provider: "", related: [] }
}

const playlist = [video("01.mp4"), video("02.mp4"), video("03.mp4")]

let wrapper: VueWrapper | null = null

function mountPreview(props: Record<string, unknown> = {}) {
  vi.stubGlobal("innerWidth", 1280)
  wrapper = mount(VideoPreview, {
    props: { obj: fsGet("02.mp4"), src: "/p/02.mp4", path: "/d/media/02.mp4", playlist, ...props },
  })
  return wrapper
}

afterEach(() => {
  vi.unstubAllGlobals()
  wrapper?.unmount()
  wrapper = null
  document.body.classList.remove("ol-theater-lock")
})

describe("VideoPreview 播放列表", () => {
  it("渲染成竖列表：序号、文件名齐全，当前集高亮", () => {
    setLocale("zh")
    const preview = mountPreview()
    const rows = preview.findAll(".ol-player-episode")

    expect(rows).toHaveLength(3)
    expect(rows[0]!.text()).toContain("01")
    expect(rows[0]!.text()).toContain("01.mp4")
    expect(rows[1]!.classes()).toContain("is-active")
    expect(rows[0]!.classes()).not.toContain("is-active")
    // 右栏网格只在确实存在播放列表时启用，单文件不会留下空的侧栏轨道
    expect(preview.find(".ol-mediaplayer").classes()).toContain("has-episodes")
  })

  it("点列表行按列表下标回调宿主，不自己拼路径", async () => {
    const calls: number[] = []
    const preview = mountPreview({ playlistPlay: (index: number) => calls.push(index) })

    await preview.findAll(".ol-player-episode")[2]!.trigger("click")
    expect(calls).toEqual([2])
  })

  it("只有一张时不渲染列表", () => {
    const preview = mountPreview({ playlist: [video("only.mp4")], obj: fsGet("only.mp4") })
    expect(preview.find(".ol-player-episodes").exists()).toBe(false)
    expect(preview.find(".ol-mediaplayer").classes()).not.toContain("has-episodes")
  })
})

describe("VideoPreview 切集起播", () => {
  const stageOf = (preview: VueWrapper) => preview.findComponent({ name: "VideoJsStage" })

  it("设置关闭时初始挂载不自动播放", () => {
    const preview = mountPreview()
    expect(stageOf(preview).props("autoplay")).toBe(false)
  })

  it("切集后即使 video_autoplay 关闭，新挂载的预览也起播（跨重挂保留意图）", async () => {
    // 宿主切文件时会先卸载旧预览（文件列表进入 loading），起播意图要跟着新实例走
    const first = mountPreview()
    await first.findAll(".ol-player-episode")[0]!.trigger("click")
    first.unmount()
    wrapper = null

    const next = mountPreview({
      obj: fsGet("01.mp4"),
      src: "/p/01.mp4",
      path: "/d/media/01.mp4",
    })
    expect(stageOf(next).props("autoplay")).toBe(true)

    // 一次性消费：之后打开别的文件不会莫名自动播放
    next.unmount()
    wrapper = null
    const unrelated = mountPreview({ obj: fsGet("other.mp4"), src: "/p/other.mp4", path: "/d/media/other.mp4" })
    expect(stageOf(unrelated).props("autoplay")).toBe(false)
  })
})

describe("VideoPreview 剧院模式", () => {
  it("开启时铺满视口并给出标题与退出按钮", () => {
    const preview = mountPreview({ theater: true })

    expect(preview.find(".ol-mediaplayer").classes()).toContain("is-theater")
    expect(preview.find(".ol-mediaplayer-title").text()).toContain("02.mp4")
    // 铺满视口后背景不能跟着滚动
    expect(document.body.classList.contains("ol-theater-lock")).toBe(true)
  })

  it("工具条的剧院按钮把「开」请求交给宿主", async () => {
    const preview = mountPreview({ theater: false })
    // 剧院按钮带原生 title，包了一层 span（移植自模板里「title 不能挂组件」的写法）
    const button = preview.find(".ol-theater-toggle button")

    await button.trigger("click")
    expect(preview.emitted("theaterChange")).toEqual([[true]])
  })

  it("关闭按钮与 Esc 都发出「关」的请求", async () => {
    const first = mountPreview({ theater: true })
    await first.find(".ol-theater-toggle button").trigger("click")
    expect(first.emitted("theaterChange")).toEqual([[false]])
    first.unmount()
    wrapper = null

    // Esc 只在剧院模式里生效；宿主还没写回状态时，本地开关已经关了，不该重复发请求
    const second = mountPreview({ theater: true })
    window.dispatchEvent(new KeyboardEvent("keydown", { key: "Escape" }))
    expect(second.emitted("theaterChange")).toEqual([[false]])

    window.dispatchEvent(new KeyboardEvent("keydown", { key: "Escape" }))
    expect(second.emitted("theaterChange")).toEqual([[false]])
  })
})

it("视频结束不自动访问同目录下一文件，手动下一项仍可用", async () => {
  const calls: number[] = []
  const preview = mountPreview({ playlistPlay: (index: number) => calls.push(index) })
  const stage = preview.getComponent({ name: "VideoJsStage" })
  stage.vm.$emit("ended")
  expect(calls).toEqual([])
  stage.vm.$emit("next")
  expect(calls).toEqual([2])
})

vi.mock("~/api/media", async importOriginal => ({
  ...await importOriginal<typeof import("~/api/media")>(),
  mediaLocatePlayback: vi.fn(async () => ({ code: 200, data: null })),
  mediaReportWatch: vi.fn(),
  mediaUpdateState: vi.fn(),
}))

it("未定位文件只在本机恢复，播完清除，不上报", async () => {
  const api = await import("~/api/media")
  const { flushPromises } = await import("@vue/test-utils")
  localStorage.clear()
  const first = mountPreview()
  await flushPromises()
  const player = first.findComponent({ name: "MediaPlayer" })
  player.vm.$emit("progress",1122,2000)
  player.vm.$emit("paused",1122)
  expect(api.mediaLocatePlayback).toHaveBeenCalled()
  expect(JSON.stringify(localStorage)).toContain("1122")
  first.unmount()
  const next = mountPreview()
  await flushPromises()
  await vi.waitFor(() => expect(next.text()).toContain("18:42"))
  next.findComponent({ name: "MediaPlayer" }).vm.$emit("completed")
  next.unmount()
  const end = mountPreview()
  await flushPromises()
  expect(end.html()).not.toContain("18:42")
  expect(api.mediaReportWatch).not.toHaveBeenCalled()
  expect(api.mediaUpdateState).not.toHaveBeenCalled()
})

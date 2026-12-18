// @vitest-environment jsdom
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest"
import { enableAutoUnmount, mount } from "@vue/test-utils"
import MediaPlayer from "./MediaPlayer"

vi.mock("~/components/player/VideoJsStage", () => ({
  default: { name: "VideoJsStage", render: () => null },
}))

enableAutoUnmount(afterEach)
beforeEach(() => {
  vi.stubGlobal("innerWidth", 1440)
  localStorage.removeItem("media.panel.folded")
})
afterEach(() => vi.unstubAllGlobals())

const props = {
  src: "/video.webm", itemId: 12, filePath: "/b.mp4",
  episodes: ["a", "b"].map(name => ({ name, path: "/" + name + ".mp4", size: 1024 })),
  queueItems: [{ id: 12, name: "Alpha" }, { id: 31, name: "Bravo" }],
}

describe("共享播放器侧栏", () => {
  it("单文件作品也能从片单切换，倒序后仍按作品 id 导航", async () => {
    const player = mount(MediaPlayer, { props: { ...props, episodes: props.episodes.slice(1) } })
    expect(player.get('[aria-current="true"]').text()).toContain("Alpha")
    await player.get(".ol-episode-tools button").trigger("click")
    await player.get(".ol-player-episode").trigger("click")
    expect(player.emitted("queueItem")).toEqual([[31]])
    expect(player.emitted("episode")).toBeUndefined()
  })

  it("片单和文件搜索分开，切集发送原始路径，换作品回到片单", async () => {
    const player = mount(MediaPlayer, { props })
    await player.get('input[type="search"]').setValue("missing")
    expect(player.find(".ol-list-empty").exists()).toBe(true)
    await player.findAll(".ol-player-list-tabs button")[1]!.trigger("click")
    expect(player.get('[aria-current="true"]').text()).toContain("b")
    await player.get(".ol-player-episode").trigger("click")
    expect(player.emitted("episode")).toEqual([["/a.mp4"]])
    await player.setProps({ itemId: 31 })
    expect(player.get('[aria-current="true"]').text()).toContain("Bravo")
  })

  it("窄屏默认折叠，选中后收起，不改变桌面偏好", async () => {
    vi.stubGlobal("innerWidth", 390)
    const player = mount(MediaPlayer, { props })
    const toggle = player.get("button.ol-player-action[aria-expanded]")
    expect(toggle.attributes("aria-expanded")).toBe("false")
    await toggle.trigger("click")
    await player.findAll(".ol-player-episode")[1]!.trigger("click")
    expect(player.emitted("queueItem")).toEqual([[31]])
    expect(toggle.attributes("aria-expanded")).toBe("false")
    expect(localStorage.getItem("media.panel.folded")).toBeNull()
  })
})

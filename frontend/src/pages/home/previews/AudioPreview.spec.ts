// @vitest-environment jsdom
import { mount } from "@vue/test-utils"
import { afterEach, expect, it, vi } from "vitest"
import { ObjType, type FsGetData } from "~/api/types"
import AudioPreview from "./AudioPreview"
vi.mock("~/stores/settings", () => ({ useSettingsStore: () => ({ getBool: () => true }) }))
afterEach(() => vi.restoreAllMocks())
it("启用文件打开即播放也不会在音乐播完时自动切到下一首", async () => {
  const obj = { name:"a.mp3", size:1, type:ObjType.AUDIO } as FsGetData
  const wrapper = mount(AudioPreview, { props: { obj, src:"/a.mp3", trackIndex:0, trackCount:2 } })
  await wrapper.get("audio").trigger("ended")
  expect(wrapper.emitted("trackChange")).toBeUndefined()
  await wrapper.findAll(".ol-audio-tracks button")[1]!.trigger("click")
  expect(wrapper.emitted("trackChange")).toEqual([[1]])
  wrapper.unmount()
})

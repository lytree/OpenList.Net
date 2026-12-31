import { flushPromises, mount } from "@vue/test-utils"
import { expect, it, vi } from "vitest"
import { t } from "~/i18n"
import Playlists from "./Playlists"
import PlaylistDetail from "./PlaylistDetail"

vi.mock("vue-router", () => ({ useRouter: () => ({}), useRoute: () => ({ params: { id: "1" } }) }))
vi.mock("~/stores/settings", () => ({ useSettingsStore: () => ({ get: () => "" }) }))
vi.mock("~/stores/user", () => ({ useUserStore: () => ({ isLogin: false }) }))
vi.mock("~/components/player/useMediaTracks", async importOriginal => ({ ...await importOriginal<typeof import("~/components/player/useMediaTracks")>(), useMediaTracks: () => ({}) }))
vi.mock("~/components/player/usePlaybackController", () => ({ usePlaybackController: () => ({}) }))
vi.mock("./MediaPlayer", () => ({ default: { render: () => null } }))
vi.mock("~/api/media", () => ({
  mediaListPlaylists: async () => ({ code: 200, data: [10, 2, 1].map(id => ({
    id, name: `列表${id === 10 ? "十" : id === 2 ? "二" : "一"}`, item_count: 0, preview_items: [], updated_at: "2026-01-01",
  })) }),
  mediaGetPlaylist: async () => ({ code: 200, data: {
    id: 1, name: "列表一", items: ["第十集", "第2集", "第一集"].map((title, id) => ({ id: id + 1, title })),
  } }),
  mediaBatchStates: async () => ({ code: 200, data: [] }),
}))

it("播放列表总览按名称自然排序", async ({ onTestFinished }) => {
  const wrapper = mount(Playlists)
  onTestFinished(() => wrapper.unmount())
  await flushPromises()
  expect(wrapper.findAll(".ol-media-playlist-name").map(row => row.text())).toEqual(["列表一", "列表二", "列表十"])
})

it("详情按标题自然排序后可恢复手动队列", async ({ onTestFinished }) => {
  const wrapper = mount(PlaylistDetail)
  onTestFinished(() => wrapper.unmount())
  await flushPromises()
  const titles = () => wrapper.findAll(".ol-media-queue-title").map(row => row.text())
  const click = (text: string) => wrapper.findAll("button").find(button => button.text() === text)!.trigger("click")
  expect(titles()).toEqual(["第一集", "第2集", "第十集"])
  await click(t("media.playlist_saved_order"))
  expect(titles()).toEqual(["第十集", "第2集", "第一集"])
  await click(t("media.playlist_sort_title"))
  expect(titles()).toEqual(["第一集", "第2集", "第十集"])
})

import { describe, expect, it, beforeEach, vi } from "vitest"
import { flushPromises, mount } from "@vue/test-utils"
import { createPinia, setActivePinia } from "pinia"
import { setLocale, t } from "~/i18n"
import Follow from "./Follow"

const mock = vi.hoisted(() => ({
  push: vi.fn(),
  user: { isLogin: true },
  followFeed: vi.fn(async () => ({ code: 200, data: { content: [], total: 0 } })),
  followed: vi.fn(async () => ({ code: 200, data: [] })),
  rssList: vi.fn(),
}))
vi.mock("vue-router", () => ({ useRouter: () => ({ push: mock.push }) }))
vi.mock("~/stores/user", () => ({ useUserStore: () => mock.user }))
vi.mock("~/api/media", async (importOriginal) => {
  const actual = await importOriginal<typeof import("~/api/media")>()
  return { ...actual, mediaFollowFeed: mock.followFeed, mediaListFollowed: mock.followed, mediaListRssSubscriptions: mock.rssList }
})

describe("media follow RSS navigation", () => {
  beforeEach(() => {
    vi.clearAllMocks()
    setActivePinia(createPinia())
    setLocale("zh")
    mock.user.isLogin = true
  })

  it("logged in user navigates to the separate administrator page without mounting RSS configuration", async () => {
    const wrapper = mount(Follow, { global: { stubs: { PersonAvatar: true, FilePager: true } } })
    await flushPromises()
    const rss = wrapper.findAll("button").find(b => b.text() === t("media.rss_tab"))
    expect(rss).toBeDefined()
    await rss!.trigger("click")
    expect(mock.push).toHaveBeenCalledWith({ name: "manage-media-rss" })
    expect(wrapper.find(".ol-rss").exists()).toBe(false)
    expect(mock.rssList).not.toHaveBeenCalled()
    wrapper.unmount()
  })

  it("guest cannot see the admin RSS shortcut or mount RSS management", async () => {
    mock.user.isLogin = false
    const wrapper = mount(Follow, { global: { stubs: { PersonAvatar: true, FilePager: true } } })
    await flushPromises()
    expect(wrapper.findAll("button").some(b => b.text() === t("media.rss_tab"))).toBe(false)
    expect(wrapper.find(".ol-rss").exists()).toBe(false)
    expect(mock.rssList).not.toHaveBeenCalled()
    wrapper.unmount()
  })
})

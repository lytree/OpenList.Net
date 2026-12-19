import { beforeEach, describe, expect, it, vi } from "vitest"
import { mount } from "@vue/test-utils"
import { createPinia, setActivePinia } from "pinia"
import { MediaLibraryType, MediaItemStatus, type MediaItem } from "~/api/media"
import { setLocale } from "~/i18n"
import MediaHomePage from "~/pages/media/Home"

/**
 * 媒体首页各 section 的「查看全部 →」入口。
 *
 * 去向分两类：**按用户的两段**（继续观看 → 观看历史页）与**发现型的两段**
 * （收藏 → `state=favorite`、最近入库 → `sort=created`，都下钻到媒体库页并预置筛选）。
 * 这条契约一旦错，用户点「查看全部」看到的是未筛选的全量列表，等于入口失效。
 * 空 section 本来就不渲染，因此也不该留下一个点了没用的链接。
 *
 * 「想看」只对登录用户渲染，这里的 pinia 是干净实例（未登录），所以只有三段。
 */

/** 首页聚合的假数据（每个测试按需替换）。 */
const state = vi.hoisted(() => ({
  code: 200,
  home: {
    recently_added: [] as unknown[],
    continue_watching: [] as unknown[],
    recently_favorited: [] as unknown[],
  },
}))

/** `useRouter().push` 的桩，用来断言跳转目标与查询参数。 */
const push = vi.hoisted(() => vi.fn())

vi.mock("vue-router", () => ({
  useRouter: () => ({ push }),
  useRoute: () => ({ name: "media", query: {} }),
}))

vi.mock("~/api/media", async (importOriginal) => {
  const actual = await importOriginal<typeof import("~/api/media")>()
  return {
    ...actual,
    mediaHome: async () => ({ code: state.code, message: "success", data: state.home }),
    mediaBatchStates: async () => ({ code: 200, message: "success", data: [] }),
    mediaUpdateState: async () => ({ code: 200, message: "success", data: {} }),
    mediaImageLink: () => "about:blank",
  }
})

function item(id: number, title: string): MediaItem {
  return {
    id,
    library_id: 1,
    type: MediaLibraryType.Movie,
    title,
    status: MediaItemStatus.Matched,
    directory_path: `/movies/${title}`,
    createdAt: "2026-01-01T00:00:00Z",
    updatedAt: "2026-01-01T00:00:00Z",
  }
}

/** 等待 `onMounted` 里的异步加载落定（挂载时 load() 会串两次 await）。 */
const flush = () => new Promise((resolve) => setTimeout(resolve, 0))

async function mountHome() {
  const wrapper = mount(MediaHomePage)
  await flush()
  await flush()
  return wrapper
}

describe("媒体首页 查看全部入口", () => {
  beforeEach(() => {
    setActivePinia(createPinia())
    setLocale("en")
    push.mockReset()
    state.code = 200
  })

  it("请求失败不显示空库引导，重试成功后恢复内容", async () => {
    state.code = 500
    const wrapper = await mountHome()
    expect(wrapper.find(".ol-home-empty").exists()).toBe(false)
    state.code = 200
    state.home = { continue_watching: [], recently_added: [item(1, "Movie A")], recently_favorited: [] }
    await wrapper.get('[role="alert"] button').trigger("click")
    await flush()
    expect(wrapper.find('[role="alert"]').exists()).toBe(false)
    expect(wrapper.text()).toContain("Movie A")
  })

  it("三个 section 各有数据时都渲染查看全部链接", async () => {
    state.home = {
      continue_watching: [item(1, "Movie A")],
      recently_added: [item(2, "Movie B")],
      recently_favorited: [item(3, "Movie C")],
    }
    const wrapper = await mountHome()

    const heads = wrapper.findAll(".ol-media-section-head")
    expect(heads).toHaveLength(3)
    for (const head of heads) {
      expect(head.find(".ol-media-section-title").text()).not.toBe("")
      expect(head.find("button").text()).toBe("View all →")
    }
  })

  it("首页主按钮直接播放，次按钮进入同一条目的详情", async () => {
    state.home = {
      continue_watching: [],
      recently_added: [item(2, "Movie B")],
      recently_favorited: [],
    }
    const wrapper = await mountHome()
    const actions = wrapper.findAll(".ol-media-hero-actions button")
    await actions[0]!.trigger("click")
    await actions[1]!.trigger("click")
    expect(push).toHaveBeenNthCalledWith(1, { name: "media-play", params: { id: 2 } })
    expect(push).toHaveBeenNthCalledWith(2, { name: "media-item", params: { id: 2 } })
  })

  it("空 section 不渲染查看全部链接", async () => {
    state.home = {
      continue_watching: [],
      recently_added: [item(2, "Movie B")],
      recently_favorited: [],
    }
    const wrapper = await mountHome()

    const heads = wrapper.findAll(".ol-media-section-head")
    expect(heads).toHaveLength(1)
    expect(heads[0]!.text()).toContain("Recently added")
  })

  it("空库游客只看到公开入口，不出现管理、个人清单或默认受限的文件入口", async () => {
    state.home = {
      continue_watching: [],
      recently_added: [],
      recently_favorited: [],
    }
    const wrapper = await mountHome()

    const destinations = wrapper.findAll(".ol-home-shortcut").map((node) => node.text())
    expect(destinations).toHaveLength(3)
    expect(destinations.join(" ")).toContain("Browse")
    expect(destinations.join(" ")).toContain("Search")
    expect(destinations.join(" ")).toContain("People")
    expect(wrapper.find(".ol-home-welcome-actions .ui-button--primary").exists()).toBe(false)
    expect(wrapper.find(".ol-home-source").exists()).toBe(false)
  })

  it("各段带正确的去向：继续观看 → 历史、最近入库 / 收藏 → 预置筛选的媒体库", async () => {
    state.home = {
      continue_watching: [item(1, "Movie A")],
      recently_added: [item(2, "Movie B")],
      recently_favorited: [item(3, "Movie C")],
    }
    const wrapper = await mountHome()

    const buttons = wrapper.findAll(".ol-media-section-head button")
    await buttons[0]!.trigger("click")
    await buttons[1]!.trigger("click")
    await buttons[2]!.trigger("click")

    expect(push).toHaveBeenNthCalledWith(1, { name: "media-history" })
    expect(push).toHaveBeenNthCalledWith(2, {
      name: "media-library",
      query: { sort: "created" },
    })
    expect(push).toHaveBeenNthCalledWith(3, {
      name: "media-library",
      query: { state: "favorite" },
    })
  })
})

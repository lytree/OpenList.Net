import { afterEach, beforeEach, describe, expect, it, vi } from "vitest"
import { enableAutoUnmount, mount } from "@vue/test-utils"
import { createPinia, setActivePinia } from "pinia"
import type { MediaItemQuery } from "~/api/media"
import { http, setToken } from "~/api/client"
import { setLocale } from "~/i18n"
import MediaLibraryPage from "~/pages/media/index"

enableAutoUnmount(afterEach)

/**
 * 媒体库页对 URL 筛选参数的接收（媒体首页「查看全部 →」的落点）。
 *
 * 首页三段带 `?state=favorite|in-progress` 与 `?sort=created` 跳过来；
 * 本页必须把这两个参数转成 `/media/items` 的查询条件，否则「查看全部」
 * 只是跳了个页，看到的仍是全量列表。非法值要静默退回默认，不能让用户
 * 通过手改 URL 把任意字符串塞进后端。
 */

/** 当前挂载时的路由查询串（每个测试替换）。 */
const routeState = vi.hoisted(() => ({
  query: {} as Record<string, unknown>,
  replace: vi.fn(),
  paged: false,
  privateLibrary: false,
}))

/** `/media/items` 收到的查询参数（逐次记录）。 */
const listCalls = vi.hoisted(() => ({ value: [] as Record<string, unknown>[] }))

/** 每个测试可替换的题材/年份聚合。 */
const facetsState = vi.hoisted(() => ({
  value: {
    total: 0,
    genres: [] as { value: string; count: number }[],
    years: [] as { value: string; count: number }[],
  },
}))

vi.mock("vue-router", () => ({
  useRoute: () => ({ name: "media-library", path: "/media/library", query: routeState.query }),
  useRouter: () => ({ push: vi.fn(), replace: routeState.replace }),
}))

vi.mock("~/api/media", async (importOriginal) => {
  const actual = await importOriginal<typeof import("~/api/media")>()
  return {
    ...actual,
    mediaListLibraries: async () => ({ code: 200, message: "success",
      data: routeState.privateLibrary ? [{ id: 1, name: "Synthetic private", private:true }] : routeState.paged ? [{ id: 1, name: "Movies" }] : [] }),
    mediaFacets: async () => ({
      code: 200,
      message: "success",
      data: facetsState.value,
    }),
    // 只要记录查询参数，内容留空（断言与渲染无关）
    mediaListItems: async (query: Record<string, unknown>) => {
      listCalls.value.push(query)
      if (routeState.paged) return { code: 200, data: {
        content: [{ id: query.page, title: "Page " + query.page }], total: 60,
      } }
      return { code: 200, message: "success", data: { content: [], total: 0 } }
    },
    mediaBatchStates: async () => ({ code: 200, message: "success", data: [] }),
    mediaUpdateState: async () => ({ code: 200, message: "success", data: {} }),
    mediaImageLink: () => "about:blank",
  }
})

const standaloneApi=vi.hoisted(()=>({list:vi.fn(),detail:vi.fn()}))
vi.mock("~/api/media/standaloneMetadata",()=>({standaloneMetadataList:(...a:unknown[])=>standaloneApi.list(...a),standaloneMetadataDetail:(...a:unknown[])=>standaloneApi.detail(...a)}))
const flush = () => new Promise((resolve) => setTimeout(resolve, 0))
const firstQuery = () => listCalls.value[0] as MediaItemQuery
const lastQuery = () => listCalls.value[listCalls.value.length - 1] as MediaItemQuery

async function mountLibrary(query: Record<string, unknown>) {
  routeState.query = query
  const wrapper = mount(MediaLibraryPage)
  await flush()
  await flush()
  return wrapper
}

describe("媒体库页 接收首页预置筛选", () => {
  beforeEach(() => {
    setActivePinia(createPinia())
    setLocale("en")
    listCalls.value = []
    routeState.replace.mockClear()
    routeState.paged = false
    routeState.privateLibrary = false
    facetsState.value = { total: 0, genres: [], years: [] }
  })

  it("standalone metadata panel is separately gated by the current private library list and does not alter the ordinary results", async () => {
    setToken("synthetic-reader")
    routeState.privateLibrary=true
    const work={itemId:42,libraryId:1,revision:1,title:"Synthetic standalone",type:0,originalTitle:null,year:null,overview:"Metadata only",fileCount:0,hasSource:false}
    standaloneApi.list.mockReset()
    standaloneApi.detail.mockReset()
    standaloneApi.list.mockResolvedValue({code:200,data:{works:[work],nextAfterId:null}})
    const get=vi.spyOn(http,"get").mockResolvedValue({code:403,message:"synthetic",data:undefined})
    try {
      const wrapper=await mountLibrary({library:"1"})
      const count=wrapper.find(".ol-media-result-count").text()
      const ordinaryRequests=listCalls.value.length
      expect(count).toContain("0 results")
      expect(standaloneApi.list).toHaveBeenCalledTimes(1)
      expect(wrapper.find("[data-standalone-metadata-panel]").exists()).toBe(true)
      expect(wrapper.text()).not.toContain(work.title)
      await wrapper.find("[data-standalone-metadata-panel] button").trigger("click")
      await flush();await flush()
      expect(wrapper.find("[data-standalone-metadata-row]").text()).toContain(work.title)
      expect(listCalls.value).toHaveLength(ordinaryRequests)
      expect(wrapper.find(".ol-media-result-count").text()).toBe(count)
      expect(standaloneApi.detail).not.toHaveBeenCalled()
      setToken("synthetic-next-reader")
      await flush()
      expect(wrapper.find("[data-standalone-metadata-panel]").exists()).toBe(false)
      expect(standaloneApi.list).toHaveBeenCalledTimes(2)
      wrapper.unmount()
    } finally {get.mockRestore();setToken(null)}
  })
  it("?state=favorite 透传给 /media/items", async () => {
    await mountLibrary({ state: "favorite" })
    expect(firstQuery()).toMatchObject({ state: "favorite", page: 1 })
  })

  it("?state=favorite 未带 sort 时默认按收藏时间（与首页「最近收藏」同序）", async () => {
    await mountLibrary({ state: "favorite" })
    expect(firstQuery()).toMatchObject({ state: "favorite", sort: "favorited", desc: true })
  })

  it("URL 显式给的 sort 优先于收藏筛选的默认排序", async () => {
    await mountLibrary({ state: "favorite", sort: "created" })
    expect(firstQuery()).toMatchObject({ state: "favorite", sort: "created" })
  })

  it("?state=in-progress 透传给 /media/items，排序仍是默认入库时间", async () => {
    await mountLibrary({ state: "in-progress" })
    expect(firstQuery()).toMatchObject({ state: "in-progress", sort: "created" })
  })

  it("勾选「收藏」状态时排序切到收藏时间，取消后回到入库时间", async () => {
    // 登录判定读的是 `client.ts` 里模块级缓存的 token，必须走 setToken 而不是 localStorage
    setToken("test-token")
    try {
      const wrapper = await mountLibrary({})
      const chips = wrapper.findAll(".ol-media-facet-row .ol-media-chip-tag")
      // 状态行：全部 / 收藏 / 继续观看
      await chips[1]!.trigger("click")
      await flush()
      expect(lastQuery()).toMatchObject({ state: "favorite", sort: "favorited" })

      await chips[0]!.trigger("click")
      await flush()
      expect(lastQuery()).toMatchObject({ state: undefined, sort: "created" })
    } finally {
      setToken(null)
    }
  })

  it("?sort=rating 恢复排序并带 descending", async () => {
    await mountLibrary({ sort: "rating" })
    expect(firstQuery()).toMatchObject({ sort: "rating", desc: true })
  })

  it("非法 state / sort 退回默认（不向主查询下传）", async () => {
    await mountLibrary({ state: "played; drop table", sort: "evil" })
    expect(firstQuery().state).toBeUndefined()
    expect(firstQuery().sort).toBe("created")
  })

  it("页头显示结果数，已选状态可单独移除，清空恢复默认查询", async () => {
    setToken("test-token")
    try {
      const wrapper = await mountLibrary({ state: "favorite", keyword: "Movie" })
      expect(wrapper.find(".ol-media-page-title").text()).toBe("Libraries")
      expect(wrapper.find(".ol-media-result-count").text()).toContain("0 results")
      expect(wrapper.find(".ol-media-library-head button").exists()).toBe(true)

      const active = wrapper.findAll(".ol-active-filter")
      expect(active.map((node) => node.text())).toEqual(["Favorite×", "Movie×"])
      await active[0]!.trigger("click")
      await flush()
      expect(lastQuery().state).toBeUndefined()
      expect(wrapper.find(".ol-active-filters").exists()).toBe(true)

      // 重新选择后验证「清空」按钮；清空只重置筛选，不改变路由之外的库。
      await wrapper.findAll(".ol-media-facet-row .ol-media-chip-tag")[1]!.trigger("click")
      await flush()
      expect(wrapper.find(".ol-active-filter-clear").exists()).toBe(true)
      await wrapper.find(".ol-active-filter-clear").trigger("click")
      await flush()
      expect(lastQuery()).toMatchObject({ state: undefined, keyword: undefined })
      expect(wrapper.find(".ol-active-filters").exists()).toBe(false)
    } finally {
      setToken(null)
    }
  })

  it("游客不显示媒体库管理入口", async () => {
    setToken(null)
    const wrapper = await mountLibrary({})
    expect(wrapper.find(".ol-media-library-head button").exists()).toBe(false)
  })

  it("恢复关键词/题材/年份/评分深链，非法值退回默认", async () => {
    await mountLibrary({
      keyword: " Movie ",
      genres: "Drama,Comedy,Drama",
      years: "2016,bad,2024",
      rating_min: "7",
    })
    expect(firstQuery()).toMatchObject({
      keyword: "Movie",
      genres: "Drama,Comedy",
      years: "2016,2024",
      rating_min: 7,
    })

    listCalls.value = []
    await mountLibrary({ genres: "../evil", years: "12,2026", rating_min: "99" })
    expect(firstQuery()).toMatchObject({
      genres: "../evil",
      years: "2026",
      rating_min: undefined,
    })
  })

  it("筛选变化回写 URL，刷新后可完整恢复", async () => {
    facetsState.value = {
      total: 2,
      genres: [{ value: "Drama", count: 2 }],
      years: [{ value: "2026", count: 2 }],
    }
    const wrapper = await mountLibrary({})
    const more = wrapper.find(".ol-media-filter-more")
    expect(more.attributes("aria-expanded")).toBe("false")
    await more.trigger("click")
    const genre = wrapper.findAll(".ol-media-facet-row .ol-media-chip-tag").find((node) =>
      node.text().includes("Drama"),
    )
    await genre!.trigger("click")
    await flush()
    expect(routeState.replace).toHaveBeenLastCalledWith(
      expect.objectContaining({
        query: expect.objectContaining({ genres: "Drama" }),
      }),
    )

    expect(genre!.attributes("aria-pressed")).toBe("true")
    await wrapper.findAll(".ol-filter-footer button")[1]!.trigger("click")
    expect(more.attributes("aria-expanded")).toBe("false")
    expect(wrapper.find(".ol-active-filter").text()).toContain("Drama")
    expect(more.find(".ol-media-facet-badge").text()).toBe("1")
  })

  it("追加第二页后打开第一页的作品，返回地址保留筛选并指向第一页", async () => {
    routeState.paged = true
    const wrapper = await mountLibrary({ keyword: "Movie" })
    await wrapper.get(".ol-media-load-more button").trigger("click")
    await flush()
    expect(wrapper.findAll(".ol-media-card")).toHaveLength(2)
    await wrapper.get(".ol-media-card").trigger("click")
    expect(routeState.replace).toHaveBeenLastCalledWith(expect.objectContaining({
      query: expect.objectContaining({ page: undefined, keyword: "Movie" }),
    }))
  })

  it("记住列表视图，游客不显示常用筛选", async () => {
    const wrapper = await mountLibrary({})
    await wrapper.get(".ol-catalog-view").setValue("list")
    expect(wrapper.classes()).toContain("ol-catalog-list")
    expect(localStorage.getItem("media.library.view")).toBe("list")
    expect(wrapper.find(".ol-catalog-presets").exists()).toBe(false)
    localStorage.removeItem("media.library.view")
  })

  it("常用筛选保留特殊字符并排除页码及无关参数", async () => {
    setToken("test-token")
    try {
      const wrapper = await mountLibrary({ keyword: "A&B", page: "3", unrelated: "x" })
      await wrapper.get(".ol-catalog-presets input").setValue("My filter")
      await wrapper.get(".ol-catalog-presets form").trigger("submit")
      expect(wrapper.get(".ol-catalog-presets a").attributes("href")).toBe("/media/library?keyword=A%26B")
      await wrapper.get(".ol-catalog-presets span button").trigger("click")
      expect(wrapper.find(".ol-catalog-presets a").exists()).toBe(false)
    } finally {
      setToken(null)
      localStorage.removeItem("media.library.presets.0")
    }
  })

  it("题材/年份很少或为空时评分仍可通过更多筛选到达", async () => {
    facetsState.value = {
      total: 1,
      genres: [{ value: "Drama", count: 1 }],
      years: [{ value: "2026", count: 1 }],
    }
    let wrapper = await mountLibrary({})
    expect(wrapper.find(".ol-media-facet-row.is-more").exists()).toBe(false)
    await wrapper.find(".ol-media-filter-more").trigger("click")
    expect(wrapper.find(".ol-media-facet-row.is-more").exists()).toBe(true)
    expect(wrapper.find(".ol-media-facet-row.is-more").text()).toContain("Rating")
    wrapper.unmount()

    facetsState.value = { total: 0, genres: [], years: [] }
    wrapper = await mountLibrary({})
    expect(wrapper.find(".ol-media-filter-more").exists()).toBe(true)
    await wrapper.find(".ol-media-filter-more").trigger("click")
    expect(wrapper.find(".ol-media-facet-row.is-more").exists()).toBe(true)
  })
})

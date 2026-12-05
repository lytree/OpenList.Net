import { beforeEach, describe, expect, it, vi } from "vitest"
import { flushPromises, mount } from "@vue/test-utils"
import { createPinia, setActivePinia } from "pinia"
import { setToken } from "~/api/client"
import { setLocale } from "~/i18n"
import SearchPage from "~/pages/media/Search"

const mocks = vi.hoisted(() => ({
  mediaSearch: vi.fn(),
  mediaBatchStates: vi.fn(),
  fsSearch: vi.fn(),
  replace: vi.fn(),
}))

vi.mock("vue-router", () => ({
  useRoute: () => ({ query: { q: "Movie" }, path: "/media/search" }),
  useRouter: () => ({ replace: mocks.replace }),
  RouterLink: {
    props: ["to"],
    template: '<a :href="typeof to === \'string\' ? to : to.query?.path || to.query?.q"><slot /></a>',
  },
}))

vi.mock("~/api/media", async (importOriginal) => {
  const actual = await importOriginal<typeof import("~/api/media")>()
  return {
    ...actual,
    mediaSearch: mocks.mediaSearch,
    mediaBatchStates: mocks.mediaBatchStates,
    mediaImageLink: () => "about:blank",
  }
})

vi.mock("~/api/fs", async (importOriginal) => {
  const actual = await importOriginal<typeof import("~/api/fs")>()
  return { ...actual, fsSearch: mocks.fsSearch }
})

function mediaData() {
  return {
    items: [],
    persons: [],
    studios: [],
    series: [],
    tags: [],
  }
}

async function mountSearch() {
  const wrapper = mount(SearchPage, {
    global: {
      stubs: {
        // 避免海报网格引入 RouterLink 之外的复杂依赖；本测试只关心分组与权限。
        MediaGrid: true,
      },
    },
  })
  await flushPromises()
  await flushPromises()
  return wrapper
}

describe("媒体搜索中的源文件结果", () => {
  beforeEach(() => {
    setActivePinia(createPinia())
    setLocale("en")
    setToken(null)
    mocks.mediaSearch.mockReset().mockResolvedValue({ code: 200, message: "ok", data: mediaData() })
    mocks.mediaBatchStates.mockReset().mockResolvedValue({ code: 200, message: "ok", data: [] })
    mocks.fsSearch.mockReset().mockResolvedValue({ code: 200, message: "ok", data: { content: [], total: 0 } })
  })

  it("游客且 home_guest_access 关闭时不请求文件，也不显示文件分组", async () => {
    const wrapper = await mountSearch()
    expect(mocks.fsSearch).not.toHaveBeenCalled()
    expect(wrapper.find(".ol-file-search-results").exists()).toBe(false)
  })

  it("登录用户并发搜索文件，失败时仍保留媒体结果并显示非阻断提示", async () => {
    setToken("test-token")
    mocks.fsSearch.mockRejectedValue(new Error("network down"))
    const wrapper = await mountSearch()

    expect(mocks.fsSearch).toHaveBeenCalledWith("/", "Movie", "", 0, 1, 12)
    // 空媒体结果没有「条目」分组，但搜索已完成，文件失败提示必须独立保留。
    expect(wrapper.find(".ol-file-search-note").text()).toContain("unavailable")
  })

  it("home_guest_access 打开后游客可搜索文件，结果显示目录并使用完整路径", async () => {
    const { useSettingsStore } = await import("~/stores/settings")
    const settings = useSettingsStore()
    settings.settings = { home_guest_access: "true" } as never
    mocks.fsSearch.mockResolvedValue({
      code: 200,
      message: "ok",
      data: {
        total: 1,
        content: [
          { parent: "/Movies", name: "Movie.mkv", path: "", is_dir: false, size: 2048, type: 0 },
        ],
      },
    })
    const wrapper = await mountSearch()

    expect(mocks.fsSearch).toHaveBeenCalledOnce()
    const row = wrapper.find(".ol-file-search-row")
    expect(row.exists()).toBe(true)
    expect(row.text()).toContain("Movie.mkv")
    expect(row.text()).toContain("/Movies")
    expect(row.attributes("href")).toBe("/Movies/Movie.mkv")
  })
})

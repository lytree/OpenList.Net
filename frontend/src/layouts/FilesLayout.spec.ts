import { beforeEach, describe, expect, it, vi } from "vitest"
import { flushPromises, mount } from "@vue/test-utils"
import { createPinia, setActivePinia } from "pinia"
import { createMemoryHistory, createRouter } from "vue-router"
import FilesLayout from "~/layouts/FilesLayout"
import { setToken } from "~/api/client"
import { useSettingsStore } from "~/stores/settings"

vi.mock("~/composables/useTheme", () => ({
  useTheme: () => ({ isDark: { value: false }, toggle: vi.fn() }),
}))

async function mountLayout() {
  const router = createRouter({
    history: createMemoryHistory(),
    routes: ["/files", "/media", "/@manage", "/@login"].map(path => ({
      path, component: { render: () => null },
    })),
  })
  await router.push("/files")
  await router.isReady()
  const wrapper = mount(FilesLayout, {
    global: { plugins: [router], stubs: { AccountMenu: true, RouterView: true } },
  })
  await flushPromises()
  return { wrapper, router }
}

describe("资源库底部入口", () => {
  beforeEach(() => {
    setActivePinia(createPinia())
    setToken(null)
    Object.defineProperty(window, "matchMedia", {
      configurable: true,
      value: (query: string) => ({
        matches: false, media: query,
        addEventListener: vi.fn(), removeEventListener: vi.fn(),
      }),
    })
  })

  it("登录后底部并列媒体库和管理，可直接跳转媒体首页", async () => {
    setToken("test-token")
    const { wrapper, router } = await mountLayout()
    const links = wrapper.findAll(".ol-view-footer a")
    expect(links.map(link => link.attributes("href"))).toEqual(["/media", "/@manage"])
    await links[0].trigger("click")
    await flushPromises()
    expect(router.currentRoute.value.path).toBe("/media")
    wrapper.unmount()
  })

  it("游客媒体库入口服从游客访问设置，管理入口仍为登录", async () => {
    const settings = useSettingsStore()
    settings.settings.media_guest_access = "false"
    const { wrapper } = await mountLayout()
    expect(wrapper.findAll(".ol-view-footer a").map(link => link.attributes("href"))).toEqual(["/@login"])
    settings.settings.media_guest_access = "true"
    await flushPromises()
    expect(wrapper.findAll(".ol-view-footer a").map(link => link.attributes("href"))).toEqual(["/media", "/@login"])
    wrapper.unmount()
  })
})

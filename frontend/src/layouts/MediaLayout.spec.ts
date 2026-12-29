import { beforeEach, describe, expect, it, vi } from "vitest"
import { flushPromises, mount } from "@vue/test-utils"
import { createPinia, setActivePinia } from "pinia"
import { createMemoryHistory, createRouter } from "vue-router"
import { defineComponent, h } from "vue"
import MediaLayout from "~/layouts/MediaLayout"
import { setToken } from "~/api/client"
import { useSettingsStore } from "~/stores/settings"

// useTheme 在模块求值时读取 matchMedia；布局测试只关心抽屉，不测试主题。
vi.mock("~/composables/useTheme", () => ({
  useTheme: () => ({ isDark: { value: false }, toggle: vi.fn() }),
}))

/** 只保留外壳行为；导航内容、任务请求和账户自身命令由各自测试覆盖。 */
const AccountStub = defineComponent({
  emits: ["navigate", "logout"],
  setup(_, { emit }) {
    return () =>
      h(
        "button",
        { type: "button", class: "account-nav-stub", onClick: () => emit("navigate") },
        "account",
      )
  },
})

async function mountLayout() {
  const router = createRouter({
    history: createMemoryHistory(),
    routes: [
      { path: "/media/:pathMatch(.*)*", component: MediaLayout },
      { path: "/files", component: { render: () => null } },
      { path: "/@manage", component: { render: () => null } },
    ],
  })
  await router.push("/media/history")
  await router.isReady()
  const wrapper = mount(MediaLayout, {
    global: {
      plugins: [router],
      stubs: {
        AccountMenu: AccountStub,
        TaskCenterPopover: true,
        MediaNav: true,
        RouterView: true,
      },
    },
  })
  await flushPromises()
  return { wrapper, router }
}

describe("媒体外壳移动抽屉", () => {
  beforeEach(() => {
    setActivePinia(createPinia())
    setToken("test-token")
    Object.defineProperty(window, "matchMedia", {
      configurable: true,
      value: (query: string) => ({
        matches: false,
        media: query,
        addEventListener: vi.fn(),
        removeEventListener: vi.fn(),
      }),
    })
  })

  it("游客只在允许浏览资源时显示资源入口，始终隐藏管理和个人菜单", async () => {
    setToken(null)
    const { wrapper } = await mountLayout()
    expect(wrapper.find('a[href="/@manage"]').exists()).toBe(false)
    expect(wrapper.find('a[href="/files"]').exists()).toBe(false)
    expect(wrapper.find(".olm-dock button").exists()).toBe(false)
    useSettingsStore().settings.home_guest_access = "true"
    await flushPromises()
    expect(wrapper.find('.ol-library-tabs a[href="/files"]').exists()).toBe(true)
    expect(wrapper.get('.ol-library-tabs a[href="/media"]').attributes("aria-current")).toBe("location")
    expect(wrapper.findAll('a[href="/files"]')).toHaveLength(3)
    wrapper.unmount()
  })

  it("底栏我的打开抽屉，Escape 关闭并同步展开状态", async () => {
    const { wrapper } = await mountLayout()
    const mine = wrapper.get(".olm-dock button")
    await mine.trigger("click")
    expect(mine.attributes("aria-expanded")).toBe("true")
    window.dispatchEvent(new KeyboardEvent("keydown", { key: "Escape" }))
    await flushPromises()
    expect(mine.attributes("aria-expanded")).toBe("false")
    wrapper.unmount()
  })

  it("路由变化和账户导航都会关闭抽屉", async () => {
    const { wrapper, router } = await mountLayout()
    const openButton = wrapper.find(".olm-menu-btn")

    await openButton.trigger("click")
    expect(wrapper.find(".olm-side").classes()).toContain("is-open")

    await router.push("/media/library")
    await flushPromises()
    expect(wrapper.find(".olm-side").classes()).not.toContain("is-open")

    await openButton.trigger("click")
    expect(wrapper.find(".olm-side").classes()).toContain("is-open")
    await wrapper.find(".account-nav-stub").trigger("click")
    expect(wrapper.find(".olm-side").classes()).not.toContain("is-open")

    wrapper.unmount()
    setToken(null)
  })
})

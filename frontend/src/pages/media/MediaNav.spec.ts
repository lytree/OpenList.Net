import { beforeEach, describe, expect, it } from "vitest"
import { flushPromises, mount } from "@vue/test-utils"
import { createPinia, setActivePinia } from "pinia"
import { createMemoryHistory, createRouter, type Router } from "vue-router"
import { defineComponent } from "vue"
import { setLocale } from "~/i18n"
import { useUserStore } from "~/stores/user"
import MediaNav from "~/pages/media/MediaNav"

/**
 * 媒体左栏导航的条目集合。
 *
 * 守两件事：
 * 1. **「资源库」（`/files`）不出现在这条导航里**，登录与否都一样。文件门面是另一套外壳，
 *    摆在媒体左栏会被读成「同一批内容的另一种视角」，点下去却是整页换版式、左栏消失。
 *    入口留在管理台的「看内容」组。
 * 2. **登录后才出现按用户的栏目**。想看 / 收藏 / 标记 / 未看 / 播放列表 / 口味都要求登录；
 *    给游客摆一个点进去就被弹回登录页的入口，比没有入口更让人困惑。
 *
 * 统计 / 标签 / 任务中心不在这一栏：它们从媒体门面迁到了管理台（库治理与运维），
 * 这里顺带守住「它们没有回流」。
 *
 * 这里只断言「渲染了哪些条目、跳到哪」，不断言样式 —— 版式归 e2e 管。
 */

const Blank = defineComponent({ render: () => null })

function makeRouter(): Router {
  return createRouter({
    history: createMemoryHistory(),
    routes: [
      { path: "/media", component: Blank },
      { path: "/@login", name: "login", component: Blank },
      { path: "/:pathMatch(.*)*", component: Blank },
    ],
  })
}

/** 每次挂载用的 router（登录跳转那条用例要断言它落到了哪个路由）。 */
let router: Router

async function mountNav(loggedIn: boolean) {
  if (loggedIn) useUserStore().token = "test-token"
  router = makeRouter()
  await router.push("/media")
  return mount(MediaNav, { global: { plugins: [router] } })
}

const labelsOf = (wrapper: Awaited<ReturnType<typeof mountNav>>) =>
  wrapper.findAll(".olm-nav a.olm-nav-link").map((link) => link.text())

describe("媒体左栏导航", () => {
  beforeEach(() => {
    setActivePinia(createPinia())
    setLocale("en")
  })

  it("游客：六个浏览入口（含全局搜索）", async () => {
    const wrapper = await mountNav(false)
    const labels = labelsOf(wrapper)

    expect(labels).toEqual(["Home", "Libraries", "People", "Studios", "Series", "Search"])
    expect(labels).not.toContain("File library")
    expect(wrapper.findAll(".olm-nav-extra")).toHaveLength(0)

    // 私有资源对游客只有一个「要登录」的锁入口，不是可点进去的栏目。
    const locked = wrapper.findAll(".olm-nav-locked")
    expect(locked).toHaveLength(1)
    expect(locked[0]!.text()).toBe("Private")
  })

  it("登录后不再显示锁入口（私有库直接出现在列表里）", async () => {
    const wrapper = await mountNav(true)
    expect(wrapper.findAll(".olm-nav-locked")).toHaveLength(0)
  })

  it("游客点锁入口去登录页，并回跳媒体首页", async () => {
    const wrapper = await mountNav(false)
    await wrapper.find(".olm-nav-locked").trigger("click")
    await flushPromises()

    expect(router.currentRoute.value.name).toBe("login")
    expect(router.currentRoute.value.query.redirect).toBe("/media")
  })

  it("登录后：九个入口（含全局搜索），跨门面的资源库仍然不在其中", async () => {
    const wrapper = await mountNav(true)
    const labels = labelsOf(wrapper)

    expect(labels).toEqual([
      "Home",
      "Libraries",
      "People",
      "Studios",
      "Series",
      "Search",
      "Watch later",
      "Following",
      "History",
    ])

    // 登录与否都不出现 `/files` 入口：文件门面换的是整套外壳，不是这一栏的兄弟页面。
    expect(labels).not.toContain("File library")
    const hrefs = wrapper.findAll(".olm-nav a.olm-nav-link").map((link) => link.attributes("href"))
    expect(hrefs).not.toContain("/files")
  })

  it("登录后第二组是「我的」六项（待下载 / 收藏 / 标记 / 未看 / 播放列表 / 口味）", async () => {
    const wrapper = await mountNav(true)
    const extra = wrapper.findAll(".olm-nav-extra .olm-nav-link").map((link) => link.text())

    expect(extra).toEqual(["Wanted", "Favorites", "Flagged", "Unseen", "Playlists", "Taste"])
    // 统计 / 标签 / 任务中心已迁入管理台，不应回流到媒体侧栏。
    expect(extra).not.toContain("Stats")
    expect(extra).not.toContain("Tags")
    expect(extra).not.toContain("Tasks")
  })
})

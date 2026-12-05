import { afterEach, beforeEach, describe, expect, it, vi } from "vitest"
import { flushPromises, mount, type VueWrapper } from "@vue/test-utils"
import { createPinia, setActivePinia } from "pinia"
import { defineComponent, h } from "vue"
import AccountMenu from "~/components/AccountMenu"
import { setToken } from "~/api/client"
import { setLocale } from "~/i18n"
import { useUserStore } from "~/stores/user"

const mocks = vi.hoisted(() => ({
  push: vi.fn(),
  updateMe: vi.fn(),
  logout: vi.fn(),
  toastWarning: vi.fn(),
  toastError: vi.fn(),
  toastSuccess: vi.fn(),
}))

vi.mock("vue-router", () => ({
  useRoute: () => ({ fullPath: "/media/history?page=2" }),
  useRouter: () => ({ push: mocks.push }),
}))

vi.mock("~/api/auth", async (importOriginal) => {
  const actual = await importOriginal<typeof import("~/api/auth")>()
  return { ...actual, updateMe: mocks.updateMe }
})

vi.mock("~/ui", async (importOriginal) => {
  const actual = await importOriginal<typeof import("~/ui")>()
  return {
    ...actual,
    toast: Object.assign(actual.toast, {
      warning: mocks.toastWarning,
      error: mocks.toastError,
      success: mocks.toastSuccess,
    }),
  }
})

/** 对话框 Teleport 到 body，测试结束必须卸载并清掉残留节点。 */
let wrapper: VueWrapper | undefined

async function mountMenu(drawer = false) {
  wrapper = mount(AccountMenu, {
    props: { drawer },
    attachTo: document.body,
  })
  await flushPromises()
  return wrapper
}

async function openDropdown() {
  await wrapper!.find(".ol-account-trigger").trigger("click")
  await flushPromises()
}

function menuItem(label: string) {
  const item = [...document.querySelectorAll<HTMLElement>('[role="menuitem"]')].find((node) =>
    node.textContent?.includes(label),
  )
  if (!item) throw new Error(`menu item not found: ${label}`)
  return item
}

async function clickMenuItem(label: string) {
  menuItem(label).click()
  await flushPromises()
}

describe("共享账户菜单", () => {
  beforeEach(() => {
    setActivePinia(createPinia())
    setLocale("en")
    setToken("test-token")
    const user = useUserStore()
    user.me = { id: 1, username: "admin" } as never
    mocks.push.mockReset()
    mocks.updateMe.mockReset().mockResolvedValue({ code: 200, message: "ok" })
    mocks.logout.mockReset().mockResolvedValue(undefined)
    mocks.toastWarning.mockReset()
    mocks.toastError.mockReset()
    mocks.toastSuccess.mockReset()
  })

  afterEach(() => {
    wrapper?.unmount()
    wrapper = undefined
    document.body.innerHTML = ""
    setToken(null)
  })

  it("游客只显示登录，并携带编码后的当前路径", async () => {
    useUserStore().clear()
    const menu = await mountMenu()
    await menu.find("button").trigger("click")
    expect(mocks.push).toHaveBeenCalledWith({
      name: "login",
      query: { redirect: encodeURIComponent("/media/history?page=2") },
    })
  })

  it("资源库/管理/改密/退出四个命令均可用，改密先校验长度与确认", async () => {
    const user = useUserStore()
    user.logout = mocks.logout
    const menu = await mountMenu()

    await openDropdown()
    await clickMenuItem("File library")
    expect(mocks.push).toHaveBeenLastCalledWith("/files")
    expect(menu.emitted("navigate")).toHaveLength(1)

    await openDropdown()
    await clickMenuItem("Manage")
    expect(mocks.push).toHaveBeenLastCalledWith("/@manage")

    await openDropdown()
    await clickMenuItem("Change Password")
    const inputs = () => document.querySelectorAll<HTMLInputElement>(".ol-dialog-col input")
    expect(inputs()).toHaveLength(2)

    const confirmButton = [...document.querySelectorAll<HTMLButtonElement>("button")]
      .find((button) => button.textContent?.trim() === "Confirm")!
    confirmButton.click()
    await flushPromises()
    expect(mocks.toastWarning).toHaveBeenCalledWith("Password must be at least 4 characters")
    expect(mocks.updateMe).not.toHaveBeenCalled()

    inputs()[0]!.value = "abcd"
    inputs()[0]!.dispatchEvent(new Event("input", { bubbles: true }))
    inputs()[1]!.value = "other"
    inputs()[1]!.dispatchEvent(new Event("input", { bubbles: true }))
    confirmButton.click()
    await flushPromises()
    expect(mocks.toastWarning).toHaveBeenLastCalledWith("The two passwords do not match")
    expect(mocks.updateMe).not.toHaveBeenCalled()

    inputs()[1]!.value = "abcd"
    inputs()[1]!.dispatchEvent(new Event("input", { bubbles: true }))
    confirmButton.click()
    await flushPromises()
    expect(mocks.updateMe).toHaveBeenCalledWith({ password: "abcd" })
    expect(mocks.toastSuccess).toHaveBeenCalled()

    await openDropdown()
    await clickMenuItem("Logout")
    expect(mocks.logout).toHaveBeenCalledOnce()
    expect(menu.emitted("logout")).toHaveLength(1)
  })

  it("抽屉模式直接渲染四个账户命令并发出对应事件", async () => {
    const user = useUserStore()
    user.logout = mocks.logout
    const menu = await mountMenu(true)
    const buttons = menu.findAll(".ol-account-drawer button")
    expect(buttons).toHaveLength(4)

    await buttons[0]!.trigger("click")
    expect(mocks.push).toHaveBeenLastCalledWith("/files")
    await buttons[1]!.trigger("click")
    expect(mocks.push).toHaveBeenLastCalledWith("/@manage")
    await buttons[2]!.trigger("click")
    expect(document.querySelectorAll(".ol-dialog-col input")).toHaveLength(2)
    await buttons[3]!.trigger("click")
    await flushPromises()
    expect(mocks.logout).toHaveBeenCalledOnce()
    expect(menu.emitted("logout")).toHaveLength(1)
  })
})

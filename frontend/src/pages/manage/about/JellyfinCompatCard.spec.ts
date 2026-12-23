import { afterEach, beforeAll, beforeEach, describe, expect, it, vi } from "vitest"
import { flushPromises, mount, type VueWrapper } from "@vue/test-utils"
import { nextTick } from "vue"
import { setLocale, t } from "~/i18n"
import type {
  JellyfinClientRecord,
  JellyfinCompatStatus,
  JellyfinRequestEntry,
} from "~/api/jellyfin"
import JellyfinCompatCard from "./JellyfinCompatCard"

/**
 * 管理台 · 关于页内的 Jellyfin 兼容性卡片：开关状态与服务地址、限制说明、
 * 客户端验证记录（只有 passed 列为已验证）增删改校验、最近脱敏请求展示。
 */

const api = vi.hoisted(() => ({
  getJellyfinStatus: vi.fn(),
  listJellyfinClients: vi.fn(),
  createJellyfinClient: vi.fn(),
  updateJellyfinClient: vi.fn(),
  deleteJellyfinClient: vi.fn(),
  listJellyfinRequests: vi.fn(),
  confirm: vi.fn(),
  success: vi.fn(),
  warning: vi.fn(),
  error: vi.fn(),
}))

vi.mock("~/api/jellyfin", () => ({
  getJellyfinStatus: api.getJellyfinStatus,
  listJellyfinClients: api.listJellyfinClients,
  createJellyfinClient: api.createJellyfinClient,
  updateJellyfinClient: api.updateJellyfinClient,
  deleteJellyfinClient: api.deleteJellyfinClient,
  listJellyfinRequests: api.listJellyfinRequests,
}))

vi.mock("~/ui", async (importOriginal) => {
  const actual = await importOriginal<typeof import("~/ui")>()
  return {
    ...actual,
    confirm: api.confirm,
    toast: Object.assign(actual.toast, {
      success: api.success,
      warning: api.warning,
      error: api.error,
    }),
  }
})

setLocale("en")

beforeAll(() => {
  ;(globalThis as unknown as { ResizeObserver: unknown }).ResizeObserver = class {
    observe() {}
    unobserve() {}
    disconnect() {}
  }
})

const STATUS: JellyfinCompatStatus = {
  enabled: true,
  experimental: true,
  path: "/jellyfin",
  baseUrl: "http://localhost:5244/jellyfin",
  version: "0.9.3",
  commit: "abcdef0123456789",
  sessionCount: 1,
  clientCount: 2,
}

const PASSED: JellyfinClientRecord = {
  id: 1,
  client: "Jellyfin Android TV",
  version: "0.16.0",
  platform: "Android 12",
  device: "Chromecast with Google TV",
  sample: "sample-720p.mkv",
  serverCommit: "abcdef0123456789",
  result: "passed",
  steps: "login=pass\nplay=pass",
  notes: "all good",
  verifiedAt: "2026-12-23T05:00:00Z",
  createdAt: "2026-12-23T04:00:00Z",
  updatedAt: "2026-12-23T05:00:00Z",
}

const PARTIAL: JellyfinClientRecord = {
  ...PASSED,
  id: 2,
  version: "0.15.0",
  result: "partial",
  steps: "login=pass",
  notes: null,
  verifiedAt: null,
}

const REQUESTS: JellyfinRequestEntry[] = [
  { time: "2026-12-23T05:00:00Z", method: "GET", path: "/jellyfin/Users/Me", status: 200, durationMs: 3.5, failed: false },
  {
    time: "2026-12-23T05:00:01Z",
    method: "POST",
    path: "/jellyfin/Users/AuthenticateByName",
    status: 401,
    durationMs: 1.2,
    failed: true,
  },
]

let wrapper: VueWrapper | undefined

async function settle() {
  await nextTick()
  await new Promise((resolve) => setTimeout(resolve, 0))
  await nextTick()
}

function popup(): HTMLElement | null {
  return document.querySelector<HTMLElement>('[data-slot="dialog-popup"]')
}

function buttonByText(root: ParentNode, label: string): HTMLButtonElement {
  const button = [...root.querySelectorAll<HTMLButtonElement>("button")].find(
    (node) => node.textContent?.trim() === label,
  )
  if (!button) throw new Error(`button not found: ${label}`)
  return button
}

function buttonsByText(root: ParentNode, label: string): HTMLButtonElement[] {
  return [...root.querySelectorAll<HTMLButtonElement>("button")].filter(
    (node) => node.textContent?.trim() === label,
  )
}

function setInput(input: HTMLInputElement | HTMLTextAreaElement, value: string) {
  input.value = value
  input.dispatchEvent(new Event("input"))
}

async function mountCard() {
  wrapper = mount(JellyfinCompatCard, {
    attachTo: document.body,
    global: { directives: { loading: {} } },
  })
  await flushPromises()
  await settle()
  return wrapper
}

beforeEach(() => {
  api.getJellyfinStatus.mockReset().mockResolvedValue({ code: 200, message: "success", data: STATUS })
  api.listJellyfinClients
    .mockReset()
    .mockResolvedValue({ code: 200, message: "success", data: [PASSED, PARTIAL] })
  api.listJellyfinRequests
    .mockReset()
    .mockResolvedValue({ code: 200, message: "success", data: REQUESTS })
  api.createJellyfinClient.mockReset().mockResolvedValue({ code: 200, message: "success", data: PASSED })
  api.updateJellyfinClient.mockReset().mockResolvedValue({ code: 200, message: "success", data: PASSED })
  api.deleteJellyfinClient.mockReset().mockResolvedValue({ code: 200, message: "success", data: {} })
  api.confirm.mockReset().mockResolvedValue(true)
  api.success.mockReset()
  api.warning.mockReset()
  api.error.mockReset()
})

afterEach(() => {
  wrapper?.unmount()
  wrapper = undefined
  document.querySelectorAll('[data-slot="dialog-layer"]').forEach((el) => el.remove())
  document.body.innerHTML = ""
  document.body.style.overflow = ""
})

describe("Jellyfin 兼容性卡片", () => {
  it("展示开关状态、服务地址、限制、验证记录与红色失败请求", async () => {
    const page = await mountCard()

    expect(api.getJellyfinStatus).toHaveBeenCalledTimes(1)
    expect(api.listJellyfinClients).toHaveBeenCalledTimes(1)
    expect(api.listJellyfinRequests).toHaveBeenCalledWith(20)

    const text = page.element.textContent ?? ""
    expect(text).toContain(t("jellyfin.title"))
    expect(text).toContain(t("jellyfin.state_on"))
    expect(text).toContain(t("jellyfin.experimental"))
    expect(text).toContain(STATUS.baseUrl)
    expect(text).toContain(t("jellyfin.limit_scope"))
    expect(text).toContain(t("jellyfin.limit_auth"))
    expect(text).toContain(t("jellyfin.limit_playback"))
    expect(text).toContain(t("jellyfin.limit_rollback"))
    expect(text).toContain(t("jellyfin.clients_approved", { verified: 1, total: 2 }))
    expect(text).toContain("Jellyfin Android TV")
    expect(text).toContain("0.16.0")
    expect(text).toContain(t("jellyfin.result_passed"))
    expect(text).toContain(t("jellyfin.result_partial"))
    expect(text).toContain("login=pass")
    expect(text).toContain("all good")
    expect(text).toContain("/jellyfin/Users/Me")
    expect(text).toContain("/jellyfin/Users/AuthenticateByName")

    // 失败步骤（4xx / 5xx）高亮
    const rows = [...page.element.querySelectorAll("tbody tr")]
    expect(rows).toHaveLength(2)
    expect(rows[0]?.classList.contains("is-failed")).toBe(false)
    expect(rows[1]?.classList.contains("is-failed")).toBe(true)
  })

  it("开关关闭时显示未开启与路由不可用提示", async () => {
    api.getJellyfinStatus.mockResolvedValue({
      code: 200,
      message: "success",
      data: { ...STATUS, enabled: false, sessionCount: 0 },
    })
    const page = await mountCard()
    const text = page.element.textContent ?? ""
    expect(text).toContain(t("jellyfin.state_off"))
    expect(text).toContain(t("jellyfin.switch_off_hint"))
  })

  it("加载失败时展示错误提示", async () => {
    api.getJellyfinStatus.mockResolvedValue({ code: 500, message: "boom", data: null })
    const page = await mountCard()
    expect(page.element.textContent).toContain(t("jellyfin.load_failed", { msg: "boom" }))
  })

  it("新增记录：必填校验与提交成功", async () => {
    const page = await mountCard()
    buttonByText(page.element, t("jellyfin.client_add")).click()
    await settle()

    const dialog = popup()
    expect(dialog).not.toBeNull()

    // 空表单直接保存 → 提示必填，不调用接口
    buttonByText(dialog!, t("jellyfin.save")).click()
    await settle()
    expect(api.warning).toHaveBeenCalledWith(t("jellyfin.required"))
    expect(api.createJellyfinClient).not.toHaveBeenCalled()

    const inputs = [...dialog!.querySelectorAll<HTMLInputElement>("input")].filter(
      (input) => input.type !== "checkbox",
    )
    setInput(inputs[0]!, "Jellyfin Android TV")
    setInput(inputs[1]!, "0.16.0")
    await settle()

    buttonByText(dialog!, t("jellyfin.save")).click()
    await flushPromises()
    await settle()

    expect(api.createJellyfinClient).toHaveBeenCalledTimes(1)
    expect(api.createJellyfinClient.mock.calls[0]![0]).toMatchObject({
      client: "Jellyfin Android TV",
      version: "0.16.0",
      result: "partial",
    })
    expect(api.success).toHaveBeenCalledWith(t("jellyfin.client_saved"))
    // 保存后重新加载列表与状态
    expect(api.listJellyfinClients).toHaveBeenCalledTimes(2)
  })

  it("编辑记录：列为已验证前必须填写逐项结果", async () => {
    const page = await mountCard()
    buttonsByText(page.element, t("global.edit"))[0]!.click()
    await settle()

    const dialog = popup()
    expect(dialog).not.toBeNull()
    const textareas = [...dialog!.querySelectorAll<HTMLTextAreaElement>("textarea")]
    expect(textareas.length).toBeGreaterThanOrEqual(1)
    // 清空逐项结果后保存（结果仍是 passed）→ 被前端拦住
    setInput(textareas[0]!, "")
    await settle()
    buttonByText(dialog!, t("jellyfin.save")).click()
    await settle()
    expect(api.warning).toHaveBeenCalledWith(t("jellyfin.steps_required"))
    expect(api.updateJellyfinClient).not.toHaveBeenCalled()

    // 填回逐项结果再保存 → 提交更新
    setInput(textareas[0]!, "login=pass\nplay=pass")
    await settle()
    buttonByText(dialog!, t("jellyfin.save")).click()
    await flushPromises()
    await settle()
    expect(api.updateJellyfinClient).toHaveBeenCalledTimes(1)
    const [id, input] = api.updateJellyfinClient.mock.calls[0]!
    expect(id).toBe(1)
    expect(input).toMatchObject({
      client: "Jellyfin Android TV",
      version: "0.16.0",
      result: "passed",
      steps: "login=pass\nplay=pass",
    })
    expect(api.success).toHaveBeenCalledWith(t("jellyfin.client_saved"))
  })

  it("删除记录需确认，取消时不调用接口", async () => {
    const page = await mountCard()
    api.confirm.mockResolvedValueOnce(false)
    buttonsByText(page.element, t("global.delete"))[0]!.click()
    await flushPromises()
    expect(api.deleteJellyfinClient).not.toHaveBeenCalled()

    api.confirm.mockResolvedValueOnce(true)
    buttonsByText(page.element, t("global.delete"))[0]!.click()
    await flushPromises()
    await settle()
    expect(api.deleteJellyfinClient).toHaveBeenCalledWith(1)
    expect(api.success).toHaveBeenCalledWith(t("jellyfin.client_deleted"))
    expect(api.listJellyfinClients).toHaveBeenCalledTimes(2)
  })
})

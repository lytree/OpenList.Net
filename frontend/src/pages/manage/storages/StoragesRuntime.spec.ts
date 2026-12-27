import { flushPromises, mount } from "@vue/test-utils"
import { beforeEach, expect, it, vi } from "vitest"
import { setLocale } from "~/i18n"
import Storages from "./Storages"

const api = vi.hoisted(() => ({
  listStorages: vi.fn(),
  listStorageRuntime: vi.fn(),
  getStorageCapacity: vi.fn(),
  deleteStorage: vi.fn(),
  disableStorage: vi.fn(),
  enableStorage: vi.fn(),
  loadAllStorages: vi.fn(),
}))

vi.mock("~/api/admin", () => api)
vi.mock("vue-router", () => ({ useRouter: () => ({ push: vi.fn() }) }))

beforeEach(() => {
  setLocale("zh")
  Object.values(api).forEach((fn) => fn.mockReset())
  api.getStorageCapacity.mockResolvedValue({ code: 200, data: { status: "unknown" } })
  ;(globalThis as unknown as { ResizeObserver: unknown }).ResizeObserver = class {
    observe() {}
    unobserve() {}
    disconnect() {}
  }
})

it("分列展示配置、挂载、访问时间与脱敏原因，且读取快照不触发重载", async () => {
  api.listStorages.mockResolvedValue({
    code: 200,
    data: {
      content: [
        { id: 1, mount_path: "/movies", driver: "Local", driver_name: "Local", addition: "{\"secret\":\"x\"}", order: 0, disabled: false, status: "work", modified: "2026-12-27T00:00:00Z", web_proxy: false, enable_sign: false },
        { id: 2, mount_path: "/off", driver: "Local", driver_name: "Local", addition: "{}", order: 1, disabled: true, status: "work", modified: "2026-12-27T00:00:00Z", web_proxy: false, enable_sign: false },
      ],
      total: 2,
    },
  })
  api.listStorageRuntime.mockResolvedValue({
    code: 200,
    data: [
      {
        storageId: 1,
        mountPath: "/movies",
        enabled: true,
        mountState: "mounted",
        generation: 3,
        changedAt: "2026-12-27T00:00:00Z",
        lastAccessState: "failed",
        checkedAt: "2026-12-27T00:05:00Z",
        reasonCode: "access_failed",
      },
      {
        storageId: 2,
        mountPath: "/off",
        enabled: false,
        mountState: "pending",
        generation: 2,
        lastAccessState: "unknown",
      },
    ],
  })

  const wrapper = mount(Storages)
  await flushPromises()

  const text = wrapper.text()
  expect(text).toContain("配置")
  expect(text).toContain("挂载")
  expect(text).toContain("最近访问")
  expect(text).toContain("脱敏原因")
  expect(text).toContain("已启用")
  expect(text).toContain("已挂载")
  expect(text).toContain("最近访问失败")
  expect(text).toContain("访问失败")
  expect(text).toContain("已禁用")
  expect(text).toContain("待加载")
  expect(text).toContain("未验证")
  expect(text).not.toContain("secret")
  expect(api.loadAllStorages).not.toHaveBeenCalled()
  expect(api.listStorageRuntime).toHaveBeenCalledTimes(1)
})

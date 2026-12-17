import { afterEach, beforeAll, beforeEach, describe, expect, it, vi } from "vitest"
import { flushPromises, mount, type VueWrapper } from "@vue/test-utils"
import { nextTick } from "vue"
import { MediaLibraryType } from "~/api/media"
import type { MediaLibrary, MediaOperation } from "~/api/media"
import { setLocale, t } from "~/i18n"
import MediaCleanup from "./MediaCleanup"

/**
 * 数据清理页的回收站恢复预览接线。
 *
 * 恢复曾经是点了就直接搬文件；现在必须先向后端要一个 <c>state=preview</c> 的整理任务，
 * 展示源/目标路径，确认后 apply、取消后 cancel。这里守的正是这条两段式路径。
 */

const api = vi.hoisted(() => ({
  listLibraries: vi.fn(),
  listOrphans: vi.fn(),
  listDuplicates: vi.fn(),
  getTrash: vi.fn(),
  listOperations: vi.fn(),
  previewOrganize: vi.fn(),
  controlOperation: vi.fn(),
}))

const toastMock = vi.hoisted(() => ({ success: vi.fn(), error: vi.fn() }))

vi.mock("vue-router", () => ({
  useRoute: () => ({ query: {} }),
  useRouter: () => ({ push: vi.fn(), replace: vi.fn() }),
}))

vi.mock("~/api/media", async (importOriginal) => {
  const actual = await importOriginal<typeof import("~/api/media")>()
  return {
    ...actual,
    mediaListLibraries: api.listLibraries,
    mediaListOrphans: api.listOrphans,
    mediaListDuplicates: api.listDuplicates,
    mediaGetTrash: api.getTrash,
    mediaListOperations: api.listOperations,
    mediaPreviewOrganize: api.previewOrganize,
    mediaControlOperation: api.controlOperation,
  }
})

vi.mock("~/ui", async (importOriginal) => {
  const actual = await importOriginal<typeof import("~/ui")>()
  return {
    ...actual,
    toast: Object.assign(actual.toast, {
      success: toastMock.success,
      error: toastMock.error,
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

const LIBRARY: MediaLibrary = {
  id: 5,
  name: "电影",
  path: "/test/lib",
  type: MediaLibraryType.Movie,
  auto_scan: false,
  private: false,
  trash_directory: "/test/trash",
  created_by: 1,
  createdAt: "2026-01-01T00:00:00Z",
  updatedAt: "2026-01-01T00:00:00Z",
}

const TRASH_PATH = "/test/trash/test/lib/a.mkv"

const PREVIEW: MediaOperation = {
  id: 42,
  libraryId: 5,
  kind: "restore",
  state: "preview",
  fileId: null,
  source: TRASH_PATH,
  target: "/test/lib/a.mkv",
  size: 1024,
  stamp: 1,
  updated: "2026-01-01T00:00:00Z",
}

let wrapper: VueWrapper | undefined

async function settle() {
  await nextTick()
  await new Promise((resolve) => setTimeout(resolve, 0))
  await nextTick()
}

function popups(): HTMLElement[] {
  return [...document.querySelectorAll<HTMLElement>('[data-slot="dialog-popup"]')]
}

function clickButton(root: ParentNode, label: string) {
  const button = [...root.querySelectorAll<HTMLButtonElement>("button")].find(
    (node) => node.textContent?.trim() === label,
  )
  if (!button) throw new Error(`找不到按钮：${label}`)
  button.click()
}

async function mountAndSelectLibrary() {
  wrapper = mount(MediaCleanup, {
    attachTo: document.body,
    global: { directives: { loading: {} } },
  })
  await flushPromises()
  await settle()

  await wrapper.find('[role="combobox"]').trigger("click")
  await nextTick()
  const option = [...document.querySelectorAll<HTMLElement>('[role="option"]')].find((node) =>
    node.textContent?.includes(LIBRARY.name),
  )
  if (!option) throw new Error("找不到媒体库选项")
  option.click()
  await nextTick()
  await flushPromises()
  await settle()
  return wrapper
}

async function openRestorePreview() {
  await mountAndSelectLibrary()
  expect(api.getTrash).toHaveBeenCalledWith(LIBRARY.id)
  await wrapper!.find(".ol-cleanup-trash-row button").trigger("click")
  await flushPromises()
  await settle()

  expect(api.previewOrganize).toHaveBeenCalledWith(LIBRARY.id, { trashPath: TRASH_PATH })
  const popup = popups().find((node) => node.querySelector(".ol-organize-preview"))
  if (!popup) throw new Error("恢复预览对话框未打开")
  expect(popup.textContent).toContain(TRASH_PATH)
  expect(popup.textContent).toContain(PREVIEW.target!)
  return popup
}

beforeEach(() => {
  api.listLibraries.mockReset().mockResolvedValue({ code: 200, message: "success", data: [LIBRARY] })
  api.listOrphans.mockReset().mockResolvedValue({ code: 200, message: "success", data: [] })
  api.listDuplicates.mockReset().mockResolvedValue({ code: 200, message: "success", data: [] })
  api.getTrash.mockReset().mockResolvedValue({
    code: 200,
    message: "success",
    data: { directory: "/test/trash", paths: [TRASH_PATH] },
  })
  api.listOperations.mockReset().mockResolvedValue({ code: 200, message: "success", data: [] })
  api.previewOrganize
    .mockReset()
    .mockResolvedValue({ code: 200, message: "success", data: PREVIEW })
  api.controlOperation.mockReset().mockResolvedValue({ code: 200, message: "success", data: {} })
  toastMock.success.mockReset()
  toastMock.error.mockReset()
})

afterEach(() => {
  wrapper?.unmount()
  wrapper = undefined
  document.querySelectorAll('[data-slot="dialog-layer"]').forEach((el) => el.remove())
  document.body.innerHTML = ""
  document.body.style.overflow = ""
})

describe("MediaCleanup 回收站恢复预览", () => {
  it("点击恢复先出预览，确认后 apply 并刷新清单", async () => {
    const popup = await openRestorePreview()
    expect(api.controlOperation).not.toHaveBeenCalled()

    clickButton(popup, t("media.cleanup.op_apply"))
    await flushPromises()
    await settle()

    expect(api.controlOperation).toHaveBeenCalledWith(PREVIEW.id, "apply")
    expect(toastMock.success).toHaveBeenCalledWith(t("media.cleanup.restored"))
    // 初次选库拉一次回收站；确认后重新拉取
    expect(api.getTrash).toHaveBeenCalledTimes(2)
  })

  it("取消预览会调用 cancel 并且不申请 apply", async () => {
    const popup = await openRestorePreview()

    clickButton(popup, t("media.cleanup.op_cancel"))
    await flushPromises()
    await settle()

    expect(api.controlOperation).toHaveBeenCalledWith(PREVIEW.id, "cancel")
    expect(api.controlOperation).not.toHaveBeenCalledWith(PREVIEW.id, "apply")
    expect(api.getTrash).toHaveBeenCalledTimes(1)
  })

  it("预览失败时提示错误且不打开确认框", async () => {
    api.previewOrganize.mockResolvedValue({
      code: 409,
      message: "Missing source or occupied target",
      data: null,
    })
    await mountAndSelectLibrary()
    await wrapper!.find(".ol-cleanup-trash-row button").trigger("click")
    await flushPromises()
    await settle()

    expect(toastMock.error).toHaveBeenCalledWith("Missing source or occupied target")
    expect(popups().some((node) => node.querySelector(".ol-organize-preview"))).toBe(false)
    expect(api.controlOperation).not.toHaveBeenCalled()
  })
})

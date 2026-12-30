import { afterEach, beforeAll, beforeEach, describe, expect, it, vi } from "vitest"
import { flushPromises, mount, type VueWrapper } from "@vue/test-utils"
import { nextTick } from "vue"
import { MediaLibraryType, ORGANIZE_PATTERNS } from "~/api/media"
import type {
  MediaLibrary,
  MediaOperation,
  OrganizeBatch,
  OrganizeBatchSummary,
} from "~/api/media"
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
  listOrganizeBatches: vi.fn(),
  getOrganizeBatch: vi.fn(),
  confirmOrganize: vi.fn(),
  cancelOrganize: vi.fn(),
  undoOrganize: vi.fn(),
  previewEmptyTrash: vi.fn(),
  emptyTrash: vi.fn(),
}))

const toastMock = vi.hoisted(() => ({ success: vi.fn(), error: vi.fn() }))
const routerPush = vi.hoisted(() => vi.fn())

vi.mock("vue-router", () => ({
  useRoute: () => ({ query: {} }),
  useRouter: () => ({ push: routerPush, replace: vi.fn() }),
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
    mediaListOrganizeBatches: api.listOrganizeBatches,
    mediaGetOrganizeBatch: api.getOrganizeBatch,
    mediaConfirmOrganize: api.confirmOrganize,
    mediaCancelOrganize: api.cancelOrganize,
    mediaUndoOrganize: api.undoOrganize,
    mediaEmptyTrash: api.emptyTrash,
  }
})

vi.mock("~/api/media/cleanup", async (importOriginal) => {
  const actual = await importOriginal<typeof import("~/api/media/cleanup")>()
  return { ...actual, mediaPreviewEmptyTrash: api.previewEmptyTrash }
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
const NOW = "2026-01-01T00:00:00Z"

const BATCH_SUMMARY: OrganizeBatchSummary = {
  id: 9,
  libraryId: 5,
  preset: "movie",
  pattern: ORGANIZE_PATTERNS.movie,
  revision: 2,
  state: "preview",
  error: null,
  createdAt: NOW,
  updatedAt: NOW,
  readyGroups: 1,
  conflictGroups: 1,
  skippedGroups: 0,
  itemCount: 2,
}

const BATCH_PREVIEW: OrganizeBatch = {
  ...BATCH_SUMMARY,
  groups: [
    {
      id: 101,
      batchId: 9,
      ordinal: 1,
      label: "Alien (1979)",
      state: "ready",
      reason: null,
      detail: null,
      updatedAt: NOW,
      items: [
        {
          id: 1,
          batchId: 9,
          groupId: 101,
          fileId: 5,
          role: "video",
          source: "/test/raw/Alien.1080p.mkv",
          target: "/test/Alien (1979)/Alien (1979) - 1080p.mkv",
          size: 2048,
          stamp: 1,
          storage: "/test",
          storageVersion: "1:1",
          state: "pending",
          error: null,
          updatedAt: NOW,
        },
      ],
    },
    {
      id: 102,
      batchId: 9,
      ordinal: 2,
      label: "NoYear",
      state: "conflict",
      reason: "missing_value",
      detail: "missing value for 'year'",
      updatedAt: NOW,
      items: [
        {
          id: 2,
          batchId: 9,
          groupId: 102,
          fileId: 6,
          role: "video",
          source: "/test/raw/NoYear.1080p.mkv",
          target: "",
          size: 1024,
          stamp: 1,
          storage: "/test",
          storageVersion: "1:1",
          state: "conflict",
          error: "missing_value",
          updatedAt: NOW,
        },
      ],
    },
  ],
}

const BATCH_DONE: OrganizeBatch = {
  ...BATCH_PREVIEW,
  revision: 3,
  state: "completed",
  readyGroups: 0,
  groups: [
    {
      ...BATCH_PREVIEW.groups[0]!,
      state: "completed",
      items: [{ ...BATCH_PREVIEW.groups[0]!.items[0]!, state: "completed" }],
    },
    BATCH_PREVIEW.groups[1]!,
  ],
}

const BATCH_UNDONE: OrganizeBatch = {
  ...BATCH_DONE,
  revision: 4,
  state: "undone",
  groups: BATCH_DONE.groups.map((group) =>
    group.id === 101
      ? { ...group, state: "undone", items: group.items.map((item) => ({ ...item, state: "undone" })) }
      : group,
  ),
}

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
  api.listOrganizeBatches.mockReset().mockResolvedValue({ code: 200, message: "success", data: [] })
  api.getOrganizeBatch.mockReset()
  api.confirmOrganize.mockReset()
  api.cancelOrganize.mockReset()
  api.undoOrganize.mockReset()
  api.previewEmptyTrash.mockReset().mockResolvedValue({
    code: 200, message: "success", data: {
      token: "fresh-token", action: "trash", targetId: LIBRARY.id, libraryId: LIBRARY.id,
      permanent: true, path: "/test/trash", totalBytes: 1024,
      files: [{ path: TRASH_PATH, size: 1024, stamp: 1, revision: 0 }],
      directories: [], removesEmptyDirectories: true, expiresAt: NOW,
    },
  })
  api.emptyTrash.mockReset().mockResolvedValue({ code: 200, message: "success", data: {} })
  toastMock.success.mockReset()
  toastMock.error.mockReset()
  routerPush.mockReset()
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

describe("MediaCleanup 批量整理记录", () => {
  it("展示历史批次，查看后可确认选中组并刷新记录", async () => {
    api.listOrganizeBatches.mockResolvedValue({
      code: 200,
      message: "success",
      data: [BATCH_SUMMARY],
    })
    api.getOrganizeBatch.mockResolvedValue({
      code: 200,
      message: "success",
      data: BATCH_PREVIEW,
    })
    api.confirmOrganize.mockResolvedValue({
      code: 200,
      message: "success",
      data: BATCH_DONE,
    })
    const page = await mountAndSelectLibrary()
    expect(api.listOrganizeBatches).toHaveBeenCalledWith(5)
    expect(page.element.textContent).toContain(ORGANIZE_PATTERNS.movie)
    expect(page.element.textContent).toContain(
      t("media.cleanup.batch_summary", { ready: 1, conflict: 1, skipped: 0 }),
    )

    clickButton(page.element, t("media.cleanup.view"))
    await flushPromises()
    await settle()
    expect(api.getOrganizeBatch).toHaveBeenCalledWith(9)
    const popup = popups().find((node) => node.querySelector(".ol-organize-batch"))
    if (!popup) throw new Error("批量整理对话框未打开")
    // 历史查看不显示模板编辑（避免用丢失的范围重算整库）
    expect(popup.querySelector(".ol-organize-batch-editor")).toBeNull()
    expect(popup.textContent).toContain("Alien (1979)")

    clickButton(popup, t("media.organize_batch.confirm_count", { count: 1 }))
    await flushPromises()
    await settle()
    expect(api.confirmOrganize).toHaveBeenCalledWith(9, 2, [101])
    expect(toastMock.success).toHaveBeenCalledWith(t("media.organize_batch.done"))
    expect(api.getTrash).toHaveBeenCalledTimes(2)
    expect(api.listOrganizeBatches).toHaveBeenCalledTimes(2)
  })

  it("已完成批次可撤销并提示结果", async () => {
    api.listOrganizeBatches.mockResolvedValue({
      code: 200,
      message: "success",
      data: [{ ...BATCH_SUMMARY, state: "completed", revision: 3, readyGroups: 0, error: null }],
    })
    api.getOrganizeBatch.mockResolvedValue({
      code: 200,
      message: "success",
      data: BATCH_DONE,
    })
    api.undoOrganize.mockResolvedValue({
      code: 200,
      message: "success",
      data: BATCH_UNDONE,
    })
    const page = await mountAndSelectLibrary()
    clickButton(page.element, t("media.cleanup.view"))
    await flushPromises()
    await settle()

    const popup = popups().find((node) => node.querySelector(".ol-organize-batch"))
    if (!popup) throw new Error("批量整理对话框未打开")
    clickButton(popup, t("media.organize_batch.undo"))
    await flushPromises()
    await settle()

    expect(api.undoOrganize).toHaveBeenCalledWith(9, 3)
    expect(toastMock.success).toHaveBeenCalledWith(t("media.organize_batch.undone"))
    expect(api.getTrash).toHaveBeenCalledTimes(2)
    expect(api.listOrganizeBatches).toHaveBeenCalledTimes(2)
  })

  it("预览批次可取消计划并关闭对话框", async () => {
    api.listOrganizeBatches.mockResolvedValue({
      code: 200,
      message: "success",
      data: [BATCH_SUMMARY],
    })
    api.getOrganizeBatch.mockResolvedValue({
      code: 200,
      message: "success",
      data: BATCH_PREVIEW,
    })
    api.cancelOrganize.mockResolvedValue({
      code: 200,
      message: "success",
      data: { ...BATCH_PREVIEW, revision: 3, state: "cancelled" },
    })
    const page = await mountAndSelectLibrary()
    clickButton(page.element, t("media.cleanup.view"))
    await flushPromises()
    await settle()

    const popup = popups().find((node) => node.querySelector(".ol-organize-batch"))
    if (!popup) throw new Error("批量整理对话框未打开")
    clickButton(popup, t("media.organize_batch.cancel"))
    await flushPromises()
    await settle()

    expect(api.cancelOrganize).toHaveBeenCalledWith(9, 2)
    expect(toastMock.success).toHaveBeenCalledWith(t("media.organize_batch.cancelled"))
    // 浮层退场动画保留 150ms，等它真正卸载。
    await new Promise((resolve) => setTimeout(resolve, 200))
    await settle()
    expect(popups().some((node) => node.querySelector(".ol-organize-batch"))).toBe(false)
    expect(api.listOrganizeBatches).toHaveBeenCalledTimes(2)
  })
})

describe("Historical operation review", () => {
  it("blocks stale rename undo and routes to fresh current selection without replay", async () => {
    api.listOperations.mockResolvedValue({
      code: 200, message: "success", data: [{ ...PREVIEW, kind: "rename", state: "completed", reviewRequired: true }],
    })
    const page = await mountAndSelectLibrary()
    expect(page.text()).toContain(t("media.organize_review_required"))
    const labels = page.findAll("button").map(b => b.text().trim())
    expect(labels).not.toContain(t("media.cleanup.op_undo"))
    clickButton(page.element, t("media.organize_review_action"))
    await flushPromises()
    expect(routerPush).toHaveBeenCalledWith("/@manage/media-items")
    expect(api.controlOperation).not.toHaveBeenCalled()
    expect(api.previewOrganize).not.toHaveBeenCalled()
  })

  it("stale restore still requires choosing an actual current trash entry again", async () => {
    api.listOperations.mockResolvedValue({
      code: 200, message: "success", data: [{ ...PREVIEW, reviewRequired: true }],
    })
    const page = await mountAndSelectLibrary()
    expect(page.findAll("button").map(b => b.text().trim())).not.toContain(t("media.cleanup.op_apply"))
    clickButton(page.element, t("media.organize_review_action"))
    await flushPromises()
    await settle()
    expect(api.previewOrganize).not.toHaveBeenCalled()
    expect(api.controlOperation).not.toHaveBeenCalled()
    await page.find(".ol-cleanup-trash-row button").trigger("click")
    await flushPromises()
    expect(api.previewOrganize).toHaveBeenCalledWith(LIBRARY.id, { trashPath: TRASH_PATH })
  })
})

describe("Physical trash preview", () => {
  it("requires explicit preview and permanent confirm; cancellation does not delete", async () => {
    const page = await mountAndSelectLibrary()
    clickButton(page.element, t("media.cleanup.empty_trash"))
    await flushPromises(); await settle()
    const popup = popups().find(p => p.querySelector(".ol-physical-review"))
    expect(popup?.textContent).toContain(TRASH_PATH)
    expect(api.previewEmptyTrash).toHaveBeenCalledWith(LIBRARY.id)
    expect(api.emptyTrash).not.toHaveBeenCalled()
    clickButton(popup!, t("media.cleanup.op_cancel"))
    await new Promise(r => setTimeout(r, 200))
    await settle()
    expect(api.emptyTrash).not.toHaveBeenCalled()
    clickButton(page.element, t("media.cleanup.empty_trash"))
    await flushPromises(); await settle()
    const fresh = popups().find(p => p.querySelector(".ol-physical-review"))!
    clickButton(fresh, t("media.physical_review_confirm_permanent"))
    await flushPromises(); await settle()
    expect(api.emptyTrash).toHaveBeenCalledWith(LIBRARY.id, "fresh-token", true)
  })

  it("distinguishes unavailable trash from empty and hides destructive action", async () => {
    api.getTrash.mockResolvedValue({ code: 409, message: "trash_unavailable" })
    const page = await mountAndSelectLibrary()
    expect(page.text()).toContain(t("media.trash_unavailable"))
    expect(page.findAll("button").map(b => b.text().trim())).not.toContain(t("media.cleanup.empty_trash"))
    expect(api.previewEmptyTrash).not.toHaveBeenCalled()
  })
})

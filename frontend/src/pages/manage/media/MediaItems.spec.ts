import { afterEach, beforeAll, beforeEach, describe, expect, it, vi } from "vitest"
import { flushPromises, mount, type VueWrapper } from "@vue/test-utils"
import { createApp, nextTick } from "vue"
import { VxeTableMenuModule } from "vxe-table"
import { MediaItemStatus, MediaLibraryType, ORGANIZE_PATTERNS } from "~/api/media"
import type {
  MediaFile,
  MediaItem,
  MediaLibrary,
  MediaOperation,
  OrganizeBatch,
} from "~/api/media"
import { setLocale, t } from "~/i18n"
import MediaItems from "./MediaItems"

/**
 * 条目管理页的批量操作与整理预览接线。
 *
 * 批量标签 / 批量修改由后端端点完成，这里守的是前端的输入整理与护栏：
 * 逗号（中英文）/换行切分并去空白、年份与评分范围校验、空修改不提交、
 * 成功后清空选择并刷新；重命名则必须先拿到预览任务，确认后 apply、取消后 cancel。
 */

const api = vi.hoisted(() => ({
  listItems: vi.fn(),
  listLibraries: vi.fn(),
  listItemFiles: vi.fn(),
  missingFiles: vi.fn(),
  batchItemTags: vi.fn(),
  batchCorrectItems: vi.fn(),
  previewOrganize: vi.fn(),
  controlOperation: vi.fn(),
  scrapeItem: vi.fn(),
  setFileScrape: vi.fn(),
  planOrganize: vi.fn(),
  confirmOrganize: vi.fn(),
  cancelOrganize: vi.fn(),
  undoOrganize: vi.fn(),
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
    mediaListItems: api.listItems,
    mediaListLibraries: api.listLibraries,
    mediaListItemFiles: api.listItemFiles,
    mediaMissingFiles: api.missingFiles,
    mediaBatchItemTags: api.batchItemTags,
    mediaBatchCorrectItems: api.batchCorrectItems,
    mediaPreviewOrganize: api.previewOrganize,
    mediaControlOperation: api.controlOperation,
    mediaScrapeItem: api.scrapeItem,
    mediaSetFileScrape: api.setFileScrape,
    mediaPlanOrganize: api.planOrganize,
    mediaConfirmOrganize: api.confirmOrganize,
    mediaCancelOrganize: api.cancelOrganize,
    mediaUndoOrganize: api.undoOrganize,
    mediaImageLink: () => "about:blank",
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
  VxeTableMenuModule.install(createApp({ render: () => null }) as never)
})

const LIBRARY: MediaLibrary = {
  id: 1,
  name: "电影",
  path: "/test/lib",
  type: MediaLibraryType.Movie,
  auto_scan: false,
  private: false,
  trash_directory: null,
  created_by: 1,
  createdAt: "2026-01-01T00:00:00Z",
  updatedAt: "2026-01-01T00:00:00Z",
}

const ITEMS: MediaItem[] = [
  {
    id: 11,
    library_id: 1,
    type: MediaLibraryType.Movie,
    title: "甲",
    year: 2020,
    status: MediaItemStatus.Matched,
    directory_path: "/test/lib/a",
    createdAt: "2026-01-01T00:00:00Z",
    updatedAt: "2026-01-01T00:00:00Z",
  },
  {
    id: 12,
    library_id: 1,
    type: MediaLibraryType.Movie,
    title: "乙",
    status: MediaItemStatus.Pending,
    directory_path: "/test/lib/b",
    createdAt: "2026-01-01T00:00:00Z",
    updatedAt: "2026-01-01T00:00:00Z",
  },
]

const FILE: MediaFile = {
  id: 31,
  item_id: 11,
  path: "/test/lib/a/old.mkv",
  size: 100,
  scrape_enabled: true,
  createdAt: "2026-01-01T00:00:00Z",
}

const PREVIEW: MediaOperation = {
  id: 21,
  libraryId: 1,
  kind: "rename",
  state: "preview",
  fileId: 31,
  source: "/test/lib/a/old.mkv",
  target: "/test/lib/a/new.mkv",
  size: 100,
  stamp: 1,
  updated: "2026-01-01T00:00:00Z",
}

let wrapper: VueWrapper | undefined

const NOW = "2026-01-01T00:00:00Z"

const BATCH_PREVIEW: OrganizeBatch = {
  id: 9,
  libraryId: 1,
  preset: "movie",
  pattern: ORGANIZE_PATTERNS.movie,
  revision: 2,
  state: "preview",
  error: null,
  createdAt: NOW,
  updatedAt: NOW,
  readyGroups: 1,
  conflictGroups: 0,
  skippedGroups: 0,
  itemCount: 1,
  groups: [
    {
      id: 101,
      batchId: 9,
      ordinal: 1,
      label: "甲 (2020)",
      state: "ready",
      reason: null,
      detail: null,
      updatedAt: NOW,
      items: [
        {
          id: 1,
          batchId: 9,
          groupId: 101,
          fileId: 31,
          role: "video",
          source: "/test/lib/a/old.mkv",
          target: "/test/lib/甲 (2020)/甲 (2020).mkv",
          size: 100,
          stamp: 1,
          storage: "/test",
          storageVersion: "1:1",
          state: "pending",
          error: null,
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
  ],
}

const BATCH_CANCELLED: OrganizeBatch = {
  ...BATCH_PREVIEW,
  revision: 3,
  state: "cancelled",
}

async function settle() {
  await nextTick()
  await new Promise((resolve) => setTimeout(resolve, 0))
  await nextTick()
}

async function mountPage() {
  wrapper = mount(MediaItems, {
    attachTo: document.body,
    // 全局 v-loading 指令在 main.tsx 注册，单测里给个空实现避免 Vue 告警刷屏
    global: { directives: { loading: {} } },
  })
  await flushPromises()
  await settle()
  return wrapper
}

function popups(): HTMLElement[] {
  return [...document.querySelectorAll<HTMLElement>('[data-slot="dialog-popup"]')]
}

function lastPopup(): HTMLElement {
  const all = popups()
  const popup = all[all.length - 1]
  if (!popup) throw new Error("没有打开的对话框")
  return popup
}

function clickButton(root: ParentNode, label: string) {
  const button = [...root.querySelectorAll<HTMLButtonElement>("button")].find(
    (node) => node.textContent?.trim() === label,
  )
  if (!button) throw new Error(`找不到按钮：${label}`)
  button.click()
}

function setNativeInput(input: HTMLInputElement, value: string) {
  input.value = value
  input.dispatchEvent(new Event("input", { bubbles: true }))
}

function popupInput(placeholder: string): HTMLInputElement {
  const input = [...lastPopup().querySelectorAll<HTMLInputElement>("input")].find(
    (node) => node.placeholder === placeholder,
  )
  if (!input) throw new Error(`找不到输入框：${placeholder}`)
  return input
}

async function selectRow(title: string) {
  await wrapper!.find(`input[aria-label="${title}"]`).trigger("change")
  await nextTick()
}

async function openFilesDialog() {
  const titles = wrapper!.findAll(".ol-manage-row-ops span")
  const span = titles.find((node) => node.attributes("title") === t("media.items.action_files"))
  if (!span) throw new Error("找不到文件面板入口")
  await span.find("button").trigger("click")
  await flushPromises()
  await settle()
}

async function openRenameAndPreview(name: string) {
  await openFilesDialog()
  expect(api.listItemFiles).toHaveBeenCalledWith(11)
  clickButton(lastPopup(), t("media.items.rename"))
  await settle()

  const renameInput = popupInput(t("media.items.rename_name"))
  expect(renameInput.value).toBe("old")
  setNativeInput(renameInput, name)
  await nextTick()
  clickButton(lastPopup(), t("media.items.rename"))
  await flushPromises()
  await settle()
}

beforeEach(() => {
  api.listItems.mockReset().mockResolvedValue({
    code: 200,
    message: "success",
    data: { content: ITEMS, total: ITEMS.length },
  })
  api.listLibraries.mockReset().mockResolvedValue({ code: 200, message: "success", data: [LIBRARY] })
  api.listItemFiles.mockReset().mockResolvedValue({ code: 200, message: "success", data: [FILE] })
  api.missingFiles.mockReset().mockResolvedValue({code:200,data:[]})
  api.batchItemTags.mockReset().mockResolvedValue({
    code: 200,
    message: "success",
    data: { updated: 2 },
  })
  api.batchCorrectItems.mockReset().mockResolvedValue({
    code: 200,
    message: "success",
    data: { updated: 1 },
  })
  api.previewOrganize.mockReset().mockResolvedValue({ code: 200, message: "success", data: PREVIEW })
  api.controlOperation.mockReset().mockResolvedValue({ code: 200, message: "success", data: {} })
  api.scrapeItem.mockReset()
  api.setFileScrape.mockReset()
  api.planOrganize
    .mockReset()
    .mockResolvedValue({ code: 200, message: "success", data: BATCH_PREVIEW })
  api.confirmOrganize
    .mockReset()
    .mockResolvedValue({ code: 200, message: "success", data: BATCH_DONE })
  api.cancelOrganize
    .mockReset()
    .mockResolvedValue({ code: 200, message: "success", data: BATCH_CANCELLED })
  api.undoOrganize.mockReset().mockResolvedValue({ code: 200, message: "success", data: BATCH_DONE })
  toastMock.success.mockReset()
  toastMock.error.mockReset()
  sessionStorage.clear()
})

afterEach(() => {
  wrapper?.unmount()
  wrapper = undefined
  document.querySelectorAll('[data-slot="dialog-layer"]').forEach((el) => el.remove())
  document.body.innerHTML = ""
  document.body.style.overflow = ""
})

describe("MediaItems 批量操作", () => {
  it("全选后批量加/减标签会切分输入、提交选中 id 并刷新", async () => {
    const page = await mountPage()

    await page.find('.ol-media-items-filters input[type="checkbox"]').trigger("change")
    await nextTick()
    const bar = page.find(".ol-media-items-batch")
    expect(bar.exists()).toBe(true)
    expect(bar.text()).toContain("2")

    clickButton(bar.element, t("media.items.batch_tags"))
    await flushPromises()
    await settle()

    setNativeInput(popupInput(t("media.items.batch_add_tags")), " 收藏, 4K，高分 ")
    setNativeInput(popupInput(t("media.items.batch_remove_tags")), " 动作 ， 旧 ")
    await nextTick()
    clickButton(lastPopup(), t("media.items.batch_apply"))
    await flushPromises()
    await settle()

    expect(api.batchItemTags).toHaveBeenCalledWith(
      [11, 12],
      ["收藏", "4K", "高分"],
      ["动作", "旧"],
    )
    expect(toastMock.success).toHaveBeenCalledWith(
      t("media.items.batch_done", { count: 2 }),
    )
    // 成功后清空选择并重新拉列表
    expect(page.find(".ol-media-items-batch").exists()).toBe(false)
    expect(api.listItems).toHaveBeenCalledTimes(2)
  })

  it("批量修改拒绝空修改与越界年份/评分，合法字段才提交", async () => {
    const page = await mountPage()
    await selectRow("甲")

    clickButton(page.find(".ol-media-items-batch").element, t("media.items.batch_edit"))
    await settle()

    clickButton(lastPopup(), t("media.items.batch_apply"))
    await settle()
    expect(toastMock.error).toHaveBeenLastCalledWith(t("media.items.batch_empty"))
    expect(api.batchCorrectItems).not.toHaveBeenCalled()

    setNativeInput(popupInput(t("media.items.batch_year")), "1500")
    await nextTick()
    clickButton(lastPopup(), t("media.items.batch_apply"))
    await settle()
    expect(toastMock.error).toHaveBeenLastCalledWith(t("media.items.batch_year_invalid"))

    setNativeInput(popupInput(t("media.items.batch_year")), "")
    setNativeInput(popupInput(t("media.items.batch_rating")), "11")
    await nextTick()
    clickButton(lastPopup(), t("media.items.batch_apply"))
    await settle()
    expect(toastMock.error).toHaveBeenLastCalledWith(t("media.items.batch_rating_invalid"))
    expect(api.batchCorrectItems).not.toHaveBeenCalled()

    setNativeInput(popupInput(t("media.items.batch_rating")), "8.5")
    setNativeInput(popupInput(t("media.items.batch_title")), " 新标题 ")
    setNativeInput(popupInput(t("media.items.batch_year")), "2024")
    setNativeInput(popupInput(t("media.items.batch_overview")), " 新简介 ")
    await nextTick()
    clickButton(lastPopup(), t("media.items.batch_apply"))
    await flushPromises()
    await settle()

    expect(api.batchCorrectItems).toHaveBeenCalledWith([11], {
      title: "新标题",
      year: 2024,
      rating: 8.5,
      overview: "新简介",
    })
    expect(toastMock.success).toHaveBeenCalledWith(
      t("media.items.batch_done", { count: 1 }),
    )
    expect(page.find(".ol-media-items-batch").exists()).toBe(false)
    expect(api.listItems).toHaveBeenCalledTimes(2)
  })
})

describe("MediaItems 重命名整理预览", () => {
  it("提交重命名先创建预览，确认后 apply 并刷新文件列表", async () => {
    await mountPage()
    await openRenameAndPreview("new")

    expect(api.previewOrganize).toHaveBeenCalledWith(1, { fileId: 31, name: "new" })
    expect(api.controlOperation).not.toHaveBeenCalled()

    const previewPopup = popups().find((popup) => popup.querySelector(".ol-organize-preview"))
    expect(previewPopup).toBeTruthy()
    expect(previewPopup!.textContent).toContain(PREVIEW.source!)
    expect(previewPopup!.textContent).toContain(PREVIEW.target!)

    clickButton(previewPopup!, t("media.cleanup.op_apply"))
    await flushPromises()
    await settle()

    expect(api.controlOperation).toHaveBeenCalledWith(PREVIEW.id, "apply")
    expect(toastMock.success).toHaveBeenCalledWith(t("media.items.renamed"))
    // 初次打开文件面板 + 执行后刷新
    expect(api.listItemFiles).toHaveBeenCalledTimes(2)
  })

  it("取消整理预览会调用 cancel 收掉预览任务", async () => {
    await mountPage()
    await openRenameAndPreview("new")

    const previewPopup = popups().find((popup) => popup.querySelector(".ol-organize-preview"))
    expect(previewPopup).toBeTruthy()
    clickButton(previewPopup!, t("media.cleanup.op_cancel"))
    await flushPromises()
    await settle()

    expect(api.controlOperation).toHaveBeenCalledWith(PREVIEW.id, "cancel")
    expect(api.controlOperation).not.toHaveBeenCalledWith(PREVIEW.id, "apply")
    expect(api.listItemFiles).toHaveBeenCalledTimes(1)
  })

  it("预览创建失败时提示错误且不打开确认框", async () => {
    api.previewOrganize.mockResolvedValue({
      code: 409,
      message: "destination occupied",
      data: null,
    })
    await mountPage()
    await openRenameAndPreview("new")

    expect(toastMock.error).toHaveBeenCalledWith("destination occupied")
    expect(popups().some((popup) => popup.querySelector(".ol-organize-preview"))).toBe(false)
    expect(api.controlOperation).not.toHaveBeenCalled()
  })
})

describe("MediaItems 批量整理计划", () => {
  it("选中条目后按库范围生成计划，确认选中组后执行并刷新", async () => {
    const page = await mountPage()
    await selectRow("甲")
    clickButton(page.find(".ol-media-items-batch").element, t("media.organize_batch.button"))
    await flushPromises()
    await settle()

    expect(api.planOrganize).toHaveBeenCalledWith(1, {
      preset: "movie",
      pattern: ORGANIZE_PATTERNS.movie,
      itemIds: [11],
    })
    const popup = lastPopup()
    expect(popup.querySelector(".ol-organize-batch")).not.toBeNull()
    expect(popup.textContent).toContain("甲 (2020)")
    expect(popup.textContent).toContain("/test/lib/甲 (2020)/甲 (2020).mkv")

    clickButton(popup, t("media.organize_batch.confirm_count", { count: 1 }))
    await flushPromises()
    await settle()

    expect(api.confirmOrganize).toHaveBeenCalledWith(9, 2, [101])
    expect(toastMock.success).toHaveBeenCalledWith(t("media.organize_batch.done"))
    expect(api.listItems).toHaveBeenCalledTimes(2)
    // 完成后对话框切到可撤销状态
    expect(lastPopup().textContent).toContain(t("media.organize_batch.undo"))
  })

  it("取消计划调用 cancel 并关闭对话框", async () => {
    const page = await mountPage()
    await selectRow("甲")
    clickButton(page.find(".ol-media-items-batch").element, t("media.organize_batch.button"))
    await flushPromises()
    await settle()

    clickButton(lastPopup(), t("media.organize_batch.cancel"))
    await flushPromises()
    await settle()

    expect(api.cancelOrganize).toHaveBeenCalledWith(9, 2)
    expect(toastMock.success).toHaveBeenCalledWith(t("media.organize_batch.cancelled"))
    // 浮层退场动画保留 150ms，等它真正卸载。
    await new Promise((resolve) => setTimeout(resolve, 200))
    await settle()
    expect(popups().some((popup) => popup.querySelector(".ol-organize-batch"))).toBe(false)
  })

  it("计划生成失败时显示错误信息且不显示确认操作", async () => {
    api.planOrganize.mockResolvedValue({
      code: 400,
      message: "unknown template field 'bad'",
      data: null,
    })
    const page = await mountPage()
    await selectRow("甲")
    clickButton(page.find(".ol-media-items-batch").element, t("media.organize_batch.button"))
    await flushPromises()
    await settle()

    const popup = lastPopup()
    expect(popup.querySelector(".ol-organize-batch-error")?.textContent).toContain(
      "unknown template field 'bad'",
    )
    expect(popup.textContent).not.toContain(t("media.organize_batch.confirm_count", { count: 1 }))
  })
})

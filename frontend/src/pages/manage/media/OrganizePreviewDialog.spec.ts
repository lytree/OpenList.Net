import { afterEach, describe, expect, it, vi } from "vitest"
import { mount } from "@vue/test-utils"
import { nextTick } from "vue"
import OrganizePreviewDialog from "./OrganizePreviewDialog"
import { ORGANIZE_PATTERNS, type MediaOperation, type OrganizeBatch } from "~/api/media"
import { setLocale, t } from "~/i18n"
import { humanSize } from "~/utils/format"

/**
 * 整理预览确认框：展示源/目标路径，确认后才真正移动文件。
 *
 * 这个对话框负责「最后一道闸」：预览信息必须完整可见，确认与取消要明确分开，
 * 点右上角 / 按 Esc 关闭等同于取消（父组件据此收掉 preview 任务，不留悬挂记录）。
 */

setLocale("en")

const OPERATION: MediaOperation = {
  id: 7,
  libraryId: 1,
  kind: "rename",
  state: "preview",
  fileId: 3,
  source: "/test/lib/old.mkv",
  target: "/test/lib/new.mkv",
  size: 2048,
  stamp: 1,
  updated: "2026-12-17T00:00:00Z",
}

function flush(times = 4): Promise<void> {
  let chain = Promise.resolve()
  for (let i = 0; i < times; i += 1) chain = chain.then(() => nextTick())
  return chain
}

let wrapper: ReturnType<typeof mount> | undefined

afterEach(() => {
  wrapper?.unmount()
  wrapper = undefined
  document.querySelectorAll('[data-slot="dialog-layer"]').forEach((el) => el.remove())
})

async function mountDialog(
  options: { open?: boolean; busy?: boolean; operation?: MediaOperation | null } = {},
) {
  const onConfirm = vi.fn()
  const onCancel = vi.fn()
  wrapper = mount(OrganizePreviewDialog, {
    props: {
      open: options.open ?? true,
      operation: options.operation === undefined ? OPERATION : options.operation,
      busy: options.busy ?? false,
      onConfirm,
      onCancel,
    },
    attachTo: document.body,
  })
  await flush()
  return { onConfirm, onCancel }
}

function footerButton(label: string): HTMLButtonElement {
  const button = [...document.querySelectorAll<HTMLButtonElement>('[data-slot="dialog-footer"] button')].find(
    (node) => node.textContent?.trim() === label,
  )
  if (!button) throw new Error(`button not found: ${label}`)
  return button
}

function clickButton(root: ParentNode, label: string): void {
  const button = [...root.querySelectorAll<HTMLButtonElement>("button")].find(
    (node) => node.textContent?.trim() === label,
  )
  if (!button) throw new Error(`button not found: ${label}`)
  button.click()
}

describe("OrganizePreviewDialog", () => {
  it("展示任务类型、源路径、目标路径与大小", async () => {
    await mountDialog()

    expect(document.querySelector('[data-slot="dialog-title"]')?.textContent).toBe(
      t("media.organize_preview"),
    )
    const rows = [...document.querySelectorAll<HTMLElement>(".ol-organize-preview-row")]
    expect(rows).toHaveLength(4)
    expect(rows[0]!.textContent).toContain("rename")
    expect(rows[1]!.textContent).toContain(OPERATION.source!)
    expect(rows[2]!.textContent).toContain(OPERATION.target!)
    expect(rows[3]!.textContent).toContain(humanSize(OPERATION.size))
  })

  it("确认与取消分别触发对应回调", async () => {
    const first = await mountDialog()
    footerButton(t("media.cleanup.op_apply")).click()
    await flush()
    expect(first.onConfirm).toHaveBeenCalledTimes(1)
    expect(first.onCancel).not.toHaveBeenCalled()

    wrapper?.unmount()
    document.querySelectorAll('[data-slot="dialog-layer"]').forEach((el) => el.remove())

    const second = await mountDialog()
    footerButton(t("media.cleanup.op_cancel")).click()
    await flush()
    expect(second.onCancel).toHaveBeenCalledTimes(1)
    expect(second.onConfirm).not.toHaveBeenCalled()
  })

  it("Esc 关闭等同于取消", async () => {
    const { onCancel, onConfirm } = await mountDialog()

    document.dispatchEvent(new KeyboardEvent("keydown", { key: "Escape" }))
    await flush()

    expect(onCancel).toHaveBeenCalledTimes(1)
    expect(onConfirm).not.toHaveBeenCalled()
  })

  it("busy 时禁用两个按钮，防止重复提交", async () => {
    await mountDialog({ busy: true })

    const apply = footerButton(t("media.cleanup.op_apply"))
    const cancel = footerButton(t("media.cleanup.op_cancel"))
    expect(cancel.disabled).toBe(true)
    expect(apply.disabled).toBe(true)
    expect(apply.getAttribute("aria-busy")).toBe("true")
  })

  it("关闭状态不渲染浮层；operation 为空时仍可显示空态", async () => {
    await mountDialog({ open: false })
    expect(document.querySelector('[data-slot="dialog-popup"]')).toBeNull()

    wrapper?.unmount()
    document.querySelectorAll('[data-slot="dialog-layer"]').forEach((el) => el.remove())

    await mountDialog({ operation: null })
    expect(document.querySelector('[data-slot="dialog-popup"]')).not.toBeNull()
    expect(document.querySelector(".ol-organize-preview")).toBeNull()
    expect(document.querySelector('[data-slot="dialog-footer"]')).not.toBeNull()
  })
})

const NOW = "2026-12-23T00:00:00Z"

const BATCH: OrganizeBatch = {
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
  conflictGroups: 1,
  skippedGroups: 0,
  itemCount: 2,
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

async function mountBatchDialog(
  overrides: {
    batch?: OrganizeBatch | null
    editor?: boolean
    planning?: boolean
    planError?: string
    pattern?: string
  } = {},
) {
  const handlers = {
    onConfirmGroups: vi.fn(),
    onUndoBatch: vi.fn(),
    onCancelBatch: vi.fn(),
    onCancel: vi.fn(),
    onPresetChange: vi.fn(),
    onPatternChange: vi.fn(),
    onRegenerate: vi.fn(),
    onReviewCurrent: vi.fn(),
  }
  const props: Record<string, unknown> = {
    open: true,
    mode: "batch",
    batch: BATCH,
    preset: "movie",
    pattern: BATCH.pattern,
    busy: false,
    undoBusy: false,
    planning: false,
    planError: "",
    editor: true,
    ...overrides,
    ...handlers,
  }
  wrapper = mount(OrganizePreviewDialog, {
    props: props as never,
    attachTo: document.body,
  })
  await flush()
  return handlers
}

function groupEls(): HTMLElement[] {
  return [...document.querySelectorAll<HTMLElement>(".ol-organize-batch-group")]
}

describe("OrganizePreviewDialog 批量整理模式", () => {
  it("展示分组、冲突原因与路径差异，默认只勾选可执行组并支持逐组切换", async () => {
    const handlers = await mountBatchDialog()

    expect(document.querySelector('[data-slot="dialog-title"]')?.textContent).toBe(
      t("media.organize_batch.title"),
    )
    expect(document.querySelector(".ol-organize-batch-editor")).not.toBeNull()
    expect(groupEls()).toHaveLength(2)
    const conflictGroup = document.querySelector(".ol-organize-batch-group--conflict")!
    expect(conflictGroup.textContent).toContain("NoYear")
    expect(conflictGroup.textContent).toContain(t("media.organize_batch.reason_missing_value"))
    expect(conflictGroup.querySelector('input[type="checkbox"]')).toBeNull()
    expect(groupEls()[0]!.textContent).toContain("/test/raw/Alien.1080p.mkv")
    expect(groupEls()[0]!.textContent).toContain("/test/Alien (1979)/Alien (1979) - 1080p.mkv")

    const confirm = footerButton(t("media.organize_batch.confirm_count", { count: 1 }))
    expect(confirm.disabled).toBe(false)
    confirm.click()
    await flush()
    expect(handlers.onConfirmGroups).toHaveBeenCalledWith([101])

    const selectBox = groupEls()[0]!.querySelector<HTMLInputElement>(
      '.ol-organize-batch-group-head input[type="checkbox"]',
    )!
    expect(selectBox.checked).toBe(true)
    selectBox.click()
    await flush()
    expect(footerButton(t("media.organize_batch.confirm_count", { count: 0 })).disabled).toBe(true)
  })

  it("仅看冲突筛选只显示冲突组，取消计划触发回调", async () => {
    const handlers = await mountBatchDialog()
    const filter = document.querySelector<HTMLInputElement>(".ol-organize-batch-filter input")!
    filter.click()
    await flush()

    expect(groupEls()).toHaveLength(1)
    expect(groupEls()[0]!.textContent).toContain("NoYear")

    footerButton(t("media.organize_batch.cancel")).click()
    await flush()
    expect(handlers.onCancelBatch).toHaveBeenCalledTimes(1)
  })

  it("修改模板与切换预设触发对应回调，重新生成按钮可重算计划", async () => {
    const handlers = await mountBatchDialog()
    const patternInput = document.querySelector<HTMLInputElement>(".ol-organize-batch-pattern input")!
    patternInput.value = "{title}/{title}"
    patternInput.dispatchEvent(new Event("input", { bubbles: true }))
    await flush()
    expect(handlers.onPatternChange).toHaveBeenCalledWith("{title}/{title}")

    clickButton(document.body, t("media.organize_batch.regenerate"))
    await flush()
    expect(handlers.onRegenerate).toHaveBeenCalledTimes(1)
  })

  it("预览失败时显示错误提示；历史批次隐藏模板编辑并可撤销已完成项", async () => {
    await mountBatchDialog({ batch: null, planning: false, planError: "unknown template field 'bad'" })
    expect(document.querySelector(".ol-organize-batch-error")?.textContent).toContain(
      "unknown template field 'bad'",
    )
    expect(document.querySelector(".ol-organize-batch-confirm")).toBeNull()

    wrapper?.unmount()
    document.querySelectorAll('[data-slot="dialog-layer"]').forEach((el) => el.remove())

    const doneBatch: OrganizeBatch = {
      ...BATCH,
      state: "completed",
      revision: 4,
      readyGroups: 0,
      groups: [
        { ...BATCH.groups[0]!, state: "completed", items: [{ ...BATCH.groups[0]!.items[0]!, state: "completed" }] },
        BATCH.groups[1]!,
      ],
    }
    const handlers = await mountBatchDialog({ batch: doneBatch, editor: false })
    expect(document.querySelector(".ol-organize-batch-editor")).toBeNull()
    expect(document.querySelector(".ol-organize-batch-group-head input[type=\"checkbox\"]")).toBeNull()
    clickButton(document.body, t("media.organize_batch.undo"))
    await flush()
    expect(handlers.onUndoBatch).toHaveBeenCalledTimes(1)
    expect(handlers.onCancelBatch).not.toHaveBeenCalled()
  })
})

describe("Stale batch root review", () => {
  it.each(["preview", "completed", "partial", "undo_partial"])("does not execute history in %s state", async (state) => {
    const handlers = await mountBatchDialog({ batch: { ...BATCH, state, reviewRequired: true }, editor: false })
    expect(document.querySelector('[role="alert"]')?.textContent).toContain(t("media.organize_review_hint"))
    expect(document.querySelector(".ol-organize-batch-group input")).toBeNull()
    const labels = [...document.querySelectorAll<HTMLButtonElement>('[data-slot="dialog-footer"] button')].map(b=>b.textContent?.trim())
    expect(labels).not.toContain(t("media.organize_batch.undo"))
    expect(labels).not.toContain(t("media.organize_batch.confirm_count", { count: 1 }))
    footerButton(t("media.organize_review_action")).click()
    await flush()
    expect(handlers.onReviewCurrent).toHaveBeenCalledTimes(1)
    expect(handlers.onUndoBatch).not.toHaveBeenCalled()
    expect(handlers.onConfirmGroups).not.toHaveBeenCalled()
  })
})

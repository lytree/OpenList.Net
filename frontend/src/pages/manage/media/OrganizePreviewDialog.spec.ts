import { afterEach, describe, expect, it, vi } from "vitest"
import { mount } from "@vue/test-utils"
import { nextTick } from "vue"
import OrganizePreviewDialog from "./OrganizePreviewDialog"
import type { MediaOperation } from "~/api/media"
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

import { afterEach, beforeAll, beforeEach, describe, expect, it, vi } from "vitest"
import { flushPromises, mount, type VueWrapper } from "@vue/test-utils"
import { nextTick } from "vue"
import type {
  BackupPlan,
  BackupRun,
  FullBackupPreview,
  FullBackupRestoreResult,
} from "~/api/backup"
import { setLocale, t } from "~/i18n"
import BackupRestore from "./BackupRestore"

/**
 * 备份 / 恢复页：定时备份计划、异地重传、完整备份预检（阻断/告警）与恢复结果。
 */

const api = vi.hoisted(() => ({
  listBackupPlans: vi.fn(),
  createBackupPlan: vi.fn(),
  updateBackupPlan: vi.fn(),
  deleteBackupPlan: vi.fn(),
  runBackupPlanNow: vi.fn(),
  listBackupRuns: vi.fn(),
  retryBackupOffsite: vi.fn(),
  exportFullBackup: vi.fn(),
  previewFullBackup: vi.fn(),
  restoreFullBackup: vi.fn(),
  confirm: vi.fn(),
  success: vi.fn(),
  warning: vi.fn(),
  error: vi.fn(),
  clearUser: vi.fn(),
}))

vi.mock("~/api/backup", () => ({
  listBackupPlans: api.listBackupPlans,
  createBackupPlan: api.createBackupPlan,
  updateBackupPlan: api.updateBackupPlan,
  deleteBackupPlan: api.deleteBackupPlan,
  runBackupPlanNow: api.runBackupPlanNow,
  listBackupRuns: api.listBackupRuns,
  retryBackupOffsite: api.retryBackupOffsite,
  exportFullBackup: api.exportFullBackup,
  previewFullBackup: api.previewFullBackup,
  restoreFullBackup: api.restoreFullBackup,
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

vi.mock("~/stores/user", () => ({
  useUserStore: () => ({ clear: api.clearUser }),
}))

vi.mock("~/stores/settings", () => ({
  useSettingsStore: () => ({ siteTitle: "OpenList" }),
}))

setLocale("en")

beforeAll(() => {
  ;(globalThis as unknown as { ResizeObserver: unknown }).ResizeObserver = class {
    observe() {}
    unobserve() {}
    disconnect() {}
  }
})

const PLAN: BackupPlan = {
  id: 3,
  name: "Nightly",
  enabled: false,
  timeZone: "UTC",
  timeOfDay: "03:00",
  retention: 2,
  directory: "/data/backups",
  encrypt: true,
  hasPassword: true,
  offsiteDirectory: "/mnt/offsite",
  offsiteRetention: 3,
  nextRunAt: null,
  lastSuccessAt: "2026-12-22T03:00:00Z",
  lastRunAt: "2026-12-22T03:00:00Z",
  createdAt: "2026-12-01T00:00:00Z",
  updatedAt: "2026-12-01T00:00:00Z",
  credentialAvailable: true,
  lastRunState: "completed",
  lastRunErrorCode: null,
  lastRunError: null,
  lastOffsiteState: "verified",
}

const PLAN_ENABLED: BackupPlan = {
  ...PLAN,
  enabled: true,
  nextRunAt: "2026-12-23T03:00:00Z",
}

const RUN_PARTIAL: BackupRun = {
  id: 11,
  planId: 3,
  planName: "Nightly",
  trigger: "manual",
  windowStart: null,
  state: "partial",
  errorCode: null,
  error: null,
  startedAt: "2026-12-22T03:00:00Z",
  completedAt: "2026-12-22T03:01:00Z",
  localFile: "/data/backups/openlist-plan-3-x.zip",
  localBytes: 2048,
  localVerified: true,
  localPruned: false,
  totalRows: 42,
  offsiteState: "failed",
  offsiteFile: null,
  offsiteError: "offsite_write_failed: disk full",
  offsitePruned: false,
  canRetryOffsite: true,
}

const RUN_RETRIED: BackupRun = {
  ...RUN_PARTIAL,
  state: "completed",
  offsiteState: "verified",
  offsiteFile: "/mnt/offsite/openlist-plan-3-x.zip",
  offsiteError: null,
  canRetryOffsite: false,
}

function makePreview(patch: Partial<FullBackupPreview> = {}): FullBackupPreview {
  return {
    format: "openlist-net-full-backup",
    version: 1,
    appVersion: "0.9.1",
    createdAt: "2026-12-22T03:00:00Z",
    provider: "sqlite",
    currentProvider: "sqlite",
    providerMatches: true,
    encrypted: false,
    totalRows: 120,
    tables: [{ name: "x_media_items", rows: 10 }],
    warnings: [],
    errors: [],
    backupMigrations: ["20260101000000_Init"],
    currentMigrations: ["20260101000000_Init"],
    migrationsInBackupOnly: [],
    migrationsInCurrentOnly: [],
    excludedTables: ["x_search_index"],
    requiresSignIn: true,
    checks: [{ code: "login_invalidated", severity: "warning", message: "login invalidated" }],
    canRestore: true,
    ...patch,
  }
}

const RESTORE_RESULT: FullBackupRestoreResult = {
  restoredRows: 120,
  tables: [{ name: "x_media_items", rows: 10 }],
  warnings: [],
  safetyBackupFile: "/data/backups/safety.zip",
  tasksToReview: [
    { id: "7", name: "Scan library", type: "scan", message: "Interrupted by restore" },
  ],
  mountAnomalies: ["/media/movies: not mounted"],
}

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

function setInput(input: HTMLInputElement, value: string) {
  input.value = value
  input.dispatchEvent(new Event("input"))
}

async function mountPage() {
  wrapper = mount(BackupRestore, {
    attachTo: document.body,
    global: { directives: { loading: {} } },
  })
  await flushPromises()
  await settle()
  return wrapper
}

beforeEach(() => {
  api.listBackupPlans.mockReset().mockResolvedValue({ code: 200, message: "success", data: [PLAN] })
  api.listBackupRuns
    .mockReset()
    .mockResolvedValue({ code: 200, message: "success", data: [RUN_PARTIAL] })
  api.createBackupPlan.mockReset()
  api.updateBackupPlan.mockReset().mockResolvedValue({ code: 200, message: "success", data: PLAN_ENABLED })
  api.deleteBackupPlan.mockReset().mockResolvedValue({ code: 200, message: "success", data: {} })
  api.runBackupPlanNow.mockReset()
  api.retryBackupOffsite.mockReset().mockResolvedValue({ code: 200, message: "success", data: RUN_RETRIED })
  api.exportFullBackup.mockReset()
  api.previewFullBackup.mockReset().mockResolvedValue({ code: 200, message: "success", data: makePreview() })
  api.restoreFullBackup.mockReset()
  api.confirm.mockReset().mockResolvedValue(true)
  api.success.mockReset()
  api.warning.mockReset()
  api.error.mockReset()
  api.clearUser.mockReset()
})

afterEach(() => {
  wrapper?.unmount()
  wrapper = undefined
  document.querySelectorAll('[data-slot="dialog-layer"]').forEach((el) => el.remove())
  document.body.innerHTML = ""
  document.body.style.overflow = ""
})

describe("定时备份计划", () => {
  it("加载并展示计划与执行记录，可重新上传异地副本", async () => {
    const page = await mountPage()
    expect(api.listBackupPlans).toHaveBeenCalledTimes(1)
    expect(api.listBackupRuns).toHaveBeenCalledWith(undefined, 50)
    expect(page.element.textContent).toContain("Nightly")
    expect(page.element.textContent).toContain(t("backup.schedule.disabled_tag"))
    expect(page.element.textContent).toContain("/mnt/offsite")
    expect(page.element.textContent).toContain(t("backup.schedule.offsite_retry"))
    // 异地失败错误码按本地化文案展示
    expect(page.element.textContent).toContain(t("backup.schedule.error_offsite_write_failed"))
    expect(page.element.textContent).toContain("2.00 KB")

    buttonByText(page.element, t("backup.schedule.offsite_retry")).click()
    await flushPromises()
    await settle()

    expect(api.retryBackupOffsite).toHaveBeenCalledWith(11)
    expect(api.success).toHaveBeenCalledWith(t("backup.schedule.offsite_done"))
    expect(api.listBackupPlans).toHaveBeenCalledTimes(2)
  })

  it("启用计划时提交更新载荷且不携带空密码", async () => {
    const page = await mountPage()
    buttonByText(page.element, t("backup.schedule.enable")).click()
    await flushPromises()
    await settle()

    expect(api.updateBackupPlan).toHaveBeenCalledTimes(1)
    const [id, input] = api.updateBackupPlan.mock.calls[0]!
    expect(id).toBe(3)
    expect(input).toMatchObject({
      name: "Nightly",
      enabled: true,
      timeZone: "UTC",
      timeOfDay: "03:00",
      retention: 2,
      directory: "/data/backups",
      encrypt: true,
      offsiteDirectory: "/mnt/offsite",
      offsiteRetention: 3,
    })
    expect("password" in input).toBe(false)
    expect(api.success).toHaveBeenCalledWith(t("backup.schedule.save_done"))
  })

  it("立即备份完成校验、部分失败分别给出提示", async () => {
    api.runBackupPlanNow.mockResolvedValueOnce({ code: 200, message: "success", data: RUN_PARTIAL })
    const page = await mountPage()
    buttonByText(page.element, t("backup.schedule.run_now")).click()
    await flushPromises()
    await settle()

    expect(api.runBackupPlanNow).toHaveBeenCalledWith(3)
    expect(api.warning).toHaveBeenCalledWith(t("backup.schedule.run_partial"))

    api.runBackupPlanNow.mockResolvedValueOnce({
      code: 200,
      message: "success",
      data: { ...RUN_PARTIAL, state: "failed", errorCode: "write_failed", error: "io error" },
    })
    buttonByText(page.element, t("backup.schedule.run_now")).click()
    await flushPromises()
    await settle()
    expect(api.error).toHaveBeenCalledWith(
      t("backup.schedule.run_failed", { msg: t("backup.schedule.error_write_failed") }),
    )
  })

  it("新建计划提交完整表单字段", async () => {
    api.createBackupPlan.mockResolvedValue({
      code: 200,
      message: "success",
      data: { ...PLAN, id: 4, name: "Daily" },
    })
    const page = await mountPage()
    buttonByText(page.element, t("backup.schedule.new_plan")).click()
    await settle()

    const dialog = popup()
    if (!dialog) throw new Error("dialog not opened")
    expect(dialog.textContent).toContain(t("backup.schedule.form_new_title"))
    setInput(
      dialog.querySelector<HTMLInputElement>(
        `input[placeholder="${t("backup.schedule.name_placeholder")}"]`,
      )!,
      "Daily",
    )
    setInput(
      dialog.querySelector<HTMLInputElement>(
        `input[placeholder="${t("backup.schedule.directory_placeholder")}"]`,
      )!,
      "/data/daily",
    )
    setInput(
      dialog.querySelector<HTMLInputElement>(
        `input[placeholder="${t("backup.schedule.password_placeholder_new")}"]`,
      )!,
      "plan-secret",
    )
    await settle()
    buttonByText(dialog, t("backup.schedule.save")).click()
    await flushPromises()
    await settle()

    expect(api.createBackupPlan).toHaveBeenCalledWith({
      name: "Daily",
      enabled: false,
      timeZone: "UTC",
      timeOfDay: "03:00",
      retention: 7,
      directory: "/data/daily",
      encrypt: true,
      password: "plan-secret",
      offsiteDirectory: null,
      offsiteRetention: 7,
    })
    expect(api.success).toHaveBeenCalledWith(t("backup.schedule.create_done"))
    expect(api.listBackupPlans).toHaveBeenCalledTimes(2)
  })

  it("编辑计划时保留原字段，留空密码不覆盖", async () => {
    api.updateBackupPlan.mockResolvedValue({
      code: 200,
      message: "success",
      data: { ...PLAN, name: "Nightly 2" },
    })
    const page = await mountPage()
    buttonByText(page.element, t("global.edit")).click()
    await settle()

    const dialog = popup()
    if (!dialog) throw new Error("dialog not opened")
    expect(dialog.textContent).toContain(t("backup.schedule.form_edit_title"))
    const nameInput = dialog.querySelector<HTMLInputElement>(
      `input[placeholder="${t("backup.schedule.name_placeholder")}"]`,
    )!
    expect(nameInput.value).toBe("Nightly")
    expect(
      dialog.querySelector<HTMLInputElement>(
        `input[placeholder="${t("backup.schedule.password_placeholder_edit")}"]`,
      ),
    ).not.toBeNull()

    setInput(nameInput, "Nightly 2")
    await settle()
    buttonByText(dialog, t("backup.schedule.save")).click()
    await flushPromises()
    await settle()

    const [id, input] = api.updateBackupPlan.mock.calls[0]!
    expect(id).toBe(3)
    expect(input).toMatchObject({ name: "Nightly 2", enabled: false, directory: "/data/backups" })
    expect("password" in input).toBe(false)
    expect(api.success).toHaveBeenCalledWith(t("backup.schedule.save_done"))
  })

  it("删除计划需确认后再调用接口", async () => {
    const page = await mountPage()
    buttonByText(page.element, t("backup.schedule.delete")).click()
    await flushPromises()
    await settle()

    expect(api.confirm).toHaveBeenCalledTimes(1)
    expect(api.deleteBackupPlan).toHaveBeenCalledWith(3)
    expect(api.success).toHaveBeenCalledWith(t("backup.schedule.delete_done"))
    expect(api.listBackupPlans).toHaveBeenCalledTimes(2)
  })

  it("凭据不可用时展示提示且不隐藏计划", async () => {
    api.listBackupPlans.mockResolvedValue({
      code: 200,
      message: "success",
      data: [{ ...PLAN, credentialAvailable: false }],
    })
    const page = await mountPage()
    expect(page.element.textContent).toContain(t("backup.schedule.credential_unavailable"))
    expect(page.element.textContent).toContain("Nightly")
  })
})

describe("完整备份预检与恢复结果", () => {
  async function selectFullFile(page: VueWrapper) {
    const input = page.findAll<HTMLInputElement>('input[type="file"]')[0]!
    const file = new File(["PK\u0003\u0004"], "backup.zip", { type: "application/zip" })
    Object.defineProperty(input.element, "files", { value: [file], configurable: true })
    await input.trigger("change")
  }

  it("预检区分阻断项与告警，并展示来源、迁移差异、排除表与登录提醒", async () => {
    const blockerMessage = "migration_unknown: 20270101000000_Future"
    api.previewFullBackup.mockResolvedValue({
      code: 200,
      message: "success",
      data: makePreview({
        canRestore: false,
        errors: [blockerMessage],
        warnings: ["existing warning"],
        backupMigrations: ["20260101000000_Init", "20270101000000_Future"],
        migrationsInBackupOnly: ["20270101000000_Future"],
        migrationsInCurrentOnly: ["20260101000000_Extra"],
        checks: [
          { code: "migration_unknown", severity: "blocker", message: blockerMessage },
          { code: "login_invalidated", severity: "warning", message: "login invalidated" },
          { code: "excluded_tables", severity: "info", message: "excluded" },
        ],
      }),
    })
    const page = await mountPage()
    await selectFullFile(page)
    buttonByText(page.element, t("backup.full_preview")).click()
    await flushPromises()
    await settle()

    const text = page.element.textContent ?? ""
    expect(api.previewFullBackup).toHaveBeenCalledWith(expect.any(File), "")
    expect(text).toContain(t("backup.blockers"))
    expect(text).toContain(t("backup.warnings"))
    expect(text).toContain(blockerMessage)
    // errors 与 checks blocker 相同消息只展示一次
    expect(text.split(blockerMessage).length - 1).toBe(1)
    expect(text).toContain(t("backup.safety_backup_note"))
    expect(text).toContain(t("backup.login_invalidated"))
    expect(text).toContain("existing warning")
    expect(text).toContain("x_search_index")
    expect(text).toContain(
      t("backup.preview_migrations_backup_only", { list: "20270101000000_Future" }),
    )
    expect(text).toContain(
      t("backup.preview_migrations_current_only", { list: "20260101000000_Extra" }),
    )
    // 有阻断项时恢复按钮不可用
    expect(buttonByText(page.element, t("backup.full_restore")).disabled).toBe(true)
  })

  it("恢复成功展示实际行数、需核对任务与挂载异常，并清除登录态", async () => {
    api.restoreFullBackup.mockResolvedValue(RESTORE_RESULT)
    const originalSetTimeout = window.setTimeout.bind(window)
    const timeoutSpy = vi.spyOn(window, "setTimeout").mockImplementation(((
      handler: TimerHandler,
      delay?: number,
      ...args: unknown[]
    ) => {
      // 恢复成功后会延时 1.2s 跳转登录页；测试里吞掉这次跳转，其余定时器照常。
      if (delay === 1200) return 0
      return originalSetTimeout(handler, delay, ...args)
    }) as unknown as typeof window.setTimeout)
    const page = await mountPage()
    await selectFullFile(page)
    buttonByText(page.element, t("backup.full_preview")).click()
    await flushPromises()
    await settle()

    const restoreButton = buttonByText(page.element, t("backup.full_restore"))
    expect(restoreButton.disabled).toBe(false)
    restoreButton.click()
    await flushPromises()
    await settle()

    expect(api.confirm).toHaveBeenCalledTimes(1)
    expect(api.restoreFullBackup).toHaveBeenCalledWith(expect.any(File), "")
    expect(api.success).toHaveBeenCalledWith(t("backup.full_restore_success"))
    expect(api.clearUser).toHaveBeenCalledTimes(1)

    const text = page.element.textContent ?? ""
    expect(text).toContain(t("backup.result_tables_title"))
    expect(text).toContain(t("backup.tasks_to_review"))
    expect(text).toContain(t("backup.mount_anomalies"))
    expect(text).toContain("Scan library")
    expect(text).toContain("Interrupted by restore")
    expect(text).toContain("/media/movies: not mounted")
    expect(text).toContain("/data/backups/safety.zip")
    expect(text).toContain("media_items")
    timeoutSpy.mockRestore()
  })

  it("预检失败时保持原库不变且不调用恢复接口", async () => {
    api.previewFullBackup.mockResolvedValue({
      code: 200,
      message: "success",
      data: makePreview({
        canRestore: false,
        errors: ["password_invalid: wrong password"],
        checks: [{ code: "password_invalid", severity: "blocker", message: "password_invalid: wrong password" }],
      }),
    })
    const page = await mountPage()
    await selectFullFile(page)
    buttonByText(page.element, t("backup.full_preview")).click()
    await flushPromises()
    await settle()

    expect(api.restoreFullBackup).not.toHaveBeenCalled()
    expect(buttonByText(page.element, t("backup.full_restore")).disabled).toBe(true)
    expect(page.element.textContent).toContain("password_invalid: wrong password")
  })
})

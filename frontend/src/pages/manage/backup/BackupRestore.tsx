import { computed, defineComponent, onMounted, ref } from "vue"
import {
  UiAlert,
  UiButton,
  UiCard,
  UiDialog,
  UiDialogBackdrop,
  UiDialogBody,
  UiDialogClose,
  UiDialogFooter,
  UiDialogHeader,
  UiDialogPopup,
  UiDialogPortal,
  UiDialogTitle,
  UiForm,
  UiFormField,
  UiIcon,
  UiInput,
  UiInputNumber,
  UiSwitch,
  UiTag,
  confirm,
  toast,
} from "~/ui"
import { Delete, Download, Edit, Plus, Refresh, Upload, VideoPlay } from "~/ui/icons"
import "~/styles/backup-extra.scss"
import {
  createStorage,
  listMetas,
  listSettings,
  listStorages,
  saveMeta,
  saveSettings,
  updateStorage,
} from "~/api/admin"
import type { Meta, SettingItem, StorageWithDriver } from "~/api/types"
import {
  backupFileName,
  canConfirmFullRestore,
  countBackup,
  openBackup,
  parseBackupText,
  reconcile,
  restorableSettings,
  sealBackup,
  serializeBackup,
  type BackupPayload,
  type BackupSection,
  type OpenFailure,
} from "~/utils/backup"
import { useSettingsStore } from "~/stores/settings"
import { useUserStore } from "~/stores/user"
import {
  createBackupPlan,
  deleteBackupPlan,
  exportFullBackup,
  listBackupPlans,
  listBackupRuns,
  previewFullBackup,
  restoreFullBackup,
  retryBackupOffsite,
  runBackupPlanNow,
  updateBackupPlan,
  type BackupPlan,
  type BackupPlanInput,
  type BackupRun,
  type FullBackupPreview,
  type FullBackupRestoreResult,
} from "~/api/backup"
import { formatTime, humanSize } from "~/utils/format"
import { t } from "~/i18n"

/**
 * 备份 / 恢复 —— `/@manage/backup-restore`（管理台最后一个就绪模块）。
 *
 * **没有后端端点**：和上游一致，备份 = 把三个既有管理端点拉下来拼成一个 JSON，
 * 恢复 = 解出 JSON 后逐条走既有 CRUD。好处是零新增接口、两套前端的文件互通；
 * 代价是恢复只能「新增 + 更新」，**永远不删**（删是另一个语义，得单独确认）。
 *
 * 两处和上游不同、但必须不同（理由都写进 §37）：
 *
 * 1. **设置项永远合并写入**，不受「覆盖」开关影响：设置是 upsert，不存在「跳过」；
 *    真按开关处理，在新实例上恢复会出现「几乎什么都没恢复」的假象。开关只作用于
 *    挂载 / 元数据这两类「对象」。
 * 2. **单用户产品不备份用户与分享**：旧备份文件里的 `users` / `shares` 数组会被忽略。
 */

type LogType = "success" | "error" | "info" | "warn"

interface LogRow {
  type: LogType
  msg: string
}

const LOG_ICON: Record<LogType, string> = { success: "✅", error: "❌", info: "ℹ️", warn: "⚠️" }

interface SectionResult {
  created: number
  updated: number
  skipped: number
  failed: number
}

const zeroResult = (): SectionResult => ({ created: 0, updated: 0, skipped: 0, failed: 0 })

const SECTION_LABEL: Record<BackupSection, string> = {
  settings: "backup.settings",
  storages: "manage.sidemenu.storages",
  metas: "manage.sidemenu.metas",
}

const FAILURE_TEXT: Record<OpenFailure, string> = {
  invalid_json: "backup.err_invalid_json",
  not_a_backup: "backup.err_not_a_backup",
  no_sections: "backup.err_no_sections",
  wrong_password: "backup.err_wrong_password",
  corrupted: "backup.err_corrupted",
}

interface PlanFormState {
  name: string
  enabled: boolean
  timeZone: string
  timeOfDay: string
  retention: number
  directory: string
  encrypt: boolean
  password: string
  offsiteDirectory: string
  offsiteRetention: number
}

function defaultPlanForm(): PlanFormState {
  return {
    name: "",
    enabled: false,
    timeZone: "UTC",
    timeOfDay: "03:00",
    retention: 7,
    directory: "",
    encrypt: true,
    password: "",
    offsiteDirectory: "",
    offsiteRetention: 7,
  }
}

const KNOWN_ERROR_CODES = new Set([
  "credential_unavailable",
  "write_failed",
  "export_failed",
  "verify_failed",
  "interrupted",
  "offsite_write_failed",
  "offsite_verify_failed",
  "offsite_failed",
  "offsite_unconfigured",
  "local_missing",
])

const RUN_STATES = new Set(["running", "completed", "partial", "failed"])

function errorText(code: string | null | undefined, fallback?: string | null): string {
  if (code) {
    const raw = code.split(":")[0]?.trim() ?? ""
    if (KNOWN_ERROR_CODES.has(raw)) return t(`backup.schedule.error_${raw}`)
  }
  return fallback || t("backup.schedule.error_unknown")
}

function runStateLabel(state: string | null | undefined): string {
  return state && RUN_STATES.has(state) ? t(`backup.schedule.state_${state}`) : "-"
}

function runStateType(state: string | null | undefined): "success" | "warning" | "danger" | "info" {
  switch (state) {
    case "completed":
      return "success"
    case "partial":
      return "warning"
    case "failed":
      return "danger"
    default:
      return "info"
  }
}

function offsiteStateLabel(state: string | null | undefined): string {
  switch (state) {
    case "none":
    case "pending":
    case "verified":
    case "failed":
      return t(`backup.schedule.state_offsite_${state}`)
    default:
      return "-"
  }
}

function offsiteStateType(state: string | null | undefined): "success" | "warning" | "danger" | "info" {
  switch (state) {
    case "verified":
      return "success"
    case "failed":
      return "danger"
    case "pending":
      return "warning"
    default:
      return "info"
  }
}

export default defineComponent({
  name: "BackupRestorePage",
  setup() {
    const settingsStore = useSettingsStore()
    const userStore = useUserStore()

    const fullPassword = ref("")
    const fullExporting = ref(false)
    const fullFile = ref<File | null>(null)
    const fullRestorePassword = ref("")
    const fullPreview = ref<FullBackupPreview | null>(null)
    const fullBusy = ref(false)
    const fullFileInput = ref<HTMLInputElement | null>(null)
    const fullResult = ref<{ result: FullBackupRestoreResult; warnings: string[] } | null>(null)

    // ---------------------------------------------------------------------
    // 定时备份计划 / 执行记录
    // ---------------------------------------------------------------------

    const plans = ref<BackupPlan[]>([])
    const runs = ref<BackupRun[]>([])
    const schedulesLoading = ref(false)
    const schedulesLoaded = ref(false)
    const schedulesError = ref("")
    const busyPlanId = ref<number | null>(null)
    const busyRunId = ref<number | null>(null)

    const scheduleDialogOpen = ref(false)
    const editingPlan = ref<BackupPlan | null>(null)
    const planForm = ref<PlanFormState>(defaultPlanForm())
    const savingPlan = ref(false)

    const password = ref("")
    const backingUp = ref(false)

    const restoreFile = ref<File | null>(null)
    const restorePassword = ref("")
    const override = ref(false)
    const restoring = ref(false)
    const dragging = ref(false)
    const fileInput = ref<HTMLInputElement | null>(null)

    const logs = ref<LogRow[]>([])
    const summary = ref<{ section: BackupSection; result: SectionResult }[]>([])

    function log(type: LogType, msg: string) {
      logs.value = [...logs.value, { type, msg }]
    }

    const fileInfo = computed(() => {
      const file = restoreFile.value
      return file ? `${file.name} · ${(file.size / 1024).toFixed(1)} KB` : ""
    })

    const previewBlockers = computed(() => {
      const preview = fullPreview.value
      if (!preview) return []
      const fromChecks = (preview.checks ?? [])
        .filter((check) => check.severity === "blocker")
        .map((check) => check.message)
      return Array.from(new Set([...preview.errors, ...fromChecks]))
    })

    const previewWarnings = computed(() => {
      const preview = fullPreview.value
      if (!preview) return []
      const fromChecks = (preview.checks ?? [])
        .filter((check) => check.severity === "warning")
        .map((check) => check.message)
      return Array.from(new Set([...preview.warnings, ...fromChecks]))
    })

    // ---------------------------------------------------------------------
    // 完整数据库逻辑备份（ZIP；与下方旧三配置 JSON 流程并存）
    // ---------------------------------------------------------------------

    function saveBlob(blob: Blob, name: string) {
      const url = URL.createObjectURL(blob)
      const a = document.createElement("a")
      a.href = url
      a.download = name
      a.click()
      setTimeout(() => URL.revokeObjectURL(url), 0)
    }

    async function doFullExport() {
      if (fullExporting.value) return
      fullExporting.value = true
      try {
        const blob = await exportFullBackup(fullPassword.value)
        saveBlob(blob, `openlist-full-${new Date().toISOString().replace(/[:.]/g, "-")}.zip`)
        toast.success(t("backup.full_export_saved"))
      } catch (error) {
        toast.error(error instanceof Error ? error.message : t("backup.full_failed"))
      } finally {
        fullExporting.value = false
      }
    }

    function pickFullFile(file: File) {
      if (!/\.zip$/i.test(file.name)) {
        toast.warning(t("backup.only_zip"))
        return
      }
      fullFile.value = file
      fullPreview.value = null
      fullResult.value = null
    }

    function onFullFilePicked(event: Event) {
      const input = event.target as HTMLInputElement
      const file = input.files?.[0]
      if (file) pickFullFile(file)
      input.value = ""
    }

    async function doFullPreview() {
      if (!fullFile.value || fullBusy.value) return
      fullBusy.value = true
      fullResult.value = null
      try {
        const resp = await previewFullBackup(fullFile.value, fullRestorePassword.value)
        if (resp.code !== 200 || !resp.data) {
          toast.error(resp.message || t("backup.full_preview_failed"))
          return
        }
        fullPreview.value = resp.data
      } catch (error) {
        toast.error(error instanceof Error ? error.message : t("backup.full_failed"))
      } finally {
        fullBusy.value = false
      }
    }

    async function doFullRestore() {
      const file = fullFile.value
      const preview = fullPreview.value
      if (!file || !preview || !canConfirmFullRestore(preview) || fullBusy.value) return
      const confirmed = await confirm({
        title: t("backup.full_confirm_title"),
        description: t("backup.full_confirm_body", { rows: preview.totalRows }),
        confirmText: t("backup.full_confirm_restore"),
        cancelText: t("global.cancel"),
        danger: true,
      })
      if (!confirmed) return

      fullBusy.value = true
      try {
        const result = await restoreFullBackup(file, fullRestorePassword.value)
        fullResult.value = {
          result: {
            ...result,
            tables: result.tables ?? [],
            tasksToReview: result.tasksToReview ?? [],
            mountAnomalies: result.mountAnomalies ?? [],
          },
          warnings: (result.warnings ?? []).filter(
            (warning) => !fullPreview.value?.warnings.includes(warning),
          ),
        }
        toast.success(t("backup.full_restore_success"))
        // 管理员账号/密码可能已被备份替换；直接清除本地凭据，避免使用已失效 token。
        userStore.clear()
        window.setTimeout(() => {
          window.location.assign("/@login?redirect=%2F%40manage%2Fbackup-restore")
        }, 1200)
      } catch (error) {
        toast.error(error instanceof Error ? error.message : t("backup.full_restore_failed"))
      } finally {
        fullBusy.value = false
      }
    }

    // ---------------------------------------------------------------------
    // 定时备份计划
    // ---------------------------------------------------------------------

    async function loadSchedules() {
      if (schedulesLoading.value) return
      schedulesLoading.value = true
      schedulesError.value = ""
      try {
        const [plansResp, runsResp] = await Promise.all([
          listBackupPlans(),
          listBackupRuns(undefined, 50),
        ])
        if (plansResp.code !== 200) {
          schedulesError.value = t("backup.schedule.load_failed", {
            msg: plansResp.message || t("backup.schedule.error_unknown"),
          })
          return
        }
        plans.value = plansResp.data ?? []
        if (runsResp.code === 200) runs.value = runsResp.data ?? []
        schedulesLoaded.value = true
      } catch (error) {
        schedulesError.value = t("backup.schedule.load_failed", {
          msg: error instanceof Error ? error.message : t("backup.schedule.error_unknown"),
        })
      } finally {
        schedulesLoading.value = false
      }
    }

    function planInput(plan: BackupPlan, patch: Partial<BackupPlanInput> = {}): BackupPlanInput {
      return {
        name: plan.name,
        enabled: plan.enabled,
        timeZone: plan.timeZone,
        timeOfDay: plan.timeOfDay,
        retention: plan.retention,
        directory: plan.directory,
        encrypt: plan.encrypt,
        offsiteDirectory: plan.offsiteDirectory ?? null,
        offsiteRetention: plan.offsiteRetention,
        ...patch,
      }
    }

    function openCreatePlan() {
      editingPlan.value = null
      planForm.value = defaultPlanForm()
      scheduleDialogOpen.value = true
    }

    function openEditPlan(plan: BackupPlan) {
      editingPlan.value = plan
      planForm.value = {
        name: plan.name,
        enabled: plan.enabled,
        timeZone: plan.timeZone,
        timeOfDay: plan.timeOfDay,
        retention: plan.retention,
        directory: plan.directory,
        encrypt: plan.encrypt,
        password: "",
        offsiteDirectory: plan.offsiteDirectory ?? "",
        offsiteRetention: plan.offsiteRetention,
      }
      scheduleDialogOpen.value = true
    }

    async function savePlan() {
      if (savingPlan.value) return
      savingPlan.value = true
      const form = planForm.value
      const input: BackupPlanInput = {
        name: form.name.trim(),
        enabled: form.enabled,
        timeZone: form.timeZone.trim(),
        timeOfDay: form.timeOfDay.trim(),
        retention: Number(form.retention) || 1,
        directory: form.directory.trim(),
        encrypt: form.encrypt,
        offsiteDirectory: form.offsiteDirectory.trim() || null,
        offsiteRetention: Number(form.offsiteRetention) || 1,
      }
      if (form.password) input.password = form.password

      try {
        const editing = editingPlan.value
        const resp = editing
          ? await updateBackupPlan(editing.id, input)
          : await createBackupPlan(input)
        if (resp.code !== 200) {
          toast.error(
            t("backup.schedule.save_failed", {
              msg: resp.message || t("backup.schedule.error_unknown"),
            }),
          )
          return
        }
        scheduleDialogOpen.value = false
        toast.success(t(editing ? "backup.schedule.save_done" : "backup.schedule.create_done"))
        await loadSchedules()
      } catch (error) {
        toast.error(
          t("backup.schedule.save_failed", {
            msg: error instanceof Error ? error.message : t("backup.schedule.error_unknown"),
          }),
        )
      } finally {
        savingPlan.value = false
      }
    }

    async function togglePlan(plan: BackupPlan) {
      if (busyPlanId.value !== null) return
      busyPlanId.value = plan.id
      try {
        const resp = await updateBackupPlan(plan.id, planInput(plan, { enabled: !plan.enabled }))
        if (resp.code !== 200) {
          toast.error(
            t("backup.schedule.toggle_failed", {
              msg: resp.message || t("backup.schedule.error_unknown"),
            }),
          )
          return
        }
        toast.success(t("backup.schedule.save_done"))
        await loadSchedules()
      } catch (error) {
        toast.error(
          t("backup.schedule.toggle_failed", {
            msg: error instanceof Error ? error.message : t("backup.schedule.error_unknown"),
          }),
        )
      } finally {
        busyPlanId.value = null
      }
    }

    async function runPlanNow(plan: BackupPlan) {
      if (busyPlanId.value !== null) return
      busyPlanId.value = plan.id
      try {
        const resp = await runBackupPlanNow(plan.id)
        if (resp.code !== 200 || !resp.data) {
          toast.error(
            t("backup.schedule.run_failed", {
              msg: resp.message || t("backup.schedule.error_unknown"),
            }),
          )
          return
        }
        const run = resp.data
        if (run.state === "completed") {
          toast.success(t("backup.schedule.run_done"))
        } else if (run.state === "partial") {
          toast.warning(t("backup.schedule.run_partial"))
        } else {
          toast.error(
            t("backup.schedule.run_failed", {
              msg: errorText(run.errorCode, run.error),
            }),
          )
        }
        await loadSchedules()
      } catch (error) {
        toast.error(
          t("backup.schedule.run_failed", {
            msg: error instanceof Error ? error.message : t("backup.schedule.error_unknown"),
          }),
        )
      } finally {
        busyPlanId.value = null
      }
    }

    async function removePlan(plan: BackupPlan) {
      const confirmed = await confirm({
        title: t("backup.schedule.delete_confirm_title"),
        description: t("backup.schedule.delete_confirm_body", { name: plan.name }),
        confirmText: t("backup.schedule.delete"),
        cancelText: t("global.cancel"),
        danger: true,
      })
      if (!confirmed) return
      try {
        const resp = await deleteBackupPlan(plan.id)
        if (resp.code !== 200) {
          toast.error(
            t("backup.schedule.delete_failed", {
              msg: resp.message || t("backup.schedule.error_unknown"),
            }),
          )
          return
        }
        toast.success(t("backup.schedule.delete_done"))
        await loadSchedules()
      } catch (error) {
        toast.error(
          t("backup.schedule.delete_failed", {
            msg: error instanceof Error ? error.message : t("backup.schedule.error_unknown"),
          }),
        )
      }
    }

    async function retryOffsite(run: BackupRun) {
      if (busyRunId.value !== null) return
      busyRunId.value = run.id
      try {
        const resp = await retryBackupOffsite(run.id)
        if (resp.code !== 200 || !resp.data) {
          toast.error(
            t("backup.schedule.offsite_failed", {
              msg: resp.message || t("backup.schedule.error_unknown"),
            }),
          )
          return
        }
        const next = resp.data
        if (next.offsiteState === "verified") {
          toast.success(t("backup.schedule.offsite_done"))
        } else {
          const raw = next.offsiteError ?? ""
          toast.error(
            t("backup.schedule.offsite_failed", {
              msg: errorText(raw.split(":")[0], raw),
            }),
          )
        }
        await loadSchedules()
      } catch (error) {
        toast.error(
          t("backup.schedule.offsite_failed", {
            msg: error instanceof Error ? error.message : t("backup.schedule.error_unknown"),
          }),
        )
      } finally {
        busyRunId.value = null
      }
    }

    onMounted(() => {
      void loadSchedules()
    })

    // ---------------------------------------------------------------------
    // 采集 / 备份
    // ---------------------------------------------------------------------

    /** 拉当前三个域；任一失败返回 null（备份不能缺块）。 */
    async function gather(): Promise<BackupPayload | null> {
      const [settings, storages, metas] = await Promise.all([
        listSettings(),
        listStorages(),
        listMetas(),
      ])
      const failed: string[] = []
      if (settings.code !== 200) failed.push(t("backup.settings"))
      if (storages.code !== 200) failed.push(t("manage.sidemenu.storages"))
      if (metas.code !== 200) failed.push(t("manage.sidemenu.metas"))
      if (failed.length > 0) {
        log("error", t("backup.gather_failed", { names: failed.join(" / ") }))
        return null
      }
      return {
        settings: settings.data ?? [],
        storages: storages.data?.content ?? [],
        metas: metas.data?.content ?? [],
      }
    }

    function download(filename: string, text: string) {
      const blob = new Blob([text], { type: "application/json" })
      const url = URL.createObjectURL(blob)
      const a = document.createElement("a")
      a.href = url
      a.download = filename
      a.click()
      // 立刻 revoke 会让部分浏览器来不及取数据，下一轮事件循环再释放
      setTimeout(() => URL.revokeObjectURL(url), 0)
    }

    async function doBackup() {
      if (backingUp.value) return
      backingUp.value = true
      logs.value = []
      summary.value = []
      try {
        log("info", t("backup.start_backup"))
        const payload = await gather()
        if (!payload) return
        log("success", t("backup.gathered", countBackup(payload)))

        const file = sealBackup(payload, {
          password: password.value,
          site: settingsStore.siteTitle,
        })
        const name = backupFileName(settingsStore.siteTitle)
        download(name, serializeBackup(file))
        log("success", t("backup.saved", { name }))
        log("info", password.value ? t("backup.encrypted_hint") : t("backup.plaintext_hint"))
      } finally {
        backingUp.value = false
      }
    }

    // ---------------------------------------------------------------------
    // 选文件
    // ---------------------------------------------------------------------

    function pickFile(file: File) {
      if (!/\.json$/i.test(file.name)) {
        toast.warning(t("backup.only_json"))
        return
      }
      restoreFile.value = file
      log("info", t("backup.file_selected", { name: file.name }))
    }

    function onPickFile(event: Event) {
      const input = event.target as HTMLInputElement
      const file = input.files?.[0]
      if (file) pickFile(file)
      input.value = "" // 允许再次选同一个文件
    }

    function onDrop(event: DragEvent) {
      dragging.value = false
      const file = event.dataTransfer?.files?.[0]
      if (file) pickFile(file)
    }

    // ---------------------------------------------------------------------
    // 恢复
    // ---------------------------------------------------------------------

    async function doRestore() {
      if (restoring.value) return
      const file = restoreFile.value
      if (!file) {
        toast.warning(t("backup.no_file"))
        return
      }
      restoring.value = true
      logs.value = []
      summary.value = []
      try {
        const text = await file.text()
        // 双重防线：扩展名过滤之外，ZIP/无效内容也不进入旧 JSON 解密与恢复流程。
        const parsed = parseBackupText(text)
        if (!parsed.ok) {
          log("error", t(FAILURE_TEXT[parsed.reason]))
          if (/^PK/.test(text)) toast.warning(t("backup.only_zip"))
          return
        }
        const opened = openBackup(text, restorePassword.value)
        if (!opened.ok) {
          log("error", t(FAILURE_TEXT[opened.reason]))
          return
        }
        const payload = opened.payload
        const counts = countBackup(payload)
        if (
          !(await confirm({
            title: t("backup.confirm_title"),
            description: t("backup.confirm_body", {
              ...counts,
              mode: t(override.value ? "backup.mode_override" : "backup.mode_add"),
            }),
            confirmText: t("backup.restore"),
            cancelText: t("global.cancel"),
            danger: true,
          }))
        ) {
          log("info", t("backup.cancelled"))
          return
        }

        log("info", t(opened.encrypted ? "backup.start_restore_encrypted" : "backup.start_restore"))

        // 对账要按自然键比，更新还要用本实例的 id —— 先把当前状态拉齐
        const current = await gather()
        if (!current) {
          log("error", t("backup.aborted"))
          return
        }

        // 计划阶段：先算完三个域的对账，再执行 —— 全部成功前不写任何数据
        const storagePlan = reconcile(payload.storages, current.storages, (row) => row.mount_path, override.value)
        const metaPlan = reconcile(payload.metas, current.metas, (row) => row.path, override.value)

        // 1) 设置：合并写，不删；不受覆盖开关影响（见文件头注释）
        summary.value.push({ section: "settings", result: await applySettings(restorableSettings(payload.settings)) })
        // 2) 挂载
        summary.value.push({ section: "storages", result: await applyStorages(storagePlan, current.storages) })
        // 3) 元数据
        summary.value.push({ section: "metas", result: await applyMetas(metaPlan) })

        // 站点名/logo 等设置改完立刻反映到外壳上，否则要等下次刷新
        await settingsStore.load(true)
        log("success", t("backup.finish_restore"))
      } finally {
        restoring.value = false
      }
    }

    async function applySettings(rows: SettingItem[]): Promise<SectionResult> {
      const result = zeroResult()
      if (rows.length === 0) return result
      const resp = await saveSettings(rows)
      if (resp.code === 200) {
        result.created = rows.length
        log("success", t("backup.result_settings", { count: rows.length }))
      } else {
        result.failed = rows.length
        log("error", t("backup.result_failed", { names: t("backup.settings"), msg: resp.message }))
      }
      return result
    }

    /** 挂载：新建与更新都发同一套字段，只有 id 不同。 */
    function storageReq(row: StorageWithDriver, id: number) {
      return {
        id,
        mount_path: row.mount_path,
        driver: row.driver,
        addition: row.addition || "{}",
        order: row.order ?? 0,
        disabled: row.disabled ?? false,
        remark: row.remark ?? null,
        order_by: row.order_by ?? null,
        order_direction: row.order_direction ?? null,
        extract_folder: row.extract_folder ?? null,
        web_proxy: row.web_proxy ?? false,
        webdav_policy: row.webdav_policy ?? null,
        enable_sign: row.enable_sign ?? false,
      }
    }

    async function applyStorages(
      plan: { creates: StorageWithDriver[]; updates: StorageWithDriver[]; skipped: StorageWithDriver[] },
      current: StorageWithDriver[],
    ): Promise<SectionResult> {
      const result = zeroResult()
      result.skipped = plan.skipped.length
      const byPath = new Map(current.map((row) => [row.mount_path, row]))

      for (const row of plan.creates) {
        const resp = await createStorage(storageReq(row, 0))
        if (resp.code === 200) result.created += 1
        else {
          result.failed += 1
          log("error", t("backup.result_failed", { names: row.mount_path, msg: resp.message }))
        }
      }
      for (const row of plan.updates) {
        const target = byPath.get(row.mount_path)
        if (!target) {
          result.failed += 1
          continue
        }
        const resp = await updateStorage(storageReq(row, target.id))
        if (resp.code === 200) result.updated += 1
        else {
          result.failed += 1
          log("error", t("backup.result_failed", { names: row.mount_path, msg: resp.message }))
        }
      }
      logResult("storages", result)
      return result
    }

    async function applyMetas(
      plan: { creates: Meta[]; updates: Meta[]; skipped: Meta[] },
    ): Promise<SectionResult> {
      const result = zeroResult()
      result.skipped = plan.skipped.length
      const currentMetas = (await listMetas()).data?.content ?? []
      const byPathMap = new Map(currentMetas.map((row) => [row.path, row]))

      for (const row of plan.creates) {
        const resp = await saveMeta({ ...row, id: 0 })
        if (resp.code === 200) result.created += 1
        else {
          result.failed += 1
          log("error", t("backup.result_failed", { names: row.path, msg: resp.message }))
        }
      }
      for (const row of plan.updates) {
        const target = byPathMap.get(row.path)
        if (!target) {
          result.failed += 1
          continue
        }
        const resp = await saveMeta({ ...row, id: target.id })
        if (resp.code === 200) result.updated += 1
        else {
          result.failed += 1
          log("error", t("backup.result_failed", { names: row.path, msg: resp.message }))
        }
      }
      logResult("metas", result)
      return result
    }

    function logResult(section: BackupSection, result: SectionResult) {
      if (result.created === 0 && result.updated === 0 && result.failed === 0) return
      log(
        result.failed > 0 ? "warn" : "success",
        t("backup.result_line", {
          name: t(SECTION_LABEL[section]),
          created: result.created,
          updated: result.updated,
          skipped: result.skipped,
          failed: result.failed,
        }),
      )
    }

    return () => (
      <div class="ol-manage-page">
        <div class="ol-manage-toolbar">
          <h2 class="ol-manage-h2">{t("manage.sidemenu.backup-restore")}</h2>
          <div class="ol-manage-actions">
            {logs.value.length > 0 ? (
              <UiButton size="small" text={true} onClick={() => (logs.value = [])}>
                {t("backup.clear_log")}
              </UiButton>
            ) : null}
          </div>
        </div>

        <UiAlert
          class="ol-br-alert"
          type="info"
          showIcon={false}
          closable={false}
          title={t("backup.intro")}
        />

        <UiCard shadow="never" class="ol-br-card ol-br-full">
          <div class="ol-br-card-head">
            <span class="ol-br-card-title">{t("backup.full_title")}</span>
            <span class="ol-br-card-note">{t("backup.full_note")}</span>
          </div>
          <UiAlert type="warning" showIcon={true} closable={false} title={t("backup.full_media_warning")} />
          <div class="ol-br-full-grid">
            <div class="ol-br-full-col">
              <label class="ol-br-label">{t("backup.full_export_password")}</label>
              <UiInput
                modelValue={fullPassword.value}
                onUpdate:modelValue={(v: string) => (fullPassword.value = v)}
                type="password"
                showPassword={true}
                clearable={true}
                placeholder={t("backup.full_password_placeholder")}
              />
              <div class="ol-field-help">{t("backup.full_export_hint")}</div>
              <UiButton type="primary" loading={fullExporting.value} onClick={() => void doFullExport()}>
                <UiIcon style={{ marginRight: "4px" }}><Download /></UiIcon>
                {t("backup.full_export")}
              </UiButton>
            </div>
            <div class="ol-br-full-col">
              <label class="ol-br-label">{t("backup.full_restore_file")}</label>
              <input
                ref={fullFileInput}
                type="file"
                accept=".zip,application/zip"
                class="ol-br-file-input"
                onChange={onFullFilePicked}
              />
              <div class="ol-br-full-file">
                <span>{fullFile.value?.name ?? t("backup.full_no_file")}</span>
                <UiButton size="small" onClick={() => fullFileInput.value?.click()}>
                  {t("backup.choose_file")}
                </UiButton>
              </div>
              <UiInput
                modelValue={fullRestorePassword.value}
                onUpdate:modelValue={(v: string) => {
                  fullRestorePassword.value = v
                  fullPreview.value = null
                }}
                type="password"
                showPassword={true}
                clearable={true}
                placeholder={t("backup.full_restore_password_placeholder")}
              />
              <div class="ol-br-full-actions">
                <UiButton loading={fullBusy.value} disabled={!fullFile.value} onClick={() => void doFullPreview()}>
                  {t("backup.full_preview")}
                </UiButton>
                <UiButton
                  type="danger"
                  loading={fullBusy.value}
                  disabled={!canConfirmFullRestore(fullPreview.value)}
                  onClick={() => void doFullRestore()}
                >
                  {t("backup.full_restore")}
                </UiButton>
              </div>
            </div>
          </div>

          {fullPreview.value ? (
            <div class="ol-br-full-preview">
              <div class="ol-br-card-note">
                {t("backup.full_preview_summary", {
                  app: fullPreview.value.appVersion,
                  provider: fullPreview.value.provider,
                  rows: fullPreview.value.totalRows,
                  tables: fullPreview.value.tables.length,
                })}
              </div>
              <div class="ol-br-preview-grid">
                <div class="ol-br-preview-item">
                  <span>{t("backup.preview_source")}</span>
                  <b>
                    {fullPreview.value.appVersion} · {fullPreview.value.provider}
                  </b>
                </div>
                <div class="ol-br-preview-item">
                  <span>{t("backup.preview_current")}</span>
                  <b>{fullPreview.value.currentProvider}</b>
                  <em
                    class={[
                      "ol-br-preview-flag",
                      fullPreview.value.providerMatches ? "is-ok" : "is-bad",
                    ]}
                  >
                    {t(
                      fullPreview.value.providerMatches
                        ? "backup.preview_provider_match"
                        : "backup.preview_provider_mismatch",
                    )}
                  </em>
                </div>
                <div class="ol-br-preview-item">
                  <span>{t("backup.preview_rows")}</span>
                  <b>{fullPreview.value.totalRows}</b>
                </div>
                <div class="ol-br-preview-item">
                  <span>{t("backup.preview_excluded")}</span>
                  <b>{(fullPreview.value.excludedTables ?? []).join(", ") || "-"}</b>
                </div>
              </div>
              <div class="ol-br-preview-migrations">
                <span class="ol-br-label">{t("backup.preview_migrations")}</span>
                {fullPreview.value.migrationsInBackupOnly?.length ||
                fullPreview.value.migrationsInCurrentOnly?.length ? (
                  <>
                    {fullPreview.value.migrationsInBackupOnly?.length ? (
                      <span class="ol-br-preview-flag is-bad">
                        {t("backup.preview_migrations_backup_only", {
                          list: fullPreview.value.migrationsInBackupOnly.join(", "),
                        })}
                      </span>
                    ) : null}
                    {fullPreview.value.migrationsInCurrentOnly?.length ? (
                      <span class="ol-br-preview-flag is-warn">
                        {t("backup.preview_migrations_current_only", {
                          list: fullPreview.value.migrationsInCurrentOnly.join(", "),
                        })}
                      </span>
                    ) : null}
                  </>
                ) : (
                  <span class="ol-br-preview-flag is-ok">{t("backup.preview_migrations_same")}</span>
                )}
              </div>
              {fullPreview.value.requiresSignIn ? (
                <UiAlert
                  type="warning"
                  showIcon={true}
                  closable={false}
                  title={t("backup.login_invalidated")}
                />
              ) : null}
              <UiAlert
                type="info"
                showIcon={true}
                closable={false}
                title={t("backup.safety_backup_note")}
              />
              {previewBlockers.value.length > 0 ? (
                <div class="ol-br-preview-group">
                  <div class="ol-br-preview-group-title is-bad">{t("backup.blockers")}</div>
                  {previewBlockers.value.map((blocker) => (
                    <UiAlert
                      key={blocker}
                      type="error"
                      showIcon={true}
                      closable={false}
                      title={blocker}
                    />
                  ))}
                </div>
              ) : null}
              {previewWarnings.value.length > 0 ? (
                <div class="ol-br-preview-group">
                  <div class="ol-br-preview-group-title is-warn">{t("backup.warnings")}</div>
                  {previewWarnings.value.map((warning) => (
                    <UiAlert
                      key={warning}
                      type="warning"
                      showIcon={true}
                      closable={false}
                      title={warning}
                    />
                  ))}
                </div>
              ) : null}
              <div class="ol-br-full-tables">
                {fullPreview.value.tables.map((table) => (
                  <span class="ol-br-full-chip" key={table.name} title={table.name}>
                    {table.name.replace(/^x_/, "")} <b>{table.rows}</b>
                  </span>
                ))}
              </div>
            </div>
          ) : null}
          {fullResult.value ? (
            <>
              <UiAlert
                type="success"
                showIcon={true}
                closable={false}
                title={t("backup.full_result", {
                  rows: fullResult.value.result.restoredRows,
                  safety: fullResult.value.result.safetyBackupFile ?? "-",
                })}
              />
              {fullResult.value.warnings.map((warning) => (
                <UiAlert
                  key={warning}
                  type="warning"
                  showIcon={true}
                  closable={false}
                  title={warning}
                />
              ))}
              {fullResult.value.result.tables.length > 0 ? (
                <div class="ol-br-result-block">
                  <div class="ol-br-result-title">{t("backup.result_tables_title")}</div>
                  <div class="ol-br-full-tables">
                    {fullResult.value.result.tables.map((table) => (
                      <span class="ol-br-full-chip" key={table.name} title={table.name}>
                        {table.name.replace(/^x_/, "")} <b>{table.rows}</b>
                      </span>
                    ))}
                  </div>
                </div>
              ) : null}
              {fullResult.value.result.tasksToReview.length > 0 ? (
                <div class="ol-br-result-block">
                  <div class="ol-br-result-title is-warn">{t("backup.tasks_to_review")}</div>
                  <div class="ol-br-result-list">
                    {fullResult.value.result.tasksToReview.map((task) => (
                      <div class="ol-br-result-item" key={`${task.id}:${task.type}`}>
                        <b>{task.name || task.id}</b>
                        <span class="ol-br-result-meta">{task.type}</span>
                        <span>{task.message}</span>
                      </div>
                    ))}
                  </div>
                </div>
              ) : null}
              {fullResult.value.result.mountAnomalies.length > 0 ? (
                <div class="ol-br-result-block">
                  <div class="ol-br-result-title is-bad">{t("backup.mount_anomalies")}</div>
                  {fullResult.value.result.mountAnomalies.map((anomaly) => (
                    <UiAlert
                      key={anomaly}
                      type="warning"
                      showIcon={true}
                      closable={false}
                      title={anomaly}
                    />
                  ))}
                </div>
              ) : null}
            </>
          ) : null}
        </UiCard>

        <UiCard shadow="never" class="ol-br-card ol-br-schedule">
          <div class="ol-br-card-head">
            <span class="ol-br-card-title">{t("backup.schedule.title")}</span>
            <div class="ol-br-schedule-head-actions">
              <UiButton
                size="small"
                loading={schedulesLoading.value}
                onClick={() => void loadSchedules()}
              >
                <UiIcon style={{ marginRight: "4px" }}>
                  <Refresh />
                </UiIcon>
                {t("backup.schedule.refresh")}
              </UiButton>
              <UiButton size="small" type="primary" onClick={openCreatePlan}>
                <UiIcon style={{ marginRight: "4px" }}>
                  <Plus />
                </UiIcon>
                {t("backup.schedule.new_plan")}
              </UiButton>
            </div>
          </div>
          <div class="ol-br-card-note ol-br-schedule-note">{t("backup.schedule.note")}</div>
          {schedulesError.value ? (
            <UiAlert
              class="ol-br-inline-alert"
              type="error"
              showIcon={true}
              closable={false}
              title={schedulesError.value}
            />
          ) : null}
          {schedulesLoading.value && !schedulesLoaded.value ? (
            <div class="ol-br-schedule-empty">{t("backup.schedule.loading")}</div>
          ) : plans.value.length === 0 ? (
            <div class="ol-br-schedule-empty">{t("backup.schedule.empty")}</div>
          ) : (
            <div class="ol-br-plan-list">
              {plans.value.map((plan) => (
                <div class="ol-br-plan" key={plan.id} data-plan-id={plan.id}>
                  <div class="ol-br-plan-head">
                    <span class="ol-br-plan-name">{plan.name}</span>
                    <UiTag size="small" type={plan.enabled ? "success" : "info"}>
                      {t(
                        plan.enabled ? "backup.schedule.enabled_tag" : "backup.schedule.disabled_tag",
                      )}
                    </UiTag>
                    <div class="ol-br-plan-actions">
                      <UiButton
                        size="small"
                        disabled={busyPlanId.value !== null && busyPlanId.value !== plan.id}
                        onClick={() => void togglePlan(plan)}
                      >
                        {t(plan.enabled ? "backup.schedule.disable" : "backup.schedule.enable")}
                      </UiButton>
                      <UiButton
                        size="small"
                        loading={busyPlanId.value === plan.id}
                        onClick={() => void runPlanNow(plan)}
                      >
                        <UiIcon style={{ marginRight: "4px" }}>
                          <VideoPlay />
                        </UiIcon>
                        {t(
                          busyPlanId.value === plan.id
                            ? "backup.schedule.running"
                            : "backup.schedule.run_now",
                        )}
                      </UiButton>
                      <UiButton size="small" onClick={() => openEditPlan(plan)}>
                        <UiIcon style={{ marginRight: "4px" }}>
                          <Edit />
                        </UiIcon>
                        {t("global.edit")}
                      </UiButton>
                      <UiButton size="small" type="danger" onClick={() => void removePlan(plan)}>
                        <UiIcon style={{ marginRight: "4px" }}>
                          <Delete />
                        </UiIcon>
                        {t("backup.schedule.delete")}
                      </UiButton>
                    </div>
                  </div>
                  {plan.encrypt && !plan.credentialAvailable ? (
                    <UiAlert
                      class="ol-br-plan-alert"
                      type="warning"
                      showIcon={true}
                      closable={false}
                      title={t("backup.schedule.credential_unavailable")}
                    />
                  ) : null}
                  <div class="ol-br-plan-meta">
                    <span>
                      <em>{t("backup.schedule.timezone")}</em>
                      {plan.timeZone}
                    </span>
                    <span>
                      <em>{t("backup.schedule.time")}</em>
                      {plan.timeOfDay}
                    </span>
                    <span>
                      <em>{t("backup.schedule.next_run")}</em>
                      {plan.enabled
                        ? formatTime(plan.nextRunAt, t("backup.schedule.never"))
                        : "-"}
                    </span>
                    <span>
                      <em>{t("backup.schedule.last_success")}</em>
                      {formatTime(plan.lastSuccessAt, t("backup.schedule.never"))}
                    </span>
                    <span>
                      <em>{t("backup.schedule.retention")}</em>
                      {t("backup.schedule.retention_summary", { count: plan.retention })}
                    </span>
                    <span>
                      <em>{t("backup.schedule.directory")}</em>
                      {plan.directory}
                    </span>
                    <span>
                      <em>{t("backup.schedule.offsite")}</em>
                      {plan.offsiteDirectory
                        ? t("backup.schedule.offsite_summary", {
                            dir: plan.offsiteDirectory,
                            count: plan.offsiteRetention,
                          })
                        : t("backup.schedule.offsite_none")}
                    </span>
                  </div>
                  {plan.lastRunState || plan.lastRunErrorCode ? (
                    <div class={["ol-br-plan-last", plan.lastRunErrorCode ? "is-bad" : ""]}>
                      <span>
                        {t("backup.schedule.state_col")}:{" "}
                        {runStateLabel(plan.lastRunState)}
                      </span>
                      {plan.lastRunErrorCode ? (
                        <span> · {errorText(plan.lastRunErrorCode, plan.lastRunError)}</span>
                      ) : null}
                    </div>
                  ) : null}
                </div>
              ))}
            </div>
          )}

          <div class="ol-br-runs">
            <div class="ol-br-runs-head">
              <span class="ol-br-card-title">{t("backup.schedule.runs_title")}</span>
            </div>
            {runs.value.length === 0 ? (
              <div class="ol-br-schedule-empty">{t("backup.schedule.runs_empty")}</div>
            ) : (
              <div class="ol-br-runs-table">
                <div class="ol-br-runs-row is-head">
                  <span>{t("backup.schedule.plan_col")}</span>
                  <span>{t("backup.schedule.started_col")}</span>
                  <span>{t("backup.schedule.state_col")}</span>
                  <span>{t("backup.schedule.local_col")}</span>
                  <span>{t("backup.schedule.offsite_col")}</span>
                </div>
                {runs.value.map((run) => (
                  <div class="ol-br-runs-row" key={run.id} data-run-id={run.id}>
                    <span>{run.planName ?? "-"}</span>
                    <span>
                      {formatTime(run.startedAt)}
                      <span class="ol-br-run-trigger">
                        {t(
                          run.trigger === "manual"
                            ? "backup.schedule.trigger_manual"
                            : "backup.schedule.trigger_scheduled",
                        )}
                      </span>
                    </span>
                    <span class="ol-br-run-state">
                      <UiTag size="small" type={runStateType(run.state)}>
                        {runStateLabel(run.state)}
                      </UiTag>
                      {run.errorCode || run.error ? (
                        <span class="ol-br-run-error">
                          {errorText(run.errorCode, run.error)}
                        </span>
                      ) : null}
                    </span>
                    <span class="ol-br-run-local">
                      {run.localVerified ? (
                        <>
                          <span class="ol-br-run-ok">{humanSize(run.localBytes)}</span>
                          <span class="ol-br-run-sub">
                            {t("backup.schedule.rows", { count: run.totalRows })}
                          </span>
                        </>
                      ) : (
                        <span class="ol-br-run-sub">-</span>
                      )}
                      {run.localPruned ? (
                        <span class="ol-br-run-pruned">
                          {t("backup.schedule.local_pruned")}
                        </span>
                      ) : null}
                    </span>
                    <span class="ol-br-run-offsite">
                      <UiTag size="small" type={offsiteStateType(run.offsiteState)}>
                        {offsiteStateLabel(run.offsiteState)}
                      </UiTag>
                      {run.offsiteFile && run.offsiteState === "verified" ? (
                        <span class="ol-br-run-sub">
                          {run.offsiteFile.split(/[\\/]/).pop()}
                        </span>
                      ) : null}
                      {run.offsiteError ? (
                        <span class="ol-br-run-error">
                          {errorText(run.offsiteError.split(":")[0], run.offsiteError)}
                        </span>
                      ) : null}
                      {run.offsitePruned ? (
                        <span class="ol-br-run-pruned">
                          {t("backup.schedule.offsite_pruned")}
                        </span>
                      ) : null}
                      {run.canRetryOffsite ? (
                        <UiButton
                          size="small"
                          loading={busyRunId.value === run.id}
                          onClick={() => void retryOffsite(run)}
                        >
                          {t("backup.schedule.offsite_retry")}
                        </UiButton>
                      ) : null}
                    </span>
                  </div>
                ))}
              </div>
            )}
          </div>
        </UiCard>

        <UiDialog
          open={scheduleDialogOpen.value}
          onOpenChange={(open: boolean) => (scheduleDialogOpen.value = open)}
        >
          <UiDialogPortal>
            <UiDialogBackdrop />
            <UiDialogPopup style={{ "--ui-dialog-width": "620px" }}>
              <UiDialogHeader>
                <UiDialogTitle>
                  {t(
                    editingPlan.value
                      ? "backup.schedule.form_edit_title"
                      : "backup.schedule.form_new_title",
                  )}
                </UiDialogTitle>
              </UiDialogHeader>
              <UiDialogBody>
                <UiForm labelWidth="160px">
                  <UiFormField label={t("backup.schedule.name")} required={true}>
                    <UiInput
                      modelValue={planForm.value.name}
                      placeholder={t("backup.schedule.name_placeholder")}
                      onUpdate:modelValue={(v: string) => (planForm.value.name = v)}
                    />
                  </UiFormField>
                  <UiFormField
                    label={t("backup.schedule.enabled")}
                    description={t("backup.schedule.enabled_help")}
                  >
                    <UiSwitch
                      modelValue={planForm.value.enabled}
                      onUpdate:modelValue={(v: string | number | boolean) =>
                        (planForm.value.enabled = Boolean(v))
                      }
                    />
                  </UiFormField>
                  <UiFormField
                    label={t("backup.schedule.timezone")}
                    description={t("backup.schedule.timezone_help")}
                  >
                    <UiInput
                      modelValue={planForm.value.timeZone}
                      placeholder="Asia/Shanghai"
                      onUpdate:modelValue={(v: string) => (planForm.value.timeZone = v)}
                    />
                  </UiFormField>
                  <UiFormField
                    label={t("backup.schedule.time")}
                    description={t("backup.schedule.time_help")}
                  >
                    <UiInput
                      modelValue={planForm.value.timeOfDay}
                      placeholder="03:00"
                      onUpdate:modelValue={(v: string) => (planForm.value.timeOfDay = v)}
                    />
                  </UiFormField>
                  <UiFormField
                    label={t("backup.schedule.retention")}
                    description={t("backup.schedule.retention_help")}
                  >
                    <UiInputNumber
                      modelValue={planForm.value.retention}
                      min={1}
                      max={365}
                      precision={0}
                      onUpdate:modelValue={(v: number | undefined) =>
                        (planForm.value.retention = v ?? 1)
                      }
                    />
                  </UiFormField>
                  <UiFormField label={t("backup.schedule.directory")} required={true}>
                    <UiInput
                      modelValue={planForm.value.directory}
                      placeholder={t("backup.schedule.directory_placeholder")}
                      onUpdate:modelValue={(v: string) => (planForm.value.directory = v)}
                    />
                  </UiFormField>
                  <UiFormField
                    label={t("backup.schedule.encrypt")}
                    description={t("backup.schedule.encrypt_help")}
                  >
                    <UiSwitch
                      modelValue={planForm.value.encrypt}
                      onUpdate:modelValue={(v: string | number | boolean) =>
                        (planForm.value.encrypt = Boolean(v))
                      }
                    />
                  </UiFormField>
                  {planForm.value.encrypt ? (
                    <UiFormField label={t("backup.schedule.password")}>
                      <UiInput
                        modelValue={planForm.value.password}
                        type="password"
                        showPassword={true}
                        clearable={true}
                        placeholder={t(
                          editingPlan.value
                            ? "backup.schedule.password_placeholder_edit"
                            : "backup.schedule.password_placeholder_new",
                        )}
                        onUpdate:modelValue={(v: string) => (planForm.value.password = v)}
                      />
                    </UiFormField>
                  ) : null}
                  <UiFormField
                    label={t("backup.schedule.offsite")}
                    description={t("backup.schedule.offsite_help")}
                  >
                    <UiInput
                      modelValue={planForm.value.offsiteDirectory}
                      placeholder={t("backup.schedule.offsite_placeholder")}
                      onUpdate:modelValue={(v: string) => (planForm.value.offsiteDirectory = v)}
                    />
                  </UiFormField>
                  <UiFormField label={t("backup.schedule.offsite_retention")}>
                    <UiInputNumber
                      modelValue={planForm.value.offsiteRetention}
                      min={1}
                      max={365}
                      precision={0}
                      onUpdate:modelValue={(v: number | undefined) =>
                        (planForm.value.offsiteRetention = v ?? 1)
                      }
                    />
                  </UiFormField>
                </UiForm>
              </UiDialogBody>
              <UiDialogFooter>
                <UiDialogClose asChild>
                  <UiButton>{t("backup.schedule.cancel")}</UiButton>
                </UiDialogClose>
                <UiButton
                  variant="default"
                  loading={savingPlan.value}
                  onClick={() => void savePlan()}
                >
                  {t(savingPlan.value ? "backup.schedule.saving" : "backup.schedule.save")}
                </UiButton>
              </UiDialogFooter>
            </UiDialogPopup>
          </UiDialogPortal>
        </UiDialog>

        <div class="ol-br-section-title">{t("backup.legacy_title")}</div>
        <UiAlert class="ol-br-alert" type="info" showIcon={false} closable={false} title={t("backup.intro")} />

        <div class="ol-br-grid">
          <UiCard shadow="never" class="ol-br-card">
            <div class="ol-br-card-head">
              <span class="ol-br-card-title">{t("backup.backup_title")}</span>
              <span class="ol-br-card-note">{t("backup.backup_note")}</span>
            </div>

            <div class="ol-br-field">
              <label class="ol-br-label">{t("backup.encrypt_password")}</label>
              <UiInput
                modelValue={password.value}
                onUpdate:modelValue={(v: string) => (password.value = v)}
                type="password"
                showPassword={true}
                clearable={true}
                placeholder={t("backup.encrypt_password_placeholder")}
              />
              <div class="ol-field-help">{t("backup.encrypt_hint")}</div>
            </div>

            <UiAlert
              class="ol-br-inline-alert"
              type="warning"
              showIcon={true}
              closable={false}
              title={t("backup.secret_warning")}
            />

            <UiButton type="primary" loading={backingUp.value} onClick={() => void doBackup()}>
              <UiIcon style={{ marginRight: "4px" }}>
                <Download />
              </UiIcon>
              {t("backup.backup")}
            </UiButton>
          </UiCard>

          <UiCard shadow="never" class="ol-br-card">
            <div class="ol-br-card-head">
              <span class="ol-br-card-title">{t("backup.restore_title")}</span>
              <span class="ol-br-card-note">{t("backup.restore_note")}</span>
            </div>

            <div
              class={["ol-br-drop", dragging.value ? "is-dragging" : ""]}
              onDragover={(e: DragEvent) => {
                e.preventDefault()
                dragging.value = true
              }}
              onDragleave={() => (dragging.value = false)}
              onDrop={(e: DragEvent) => {
                e.preventDefault()
                onDrop(e)
              }}
            >
              <div class="ol-br-drop-text">
                {restoreFile.value ? fileInfo.value : t("backup.drop_hint")}
              </div>
              <div class="ol-br-drop-actions">
                <UiButton size="small" onClick={() => fileInput.value?.click()}>
                  {t("backup.choose_file")}
                </UiButton>
                {restoreFile.value ? (
                  <UiButton size="small" text={true} onClick={() => (restoreFile.value = null)}>
                    {t("backup.clear_file")}
                  </UiButton>
                ) : null}
              </div>
              <input
                ref={fileInput}
                type="file"
                accept=".json,application/json"
                class="ol-br-file-input"
                onChange={onPickFile}
              />
            </div>

            <div class="ol-br-field">
              <label class="ol-br-label">{t("backup.restore_password")}</label>
              <UiInput
                modelValue={restorePassword.value}
                onUpdate:modelValue={(v: string) => (restorePassword.value = v)}
                type="password"
                showPassword={true}
                clearable={true}
                placeholder={t("backup.restore_password_placeholder")}
              />
            </div>

            <div class="ol-br-switch">
              <UiSwitch
                modelValue={override.value}
                onUpdate:modelValue={(v: string | number | boolean) => (override.value = Boolean(v))}
              />
              <div class="ol-br-switch-text">
                <span class="ol-br-label">{t("backup.override")}</span>
                <span class="ol-field-help">{t("backup.override_hint")}</span>
              </div>
            </div>

            <UiButton type="primary" loading={restoring.value} onClick={() => void doRestore()}>
              <UiIcon style={{ marginRight: "4px" }}>
                <Upload />
              </UiIcon>
              {t("backup.restore")}
            </UiButton>
          </UiCard>
        </div>

        {summary.value.length > 0 ? (
          <UiCard shadow="never" class="ol-br-card ol-br-summary">
            <div class="ol-br-card-head">
              <span class="ol-br-card-title">{t("backup.summary_title")}</span>
            </div>
            <div class="ol-br-summary-list">
              {summary.value.map(({ section, result }) => (
                <div class="ol-br-summary-row" key={section}>
                  <span class="ol-br-summary-name">{t(SECTION_LABEL[section])}</span>
                  <span class="ol-br-summary-cell">
                    {t("backup.col_created")} <b>{result.created}</b>
                  </span>
                  <span class="ol-br-summary-cell">
                    {t("backup.col_updated")} <b>{result.updated}</b>
                  </span>
                  <span class="ol-br-summary-cell">
                    {t("backup.col_skipped")} <b>{result.skipped}</b>
                  </span>
                  <span class={["ol-br-summary-cell", result.failed > 0 ? "is-bad" : ""]}>
                    {t("backup.col_failed")} <b>{result.failed}</b>
                  </span>
                </div>
              ))}
            </div>
          </UiCard>
        ) : null}

        <UiCard shadow="never" class="ol-br-card">
          <div class="ol-br-card-head">
            <span class="ol-br-card-title">{t("backup.log_title")}</span>
            <span class="ol-br-card-note">
              {logs.value.length > 0
                ? t("backup.log_count", { count: logs.value.length })
                : t("backup.log_empty")}
            </span>
          </div>
          <div class="ol-br-log" data-log-count={logs.value.length}>
            {logs.value.length === 0 ? (
              <div class="ol-br-log-placeholder">{t("backup.log_placeholder")}</div>
            ) : (
              logs.value.map((row, index) => (
                <div class={`ol-br-log-row is-${row.type}`} key={index}>
                  <span class="ol-br-log-icon">{LOG_ICON[row.type]}</span>
                  <span class="ol-br-log-msg">{row.msg}</span>
                </div>
              ))
            )}
          </div>
        </UiCard>
      </div>
    )
  },
})

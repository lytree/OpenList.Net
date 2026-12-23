import { ApiError, fetchData, http, instance } from "./client"
import type { Resp } from "./types"

export interface FullBackupTablePreview {
  name: string
  rows: number
}

export interface BackupCheck {
  code: string
  severity: "blocker" | "warning" | "info" | string
  message: string
}

export interface FullBackupPreview {
  format: string
  version: number
  appVersion: string
  createdAt: string
  provider: string
  currentProvider: string
  providerMatches: boolean
  encrypted: boolean
  totalRows: number
  tables: FullBackupTablePreview[]
  warnings: string[]
  errors: string[]
  backupMigrations: string[]
  currentMigrations: string[]
  migrationsInBackupOnly: string[]
  migrationsInCurrentOnly: string[]
  excludedTables: string[]
  requiresSignIn: boolean
  checks: BackupCheck[]
  canRestore: boolean
}

export interface BackupTaskReview {
  id: string
  name: string
  type: string
  message: string
}

export interface FullBackupRestoreResult {
  restoredRows: number
  tables: FullBackupTablePreview[]
  warnings: string[]
  safetyBackupFile: string | null
  tasksToReview: BackupTaskReview[]
  mountAnomalies: string[]
}

export interface BackupPlan {
  id: number
  name: string
  enabled: boolean
  timeZone: string
  timeOfDay: string
  retention: number
  directory: string
  encrypt: boolean
  hasPassword: boolean
  offsiteDirectory: string | null
  offsiteRetention: number
  nextRunAt: string | null
  lastSuccessAt: string | null
  lastRunAt: string | null
  createdAt: string
  updatedAt: string
  credentialAvailable: boolean
  lastRunState: string | null
  lastRunErrorCode: string | null
  lastRunError: string | null
  lastOffsiteState: string | null
}

export interface BackupPlanInput {
  name: string
  enabled: boolean
  timeZone: string
  timeOfDay: string
  retention: number
  directory: string
  encrypt: boolean
  password?: string
  offsiteDirectory?: string | null
  offsiteRetention: number
}

export interface BackupRun {
  id: number
  planId: number
  planName: string | null
  trigger: string
  windowStart: string | null
  state: string
  errorCode: string | null
  error: string | null
  startedAt: string
  completedAt: string | null
  localFile: string | null
  localBytes: number
  localVerified: boolean
  localPruned: boolean
  totalRows: number
  offsiteState: string
  offsiteFile: string | null
  offsiteError: string | null
  offsitePruned: boolean
  canRetryOffsite: boolean
}

export async function exportFullBackup(password: string, signal?: AbortSignal): Promise<Blob> {
  const response = await instance.post(
    "/admin/backup/export",
    password ? { password } : {},
    { responseType: "blob", signal, timeout: 30 * 60_000 },
  )
  const blob = response.data as Blob
  // 错误中间件可能返回 application/json；部分环境也可能给出空/通用 MIME，因此按内容嗅探。
  if (blob.size > 0 && !blob.type.includes("zip") && !blob.type.includes("octet-stream")) {
    const text = await blob.text()
    if (text.trimStart().startsWith("{")) {
      try {
        const body = JSON.parse(text) as { code?: number; message?: string }
        throw new ApiError(body.code ?? 500, body.message || "Backup export failed")
      } catch (error) {
        if (error instanceof SyntaxError) throw new Error("Backup export failed")
        throw error
      }
    }
  }
  return blob
}

function uploadBackup(file: File, password: string): FormData {
  const form = new FormData()
  form.append("file", file)
  if (password) form.append("password", password)
  return form
}

export const previewFullBackup = (file: File, password: string): Promise<Resp<FullBackupPreview>> =>
  http.post<FullBackupPreview>("/admin/backup/preview", uploadBackup(file, password), {
    timeout: 10 * 60_000,
  })

export const restoreFullBackup = (file: File, password: string): Promise<FullBackupRestoreResult> =>
  fetchData<FullBackupRestoreResult>("post", "/admin/backup/restore", uploadBackup(file, password), {
    timeout: 30 * 60_000,
  })

// ---------------------------------------------------------------------------
// 定时备份计划 / 执行记录 / 异地副本重传
// ---------------------------------------------------------------------------

export const listBackupPlans = (): Promise<Resp<BackupPlan[]>> =>
  http.get<BackupPlan[]>("/admin/backup/plans")

export const createBackupPlan = (input: BackupPlanInput): Promise<Resp<BackupPlan>> =>
  http.post<BackupPlan>("/admin/backup/plans", input)

export const updateBackupPlan = (id: number, input: BackupPlanInput): Promise<Resp<BackupPlan>> =>
  http.put<BackupPlan>(`/admin/backup/plans/${id}`, input)

export const deleteBackupPlan = (id: number): Promise<Resp<unknown>> =>
  http.delete(`/admin/backup/plans/${id}`)

export const runBackupPlanNow = (id: number): Promise<Resp<BackupRun>> =>
  http.post<BackupRun>(`/admin/backup/plans/${id}/run`)

export const listBackupRuns = (planId?: number, limit = 20): Promise<Resp<BackupRun[]>> =>
  http.get<BackupRun[]>("/admin/backup/runs", { params: { planId, limit } })

export const retryBackupOffsite = (runId: number): Promise<Resp<BackupRun>> =>
  http.post<BackupRun>(`/admin/backup/runs/${runId}/offsite`)

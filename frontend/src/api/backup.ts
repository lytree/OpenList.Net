import { ApiError, fetchData, http, instance } from "./client"
import type { Resp } from "./types"

export interface FullBackupTablePreview {
  name: string
  rows: number
}

export interface FullBackupPreview {
  format: string
  version: number
  appVersion: string
  createdAt: string
  provider: string
  encrypted: boolean
  totalRows: number
  tables: FullBackupTablePreview[]
  warnings: string[]
  errors: string[]
  canRestore: boolean
}

export interface FullBackupRestoreResult {
  restoredRows: number
  tables: FullBackupTablePreview[]
  warnings: string[]
  safetyBackupFile: string | null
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

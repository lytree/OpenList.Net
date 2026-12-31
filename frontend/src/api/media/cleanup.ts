import { http } from "../client"
import type { Resp } from "../types"

// ======================================================================
// 数据清理：孤儿条目 / 重复文件 / 单条删除 / 回收站
// ======================================================================

/** 孤儿条目：文件已全部消失、只剩数据库行（`GET /media/manage/cleanup/orphans`）。 */
export interface OrphanItem {
  item_id: number
  title: string
  directory_path: string
  library_id: number
  library_name: string
  /** 该条目原本有几个文件行（全都不存在）；本来就没文件时为 0。 */
  missing_files: number
}

/** 重复组里的一个条目。 */
export interface DuplicateItem {
  file_id: number
  local_candidate: boolean
  item_id: number
  title: string
  directory_path: string
  library_id: number
  /** 命中的那个文件（组内该条目的第一个文件）。 */
  file_path: string
  duration_seconds?: number | null
  resolution?: string | null
}

/** 按大小和时长分组的疑似重复文件。 */
export interface DuplicateGroup {
  size_bytes: number
  /** 组内文件数（同一条目的多版本各算一个）。 */
  count: number
  items: DuplicateItem[]
}

/** 列孤儿条目；`libraryId` 为 0 表示全部可见库。 */
export const mediaListOrphans = (libraryId = 0): Promise<Resp<OrphanItem[]>> =>
  http.get<OrphanItem[]>("/media/manage/cleanup/orphans", {
    params: { library_id: libraryId },
  }) as Promise<Resp<OrphanItem[]>>

/** 删除孤儿条目：只删数据库行，不碰文件（文件早已不在）。 */
export const mediaDeleteOrphans = (itemIds: number[]): Promise<Resp<unknown>> =>
  http.post("/media/manage/cleanup/orphans/delete", { item_ids: itemIds }) as Promise<Resp<unknown>>

/** 列重复文件组；`libraryId` 为 0 表示全部可见库。 */
export const mediaListDuplicates = (libraryId = 0): Promise<Resp<DuplicateGroup[]>> =>
  http.get<DuplicateGroup[]>("/media/manage/cleanup/duplicates", {
    params: { library_id: libraryId },
  }) as Promise<Resp<DuplicateGroup[]>>

/** 删除重复条目：按所属库的回收站规则处理文件，再删行。 */
export const mediaDeleteDuplicates = (itemIds: number[]): Promise<Resp<unknown>> =>
  http.post("/media/manage/cleanup/duplicates/delete", { item_ids: itemIds }) as Promise<Resp<unknown>>

/** 删除单个条目；`deleteFiles` 为 true 时按回收站规则连文件一起处理。 */
export const mediaDeleteItem = (itemId: number, deleteFiles: boolean, token?: string, confirmPermanent = false): Promise<Resp<unknown>> =>
  http.post(`/media/manage/cleanup/items/${itemId}/delete`, { delete_files: deleteFiles, token, confirm_permanent: confirmPermanent }) as Promise<Resp<unknown>>

export interface PhysicalCleanupFile {
  fileId?: number | null
  revision: number
  path: string
  size: number
  stamp: number
  destination?: string | null
}
export interface PhysicalCleanupPreview {
  token: string
  action: "item" | "trash"
  targetId: number
  libraryId: number
  path: string
  permanent: boolean
  totalBytes: number
  files: PhysicalCleanupFile[]
  directories: string[]
  removesEmptyDirectories: boolean
  expiresAt: string
}
export const mediaPreviewDeleteItem = (itemId: number) =>
  http.post<PhysicalCleanupPreview>(`/media/manage/cleanup/items/${itemId}/delete/preview`, {})
export const mediaPreviewEmptyTrash = (libraryId: number) =>
  http.post<PhysicalCleanupPreview>("/media/manage/cleanup/trash/empty/preview", { library_id: libraryId })

/** 清空某个库的回收站目录（库未配置回收站时后端回 400）。 */
export const mediaEmptyTrash = (libraryId: number, token: string, confirmPermanent: boolean): Promise<Resp<unknown>> =>
  http.post("/media/manage/cleanup/trash/empty", { library_id: libraryId, token, confirm_permanent: confirmPermanent }) as Promise<Resp<unknown>>


/** Canonical missing-record actions preserve the server's immutable preview/revision contract. */
export type Missing = { targetType: string; targetId: number; itemId?: number; revision: number; path: string; fileCount: number; reasons: string[]; allowedActions: string[] }
export interface MissingSelection { targetType: string; targetId: number; revision: number }
export interface MissingRequest { libraryId: number; action: string; targets: MissingSelection[] }
export interface MissingPreview { previewId: string; executable: number; rows: Missing[] }
export interface MissingConfirmation { removed: number; kept: number; skipped: number; rows: { targetId: number; status: "removed" | "kept" | "skipped"; reason?: string }[] }
export const mediaListMissing = (libraryId: number, disposition: string, page = 1, perPage = 20) =>
  http.get<{ total: number; content: Missing[] }>("/media/manage/cleanup/missing", { params: { libraryId, disposition, page, perPage } })
export const mediaPreviewMissing = (input: MissingRequest) =>
  http.post<MissingPreview>("/media/manage/cleanup/missing/preview", input)
export const mediaConfirmMissing = (input: MissingRequest & { previewId: string; requestId: string }) =>
  http.post<MissingConfirmation>("/media/manage/cleanup/missing/confirm", input)

export interface DuplicateReviewPlan { token: string; permanent: boolean; keep: { title: string; path: string }; remove: { title: string; path: string; size: number; trash?: string }; unaffected: string[] }
export const mediaPreviewDuplicate = (input: { keep: number; remove: number }) =>
  http.post<DuplicateReviewPlan>("/media/manage/cleanup/duplicates/review", input)
export const mediaConfirmDuplicate = (input: { keep: number; remove: number; token: string; confirmPermanent: boolean }) =>
  http.post("/media/manage/cleanup/duplicates/review", input)

export interface PhysicalReceiptSummary {
  id: number
  libraryId: number
  targetId: number
  action: "item" | "trash"
  path: string
  permanent: boolean
  fileCount: number
  directoryCount: number
  status: "completed" | "review_required"
  createdAt: string
}
export interface PhysicalReceiptEntry {
  kind: "file" | "directory"
  path: string
  destination?: string | null
  fileId?: number | null
  revision: number
  size: number
  stamp: number
  status: "not_started" | "verified" | "uncertain" | "skipped"
}
export interface PhysicalReceiptDetail { summary: PhysicalReceiptSummary; entries: PhysicalReceiptEntry[] }
export const mediaListPhysicalReceipts = (libraryId: number, beforeId?: number) =>
  http.get<{ content: PhysicalReceiptSummary[]; nextBeforeId?: number | null }>("/media/manage/cleanup/receipts", { params: { libraryId, beforeId } })
export const mediaGetPhysicalReceipt = (libraryId: number, id: number) =>
  http.get<PhysicalReceiptDetail>(`/media/manage/cleanup/receipts/${id}`, { params: { libraryId } })

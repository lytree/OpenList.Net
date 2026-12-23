import { http } from "../client"
import type { Resp } from "../types"

// ======================================================================
// 批量整理：模板预览 → 分组确认 → 执行 → 撤销
// ======================================================================

/** 整理模板预设。 */
export type OrganizePreset = "movie" | "series"

/** 生成整理计划（只落库，不建目录、不移动文件）。 */
export interface OrganizePlanReq {
  preset: OrganizePreset
  pattern?: string
  itemIds?: number[]
  fileIds?: number[]
}

export interface OrganizeItem {
  id: number
  batchId: number
  groupId: number
  fileId?: number | null
  /** video / subtitle / nfo */
  role: string
  source: string
  target: string
  size: number
  stamp: number
  storage?: string | null
  storageVersion?: string | null
  /** pending / conflict / skipped / moving / completed / failed / stopped / restoring / undone / undo_blocked */
  state: string
  error?: string | null
  updatedAt: string
}

export interface OrganizeGroup {
  id: number
  batchId: number
  ordinal: number
  label: string
  /** ready / conflict / skipped / running / completed / partial / failed / undone / undo_blocked */
  state: string
  reason?: string | null
  detail?: string | null
  updatedAt: string
  items: OrganizeItem[]
}

export interface OrganizeBatch {
  id: number
  libraryId: number
  preset: string
  pattern: string
  revision: number
  state: string
  error?: string | null
  createdAt: string
  updatedAt: string
  readyGroups: number
  conflictGroups: number
  skippedGroups: number
  itemCount: number
  groups: OrganizeGroup[]
}

export interface OrganizeBatchSummary {
  id: number
  libraryId: number
  preset: string
  pattern: string
  revision: number
  state: string
  error?: string | null
  createdAt: string
  updatedAt: string
  readyGroups: number
  conflictGroups: number
  skippedGroups: number
  itemCount: number
}

/** 预设默认模板（与后端 `MediaOrganizeNaming` 一致）。 */
export const ORGANIZE_PATTERNS: Record<OrganizePreset, string> = {
  movie: "{title} ({year})/{title} ({year})[ - {version}]",
  series: "{title} ({year})/Season {season:2}/{title} - S{season:2}E{episode:2}[ - {version}]",
}

export const mediaPlanOrganize = (
  libraryId: number,
  req: OrganizePlanReq,
): Promise<Resp<OrganizeBatch>> =>
  http.post<OrganizeBatch>(`/media/libraries/${libraryId}/organize/plan`, req) as Promise<
    Resp<OrganizeBatch>
  >

export const mediaListOrganizeBatches = (
  libraryId: number,
): Promise<Resp<OrganizeBatchSummary[]>> =>
  http.get<OrganizeBatchSummary[]>(`/media/libraries/${libraryId}/organize/batches`) as Promise<
    Resp<OrganizeBatchSummary[]>
  >

export const mediaGetOrganizeBatch = (id: number): Promise<Resp<OrganizeBatch>> =>
  http.get<OrganizeBatch>(`/media/organize/batches/${id}`) as Promise<Resp<OrganizeBatch>>

export const mediaConfirmOrganize = (
  id: number,
  revision: number,
  groupIds: number[],
): Promise<Resp<OrganizeBatch>> =>
  http.post<OrganizeBatch>(`/media/organize/batches/${id}/confirm`, {
    revision,
    groupIds,
  }) as Promise<Resp<OrganizeBatch>>

export const mediaCancelOrganize = (
  id: number,
  revision: number,
): Promise<Resp<OrganizeBatch>> =>
  http.post<OrganizeBatch>(`/media/organize/batches/${id}/cancel`, { revision }) as Promise<
    Resp<OrganizeBatch>
  >

export const mediaUndoOrganize = (id: number, revision: number): Promise<Resp<OrganizeBatch>> =>
  http.post<OrganizeBatch>(`/media/organize/batches/${id}/undo`, { revision }) as Promise<
    Resp<OrganizeBatch>
  >

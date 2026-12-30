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
  reviewRequired?: boolean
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
  reviewRequired?: boolean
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
  http.post<OrganizeBatch>(`/media/manage/organize/libraries/${libraryId}/plan`, req) as Promise<
    Resp<OrganizeBatch>
  >

export const mediaListOrganizeBatches = (
  libraryId: number,
): Promise<Resp<OrganizeBatchSummary[]>> =>
  http.get<OrganizeBatchSummary[]>(`/media/manage/organize/libraries/${libraryId}/batches`) as Promise<
    Resp<OrganizeBatchSummary[]>
  >

export const mediaGetOrganizeBatch = (id: number): Promise<Resp<OrganizeBatch>> =>
  http.get<OrganizeBatch>(`/media/manage/organize/batches/${id}`) as Promise<Resp<OrganizeBatch>>

export const mediaConfirmOrganize = (
  id: number,
  revision: number,
  groupIds: number[],
): Promise<Resp<OrganizeBatch>> =>
  http.post<OrganizeBatch>(`/media/manage/organize/batches/${id}/confirm`, {
    revision,
    groupIds,
  }) as Promise<Resp<OrganizeBatch>>

export const mediaCancelOrganize = (
  id: number,
  revision: number,
): Promise<Resp<OrganizeBatch>> =>
  http.post<OrganizeBatch>(`/media/manage/organize/batches/${id}/cancel`, { revision }) as Promise<
    Resp<OrganizeBatch>
  >

export const mediaUndoOrganize = (id: number, revision: number): Promise<Resp<OrganizeBatch>> =>
  http.post<OrganizeBatch>(`/media/manage/organize/batches/${id}/undo`, { revision }) as Promise<
    Resp<OrganizeBatch>
  >

// ======================================================================
// 整理任务 / 回收站操作记录 / 移动恢复
// ======================================================================

/** 一条整理或后台任务记录（扫描 / 刮削 / 重命名 / 回收站恢复）。 */
export interface MediaOperation {
  id: number
  libraryId: number
  owner?: string | null
  kind: string
  state: string
  fileId?: number | null
  source?: string | null
  target?: string | null
  size: number
  stamp: number
  error?: string | null
  reviewRequired?: boolean
  updated: string
}

/** 回收站目录与文件清单（`GET /media/manage/organize/libraries/{id}/trash`）。 */
export interface TrashListing {
  directory?: string | null
  paths: string[]
}

/** 整理预览入参：`fileId + name` 为重命名，`trashPath` 为从回收站恢复。 */
export interface OrganizePreviewReq {
  fileId?: number
  name?: string
  trashPath?: string
}

export const mediaListOperations = (libraryId: number): Promise<Resp<MediaOperation[]>> =>
  http.get<MediaOperation[]>(`/media/manage/organize/libraries/${libraryId}/operations`) as Promise<
    Resp<MediaOperation[]>
  >

/** 创建整理预览（state=preview）；还需调用 `mediaControlOperation(id, "apply")` 才真正移动。 */
export const mediaPreviewOrganize = (
  libraryId: number,
  req: OrganizePreviewReq,
): Promise<Resp<MediaOperation>> =>
  http.post<MediaOperation>(`/media/manage/organize/libraries/${libraryId}/preview`, req) as Promise<
    Resp<MediaOperation>
  >

/** 控制整理任务：apply / cancel / undo / pause / resume / retry。 */
export const mediaControlOperation = (id: number, action: string): Promise<Resp<unknown>> =>
  http.post(`/media/manage/organize/operations/${id}/${action}`, {}) as Promise<Resp<unknown>>

export const mediaGetTrash = (libraryId: number): Promise<Resp<TrashListing>> =>
  http.get<TrashListing>(`/media/manage/organize/libraries/${libraryId}/trash`) as Promise<Resp<TrashListing>>

/** 设置某个库的回收站目录（必须位于库目录之外）。 */
export const mediaSetTrashDirectory = (
  libraryId: number,
  directory: string,
): Promise<Resp<unknown>> =>
  http.post(`/media/manage/organize/libraries/${libraryId}/trash`, { directory }) as Promise<Resp<unknown>>

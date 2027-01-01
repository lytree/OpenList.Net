import { http } from "../client"
import type { Resp } from "../types"
import type { MediaLibrary, MediaLibraryType, MixedScrapeRule } from "./types"

// ---- 库 ------------------------------------------------------------------

export const mediaListLibraries = (): Promise<Resp<MediaLibrary[]>> =>
  http.get<MediaLibrary[]>("/media/libraries") as Promise<Resp<MediaLibrary[]>>

export type CreateMediaLibraryReq = {
  name: string
  path: string
  type: MediaLibraryType
  auto_scan?: boolean
  /** 私有库：只对登录用户可见。 */
  private?: boolean
  metadata_language?: string
  /** 白名单/黑名单：一行一个正则；空串表示清除。 */
  include_regexes?: string
  exclude_regexes?: string
  /** 混合库自定义刮削规则；空数组 = 混合库不再自动刮削。 */
  scrape_rules?: MixedScrapeRule[]
}

export const mediaCreateLibrary = (req: CreateMediaLibraryReq): Promise<Resp<MediaLibrary>> =>
  http.post<MediaLibrary>("/media/manage/library/libraries", req) as Promise<Resp<MediaLibrary>>

export const mediaUpdateLibrary = (
  id: number,
  req: Partial<CreateMediaLibraryReq>,
): Promise<Resp<unknown>> =>
  http.post(`/media/manage/library/libraries/${id}/update`, req) as Promise<Resp<unknown>>

export const mediaDeleteLibrary = (id: number): Promise<Resp<unknown>> =>
  http.post(`/media/manage/library/libraries/${id}/delete`, {}) as Promise<Resp<unknown>>

export const mediaScanLibrary = (id: number): Promise<Resp<unknown>> =>
  http.post(`/media/manage/library/libraries/${id}/scan`, {}) as Promise<Resp<unknown>>

export const mediaStopScan = (id: number): Promise<Resp<unknown>> =>
  http.post(`/media/manage/library/libraries/${id}/scan/stop`, {}) as Promise<Resp<unknown>>

/** 扫描状态快照 / 跨库任务卡的公共字段（state: idle/running/completed/failed/cancelled）。 */
export interface MediaScanStats {
  found: number
  added: number
  updated: number
  removed: number
}

/** 扫描进度快照（`GET /media/manage/library/libraries/{id}/scan`，仅管理员 —— 后端以库 id 为粒度）。 */
export type MediaScanProgress = MediaScanStats & {
  state: string
  current_path?: string | null
  started_at?: string | null
  finished_at?: string | null
}

/** 扫描历史行（映射 x_media_scan_logs）。 */
export interface MediaScanLog extends MediaScanStats {
  scope?: string
  coverage?: string
  missingCount?: number
  protectedCount?: number
  reviewCount?: number
  id: number
  library_id: number
  task_id?: string | null
  error?: string | null
  started_at: string
  finished_at?: string | null
}

export const mediaGetScanProgress = (id: number): Promise<Resp<MediaScanProgress>> =>
  http.get<MediaScanProgress>(`/media/manage/library/libraries/${id}/scan`) as Promise<Resp<MediaScanProgress>>

export const mediaListScanLogs = (id: number, limit = 20): Promise<Resp<MediaScanLog[]>> =>
  http.get<MediaScanLog[]>(`/media/manage/library/libraries/${id}/scan/logs`, {
    params: { limit },
  }) as Promise<Resp<MediaScanLog[]>>

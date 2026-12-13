import { http } from "../client"
import type { Resp } from "../types"

// ======================================================================
// 数据清理：孤儿条目 / 重复文件 / 单条删除 / 回收站
// ======================================================================

/** 孤儿条目：文件已全部消失、只剩数据库行（`GET /media/cleanup/orphans`）。 */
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
  item_id: number
  title: string
  directory_path: string
  library_id: number
  /** 命中的那个文件（组内该条目的第一个文件）。 */
  file_path: string
  duration_seconds?: number | null
  resolution?: string | null
}

/** 一组经哈希确认的重复文件（同库、同大小、同时长、同前 1 MB）。 */
export interface DuplicateGroup {
  size_bytes: number
  /** 组内文件数（同一条目的多版本各算一个）。 */
  count: number
  items: DuplicateItem[]
}

/** 列孤儿条目；`libraryId` 为 0 表示全部可见库。 */
export const mediaListOrphans = (libraryId = 0): Promise<Resp<OrphanItem[]>> =>
  http.get<OrphanItem[]>("/media/cleanup/orphans", {
    params: { library_id: libraryId },
  }) as Promise<Resp<OrphanItem[]>>

/** 删除孤儿条目：只删数据库行，不碰文件（文件早已不在）。 */
export const mediaDeleteOrphans = (itemIds: number[]): Promise<Resp<unknown>> =>
  http.post("/media/cleanup/orphans/delete", { item_ids: itemIds }) as Promise<Resp<unknown>>

/** 列重复文件组；`libraryId` 为 0 表示全部可见库。 */
export const mediaListDuplicates = (libraryId = 0): Promise<Resp<DuplicateGroup[]>> =>
  http.get<DuplicateGroup[]>("/media/cleanup/duplicates", {
    params: { library_id: libraryId },
  }) as Promise<Resp<DuplicateGroup[]>>

/** 删除重复条目：按所属库的回收站规则处理文件，再删行。 */
export const mediaDeleteDuplicates = (itemIds: number[]): Promise<Resp<unknown>> =>
  http.post("/media/cleanup/duplicates/delete", { item_ids: itemIds }) as Promise<Resp<unknown>>

/** 删除单个条目；`deleteFiles` 为 true 时按回收站规则连文件一起处理。 */
export const mediaDeleteItem = (itemId: number, deleteFiles: boolean): Promise<Resp<unknown>> =>
  http.post(`/media/cleanup/items/${itemId}/delete`, { delete_files: deleteFiles }) as Promise<Resp<unknown>>

/** 清空某个库的回收站目录（库未配置回收站时后端回 400）。 */
export const mediaEmptyTrash = (libraryId: number): Promise<Resp<unknown>> =>
  http.post("/media/cleanup/trash/empty", { library_id: libraryId }) as Promise<Resp<unknown>>

import { http } from "../client"
import type { Resp } from "../types"
import type { MediaItem, Page } from "./types"

// ======================================================================
// 自定义标签
// ======================================================================

/** 条目标签（关联表投影）。 */
export interface MediaTag {
  id: number
  name: string
}

/** 标签摘要（列表页带可见条目数）。 */
export interface MediaTagSummary extends MediaTag {
  item_count: number
  created_at: string
}

/** 全部标签及可见条目数（游客只统计公开库）。 */
export const mediaListTags = (): Promise<Resp<MediaTagSummary[]>> =>
  http.get<MediaTagSummary[]>("/media/tags") as Promise<Resp<MediaTagSummary[]>>

/** 新建标签（同名幂等）。 */
export const mediaCreateTag = (name: string): Promise<Resp<MediaTagSummary>> =>
  http.post<MediaTagSummary>("/media/manage/tagging/tags", { name }) as Promise<Resp<MediaTagSummary>>

/** 删除标签（只删标签本身，不动条目）。 */
export const mediaDeleteTag = (id: number): Promise<Resp<unknown>> =>
  http.post(`/media/manage/tagging/tags/${id}/delete`, {}) as Promise<Resp<unknown>>

/** 合并标签：来源全部迁入目标（target_id）或按名称新建的目标（name）。 */
export const mediaMergeTags = (req: {
  source_ids: number[]
  target_id?: number
  name?: string
}): Promise<Resp<MediaTagSummary>> =>
  http.post<MediaTagSummary>("/media/manage/tagging/tags/merge", req) as Promise<Resp<MediaTagSummary>>

/** 某标签下的可见条目（按入库时间倒序）。 */
export const mediaListTagItems = (
  id: number,
  page = 1,
  perPage = 30,
): Promise<Resp<Page<MediaItem>>> =>
  http.get<Page<MediaItem>>(`/media/tags/${id}/items`, {
    params: { page, per_page: perPage },
  }) as Promise<Resp<Page<MediaItem>>>

/** 条目挂的标签。 */
export const mediaGetItemTags = (id: number): Promise<Resp<MediaTag[]>> =>
  http.get<MediaTag[]>(`/media/items/${id}/tags`) as Promise<Resp<MediaTag[]>>

/** 整体替换条目的标签；不存在的标签按名称自动创建。 */
export const mediaSetItemTags = (id: number, tags: string[]): Promise<Resp<MediaTag[]>> =>
  http.post<MediaTag[]>(`/media/manage/tagging/items/${id}/tags`, { tags }) as Promise<Resp<MediaTag[]>>

/** 批量加/减标签：其余已有标签保持不变。 */
export const mediaBatchItemTags = (
  itemIds: number[],
  add: string[],
  remove: string[],
): Promise<Resp<{ updated: number }>> =>
  http.post<{ updated: number }>("/media/manage/tagging/items/tags/batch", {
    item_ids: itemIds,
    add,
    remove,
  }) as Promise<Resp<{ updated: number }>>

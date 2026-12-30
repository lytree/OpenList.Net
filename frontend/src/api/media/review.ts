import { http } from "../client"
import type { Resp } from "../types"
import type { MediaItem, Page } from "./types"

// ---- 元数据复核（管理台） ------------------------------------------------

/** 人工修正条目关键字段；未提供的字段保持不变。 */
export interface MediaCorrectReq {
  title?: string
  year?: number
  rating?: number
  overview?: string
}

/** 低置信度、需要人工复核的已匹配条目（按置信度升序）。 */
export const mediaListReview = (
  threshold = 0.75,
  page = 1,
  perPage = 30,
): Promise<Resp<Page<MediaItem>>> =>
  http.get<Page<MediaItem>>("/media/manage/review/queue", {
    params: { threshold, page, per_page: perPage },
  }) as Promise<Resp<Page<MediaItem>>>

/** 人工修正（字段所有权记为 manual，后续刮削不再覆盖）。 */
export const mediaCorrectItem = (
  itemId: number,
  req: MediaCorrectReq,
): Promise<Resp<MediaItem>> =>
  http.post<MediaItem>(`/media/manage/review/items/${itemId}/correct`, req) as Promise<Resp<MediaItem>>

/** 通过待确认的刮削候选：正式写库并写回 NFO/图片。 */
export const mediaApproveCandidate = (itemId: number): Promise<Resp<MediaItem>> =>
  http.post<MediaItem>(`/media/manage/review/items/${itemId}/approve`, {}) as Promise<Resp<MediaItem>>

/** 拒绝待确认的刮削候选：丢弃候选快照，条目置为未匹配。 */
export const mediaRejectCandidate = (itemId: number): Promise<Resp<MediaItem>> =>
  http.post<MediaItem>(`/media/manage/review/items/${itemId}/reject`, {}) as Promise<Resp<MediaItem>>

/** 批量人工修正：把同一组字段修正应用到选中条目。 */
export const mediaBatchCorrectItems = (
  itemIds: number[],
  patch: MediaCorrectReq,
): Promise<Resp<{ updated: number }>> =>
  http.post<{ updated: number }>("/media/manage/review/items/correct/batch", {
    item_ids: itemIds,
    patch,
  }) as Promise<Resp<{ updated: number }>>

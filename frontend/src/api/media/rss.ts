import { http } from "../client"
import type { Resp } from "../types"
import type { Page } from "./types"

// ======================================================================
// RSS 订阅入库（0.9.4）：订阅配置 → 试读 / 检查 → 候选 → 下载 / 整理 / 入库
// ======================================================================

/** 新建 / 更新订阅请求。 */
export interface RssSubscriptionRequest {
  name?: string
  url: string
  enabled?: boolean
  check_interval_minutes?: number
  include_keywords?: string
  exclude_keywords?: string
  auto_download?: boolean
  download_tool?: string
  staging_directory?: string
  auto_organize?: boolean
  library_id?: number
  preset?: string
  pattern?: string
}

/** 订阅视图（含候选计数与下次检查时间）。 */
export interface RssSubscriptionView {
  id: number
  name: string
  url: string
  /** 脱敏后的地址（列表展示用，订阅密钥不会直接露出）。 */
  masked_url: string
  enabled: boolean
  check_interval_minutes: number
  include_keywords?: string | null
  exclude_keywords?: string | null
  auto_download: boolean
  download_tool?: string | null
  staging_directory?: string | null
  auto_organize: boolean
  library_id?: number | null
  library_name?: string | null
  preset: string
  pattern?: string | null
  cursor_key?: string | null
  cursor_published_at?: string | null
  last_checked_at?: string | null
  last_error?: string | null
  next_check_at?: string | null
  created_at: string
  updated_at: string
  candidate_count: number
  pending_count: number
  ingested_count: number
  excluded_count: number
  duplicate_count: number
  awaiting_count: number
  in_progress_count: number
  failed_count: number
}

/** 试读请求（不落库、不下载）。 */
export interface RssPreviewRequest {
  url: string
  include_keywords?: string
  exclude_keywords?: string
  library_id?: number
  /** 编辑已有订阅时带上其 id，用于把该订阅已记录的候选算作重复。 */
  subscription_id?: number
}

/** 试读 / 检查结果里的单条条目分类。 */
export interface RssPreviewEntry {
  title: string
  link?: string | null
  enclosure_url?: string | null
  guid?: string | null
  published_at?: string | null
  /** hit / duplicate / ingested / excluded / awaiting_confirmation */
  status: string
  reason?: string | null
  media_title?: string | null
  season?: number | null
  episode?: number | null
  version?: string | null
  item_id?: number | null
  candidate_id?: number | null
}

/** 试读结果。 */
export interface RssPreviewResult {
  feed_title?: string | null
  total: number
  hits: number
  duplicates: number
  ingested: number
  excluded: number
  awaiting: number
  entries: RssPreviewEntry[]
}

/** 应用检查的结果。 */
export interface RssCheckResult {
  subscription_id: number
  applied: boolean
  feed_title?: string | null
  total: number
  hits: number
  duplicates: number
  ingested: number
  excluded: number
  awaiting: number
  /** 本次新提交下载的数量（仅应用检查且开启自动下载时可能大于 0）。 */
  downloads_submitted: number
  entries: RssPreviewEntry[]
}

/** 候选记录。 */
export interface RssCandidateView {
  id: number
  subscription_id: number
  entry_guid?: string | null
  title: string
  link?: string | null
  enclosure_url?: string | null
  published_at?: string | null
  size?: number | null
  /** pending / excluded / ingested / awaiting_confirmation / submitting / downloading / downloaded / stored / indexing / organizing / organized / scanning / scan_failed / conflict / failed / duplicate */
  state?: string | null
  reason?: string | null
  error?: string | null
  media_title?: string | null
  season?: number | null
  episode?: number | null
  version?: string | null
  media_key?: string | null
  download_tool?: string | null
  download_task_id?: string | null
  organize_batch_id?: number | null
  library_id?: number | null
  item_id?: number | null
  stage_directory?: string | null
  completed_at?: string | null
  created_at: string
  updated_at: string
}

/** 试读订阅地址（只读：不写候选、不下载）。 */
export const mediaRssPreview = (req: RssPreviewRequest): Promise<Resp<RssPreviewResult>> =>
  http.post<RssPreviewResult>("/media/manage/rss/preview", req) as Promise<Resp<RssPreviewResult>>

/** 订阅列表。 */
export const mediaListRssSubscriptions = (): Promise<Resp<RssSubscriptionView[]>> =>
  http.get<RssSubscriptionView[]>("/media/manage/rss/subscriptions") as Promise<
    Resp<RssSubscriptionView[]>
  >

/** 单个订阅。 */
export const mediaGetRssSubscription = (id: number): Promise<Resp<RssSubscriptionView>> =>
  http.get<RssSubscriptionView>(`/media/manage/rss/subscriptions/${id}`) as Promise<
    Resp<RssSubscriptionView>
  >

/** 新建订阅（默认仅提示，不自动下载）。 */
export const mediaCreateRssSubscription = (
  req: RssSubscriptionRequest,
): Promise<Resp<RssSubscriptionView>> =>
  http.post<RssSubscriptionView>("/media/manage/rss/subscriptions", req) as Promise<
    Resp<RssSubscriptionView>
  >

/** 更新订阅（整体替换配置；可暂停 / 恢复）。 */
export const mediaUpdateRssSubscription = (
  id: number,
  req: RssSubscriptionRequest,
): Promise<Resp<RssSubscriptionView>> =>
  http.put<RssSubscriptionView>(`/media/manage/rss/subscriptions/${id}`, req) as Promise<
    Resp<RssSubscriptionView>
  >

/** 删除订阅及候选记录（不删除已下载文件与任务中心任务）。 */
export const mediaDeleteRssSubscription = (id: number): Promise<Resp<unknown>> =>
  http.delete(`/media/manage/rss/subscriptions/${id}`) as Promise<Resp<unknown>>

/** 检查订阅：`apply=false` 只读试跑，`apply=true` 写候选并推进游标（开启自动下载时提交下载）。 */
export const mediaCheckRssSubscription = (
  id: number,
  apply: boolean,
): Promise<Resp<RssCheckResult>> =>
  http.post<RssCheckResult>(`/media/manage/rss/subscriptions/${id}/check`, undefined, {
    params: { apply },
  }) as Promise<Resp<RssCheckResult>>

/** 候选记录（按 id 倒序分页，可按状态过滤，多个状态用逗号分隔）。 */
export const mediaListRssCandidates = (
  subscriptionId: number,
  page = 1,
  perPage = 20,
  state?: string,
): Promise<Resp<Page<RssCandidateView>>> =>
  http.get<Page<RssCandidateView>>(`/media/manage/rss/subscriptions/${subscriptionId}/candidates`, {
    params: { page, per_page: perPage, state: state || undefined },
  }) as Promise<Resp<Page<RssCandidateView>>>

/** 确认「等待确认」的候选。 */
export const mediaConfirmRssCandidate = (id: number): Promise<Resp<RssCandidateView>> =>
  http.post<RssCandidateView>(`/media/manage/rss/candidates/${id}/confirm`, {}) as Promise<
    Resp<RssCandidateView>
  >

/** 手动下载命中候选（需订阅已配置下载工具与暂存目录）。 */
export const mediaDownloadRssCandidate = (id: number): Promise<Resp<RssCandidateView>> =>
  http.post<RssCandidateView>(`/media/manage/rss/candidates/${id}/download`, {}) as Promise<
    Resp<RssCandidateView>
  >

/** 重试候选（扫描失败只重试扫描；提交不明先查任务中心）。 */
export const mediaRetryRssCandidate = (id: number): Promise<Resp<RssCandidateView>> =>
  http.post<RssCandidateView>(`/media/manage/rss/candidates/${id}/retry`, {}) as Promise<
    Resp<RssCandidateView>
  >

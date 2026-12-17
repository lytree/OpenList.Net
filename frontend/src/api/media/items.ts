import { http } from "../client"
import type { Resp } from "../types"
import type { MediaFile, MediaItem, MediaItemQuery, Page } from "./types"

// ---- 条目 ----------------------------------------------------------------

export const mediaListItems = (query: MediaItemQuery): Promise<Resp<Page<MediaItem>>> =>
  query.filters || query.fieldSort ? http.post<Page<MediaItem>>("/media/items/query", {
    ...query,
    fieldValue: query.field_value,
    genres: query.genres?.split(",").filter(Boolean),
    years: query.years?.split(",").map(Number).filter(Number.isInteger),
  }) :
  http.get<Page<MediaItem>>("/media/items", { params: query }) as Promise<Resp<Page<MediaItem>>>

export const mediaGetItem = (id: number): Promise<Resp<MediaItem>> =>
  http.get<MediaItem>(`/media/items/${id}`) as Promise<Resp<MediaItem>>

export const mediaListItemFiles = (id: number): Promise<Resp<MediaFile[]>> =>
  http.get<MediaFile[]>(`/media/items/${id}/files`) as Promise<Resp<MediaFile[]>>

/** 设置单个视频文件是否参与刮削（全部关闭时整条不再自动刮削）。 */
export const mediaSetFileScrape = (
  itemId: number,
  fileId: number,
  enabled: boolean,
): Promise<Resp<MediaFile>> =>
  http.post<MediaFile>(
    `/media/items/${itemId}/files/${fileId}/scrape?enabled=${enabled ? "true" : "false"}`,
    {},
  ) as Promise<Resp<MediaFile>>

/**
 * 一个可选的刮削源。
 *
 * `configured` 为 false 时前端必须置灰：让用户选完再收到 400 是最差的顺序。
 * `sites` 是番号域已启用的站点名（r18 / javbus / javdb / custom），品牌名不翻译，原样展示。
 */
export interface MediaScrapeSource {
  name: string
  /** 省略 provider 时走它（TMDB）。 */
  default: boolean
  configured: boolean
  /** 未配置时要改哪个设置项（英文原文，来自后端）。 */
  detail?: string | null
  sites?: string[]
}

/** 可选刮削源 + 配置状态（下拉框数据源）。 */
export const mediaListScrapeSources = (): Promise<Resp<MediaScrapeSource[]>> =>
  http.get<MediaScrapeSource[]>("/media/scrape/providers") as Promise<Resp<MediaScrapeSource[]>>

/** `provider` 省略表示「按条目自动挑」；显式传 `tmdb` / `code` 则强制走那一个。 */
export type MediaScrapeProvider = string

/**
 * 刮削单条（`fileId` 指定时只按这个文件名去搜，见后端 `ScrapeItemAsync` 的 file 参数）。
 *
 * 会同步等到结果返回：单条最多一次搜索 + 一次详情，前端用 loading 态覆盖即可。
 */
export const mediaScrapeItem = (
  id: number,
  provider?: MediaScrapeProvider,
  fileId?: number,
): Promise<Resp<MediaItem>> => {
  const query = provider ? `?provider=${encodeURIComponent(provider)}` : ""
  const path = fileId
    ? `/media/items/${id}/files/${fileId}/scrape/run${query}`
    : `/media/items/${id}/scrape${query}`
  return http.post<MediaItem>(path, {}) as Promise<Resp<MediaItem>>
}

/** 选中批次的提交凭据：用 `run_key` 轮询进度。 */
export interface MediaScrapeLaunch {
  run_key: string
  total: number
}

/** 选中批次的一次进度快照。 */
export interface MediaScrapeRunStatus {
  running: boolean
  total: number
  /** 已处理（成功 + 失败）。 */
  done: number
  /** 批内失败数（含「没匹配上」）。 */
  failed: number
  error?: string | null
}

/**
 * 刮削「勾选的若干条目」（后台任务，立即返回批次键）。
 *
 * 与整库刮削不同：不看条目状态，勾中即重刮 —— 复核页发现匹配错了正是这个场景。
 * 后端会剔除不可见/不存在的 id，`total` 是实际处理数。
 */
export const mediaScrapeItems = (
  itemIds: number[],
  provider?: MediaScrapeProvider,
): Promise<Resp<MediaScrapeLaunch>> =>
  http.post<MediaScrapeLaunch>("/media/items/scrape", {
    item_ids: itemIds,
    provider: provider || undefined,
  }) as Promise<Resp<MediaScrapeLaunch>>

/** 轮询选中批次进度；批次记录过期/被淘汰时返回 404。 */
export const mediaGetScrapeRun = (runKey: string): Promise<Resp<MediaScrapeRunStatus>> =>
  http.get<MediaScrapeRunStatus>(
    `/media/scrape/runs/${encodeURIComponent(runKey)}`,
  ) as Promise<Resp<MediaScrapeRunStatus>>

export const mediaScrapeLibrary = (id: number): Promise<Resp<unknown>> =>
  http.post(`/media/libraries/${id}/scrape`, {}) as Promise<Resp<unknown>>

/**
 * 中止正在跑的一轮整库刮削。
 *
 * 后端只发取消请求（轮询每条之间隔 250ms），`running` 会在下一次轮询时变 false；
 * 已刮削的条目都已落库，中断后重新点「刮削」会从剩余的 Pending 继续。
 */
export const mediaCancelScrape = (id: number): Promise<Resp<unknown>> =>
  http.post(`/media/libraries/${id}/scrape/cancel`, {}) as Promise<Resp<unknown>>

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
  http.get<Page<MediaItem>>("/media/review", {
    params: { threshold, page, per_page: perPage },
  }) as Promise<Resp<Page<MediaItem>>>

/** 人工修正（字段所有权记为 manual，后续刮削不再覆盖）。 */
export const mediaCorrectItem = (
  itemId: number,
  req: MediaCorrectReq,
): Promise<Resp<MediaItem>> =>
  http.post<MediaItem>(`/media/items/${itemId}/correct`, req) as Promise<Resp<MediaItem>>

import { http } from "../client"
import type { Resp } from "../types"
import type { MediaFile, MediaItem } from "./types"

/** 设置单个视频文件是否参与刮削（全部关闭时整条不再自动刮削）。 */
export const mediaSetFileScrape = (
  itemId: number,
  fileId: number,
  enabled: boolean,
): Promise<Resp<MediaFile>> =>
  http.post<MediaFile>(
    `/media/manage/scrape/items/${itemId}/files/${fileId}/enabled?enabled=${enabled ? "true" : "false"}`,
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
  http.get<MediaScrapeSource[]>("/media/manage/scrape/providers") as Promise<Resp<MediaScrapeSource[]>>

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
    ? `/media/manage/scrape/items/${id}/files/${fileId}/run${query}`
    : `/media/manage/scrape/items/${id}/run${query}`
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
  http.post<MediaScrapeLaunch>("/media/manage/scrape/items", {
    item_ids: itemIds,
    provider: provider || undefined,
  }) as Promise<Resp<MediaScrapeLaunch>>

/** 轮询选中批次进度；批次记录过期/被淘汰时返回 404。 */
export const mediaGetScrapeRun = (runKey: string): Promise<Resp<MediaScrapeRunStatus>> =>
  http.get<MediaScrapeRunStatus>(
    `/media/manage/scrape/runs/${encodeURIComponent(runKey)}`,
  ) as Promise<Resp<MediaScrapeRunStatus>>

export const mediaScrapeLibrary = (id: number): Promise<Resp<unknown>> =>
  http.post(`/media/manage/library/libraries/${id}/scrape`, {}) as Promise<Resp<unknown>>

/**
 * 中止正在跑的一轮整库刮削。
 *
 * 后端只发取消请求（轮询每条之间隔 250ms），`running` 会在下一次轮询时变 false；
 * 已刮削的条目都已落库，中断后重新点「刮削」会从剩余的 Pending 继续。
 */
export const mediaCancelScrape = (id: number): Promise<Resp<unknown>> =>
  http.post(`/media/manage/library/libraries/${id}/scrape/cancel`, {}) as Promise<Resp<unknown>>

/** 人工指定匹配来源 ID，保留服务端原始参数及响应。 */
export const mediaMatchItem = (id: number, providerId: string): Promise<Resp<MediaItem>> =>
  http.post<MediaItem>(`/media/manage/scrape/items/${id}/match`, {}, {
    params: { provider_id: providerId },
  }) as Promise<Resp<MediaItem>>

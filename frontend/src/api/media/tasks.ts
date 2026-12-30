import { http } from "../client"
import type { Resp } from "../types"
import type { MediaScanStats } from "./libraries"

/** 跨库扫描任务项（`GET /media/manage/tasks/scan`，管理台任务卡 / 行内状态徽标的数据源）。 */
export type MediaScanTask = MediaScanStats & {
  library_id: number
  library_name: string
  path: string
  state: string
  current_path?: string | null
  started_at?: string | null
  finished_at?: string | null
  error?: string | null
  is_running: boolean
}

export const mediaListScanTasks = (): Promise<Resp<MediaScanTask[]>> =>
  http.get<MediaScanTask[]>("/media/manage/tasks/scan") as Promise<Resp<MediaScanTask[]>>

/**
 * 任务中心行内操作（`taskKey` 形如 `scan:12` / `scrape:12`）。
 *
 * 两类任务共用库 id，所以键里必须带类型前缀；后端按前缀委派给扫描服务或刮削协调器。
 * 取消只发中止请求（下一个轮询周期状态才翻转），重试则在「已在跑」时回 409。
 */
export const mediaCancelTask = (taskKey: string): Promise<Resp<unknown>> =>
  http.post(`/media/manage/tasks/${encodeURIComponent(taskKey)}/cancel`, {}) as Promise<Resp<unknown>>

export const mediaRetryTask = (taskKey: string): Promise<Resp<unknown>> =>
  http.post(`/media/manage/tasks/${encodeURIComponent(taskKey)}/retry`, {}) as Promise<Resp<unknown>>

/**
 * 单个库的刮削状态。
 *
 * 三个计数刻意分开返回：`pending` 会被批量任务消费，`unmatched` 是自动匹配失败过、
 * 批量任务**不会**再碰的（重试只能逐条走详情页），`matched` 才是真正完成的。
 * 只看总数的话，「点完没反应」与「早就刮完了」在界面上长得一模一样。
 */
export interface MediaScrapeStatus {
  library_id: number
  library_name: string
  /** 等待刮削的条目数（批量任务的取数范围）。 */
  pending: number
  /** 自动匹配失败、批量任务不会再处理的条目数。 */
  unmatched: number
  /** 已写入元数据的条目数。 */
  matched: number
  /** 是否有批量刮削正在运行。 */
  running: boolean
  /** 本轮计划处理的条目数；未运行时为 0。 */
  batch_size: number
  /** 本轮已处理条目数；未运行时为 0。 */
  batch_done: number
  /** 本轮累计失败条目数。 */
  failed: number
  /** 整库自动刮削被禁用（如混合库未配置任何可刮削规则）。 */
  scrape_disabled?: boolean
  /** 本轮最近一次失败的错误信息。 */
  error?: string | null
}

/** 各库刮削状态（一次取全部库，管理台 2.5s 轮询一次即可）。 */
export const mediaListScrapeTasks = (): Promise<Resp<MediaScrapeStatus[]>> =>
  http.get<MediaScrapeStatus[]>("/media/manage/tasks/scrape") as Promise<Resp<MediaScrapeStatus[]>>

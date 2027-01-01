import { http } from "../client"
import type { Resp } from "../types"
import type {
  MediaItem,
  MediaStatePatch,
  Page,
  UserMediaFileState,
  UserMediaFileStatePatch,
  UserMediaState,
} from "./types"

// ---- 个人状态 ------------------------------------------------------------

export const mediaGetState = (id: number, libraryId?: number): Promise<Resp<UserMediaState | null>> =>
  http.get<UserMediaState | null>(`/media/items/${id}/state`, {params:{library_id:libraryId}}) as Promise<Resp<UserMediaState | null>>

export const mediaUpdateState = (id: number, patch: MediaStatePatch, libraryId?: number): Promise<Resp<UserMediaState>> =>
  http.post<UserMediaState>(`/media/items/${id}/state`, patch,{params:{library_id:libraryId}}) as Promise<Resp<UserMediaState>>

/** 清除观看进度：条目进度归零、已看复位，同时清空各文件的续播点（收藏/稍后/标记保留）。 */
export const mediaClearProgress = (id: number): Promise<Resp<UserMediaState>> =>
  http.post<UserMediaState>(`/media/items/${id}/progress/clear`, {}) as Promise<Resp<UserMediaState>>

/** 取某个条目下「播过」的全部文件状态（没播过的文件不会出现）。 */
export const mediaListItemFileStates = (id: number, libraryId?: number): Promise<Resp<UserMediaFileState[]>> =>
  http.get<UserMediaFileState[]>(`/media/items/${id}/file-states`,{params:{library_id:libraryId}}) as Promise<Resp<UserMediaFileState[]>>

/**
 * 显式写回某个文件的观看状态。
 *
 * 心跳（watch/report 带 `file_id`）已经会更新位置，这条用于没有心跳的场合：
 * 手动标记已看、换轨后记住选择。
 */
export const mediaUpdateFileState = (
  fileId: number,
  patch: UserMediaFileStatePatch,
  libraryId?: number,
): Promise<Resp<UserMediaFileState>> =>
  http.post<UserMediaFileState>(`/media/files/${fileId}/state`, patch,{params:{library_id:libraryId}}) as Promise<Resp<UserMediaFileState>>

/**
 * 批量取个人状态（列表页/播放队列打「已看」角标用）。
 *
 * 返回里**每个请求过的可见 id 都有一条**（没有状态行的给默认值），
 * 不可见的条目会被后端静默剔除 —— 所以渲染侧要按 `item_id` 建 map，而不是按下标对齐。
 */
export const mediaBatchStates = (itemIds: number[]): Promise<Resp<UserMediaState[]>> =>
  http.post<UserMediaState[]>("/media/items/states", { item_ids: itemIds }) as Promise<Resp<UserMediaState[]>>

// ---- 观看会话 ------------------------------------------------------------

/** 一次播放心跳。`closing` 为真表示这次上报同时结束了会话（换文件 / 播完 / 关播放器）。 */
export interface WatchReportPayload {
  /** 客户端为这次播放生成的标识；一次播放一个，换文件换新的。 */
  token: string
  item_id: number
  file_id?: number | null
  position_seconds: number
  /** 当前片长（秒）。比例类度量（最远/离开位置）靠它当分母，缺省时服务端不更新这些列。 */
  duration_seconds?: number
  /** 自上次上报以来新增的拖动次数。传增量不传累计：丢一发只少记一次，不会把已有数据算错。 */
  seeks?: number
  closing?: boolean
  completed?: boolean
}

export const mediaReportWatch = (payload: WatchReportPayload): Promise<Resp<unknown>> =>
  http.post<unknown>("/media/watch/report", payload) as Promise<Resp<unknown>>

/**
 * 观看历史的一条（按条目聚合）。
 *
 * 字段分两层，别混着读：`last_at` / `watched_seconds` / `completed` 只统计**当前时间窗**内的会话；
 * `play_count` / `max_reached` / `leave_ratio` / `seek_count` / `skimmed` 是**条目级**的
 * （来自用户状态表），切时间窗不会让续播点和划水判定跟着变。
 */
export interface WatchHistoryEntry {
  item_id: number
  title: string
  poster_path?: string | null
  poster_available?: boolean
  year?: number | null
  last_at: string
  /** 窗口内累计观看秒数。 */
  watched_seconds: number
  /** 窗口内是否有一次看到结尾。 */
  completed: boolean
  /** 播放次数（条目级）。 */
  play_count?: number
  /** 累计观看秒数（条目级，跨会话累加）。 */
  play_seconds?: number
  /** 最近一次上报的片长（秒）。比例类度量的分母。 */
  duration_seconds?: number | null
  /** 到过的最远位置比例 0–1（条目级）。 */
  max_reached?: number
  /** 最近一次离开位置比例 0–1（条目级），播完为 1；续播点用它。 */
  leave_ratio?: number | null
  /** 累计拖动次数（条目级）。 */
  seek_count?: number
  /** 是否划水：到过 60% 以上，但真实观看比最远位置少 25% 以上。 */
  skimmed?: boolean
}

export interface WatchDailyStat {
  /** `yyyy-MM-dd`（UTC）。 */
  date: string
  seconds: number
}

export interface WatchStats {
  window_days: number
  total_seconds: number
  days: WatchDailyStat[]
}

export const mediaWatchHistory = (days = 30, limit = 12): Promise<Resp<WatchHistoryEntry[]>> =>
  http.get<WatchHistoryEntry[]>("/media/watch/history", { params: { days, limit } }) as Promise<
    Resp<WatchHistoryEntry[]>
  >

export const mediaWatchStats = (days = 30): Promise<Resp<WatchStats>> =>
  http.get<WatchStats>("/media/watch/stats", { params: { days } }) as Promise<Resp<WatchStats>>

export const mediaListInProgress = (page = 1, perPage = 12): Promise<Resp<Page<MediaItem>>> =>
  http.get<Page<MediaItem>>("/media/in-progress", { params: { page, per_page: perPage } }) as Promise<
    Resp<Page<MediaItem>>
  >

export const mediaListFavorites = (page = 1, perPage = 30): Promise<Resp<Page<MediaItem>>> =>
  http.get<Page<MediaItem>>("/media/favorites", { params: { page, per_page: perPage } }) as Promise<
    Resp<Page<MediaItem>>
  >

/**
 * 想看清单（个人 `watch_later` 标记的条目）。
 *
 * 与「媒体库 + `state=later`」的差别只在形状：这个端点直接给 `Page<MediaItem>`，
 * 不带筛选组合，适合独立页面整页翻。仅登录用户可读（游客没有「想看」这个概念）。
 */
export const mediaListWatchLater = (page = 1, perPage = 30): Promise<Resp<Page<MediaItem>>> =>
  http.get<Page<MediaItem>>("/media/watch-later", {
    params: { page, per_page: perPage },
  }) as Promise<Resp<Page<MediaItem>>>

/** 已标记（个人 `flagged` 状态），按状态行时间倒序。 */
export const mediaListFlagged = (page = 1, perPage = 30): Promise<Resp<Page<MediaItem>>> =>
  http.get<Page<MediaItem>>("/media/flagged", {
    params: { page, per_page: perPage },
  }) as Promise<Resp<Page<MediaItem>>>

/** 未看（没有任何看过记录）。`libraryId` 为空时跨库。 */
export const mediaListUnseen = (
  page = 1,
  perPage = 30,
  libraryId?: number,
): Promise<Resp<Page<MediaItem>>> =>
  http.get<Page<MediaItem>>("/media/unseen", {
    params: { page, per_page: perPage, library_id: libraryId || undefined },
  }) as Promise<Resp<Page<MediaItem>>>

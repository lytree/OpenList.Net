import { http } from "../client"
import type { Resp } from "../types"
import type { MediaTagSummary } from "./tags"
import type { MediaHome, MediaItem, Page } from "./types"

// ---- 聚合 ----------------------------------------------------------------

export const mediaHome = (limit = 12): Promise<Resp<MediaHome>> =>
  http.get<MediaHome>("/media/home", { params: { limit } }) as Promise<Resp<MediaHome>>

/**
 * 全局搜索结果（`GET /media/search?q=&limit=`）。
 *
 * 五个分组各自截断到 `limit` 条；空数组表示这一组没有命中，前端不渲染该组。
 * 可见性由后端按当前身份过滤（游客看不到私有库的条目与计数）。
 */
export interface MediaSearchResult {
  items: MediaItem[]
  persons: MediaPersonSummary[]
  studios: MediaTaxonomySummary[]
  series: MediaTaxonomySummary[]
  tags: MediaTagSummary[]
}

export const mediaSearch = (q: string, limit = 12): Promise<Resp<MediaSearchResult>> =>
  http.get<MediaSearchResult>("/media/search", {
    params: { q, limit },
  }) as Promise<Resp<MediaSearchResult>>

// ---- 聚合：筛选条 / 统计 / 人物 / 片商 / 系列 -----------------------------

/** 单个聚合桶（题材名或年份字符串 + 条目数）。 */
export interface MediaFacetCount {
  value: string
  count: number
}

/** `GET /media/facets` 结果。 */
export interface MediaFacets {
  total: number
  genres: MediaFacetCount[]
  years: MediaFacetCount[]
}

/** 评分分布桶，标签形如 `8.0-8.9`。 */
export interface MediaRatingBucket {
  label: string
  count: number
}

/** `GET /media/stats`：可见范围内的数量/体积/时长与分布。 */
export interface MediaStats {
  library_count: number
  item_count: number
  file_count: number
  total_bytes: number
  total_duration_seconds: number
  watched_count: number
  favorite_count: number
  by_year: MediaFacetCount[]
  by_genre: MediaFacetCount[]
  ratings: MediaRatingBucket[]
}

/** 创作者列表项（`item_count` 已按当前用户可见范围统计）。 */
export interface MediaPersonSummary {
  id: number
  name: string
  tmdb_id?: string | null
  profile_path?: string | null
  item_count: number
  /** `director` / `actor` / `writer` 等，可能多个。 */
  roles: string[]
}

/** 片商/系列列表项。 */
export interface MediaTaxonomySummary {
  id: number
  name: string
  item_count: number
}

/** 创作者实体。 */
export interface MediaPerson {
  id: number
  name: string
  tmdb_id?: string | null
  profile_path?: string | null
  /** 别名（JSON 数组字符串；合并人物时把被并掉的名字记在这里）。 */
  aliases?: string | null
  /** 被合并进的人物 id；非空表示该人物已并入目标，旧 id 会解析到目标。 */
  merged_into_id?: number | null
  createdAt: string
  updatedAt: string
}

/** 创作者作品条目（带参与角色）。 */
export interface PersonAggregateItem {
  item: MediaItem
  role: string
  character?: string | null
}

/** `GET /media/persons/{id}`：人物 + 名下作品。 */
export interface PersonAggregate {
  person: MediaPerson
  items: PersonAggregateItem[]
}

/** 个人口味画像（`GET /media/taste`，与库统计不同 —— 只算本人的收藏/看过/评分）。 */
export interface TasteGenreWeight {
  genre: string
  weight: number
}

export interface TastePersonWeight {
  personId: number
  name: string
  profilePath?: string | null
  weight: number
}

export interface TasteProfile {
  /** 统计窗口天数，`0` = 不限（全量）。由后端归一后回显，前端据此标注口径。 */
  windowDays: number
  favoriteCount: number
  watchedCount: number
  totalWatchSeconds: number
  genres: TasteGenreWeight[]
  persons: TastePersonWeight[]
}

export const mediaFacets = (libraryId?: number): Promise<Resp<MediaFacets>> =>
  http.get<MediaFacets>("/media/facets", {
    params: { library_id: libraryId || undefined },
  }) as Promise<Resp<MediaFacets>>

export const mediaStats = (libraryId?: number): Promise<Resp<MediaStats>> =>
  http.get<MediaStats>("/media/stats", {
    params: { library_id: libraryId || undefined },
  }) as Promise<Resp<MediaStats>>

/**
 * 口味画像。`days` 是「最近 N 天内看过」的窗口，缺省/0 表示全量。
 *
 * 有观看会话的条目以 `x_media_watch_sessions` 为准；完全没有会话的旧条目
 * 才回退到状态行时间（`LastPlayedAt`/`UpdatedAt`），见后端 `TasteWindow`。
 */
export const mediaTaste = (days?: number): Promise<Resp<TasteProfile>> =>
  http.get<TasteProfile>("/media/taste", {
    params: { days: days || undefined },
  }) as Promise<Resp<TasteProfile>>

export interface MediaPersonQuery {
  keyword?: string
  /** 限定角色类型，如 `director`。 */
  role?: string
  page?: number
  per_page?: number
}

export const mediaListPersons = (
  query: MediaPersonQuery = {},
): Promise<Resp<Page<MediaPersonSummary>>> =>
  http.get<Page<MediaPersonSummary>>("/media/persons", {
    params: query,
  }) as Promise<Resp<Page<MediaPersonSummary>>>

export const mediaGetPerson = (id: number): Promise<Resp<PersonAggregate>> =>
  http.get<PersonAggregate>(`/media/persons/${id}`) as Promise<Resp<PersonAggregate>>

/** 整体替换人物别名（管理台；已登录即可）。 */
export const mediaSetPersonAliases = (
  id: number,
  aliases: string[],
): Promise<Resp<MediaPerson>> =>
  http.post<MediaPerson>(`/media/persons/${id}/aliases`, { aliases }) as Promise<Resp<MediaPerson>>

/** 把来源人物合并进目标人物（管理台）；旧 id 之后的访问会解析到目标。 */
export const mediaMergePersons = (
  targetId: number,
  sourceId: number,
): Promise<Resp<MediaPerson>> =>
  http.post<MediaPerson>(`/media/persons/${targetId}/merge`, {
    source_id: sourceId,
  }) as Promise<Resp<MediaPerson>>

export const mediaListPersonItems = (
  id: number,
  page = 1,
  perPage = 30,
): Promise<Resp<Page<MediaItem>>> =>
  http.get<Page<MediaItem>>(`/media/persons/${id}/items`, {
    params: { page, per_page: perPage },
  }) as Promise<Resp<Page<MediaItem>>>

/** 分类维度：片商（番号域主场）与系列共用同一套端点形状。 */
export type MediaTaxonomyKind = "studios" | "series"

export const mediaListTaxonomies = (
  kind: MediaTaxonomyKind,
  keyword?: string,
  page = 1,
  perPage = 30,
): Promise<Resp<Page<MediaTaxonomySummary>>> =>
  http.get<Page<MediaTaxonomySummary>>(`/media/${kind}`, {
    params: { keyword: keyword || undefined, page, per_page: perPage },
  }) as Promise<Resp<Page<MediaTaxonomySummary>>>

export const mediaListTaxonomyItems = (
  kind: MediaTaxonomyKind,
  id: number,
  page = 1,
  perPage = 30,
): Promise<Resp<Page<MediaItem>>> =>
  http.get<Page<MediaItem>>(`/media/${kind}/${id}/items`, {
    params: { page, per_page: perPage },
  }) as Promise<Resp<Page<MediaItem>>>

/**
 * 单个片商/系列（详情页标题与条目数）。
 *
 * 之前详情页只能靠列表页跳转时塞进 URL 的 `?name=` 显示标题，直接输地址就退化成
 * 「片商 #3」；有了这个接口，标题不再依赖来源，`item_count` 也不必再从分页 total 猜。
 * 不存在时后端给 404（`code === 404`），前端按「找不到」渲染而不是编个名字出来。
 */
export const mediaTaxonomyDetail = (
  kind: MediaTaxonomyKind,
  id: number,
): Promise<Resp<MediaTaxonomySummary>> =>
  http.get<MediaTaxonomySummary>(`/media/${kind}/${id}`) as Promise<Resp<MediaTaxonomySummary>>

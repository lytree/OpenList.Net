/** 媒体库类型（与后端 MediaLibraryType 对齐）。 */
export enum MediaLibraryType {
  Movie = 0,
  TvShow = 1,
  Mixed = 2,
  /** 番号库：条目按番号走来源链，不走 TMDB。 */
  Code = 3,
}

/** 刮削匹配状态。 */
export enum MediaItemStatus {
  Pending = 0,
  Matched = 1,
  Unmatched = 2,
  Ignored = 3,
  /** 候选：单源社区结果未落库，等待人工通过或拒绝。 */
  Candidate = 4,
}

/** 待确认的刮削候选快照（后端 MediaScrapeCandidate，camelCase 序列化）。 */
export interface MediaScrapeCandidate {
  provider: string
  metadata: {
    id: string
    title: string
    original_title?: string | null
    year?: number | null
    overview?: string | null
    poster_path?: string | null
    backdrop_path?: string | null
    rating?: number | null
    genres?: string[]
    studio?: string | null
    series?: string | null
    confidence?: number | null
  }
}

/**
 * 混合库自定义刮削规则（有序，首条命中生效）。
 * 匹配相对库根路径（以 `/` 开头）；未配置或未命中规则时混合库不自动刮削。
 */
export interface MixedScrapeRule {
  name?: string | null
  enabled?: boolean
  match: "prefix" | "contains" | "regex"
  pattern: string
  provider: "tmdb" | "code" | "none"
  /** 仅 provider = tmdb 时生效：强制按电影或剧集检索；空表示跟随条目类型。 */
  media_type?: "movie" | "tv" | "" | null
}

export interface MediaLibrary {
  id: number
  name: string
  /** VFS 标准化绝对路径。 */
  path: string
  type: MediaLibraryType
  auto_scan: boolean
  /** 私有库：只对登录用户可见，游客在列表 / 首页 / 聚合里都看不到。 */
  private: boolean
  /** 回收站目录（VFS 路径）：为空表示删除文件时直接删，不做回收。 */
  trash_directory?: string | null
  metadata_language?: string | null
  /** 扫描白名单：一行一个正则，按相对库根路径匹配视频文件；空表示不限制。 */
  include_regexes?: string | null
  /** 扫描黑名单：一行一个正则，命中即排除（优先于白名单）。 */
  exclude_regexes?: string | null
  /** 混合库自定义刮削规则：仅混合库自动刮削使用，空数组 = 不刮削。 */
  scrape_rules?: MixedScrapeRule[]
  created_by: number
  last_scan_at?: string | null
  /** 注意：实体的 CreatedAt/UpdatedAt 没有 [JsonPropertyName]，线上是 camelCase */
  createdAt: string
  updatedAt: string
}

export interface MediaGraphLibrary { id: number; name: string }
export interface MediaItem {
  graph_managed?: boolean
  graph_libraries?: MediaGraphLibrary[]
  additional_read_only?: boolean
  content_protected?: boolean
  published_subtitles_available?: boolean
  published_danmaku_available?: boolean
  card_title?: string
  id: number
  library_id: number
  type: MediaLibraryType
  title: string
  original_title?: string | null
  year?: number | null
  tmdb_id?: string | null
  /** 番号（番号域库的检索键）。 */
  code?: string | null
  studio_id?: number | null
  series_id?: number | null
  metadata_provider?: string | null
  overview?: string | null
  /** VFS 内图片路径或外部 URL；空表示没有图。 */
  poster_path?: string | null
  backdrop_path?: string | null
  poster_available?: boolean
  backdrop_available?: boolean
  rating?: number | null
  /** JSON 数组字符串（后端原样透传列值）。 */
  genres?: string | null
  /** 字段所有权账本（JSON 对象字符串：field → manual/nfo/provider）。 */
  field_owners?: string | null
  /** 自动匹配置信度 0–1；人工修正后为 1，空表示未知。 */
  match_confidence?: number | null
  status: MediaItemStatus
  /** 待确认的刮削候选（status 为 Candidate 时有值）。 */
  candidate?: MediaScrapeCandidate | null
  directory_path: string
  createdAt: string
  updatedAt: string
}

export interface MediaFile {
  unit_id?: string
  version_label?: string
  segment?: number
  published_sprite_available?: boolean
  published_transport_available?: boolean
  published_transcode_available?: boolean
  published_hls_available?: boolean
  season?: number
  episode?: number
  id: number
  item_id: number
  path: string
  size: number
  duration_seconds?: number | null
  resolution?: string | null
  /** 是否参与刮削（默认 true）；条目下全部文件关闭后整条不再自动刮削。 */
  scrape_enabled: boolean
  createdAt: string
}

/** 当前用户的个人状态（收藏/看过/进度）。所有字段都可能有默认值。 */
export interface UserMediaState {
  id: number
  user_id: number
  item_id: number
  favorite: boolean
  watched: boolean
  watch_later: boolean
  flagged: boolean
  flag_note?: string | null
  user_rating?: number | null
  duration_seconds?: number | null
  /** 播放进度（秒）。 */
  progress_seconds: number
  last_played_at?: string | null
  updated_at: string
}

export interface MediaStatePatch {
  favorite?: boolean
  watched?: boolean
  watch_later?: boolean
  flagged?: boolean
  flag_note?: string
  user_rating?: number
  progress_seconds?: number
}

/**
 * 文件级观看状态（按文件续播）。
 *
 * 与 {@link UserMediaState} 的分工：那个回答「这部片看到哪」，这个回答「这一集看到哪」——
 * 多集条目、分段影片、同片多版本都靠它区分。只包含播过的文件。
 */
export interface UserMediaFileState {
  unit_id?: string
  unit_revision?: number
  id: number
  user_id: number
  item_id: number
  file_id: number
  /** 最后上报的播放位置（秒）。 */
  position_seconds: number
  /** 最后上报的片长（秒）；扫描期探不到时为 null。 */
  duration_seconds?: number | null
  /** 这一集是否看完（不是整个条目）。 */
  watched: boolean
  audio_track?: string | null
  subtitle_track?: string | null
  last_played_at?: string | null
  updated_at: string
}

export interface UserMediaFileStatePatch {
  expected_unit_revision?: number
  position_seconds?: number
  duration_seconds?: number
  watched?: boolean
  audio_track?: string
  subtitle_track?: string
}

/** 分页载荷（与后端 PageResp<T> 对齐）。 */
export interface Page<T> {
  content: T[]
  total: number
}

/** 条目查询参数（全部可选；后端缺省 page=1 per_page=30）。 */
export interface MediaItemQuery {
  field?: string
  fieldSort?: string
  fieldDescending?: boolean
  filters?: Record<string, string>
  field_value?: string
  library_id?: number
  page?: number
  per_page?: number
  keyword?: string
  status?: MediaItemStatus
  genre?: string
  /** 多选题材（逗号分隔，OR 语义；与 `genre` 同时给出时都生效）。 */
  genres?: string
  /** 多选年份（逗号分隔，OR 语义；与 `year_from`/`year_to` 同时给出时都生效）。 */
  years?: string
  year_from?: number
  year_to?: number
  rating_min?: number
  person_id?: number
  studio_id?: number
  series_id?: number
  /**
   * created（默认，最近入库）/ title / rating / year / updated /
   * favorited（按当前用户收藏时间，未收藏的排后面）—— 对齐后端 ApplySort。
   */
  sort?: "created" | "updated" | "title" | "rating" | "year" | "favorited"
  desc?: boolean
  /** fresh / played / flagged / later / favorite / in-progress。 */
  state?: string
}

export interface MediaHome {
  recently_added: MediaItem[]
  continue_watching: MediaItem[]
  recently_favorited: MediaItem[]
}

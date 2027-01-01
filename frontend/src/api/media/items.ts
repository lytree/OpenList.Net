import { http } from "../client"
import type { Resp } from "../types"
import type { MediaFile, MediaItem, MediaItemQuery, Page, UserMediaFileState } from "./types"

// ---- 条目 ----------------------------------------------------------------

export const mediaListItems = (query: MediaItemQuery): Promise<Resp<Page<MediaItem>>> =>
  query.filters || query.fieldSort ? http.post<Page<MediaItem>>("/media/items/query", {
    ...query,
    fieldValue: query.field_value,
    genres: query.genres?.split(",").filter(Boolean),
    years: query.years?.split(",").map(Number).filter(Number.isInteger),
  }) :
  http.get<Page<MediaItem>>("/media/items", { params: query }) as Promise<Resp<Page<MediaItem>>>

export const mediaGetItem = (id: number, libraryId?: number): Promise<Resp<MediaItem>> =>
  http.get<MediaItem>(`/media/items/${id}`, {params:{library_id:libraryId}}) as Promise<Resp<MediaItem>>

export interface MissingMediaFile {
  fileId?: number
  name: string
  disposition?: "Protected" | "Review" | "Eligible" | null
  reasons?: string[] | null
}

export const mediaMissingFiles = (id: number): Promise<Resp<MissingMediaFile[]>> =>
  http.get<MissingMediaFile[]>(`/media/items/${id}/missing`) as Promise<Resp<MissingMediaFile[]>>

export const mediaListItemFiles = (id: number, libraryId?: number): Promise<Resp<MediaFile[]>> =>
  http.get<MediaFile[]>(`/media/items/${id}/files`, {params:{library_id:libraryId}}) as Promise<Resp<MediaFile[]>>

export * from "./review"

// ---- 播放书签 / 片头片尾 --------------------------------------------------

/** 单个文件的书签与片头片尾跳过秒数（`GET /media/files/{id}/bookmarks`）。 */
export interface MediaFileBookmarks {
  marks: number[]
  intro: number
  outro: number
  /** 乐观并发版本号：保存时原样回传，冲突回 409。 */
  version: number
}

export const mediaGetFileBookmarks = (fileId: number): Promise<Resp<MediaFileBookmarks>> =>
  http.get<MediaFileBookmarks>(`/media/files/${fileId}/bookmarks`) as Promise<
    Resp<MediaFileBookmarks>
  >

/** 保存书签；成功后返回新的版本号。 */
export const mediaSaveFileBookmarks = (
  fileId: number,
  input: MediaFileBookmarks,
): Promise<Resp<number>> =>
  http.post<number>(`/media/files/${fileId}/bookmarks`, input) as Promise<Resp<number>>

// ---- 播放定位（资源库预览 → 媒体条目/文件） --------------------------------

/**
 * 按 VFS 路径定位对应的媒体文件及个人续播状态。
 *
 * 文件未入库或当前用户不可见时 `item_id` / `file_id` 为 0；
 * 游客也能调用，但 `progress_seconds` / `file_states` 为空（没有个人状态）。
 */
export interface MediaPlaybackLocation {
  item_id: number
  file_id: number
  unit_id?: string
  unit_revision?: number
  graph_libraries?: import("./types").MediaGraphLibrary[]
  title: string
  file_path: string
  duration_seconds: number
  first_file: boolean
  progress_seconds: number
  file_states: UserMediaFileState[]
}

export const mediaLocatePlayback = (path: string): Promise<Resp<MediaPlaybackLocation>> =>
  http.post<MediaPlaybackLocation>("/media/playback/locate", { path }) as Promise<
    Resp<MediaPlaybackLocation>
  >

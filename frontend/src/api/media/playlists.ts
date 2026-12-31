import { http } from "../client"
import type { Resp } from "../types"
import type { MediaItem } from "./types"

// ---- 播放列表 ------------------------------------------------------------

/** 播放列表封面预览项。`poster_path` 为空表示没有海报，不要发图片请求。 */
export interface MediaPlaylistPreviewItem {
  id: number
  title: string
  poster_path?: string | null
  poster_available?: boolean
}

/** 播放列表摘要（带条目数与封面预览）。 */
export interface MediaPlaylistSummary {
  id: number
  name: string
  description?: string | null
  item_count: number
  /** 前几个条目 id（保留给只认 id 的客户端；本前端改用 preview_items）。 */
  preview_item_ids: number[]
  /** 封面预览：带标题与海报路径，仅列表接口填充。 */
  preview_items: MediaPlaylistPreviewItem[]
  created_at: string
  updated_at: string
}

/** 播放列表详情（含完整条目）。 */
export interface MediaPlaylistDetail {
  id: number
  name: string
  description?: string | null
  items: MediaItem[]
  created_at: string
  updated_at: string
}

export const mediaListPlaylists = (): Promise<Resp<MediaPlaylistSummary[]>> =>
  http.get<MediaPlaylistSummary[]>("/media/playlists") as Promise<Resp<MediaPlaylistSummary[]>>

export const mediaGetPlaylist = (id: number): Promise<Resp<MediaPlaylistDetail>> =>
  http.get<MediaPlaylistDetail>(`/media/playlists/${id}`) as Promise<Resp<MediaPlaylistDetail>>

export const mediaCreatePlaylist = (
  name: string,
  description?: string,
): Promise<Resp<MediaPlaylistSummary>> =>
  http.post<MediaPlaylistSummary>("/media/playlists", {
    name,
    description,
  }) as Promise<Resp<MediaPlaylistSummary>>

export const mediaUpdatePlaylist = (
  id: number,
  patch: { name?: string; description?: string },
): Promise<Resp<MediaPlaylistSummary>> =>
  http.post<MediaPlaylistSummary>(`/media/playlists/${id}/update`, patch) as Promise<
    Resp<MediaPlaylistSummary>
  >

export const mediaDeletePlaylist = (id: number): Promise<Resp<unknown>> =>
  http.post(`/media/playlists/${id}/delete`, {}) as Promise<Resp<unknown>>

export const mediaAddPlaylistItem = (
  id: number,
  itemId: number,
): Promise<Resp<MediaPlaylistDetail>> =>
  http.post<MediaPlaylistDetail>(`/media/playlists/${id}/items`, {
    item_id: itemId,
  }) as Promise<Resp<MediaPlaylistDetail>>

export const mediaRemovePlaylistItem = (
  id: number,
  itemId: number,
): Promise<Resp<MediaPlaylistDetail>> =>
  http.post<MediaPlaylistDetail>(`/media/playlists/${id}/items/remove`, {
    item_id: itemId,
  }) as Promise<Resp<MediaPlaylistDetail>>

/** 重排：传完整的新顺序；未列出的成员由后端追加到末尾。 */
export const mediaReorderPlaylist = (
  id: number,
  itemIds: number[],
): Promise<Resp<MediaPlaylistDetail>> =>
  http.post<MediaPlaylistDetail>(`/media/playlists/${id}/items/reorder`, {
    item_ids: itemIds,
  }) as Promise<Resp<MediaPlaylistDetail>>

/**
 * 便捷入口：给了 playlistId 就加进该列表，否则按 name 新建一个。
 * 详情页的「加入播放列表」对话框走这个，省一次「先建后加」的往返。
 */
export const mediaAddToPlaylist = (req: {
  item_id: number
  playlist_id?: number
  name?: string
}): Promise<Resp<MediaPlaylistDetail>> =>
  http.post<MediaPlaylistDetail>("/media/playlists/add", req) as Promise<
    Resp<MediaPlaylistDetail>
  >

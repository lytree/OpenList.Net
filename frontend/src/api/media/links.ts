import { getToken, http } from "../client"
import type { Resp } from "../types"

/**
 * 条目海报/背景图的直链。
 *
 * 图片本身走专用端点（后端做可见性校验 + 读取），而不是 `poster_path` 拼 `/d`：
 * 一页 30 张海报逐条 fs/get 取签名不可接受。
 */
export function mediaImageLink(itemId: number, kind: "poster" | "backdrop" = "poster", libraryId?: number): string {
  const token = getToken()
  // `<img>` 发不了 Authorization 头，令牌走查询参数（后端在 header 缺失时才读它）
  const auth = token ? `&access_token=${encodeURIComponent(token)}` : ""
  return `${location.origin}/api/media/items/${itemId}/image?kind=${kind}${auth}${libraryId ? `&library_id=${libraryId}` : ""}`
}

/**
 * 游客播放公开媒体的服务端代理地址（`/api/media/items/{id}/stream?file=`）。
 *
 * 登录用户走 `fs/get` 拿签名直链；游客没有登录态也拿不到签名，只能由服务端以系统身份
 * 代读（支持 Range）。`file` 必须是该条目文件清单里的路径，否则后端 404。
 */
export function mediaItemStreamLink(itemId: number, file: string, authenticated = false, libraryId?: number): string {
  // The native media element cannot set Authorization; use the same first-party
  // auth mechanism already used by the private media image endpoints.
  const token = authenticated ? getToken() : ""
  const auth = token ? `&access_token=${encodeURIComponent(token)}` : ""
  return `${location.origin}/api/media/items/${itemId}/stream?file=${encodeURIComponent(file)}${auth}${libraryId ? `&library_id=${libraryId}` : ""}`
}

/**
 * 人物头像直链（`/media/persons/{id}/image`）。
 *
 * 与条目图同一套：专用端点做可见性校验后直读，外链头像后端 302 转出去。
 * 没有头像的人物会 404 —— 调用方必须**先看 `profile_path` 是否为空**再决定要不要请求，
 * 否则一页 30 张占位头像就是 30 条 404（浏览器会把它记进控制台）。
 */
export function mediaPersonImageLink(personId: number): string {
  const token = getToken()
  const auth = token ? `?access_token=${encodeURIComponent(token)}` : ""
  return `${location.origin}/api/media/persons/${personId}/image${auth}`
}

// ======================================================================
// 时间轴预览精灵图
// ======================================================================

/** 精灵图元数据（10×10 网格，每帧 160×90）。 */
export interface MediaSpriteMeta {
  columns: number
  rows: number
  frame_width: number
  frame_height: number
  interval_seconds: number
  url: string
}

/**
 * 取条目的精灵图元数据。
 *
 * 只取元数据不取图：播放器先问「能不能出图、网格怎么排」，拿到再在悬停时按
 * `background-position` 取格子。生成失败（ffmpeg 缺失 / 时长未知）返回非 200，
 * 调用方据此不渲染时间轴。
 */
export const mediaSpriteMeta = (id: number, fileId?: number): Promise<Resp<MediaSpriteMeta>> =>
  http.get<MediaSpriteMeta>(`/media/items/${id}/sprite`, {
    params: { meta: 1, file_id: fileId || undefined },
  }) as Promise<Resp<MediaSpriteMeta>>

/**
 * 精灵图直链（`<img>` / CSS 背景发不了 Authorization 头，令牌走查询参数）。
 */
export function mediaSpriteUrl(id: number, fileId?: number): string {
  const token = getToken()
  const auth = token ? `?access_token=${encodeURIComponent(token)}` : ""
  return `${location.origin}/api/media/items/${id}/sprite${auth}${fileId ? `${auth ? "&" : "?"}file_id=${fileId}` : ""}`
}

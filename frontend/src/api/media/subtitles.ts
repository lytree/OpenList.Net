import { getToken, http } from "../client"
import type { Resp } from "../types"

// ---- 字幕 ----------------------------------------------------------------

/** 字幕候选（`downloadToken` 由 provider 自定义，挂载时原样回传）。 */
export interface SubtitleCandidate {
  id: string
  name: string
  language: string
  downloads: number
  format: string
  downloadToken?: string | null
}

export const mediaSearchSubtitles = (
  title: string,
  year?: number | null,
  language = "zh-cn",
): Promise<Resp<SubtitleCandidate[]>> =>
  http.get<SubtitleCandidate[]>("/media/subtitles/search", {
    params: { title, year: year ?? undefined, language },
  }) as Promise<Resp<SubtitleCandidate[]>>

/** 把选中的字幕下载到媒体文件同目录，返回落盘路径。 */
export const mediaApplySubtitle = (
  itemId: number,
  candidate: SubtitleCandidate,
): Promise<Resp<string>> =>
  http.post<string>(`/media/items/${itemId}/subtitles`, candidate) as Promise<Resp<string>>

/** 条目目录里已有的字幕文件（播放器字幕轨道的数据源）。 */
export interface PluginSubtitleOffer {
  ticket: string; language: string; format: string; version: string; season?: number; episode?: number; size?: number
}
export interface PluginSubtitleVerification {
  format: string; language: string; sha256: string; contentBase64: string; fileName: string
}
export const mediaPluginSubtitleEnabled = (signal?: AbortSignal) =>
  http.get<boolean>("/media/subtitles/plugin-enabled", { signal }) as Promise<Resp<boolean>>
export const mediaPluginSubtitleSearch = (itemId: number, fileId: number, language: string, signal?: AbortSignal, libraryId?: number) =>
  http.get<PluginSubtitleOffer[]>(`/media/items/${itemId}/subtitles/plugin-candidates`, {
    params: { file_id: fileId, language, library_id: libraryId || undefined }, signal,
  }) as Promise<Resp<PluginSubtitleOffer[]>>
export const mediaPluginSubtitleVerify = (itemId: number, fileId: number, ticket: string, signal?: AbortSignal, libraryId?: number) =>
  http.post<PluginSubtitleVerification>(`/media/items/${itemId}/subtitles/plugin-candidate/verify`, {
    fileId, ticket,
  }, { signal, params: { library_id: libraryId || undefined } }) as Promise<Resp<PluginSubtitleVerification>>
export interface ItemSubtitleFile {
  path: string
  name: string
  /** srt / ass / ssa / vtt / sub（小写无点）。 */
  format: string
  /** 该字幕对应的视频路径（同名字幕优先，否则同目录第一个视频）。 */
  video_path?: string | null
}

/** 列出条目目录里的字幕文件（公开读，可见性按条目判定）。 */
export const mediaListItemSubtitles = (itemId: number): Promise<Resp<ItemSubtitleFile[]>> =>
  http.get<ItemSubtitleFile[]>(`/media/items/${itemId}/subtitles`) as Promise<
    Resp<ItemSubtitleFile[]>
  >

/**
 * 字幕文本的直链（原始文本，不是 Resp 信封）。
 *
 * `<track>` 需要可直接 fetch 的 URL，而 fetch 不方便带 Authorization 头，
 * 因此与海报端点一样把令牌放进查询参数（后端在 header 缺失时才读它）。
 */
export function mediaSubtitleRawUrl(itemId: number, file: string): string {
  const token = getToken()
  const auth = token ? `&access_token=${encodeURIComponent(token)}` : ""
  return `${location.origin}/api/media/items/${itemId}/subtitles/raw?file=${encodeURIComponent(file)}${auth}`
}

// ---- 弹幕 ------------------------------------------------------------------

/** 条目目录里的一个弹幕文件（`.xml` / `.json`）。 */
export interface ItemDanmakuFile {
  path: string
  name: string
  format: string
  /** 对应的视频文件路径；匹配不到时为空。 */
  video_path?: string | null
}

/** 列出条目目录里的弹幕文件（公开读，可见性按条目判定）。 */
export const mediaListItemDanmaku = (itemId: number): Promise<Resp<ItemDanmakuFile[]>> =>
  http.get<ItemDanmakuFile[]>(`/media/items/${itemId}/danmaku`) as Promise<Resp<ItemDanmakuFile[]>>

/**
 * 弹幕文本的直链（原始文本，不是 Resp 信封）。
 *
 * 与字幕同一条做法：`fetch` 带 Authorization 不方便，令牌放查询参数。
 */
export function mediaDanmakuRawUrl(itemId: number, file: string): string {
  const token = getToken()
  const auth = token ? `&access_token=${encodeURIComponent(token)}` : ""
  return `${location.origin}/api/media/items/${itemId}/danmaku/raw?file=${encodeURIComponent(file)}${auth}`
}

/**
 * 手动拉取 B 站弹幕（只读，不落盘）。`input` 可以是 BV 号 / av 号 / 视频链接。
 *
 * 注意这是**显式动作**：没有任何自动匹配，前端只在用户点按钮时调用。
 */
export const mediaFetchBiliDanmaku = (input: string, page = 1): Promise<Resp<string>> =>
  http.get<string>("/media/danmaku/bili", { params: { input, page } }) as Promise<Resp<string>>

/**
 * 拉取并落盘到视频同目录（`<视频名>.danmaku.xml`，已存在则覆盖）。
 * 返回写入的 VFS 路径。
 */
export const mediaSaveBiliDanmaku = (
  itemId: number,
  input: string,
  page = 1,
  file = "",
): Promise<Resp<string>> =>
  http.post<string>(`/media/items/${itemId}/danmaku/save`, { input, page, file }) as Promise<
    Resp<string>
  >

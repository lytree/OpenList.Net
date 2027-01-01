import { http } from "./client"
import type {
  FsGetResp,
  FsListResp,
  Obj,
  PEmptyResp,
  PResp,
  RenameObj,
  Resp,
} from "./types"

/**
 * 文件系统 API（`/api/fs/*`）。
 *
 * M0 只落地首页文件管理真正用到的一组；`/fs/archive/*`、`/fs/torrent/*`
 * 等归档/种子接口在 M3（预览器）阶段补齐，届时连同取消令牌一起加。
 */

export const fsGet = (
  path = "/",
  password = "",
  signal?: AbortSignal,
): Promise<FsGetResp> => http.post<FsGetResp["data"]>("/fs/get", { path, password }, { signal }) as Promise<FsGetResp>

/** 一档可选的转码清晰度（`/fs/video_qualities`）。 */
export interface PluginFilePreviewData { available: boolean; kind?: "text" | "png" | "jpeg"; contentBase64?: string }
export const fsPluginPreviewAvailability = (path: string, password: string, signal?: AbortSignal) =>
  http.post<PluginFilePreviewData>("/fs/plugin-preview/availability", { path, password }, { signal })
export const fsPluginPreview = (path: string, password: string, signal?: AbortSignal) =>
  http.post<PluginFilePreviewData>("/fs/plugin-preview", { path, password }, { signal })
export interface VideoQualityOption {
  /** 稳定标识，作为 `/p?...&q=` 的值。 */
  id: string
  /** 展示标签（`1080P`）。 */
  label: string
  /** 档位短边像素。 */
  height: number
  videoBitrateKbps?: number
  audioBitrateKbps?: number
}

/** `/fs/video_qualities` 的响应体：原画不在此列表，前端自己补一项。 */
export interface VideoQualitiesData {
  mode?: string
  probe?: { subtitles: { index: number; language: string; title: string; codec: string }[]; audio: { index: number; language: string; title: string; codec: string }[]; chapters: { start: number; title: string }[]; codec: string; width: number; height: number; fps: number; bitrate?: number }
  enabled: boolean
  reason?: string | null
  qualities: VideoQualityOption[]
}

/**
 * 查询某个本地视频可用的转码清晰度。
 * `enabled=false`（云盘 / 挂载关闭 / 没有 ffmpeg）时播放器完全不渲染清晰度入口。
 */
export const fsVideoQualities = (path: string): PResp<VideoQualitiesData> =>
  http.post<VideoQualitiesData>("/fs/video_qualities", { path })

/** 客户端播放能力（`/fs/playback_plan` 请求体里的可选字段，全空时服务端按常见浏览器能力决策）。 */
export interface PlaybackCapabilitiesRequest {
  /** 能直接播的容器（`mp4` / `webm` / `mkv` ...）。 */
  containers?: string[]
  /** 能直接解码的视频编码（`h264` / `hevc` / `vp9` / `av1` ...）。 */
  video_codecs?: string[]
  /** 能直接解码的音频编码（`aac` / `mp3` / `opus` ...）。 */
  audio_codecs?: string[]
  /** 最大码率（bit/s），0 表示不限制。 */
  max_bitrate?: number
  max_width?: number
  max_height?: number
  max_channels?: number
  /** 是否支持 HDR 直出。 */
  supports_hdr?: boolean
  /** Web 播放器要求逐行画面，交错源走反交错转码。 */
  requires_progressive_video?: boolean
  /** 选中的音轨（ffprobe 绝对流下标）。 */
  audio_stream?: number
  /** 选中的字幕轨（ffprobe 绝对流下标）。 */
  subtitle_stream?: number
}

/** 播放计划返回的单条流信息（视频 / 音频 / 字幕共用）。 */
export interface PlaybackStreamInfo {
  index: number
  codec: string
  profile?: string | null
  level?: number | null
  width?: number | null
  height?: number | null
  fps?: number | null
  fieldOrder?: string | null
  bitDepth?: number | null
  hdr?: boolean | null
  dolbyVision?: boolean | null
  channels?: number | null
  sampleRate?: number | null
  language?: string | null
  title?: string | null
  default?: boolean | null
  forced?: boolean | null
  external?: boolean | null
  bitrate?: number | null
}

/** 章节信息（秒）。 */
export interface PlaybackChapterInfo {
  start: number
  end: number
  title: string
}

/** 服务端统一播放决策的结果（`/fs/playback_plan` 响应体）。 */
export interface PlaybackPlanData {
  /** 是否成功探测并给出决策；false 时看 `reason`（not-found / not-local / ffmpeg-unavailable / probe-unavailable）。 */
  ok: boolean
  reason?: string | null
  /** direct / remux / audio_transcode / video_transcode。 */
  mode?: string | null
  /** 服务端是否能兑现该模式（挂载转码开关关闭时可能为 false）。 */
  available?: boolean
  /** 输出容器（Direct Play 为源容器；视频转码为 hls）。 */
  container?: string | null
  /** 可播地址（相对本站，已带 type / fmt / a / q 与可选 sign）。 */
  url?: string | null
  sessionId?: string | null
  videoStream?: number | null
  audioStream?: number | null
  subtitleStream?: number | null
  qualityId?: string | null
  duration?: number
  bitrate?: number
  reasons?: string[]
  video?: PlaybackStreamInfo[]
  audio?: PlaybackStreamInfo[]
  subtitle?: PlaybackStreamInfo[]
  chapters?: PlaybackChapterInfo[]
}

/** 请求统一播放决策：探测源媒体并结合客户端能力给出 Direct Play / Remux / 仅音频转码 / 视频转码。 */
export const fsPlaybackPlan = (
  path: string,
  capabilities: PlaybackCapabilitiesRequest = {},
  options: { sign?: string | null; password?: string } = {},
): PResp<PlaybackPlanData> =>
  http.post<PlaybackPlanData>("/fs/playback_plan", {
    path,
    ...(options.password ? { password: options.password } : {}),
    ...(options.sign ? { sign: options.sign } : {}),
    ...capabilities,
  }, { timeout: 6000 })

/** 释放某文件的按需转码会话（播放器卸载 / 切换源时调用，后端立即停编码进程）。 */
export const fsReleasePlayback = (path: string, player: string): PResp<number> =>
  http.post<number>("/fs/playback/release", { path }, { timeout: 4000, params: { player } })

export const fsList = (
  path = "/",
  password = "",
  page = 1,
  per_page = 0,
  refresh = false,
  signal?: AbortSignal,
): Promise<FsListResp> =>
  http.post<FsListResp["data"]>(
    "/fs/list",
    { path, password, page, per_page, refresh },
    { signal },
  ) as Promise<FsListResp>

/** 后端 `fs/dirs` 响应：初始目录下深度 3 以内的**全路径**子目录列表。 */
export type DirsResp = { dirs: string[] }

export const fsDirs = (path = "/", password = "", forceRoot = false): PResp<DirsResp> =>
  http.post<DirsResp>("/fs/dirs", { path, password, force_root: forceRoot })

export const fsMkdir = (path: string): PEmptyResp =>
  http.post("/fs/mkdir", { path })

export const fsRename = (
  path: string,
  name: string,
  overwrite: boolean,
): PEmptyResp => http.post("/fs/rename", { path, name, overwrite })

export const fsBatchRename = (
  src_dir: string,
  rename_objects: RenameObj[],
): PEmptyResp => http.post("/fs/batch_rename", { src_dir, rename_objects })

export const fsMove = (
  src_dir: string,
  dst_dir: string,
  names: string[],
  overwrite = false,
  skip_existing = false,
): PEmptyResp =>
  http.post("/fs/move", { src_dir, dst_dir, names, overwrite, skip_existing })

export const fsCopy = (
  src_dir: string,
  dst_dir: string,
  names: string[],
  overwrite = false,
  skip_existing = false,
  merge = false,
): PEmptyResp =>
  http.post("/fs/copy", {
    src_dir,
    dst_dir,
    names,
    overwrite,
    skip_existing,
    merge,
  })

export const fsRemove = (dir: string, names: string[]): PEmptyResp =>
  http.post("/fs/remove", { dir, names })

/**
 * 递归删除目录下的空子目录。
 *
 * ⚠️ 字段名与 Go 上游不同：Go 的 `FsRemoveEmptyDirectoryReq` 用 `src_dir`，
 * 本仓库 C# 端复用 `PathReq`（字段名 `path`）。所以**必须传 path**，
 * 传 `src_dir` 会被 JSON 绑定忽略、`Path` 落到默认值 `"/"`——那样会去扫整站根目录。
 */
export const fsRemoveEmptyDirectory = (path: string): PEmptyResp =>
  http.post("/fs/remove_empty_directory", { path })

/**
 * 递归移动（把 `src_dir` 整个搬到 `dst_dir`，含所有子目录）。
 *
 * `conflict_policy`：0 = 跳过已存在（Go `ConflictPolicy` 默认值），1 = 覆盖。
 * 与 `/fs/move` 的区别是后者按「names 列表」在**同一层**移动，前者是整个子树。
 */
export const fsRecursiveMove = (
  src_dir: string,
  dst_dir: string,
  conflict_policy = 0,
): PEmptyResp => http.post("/fs/recursive_move", { src_dir, dst_dir, conflict_policy })

export interface ArchiveDecompressReq {
  src_dir: string
  dst_dir: string
  /** 归档文件名（数组，取第一个），与 `src_dir` 拼出归档路径。 */
  name: string[]
  archive_pass?: string
  inner_path?: string
  cache_full?: boolean
  /** 解压到同名新目录（多一层 folder）。 */
  put_into_new_dir?: boolean
  overwrite?: boolean
}

/** 解压归档文件（后端委托给驱动的归档解压接口）。 */
export const fsArchiveDecompress = (req: ArchiveDecompressReq): PEmptyResp =>
  http.post("/fs/archive/decompress", req)

/** 列举归档内部条目（用于解压前确认可读，驱动不支持时返回 501）。 */
export const fsArchiveList = (path: string, password = "", archive_pass = "") =>
  http.post<{ content: { name: string; size: number; is_dir: boolean; modified: string }[]; total: number }>(
    "/fs/archive/list",
    { path, password, archive_pass },
  )

/** 离线下载的「下载完成后删除策略」。数值与 Go `model.DeletePolicy` 一致。 */
export enum DeletePolicy {
  DeleteOnUploadSucceed = 0,
  DeleteOnUploadFailed = 1,
  DeleteNever = 2,
  DeleteAlways = 3,
  UploadDownloadStream = 4,
}

/** 提交离线下载任务（后端据此调用 aria2/qbit 等，未配置时返回 501）。 */
export const fsAddOfflineDownload = (
  path: string,
  urls: string[],
  tool: string,
  delete_policy: DeletePolicy,
): PEmptyResp => http.post("/fs/add_offline_download", { path, urls, tool, delete_policy })

/** 站点已启用的离线下载工具名（Public 设置派生，未启用时为空数组）。 */
export interface OfflineCheck {
  configured: boolean
  connected?: boolean | null
  writable: boolean
  schemes: string[]
  sharedDirectory: boolean
  torrentOnly: boolean
}

export const checkOfflineDownload = (tool: string, path: string): PResp<OfflineCheck> =>
  http.get<OfflineCheck>("/fs/offline_download_check", { params: { tool, path } })

export const fetchOfflineDownloadTools = (): PResp<string[]> =>
  http.get<string[]>("/public/offline_download_tools")

export type SearchNode = {
  parent: string
  name: string
  is_dir: boolean
  size: number
  path: string
  type: number
  modified?: string | null
  thumb?: string | null
  sign?: string | null
}

export const fsSearch = (
  parent: string,
  keywords: string,
  password = "",
  scope = 0,
  page = 1,
  per_page = 100,
  recursive = true,
  signal?: AbortSignal,
  sort?: string,
  order?: string,
  imageOnly = false,
): Promise<Resp<{ content: SearchNode[]; total: number }>> =>
  http.post<{ content: SearchNode[]; total: number }>(
    "/fs/search",
    {
      parent,
      keywords,
      scope,
      page,
      per_page,
      password,
      recursive,
      sort,
      order,
      image_only: imageOnly,
    },
    { signal },
  )

export const fsPutFile = (
  path: string,
  password: string,
  overwrite: boolean,
  body?: BodyInit,
): PEmptyResp =>
  http.put("/fs/put", body, {
    headers: {
      "File-Path": encodeURIComponent(path),
      Password: password,
      Overwrite: String(overwrite),
    },
  })

export function resolveVideo(path: string, itemId: number, fileId: number) {
  return itemId && fileId ? http.post<VideoQualitiesData>("/media/playback/resolve", { itemId, fileId }) :
    http.post<VideoQualitiesData>("/fs/playback/resolve", { path })
}

/** 右侧选集栏所需的最小文件信息。 */
export interface PlayerEpisode {
  /** VFS 路径，也是切集回调的参数。 */
  path: string
  /** 展示名（通常是文件名）。 */
  name: string
  /** 字节数；当前选集栏不强制展示，保留给后续清晰度/来源信息。 */
  size: number
  /** 扫描期探测的时长（秒）；未知为 0。 */
  watched?: boolean
  position?: number
  duration?: number
}

/** 播放器要挂的字幕轨道（VTT Blob URL 由父组件准备好）。 */
export interface PlayerSubtitleTrack {
  /** `<track src>`：通常是 Blob URL。 */
  src: string
  /** 显示名（文件名）。 */
  label: string
  /** BCP-47 语言标签。 */
  lang: string
}

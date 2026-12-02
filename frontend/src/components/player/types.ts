/** 播放器要挂的字幕轨道（VTT Blob URL 由父组件准备好）。 */
export interface PlayerSubtitleTrack {
  /** `<track src>`：通常是 Blob URL。 */
  src: string
  /** 显示名（文件名）。 */
  label: string
  /** BCP-47 语言标签。 */
  lang: string
}

import { ref, onUnmounted, type Ref } from "vue"
import { mediaDanmakuRawUrl, mediaListItemDanmaku, mediaListItemSubtitles, mediaSubtitleRawUrl, type MediaFile } from "~/api/media"
import { subtitleToVtt } from "~/utils/subtitles"
import { parseDanmaku } from "./danmaku/parse"
import type { DanmakuItem } from "./danmaku/types"
import type { PlayerSubtitleTrack } from "./types"

export function useMediaTracks(itemId: Readonly<Ref<number>>) {
  /** 当前文件可用的字幕轨道（VTT Blob URL；换文件时整体重建）。 */
  const subtitleTracks = ref<PlayerSubtitleTrack[]>([])
  /** 已创建的 Blob URL：换文件/离开页面时必须逐个回收，否则一直占着内存。 */
  let subtitleBlobUrls: string[] = []
  /** 字幕加载令牌：快速切集时丢弃过期的结果。 */
  let subtitleToken = 0
  /** 当前文件的本地弹幕（目录里的 `.danmaku.xml`）；没找到就是空数组。 */
  const danmakuItems = ref<DanmakuItem[]>([])
  let danmakuToken = 0
  /** 回收字幕 Blob URL（换文件 / 关播放器 / 离开页面都要做）。 */
  function resetSubtitles() {
    subtitleToken++
    for (const url of subtitleBlobUrls) URL.revokeObjectURL(url)
    subtitleBlobUrls = []
    subtitleTracks.value = []
  }

  /**
   * 准备当前文件的字幕轨道。
   *
   * 服务端只给出条目目录里的字幕文件清单，文本由本组件按需取回并转成 VTT ——
   * `<track>` 只认 VTT，而媒体目录里多半是 SRT / ASS。转换失败或格式不支持的字幕直接跳过。
   */
  async function loadSubtitles(file: MediaFile) {
    resetSubtitles()
    const token = subtitleToken
    const resp = await mediaListItemSubtitles(itemId.value)
    if (token !== subtitleToken) return
    if (resp.code !== 200) return
    const related = (resp.data ?? []).filter(
      (sub) => !sub.video_path || sub.video_path === file.path,
    )

    const tracks: PlayerSubtitleTrack[] = []
    for (const sub of related) {
      if (token !== subtitleToken) break
      try {
        const raw = await fetch(mediaSubtitleRawUrl(itemId.value, sub.path))
        if (!raw.ok) continue
        const vtt = subtitleToVtt(await raw.text(), sub.format)
        if (token !== subtitleToken) return
        if (!vtt) continue
        const url = URL.createObjectURL(new Blob([vtt], { type: "text/vtt" }))
        subtitleBlobUrls.push(url)
        tracks.push({ src: url, label: sub.name, lang: guessSubtitleLang(sub.name) })
      } catch {
        // 单个字幕读失败不影响其它轨道
      }
    }
    if (token !== subtitleToken) return
    subtitleTracks.value = tracks
  }

  /**
   * 准备当前文件的弹幕。
   *
   * 与字幕不同，弹幕不是 `<track>` 而是引擎自己的数据：服务端只给出目录里的候选
   * 文件（同名优先），文本读回来由前端解析，XML / JSON 都行。没有弹幕文件就让数组
   * 保持空 —— 播放器那边不渲染画布，用户仍可手动在线拉取。
   */
  async function loadDanmaku(file: MediaFile) {
    const token = ++danmakuToken
    danmakuItems.value = []
    const resp = await mediaListItemDanmaku(itemId.value)
    if (token !== danmakuToken || resp.code !== 200) return
    const related = (resp.data ?? []).filter(
      (item) => !item.video_path || item.video_path === file.path,
    )
    const first = related[0]
    if (!first) return
    try {
      const raw = await fetch(mediaDanmakuRawUrl(itemId.value, first.path))
      if (!raw.ok) return
      const items = parseDanmaku(await raw.text())
      if (token === danmakuToken) danmakuItems.value = items
    } catch {
      // 弹幕读失败不影响播放
    }
  }

  /** 从文件名猜语言标签（`movie.zh-CN.srt` → `zh-CN`）；猜不到给 `und`。 */
  function guessSubtitleLang(name: string): string {
    const lower = name.toLowerCase()
    if (/\.(zh|chs|chi|sc)([.\-]|$)/.test(lower)) return "zh"
    if (/\.(cht|tc)([.\-]|$)/.test(lower)) return "zh-Hant"
    if (/\.(en|eng)([.\-]|$)/.test(lower)) return "en"
    if (/\.(ja|jp|jpn)([.\-]|$)/.test(lower)) return "ja"
    if (/\.(ko|kor)([.\-]|$)/.test(lower)) return "ko"
    return "und"
  }

  function clearTracks() {
    resetSubtitles()
    danmakuToken++
    danmakuItems.value = []
  }
  onUnmounted(clearTracks)
  return { loadSubtitles, loadDanmaku, subtitleTracks, danmakuItems, clearTracks }
}

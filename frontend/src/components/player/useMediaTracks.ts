import { ref, onUnmounted, watch, type Ref } from "vue"
import { mediaDanmakuRawUrl, mediaListItemDanmaku, mediaListItemSubtitles, mediaSubtitleRawUrl, type MediaFile } from "~/api/media"
import { subtitleToVtt } from "~/utils/subtitles"
import { parseDanmaku } from "./danmaku/parse"
import type { DanmakuItem } from "./danmaku/types"
import type { PlayerSubtitleTrack } from "./types"

export interface MediaTrackPolicy {
  restricted: boolean
  subtitles: boolean
  danmaku: boolean
}
export function mediaTrackPolicy(item: {graph_managed?: boolean; content_protected?: boolean; additional_read_only?: boolean; published_subtitles_available?: boolean; published_danmaku_available?: boolean} | null | undefined): MediaTrackPolicy {
  const protectedItem = item?.content_protected === true
  const restricted = protectedItem || item?.additional_read_only === true || item?.graph_managed === true
  return { restricted, subtitles: !restricted || protectedItem && item?.published_subtitles_available === true,
    danmaku: !restricted || protectedItem && item?.published_danmaku_available === true }
}
const opaqueEvidence = /^published:[0-9a-f]{32}$/
function relatedTrack(row: {path: string; video_path?: string | null; format: string}, file: MediaFile, restricted: boolean, allowed: string[]) {
  if (!restricted) return !row.video_path || row.video_path === file.path
  return row.video_path === file.path && opaqueEvidence.test(row.path) && allowed.includes(row.format)
}

export function useMediaTracks(itemId: Readonly<Ref<number>>) {
  /** 当前文件可用的字幕轨道（VTT Blob URL；换文件时整体重建）。 */
  const subtitleTracks = ref<PlayerSubtitleTrack[]>([])
  /** 已创建的 Blob URL：换文件/离开页面时必须逐个回收，否则一直占着内存。 */
  let subtitleBlobUrls: string[] = []
  /** 字幕加载令牌：快速切集时丢弃过期的结果。 */
  let subtitleToken = 0
  let subtitleAbort: AbortController | undefined
  /** 当前文件的本地弹幕（目录里的 `.danmaku.xml`）；没找到就是空数组。 */
  const danmakuItems = ref<DanmakuItem[]>([])
  let danmakuToken = 0
  let danmakuAbort: AbortController | undefined
  /** 回收字幕 Blob URL（换文件 / 关播放器 / 离开页面都要做）。 */
  function resetSubtitles() {
    subtitleToken++
    subtitleAbort?.abort()
    subtitleAbort = undefined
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
  async function loadSubtitles(file: MediaFile, restricted = false) {
    resetSubtitles()
    const token = subtitleToken
    const controller = subtitleAbort = new AbortController()
    const id = itemId.value
    const current = () => token === subtitleToken && id === itemId.value
    const resp = await mediaListItemSubtitles(id).catch(() => null)
    if (!current() || !resp || resp.code !== 200) return
    const related = (resp.data ?? []).filter(sub => relatedTrack(sub, file, restricted, ["srt", "vtt"]))

    const tracks: PlayerSubtitleTrack[] = []
    for (const sub of related) {
      if (!current()) break
      try {
        const raw = await fetch(mediaSubtitleRawUrl(id, sub.path), restricted ? { redirect: "error", cache: "no-store", signal: controller.signal } : { signal: controller.signal })
        if (!raw.ok || restricted && !raw.headers.get("content-type")?.toLowerCase().startsWith("text/plain")) continue
        const vtt = subtitleToVtt(await raw.text(), sub.format)
        if (!current()) return
        if (!vtt) continue
        const url = URL.createObjectURL(new Blob([vtt], { type: "text/vtt" }))
        subtitleBlobUrls.push(url)
        tracks.push({ src: url, label: sub.name, lang: guessSubtitleLang(sub.name) })
      } catch {
        // 单个字幕读失败不影响其它轨道
      }
    }
    if (!current()) return
    subtitleTracks.value = tracks
  }

  /**
   * 准备当前文件的弹幕。
   *
   * 与字幕不同，弹幕不是 `<track>` 而是引擎自己的数据：服务端只给出目录里的候选
   * 文件（同名优先），文本读回来由前端解析，XML / JSON 都行。没有弹幕文件就让数组
   * 保持空 —— 播放器那边不渲染画布，用户仍可手动在线拉取。
   */
  async function loadDanmaku(file: MediaFile, restricted = false) {
    danmakuAbort?.abort()
    const controller = danmakuAbort = new AbortController()
    const token = ++danmakuToken
    const id = itemId.value
    const current = () => token === danmakuToken && id === itemId.value
    danmakuItems.value = []
    const resp = await mediaListItemDanmaku(id).catch(() => null)
    if (!current() || !resp || resp.code !== 200) return
    const related = (resp.data ?? []).filter(row => relatedTrack(row, file, restricted, ["xml", "json"]))
    const first = related[0]
    if (!first) return
    try {
      const raw = await fetch(mediaDanmakuRawUrl(id, first.path), restricted ? { redirect: "error", cache: "no-store", signal: controller.signal } : { signal: controller.signal })
      if (!raw.ok || restricted && !raw.headers.get("content-type")?.toLowerCase().startsWith("text/plain")) return
      const items = parseDanmaku(await raw.text())
      if (current()) danmakuItems.value = items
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
    danmakuAbort?.abort()
    danmakuAbort = undefined
    danmakuItems.value = []
  }
  function loadTracks(file: MediaFile, policy: MediaTrackPolicy) {
    clearTracks()
    if (policy.subtitles) void loadSubtitles(file, policy.restricted)
    if (policy.danmaku) void loadDanmaku(file, policy.restricted)
  }
  watch(itemId, clearTracks, { flush: "sync" })
  onUnmounted(clearTracks)
  return { loadSubtitles, loadDanmaku, loadTracks, subtitleTracks, danmakuItems, clearTracks }
}

/**
 * 播放源相关的纯函数：地址改写、MIME 推断、重试预算与时间格式。
 *
 * 从 VideoJsStage 拆出，方便单独测试，也让舞台组件只关心事件与状态编排。
 */

/** 换源重试预算（毫秒）：第一档给网络抖动 / 分片临时 5xx，第二档给「刚才那一下太急」。 */
export const SWITCH_RETRY_DELAYS = [600, 1800]

/** 按地址后缀猜 MIME：签名代理地址可能没有扩展名，此时按 MP4 处理。 */
export function guessType(src: string): string {
  const path = src.split("?")[0]!.toLowerCase()
  if (path.endsWith(".m3u8")) return "application/x-mpegURL"
  if (path.endsWith(".mpd")) return "application/dash+xml"
  if (path.endsWith(".webm")) return "video/webm"
  if (path.endsWith(".ogv") || path.endsWith(".ogg")) return "video/ogg"
  return "video/mp4"
}

/** 秒 → mm:ss / h:mm:ss（时间轴悬浮提示用）。 */
export function formatClock(seconds: number): string {
  const total = Math.max(0, Math.floor(seconds))
  const h = Math.floor(total / 3600)
  const m = Math.floor((total % 3600) / 60)
  const s = total % 60
  const mm = String(m).padStart(2, "0")
  const ss = String(s).padStart(2, "0")
  return h > 0 ? `${h}:${mm}:${ss}` : `${mm}:${ss}`
}

/** 把原文件地址改写成对应档位的播放地址（保留签名等全部 query）。 */
export function qualitySrc(
  src: string,
  id: string,
  audioIndex: number,
  burnIndex: number,
): string {
  if (id === "original") return src
  const url = new URL(src, location.origin)
  if (id === "audio" || id === "remux") {
    url.searchParams.set("type", id)
    url.searchParams.set("track", String(audioIndex))
    return url.toString()
  }
  url.searchParams.set("type", "hls")
  url.searchParams.set("q", id)
  url.searchParams.set("audio", String(audioIndex))
  if (burnIndex >= 0) url.searchParams.set("burn", String(burnIndex))
  url.searchParams.delete("seg")
  return url.origin === location.origin ? `${url.pathname}${url.search}` : url.toString()
}

/** 第 `attempt` 次尝试的地址：重试时加 nonce，避免浏览器 / 中间层复用上一次的失败结果。 */
export function sourceForAttempt(
  src: string,
  id: string,
  attempt: number,
  audioIndex: number,
  burnIndex: number,
): string {
  let base = id === "original" ? src : qualitySrc(src, id, audioIndex, burnIndex)
  if (id === "original" && src) {
    const url = new URL(src, location.origin)
    // 单独区分播放和下载的 URL，避免浏览器将两种内容的 Range 混用。
    if (url.origin === location.origin && /^\/(p|d)\/.+\.mp4$/i.test(url.pathname) && !url.searchParams.has("type")) {
      url.searchParams.set("type", "play")
      base = url.pathname + url.search
    }
  }
  if (attempt <= 0) return base
  const url = new URL(base, location.origin)
  url.searchParams.set("_r", String(attempt))
  return url.origin === location.origin ? `${url.pathname}${url.search}` : url.toString()
}

/** 各档位对应的 MIME 类型。 */
export function sourceType(src: string, id: string): string {
  if (id === "audio" || id === "remux") return "video/mp4"
  return id === "original" ? guessType(src) : "application/x-mpegURL"
}

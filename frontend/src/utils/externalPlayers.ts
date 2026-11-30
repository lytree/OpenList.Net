/**
 * 媒体播放器「用外部播放器打开」的清单与 URL 模板。
 *
 * 设置项 `media_external_players` 是 JSON 数组（`[{id,name,scheme,platforms?}]`），
 * 为空时使用内置预设。模板支持两个占位符：
 * - `$url`  —— 原样拼接媒体地址；
 * - `$eurl` —— 先 `encodeURIComponent` 再拼接（多数播放器的 `?url=` 参数需要）。
 *
 * 注意：浏览器无法可靠探测本机是否安装了某个播放器，因此这里只按平台过滤，
 * 点击后由系统协议处理；没装就是静默失败（与首页外置预览同一策略）。
 */

export interface ExternalPlayer {
  id: string
  name: string
  scheme: string
  /** 目标平台（windows / macos / linux）；缺省表示全平台。 */
  platforms?: string[]
}

/** 内置预设：覆盖方案里点名的 mpv / VLC / PotPlayer / IINA / nPlayer / Infuse。 */
const PRESETS: ExternalPlayer[] = [
  { id: "vlc", name: "VLC", scheme: "vlc://$eurl" },
  { id: "mpv", name: "mpv", scheme: "mpv://$eurl" },
  { id: "potplayer", name: "PotPlayer", scheme: "potplayer://$url", platforms: ["windows"] },
  { id: "iina", name: "IINA", scheme: "iina://weblink?url=$eurl", platforms: ["macos"] },
  { id: "infuse", name: "Infuse", scheme: "infuse://x-callback-url/play?url=$eurl", platforms: ["macos"] },
  { id: "nplayer", name: "nPlayer", scheme: "nplayer://$eurl", platforms: ["macos"] },
]

/** 当前平台：只做粗粒度识别，用于过滤带 `platforms` 的条目。 */
export function detectPlatform(): string {
  const ua = navigator.userAgent.toLowerCase()
  if (ua.includes("windows")) return "windows"
  if (ua.includes("mac os") || ua.includes("macintosh")) return "macos"
  if (ua.includes("linux") || ua.includes("android")) return "linux"
  return "other"
}

function normalize(input: unknown): ExternalPlayer | null {
  if (!input || typeof input !== "object") return null
  const raw = input as Record<string, unknown>
  const id = typeof raw.id === "string" ? raw.id.trim() : ""
  const name = typeof raw.name === "string" ? raw.name.trim() : ""
  const scheme = typeof raw.scheme === "string" ? raw.scheme.trim() : ""
  if (!id || !name || !scheme) return null
  const platforms = Array.isArray(raw.platforms)
    ? raw.platforms.filter((p): p is string => typeof p === "string")
    : undefined
  return { id, name, scheme, platforms }
}

/** 解析设置值；空串 / 非法 JSON / 空数组都回退到内置预设。 */
export function parseExternalPlayers(raw: string | null | undefined): ExternalPlayer[] {
  let list: ExternalPlayer[] = []
  if (raw && raw.trim()) {
    try {
      const parsed = JSON.parse(raw)
      if (Array.isArray(parsed)) {
        list = parsed.map(normalize).filter((p): p is ExternalPlayer => p !== null)
      }
    } catch {
      // 配置写坏时退回预设，至少保留可用入口
      list = []
    }
  }
  if (list.length === 0) list = PRESETS

  const platform = detectPlatform()
  return list.filter((p) => !p.platforms?.length || p.platforms.includes(platform))
}

/** 按模板生成外部播放器可识别的地址。 */
export function buildExternalPlayerUrl(player: ExternalPlayer, mediaUrl: string): string {
  return player.scheme
    .replace(/\$eurl/g, encodeURIComponent(mediaUrl))
    .replace(/\$url/g, mediaUrl)
}

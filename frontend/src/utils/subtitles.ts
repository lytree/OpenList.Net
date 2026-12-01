/**
 * 字幕文本转换。
 *
 * 浏览器 `<track>` 只吃 WebVTT，而媒体目录里的字幕大多是 SRT（也有 ASS/SSA）。
 * 这里把服务端读到的原始文本转成 VTT，再由播放器用 Blob URL 挂成字幕轨道 ——
 * 不在服务端做转换，因为转换是纯文本操作，放到前端可以省一次落盘/缓存。
 */

/** 把 SRT 的 `00:00:01,000` 时间戳换成分隔符为点号的 VTT 形式。 */
const SRT_TIME = /(\d{1,2}:\d{2}:\d{2}),(\d{1,3})/g

/** 去掉 BOM 并统一换行。 */
function normalize(text: string): string {
  return text.replace(/^\uFEFF/, "").replace(/\r\n?/g, "\n")
}

/** SRT → WebVTT。已经带 `WEBVTT` 头的文本原样返回。 */
export function srtToVtt(input: string): string {
  const body = normalize(input).trim()
  if (!body) return "WEBVTT\n\n"
  if (/^WEBVTT/.test(body)) return body
  // 序号行在 VTT 里是合法的 cue identifier，直接保留；只需改时间戳分隔符。
  return `WEBVTT\n\n${body.replace(SRT_TIME, "$1.$2")}`
}

/** ASS/SSA 的时间戳 `0:00:01.00`（百分之一秒）→ VTT 的 `00:00:01.000`。 */
function assTime(value: string): string | null {
  const match = /^(\d+):(\d{2}):(\d{2})[.:](\d{1,3})$/.exec(value.trim())
  if (!match) return null
  const [, h, m, s, frac] = match
  const ms = (frac ?? "0").padEnd(3, "0").slice(0, 3)
  return `${h!.padStart(2, "0")}:${m}:${s}.${ms}`
}

/** 去掉 ASS 的样式标签（`{\pos(...)}` 之类），并把换行转义还原。 */
function stripAssTags(text: string): string {
  return text
    .replace(/\{[^}]*\}/g, "")
    .replace(/\\N/gi, "\n")
    .replace(/\\n/gi, "\n")
    .trim()
}

/**
 * ASS/SSA → WebVTT 的简化转换：只提取 `Dialogue:` 行的时间与文本，
 * 样式/定位丢弃（浏览器字幕轨本来也不支持 ASS 排版）。
 */
export function assToVtt(input: string): string {
  const lines = normalize(input).split("\n")
  const cues: string[] = []
  for (const line of lines) {
    if (!/^Dialogue\s*:/i.test(line)) continue
    // 前九个字段是固定列，第十个字段（文本）可能本身含逗号，必须 limit 后整体取。
    const parts = line.slice(line.indexOf(":") + 1).split(",")
    if (parts.length < 10) continue
    const start = assTime(parts[1] ?? "")
    const end = assTime(parts[2] ?? "")
    const text = stripAssTags(parts.slice(9).join(","))
    if (!start || !end || !text) continue
    cues.push(`${start} --> ${end}\n${text}`)
  }
  return cues.length > 0 ? `WEBVTT\n\n${cues.join("\n\n")}\n` : "WEBVTT\n\n"
}

/** 按扩展名把原始字幕转成 VTT；不支持的格式返回 null。 */
export function subtitleToVtt(input: string, format: string): string | null {
  switch ((format || "").toLowerCase()) {
    case "vtt":
      return srtToVtt(input)
    case "srt":
      return srtToVtt(input)
    case "ass":
    case "ssa":
      return assToVtt(input)
    default:
      return null
  }
}

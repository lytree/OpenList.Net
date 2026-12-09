import {
  DANMAKU_BOTTOM,
  DANMAKU_SCROLL,
  DANMAKU_TOP,
  type DanmakuItem,
} from "./types"

/**
 * 弹幕文本解析。
 *
 * 支持三种实际会遇到的形态：
 * 1. B 站导出的 `*.xml`（`<d p="时间,模式,字号,颜色,...">文本</d>`）—— 最常见；
 * 2. 工具导出的 `*.*` JSON 数组（本项目的推荐格式，字段见 `DanmakuItem`）；
 * 3. 老播放器的 `{ "c": "时间,模式,字号,颜色", "m": "文本" }` 数组（danmaku2ass 一类工具的输出）。
 *
 * 解析只做「归一化 + 过滤」，不做轨道排布（那是引擎的事），也不抛异常：
 * 坏行直接跳过，一份文件里混着坏行比整份失败更常见。
 */

/** 单文件条数上限：再大的文件基本是抓取事故，画也画不完。 */
const MAX_ITEMS = 20000

/** 十进制的 B 站颜色转 `#rrggbb`。 */
function decimalToHex(value: number): string {
  if (!Number.isFinite(value) || value < 0) return "#ffffff"
  return `#${Math.trunc(value).toString(16).padStart(6, "0").slice(-6)}`
}

/** 颜色归一化：`#fff` / `#ffffff` / `16777215` / `"16777215"` 都能吃。 */
export function normalizeColor(raw: unknown): string {
  if (typeof raw === "number") return decimalToHex(raw)
  if (typeof raw !== "string" || raw.trim() === "") return "#ffffff"
  const text = raw.trim()
  if (text.startsWith("#")) {
    if (text.length === 4) {
      // #abc → #aabbcc
      return `#${text[1]}${text[1]}${text[2]}${text[2]}${text[3]}${text[3]}`.toLowerCase()
    }
    return text.length === 7 ? text.toLowerCase() : "#ffffff"
  }
  const numeric = Number(text)
  return Number.isFinite(numeric) ? decimalToHex(numeric) : "#ffffff"
}

/** 模式归一化：B 站的 2/3 也是滚动，其余非法值一律按滚动处理。 */
function normalizeMode(raw: unknown): number {
  const value = typeof raw === "number" ? raw : Number(raw)
  if (value === DANMAKU_BOTTOM) return DANMAKU_BOTTOM
  if (value === DANMAKU_TOP) return DANMAKU_TOP
  return DANMAKU_SCROLL
}

/** 一行「时间,模式,字号,颜色,...」拆成字段（B 站 XML 与老 JSON 共用）。 */
function parseParamLine(line: string): (string | undefined)[] {
  return line.split(",").map((part) => part.trim())
}

/** 统一的构造入口：把散装字段收口成 `DanmakuItem`，非法值返回 null。 */
function buildItem(
  time: unknown,
  mode: unknown,
  size: unknown,
  color: unknown,
  text: unknown,
): DanmakuItem | null {
  const seconds = typeof time === "number" ? time : Number(time)
  if (!Number.isFinite(seconds) || seconds < 0) return null
  const body = typeof text === "string" ? text.replace(/\s+/g, " ").trim() : ""
  if (!body) return null
  const fontSize = typeof size === "number" ? size : Number(size)
  return {
    time: seconds,
    text: body,
    mode: normalizeMode(mode),
    color: normalizeColor(color),
    big: Number.isFinite(fontSize) && fontSize >= 36,
  }
}

/** B 站 XML：`<d p="时间,模式,字号,颜色,时间戳,池,用户,行号">文本</d>`。 */
export function parseBiliXml(xml: string): DanmakuItem[] {
  if (typeof DOMParser === "undefined") return []
  const doc = new DOMParser().parseFromString(xml, "text/xml")
  // 解析失败时浏览器会塞一个 parsererror 根节点，此时当成空文件处理
  if (doc.getElementsByTagName("parsererror").length > 0) return []

  const nodes = doc.getElementsByTagName("d")
  const items: DanmakuItem[] = []
  for (let i = 0; i < nodes.length && items.length < MAX_ITEMS; i++) {
    const node = nodes[i]!
    const param = parseParamLine(node.getAttribute("p") ?? "")
    const item = buildItem(param[0], param[1], param[2], param[3], node.textContent)
    if (item) items.push(item)
  }
  return items
}

/** JSON：本项目格式的数组，或老播放器的 `{c, m}` 数组，或 `{danmaku: [...]}` 包装。 */
export function parseDanmakuJson(json: string): DanmakuItem[] {
  let root: unknown
  try {
    root = JSON.parse(json)
  } catch {
    return []
  }

  const list = Array.isArray(root)
    ? root
    : root && typeof root === "object" && Array.isArray((root as { danmaku?: unknown }).danmaku)
      ? ((root as { danmaku: unknown[] }).danmaku)
      : []
  if (list.length === 0) return []

  const items: DanmakuItem[] = []
  for (const row of list) {
    if (items.length >= MAX_ITEMS) break
    if (!row || typeof row !== "object") continue
    const record = row as Record<string, unknown>

    // 形态一：`{c: "时间,模式,字号,颜色", m: "文本"}`
    if (typeof record.c === "string") {
      const param = parseParamLine(record.c)
      const item = buildItem(param[0], param[1], param[2], param[3], record.m)
      if (item) items.push(item)
      continue
    }

    // 形态二：本项目格式（字段名宽松一点，`t`/`text`、`mode`/`type` 都认）
    const item = buildItem(
      record.time ?? record.t,
      record.mode ?? record.type,
      record.size ?? 25,
      record.color,
      record.text ?? record.content ?? record.m,
    )
    if (item) items.push(item)
  }
  return items
}

/**
 * 按内容自动选解析器：以 `<` 开头当 XML，其余当 JSON。
 *
 * 有些导出工具会在 JSON 前面留 BOM 或空白，这里先剥掉再判断。
 */
export function parseDanmaku(input: string): DanmakuItem[] {
  const text = input.replace(/^\uFEFF/, "").trim()
  if (!text) return []
  const items = text.startsWith("<") ? parseBiliXml(text) : parseDanmakuJson(text)
  // 按时间排序是引擎的前提（游标只往前走），顺手在这里统一保证
  return items.sort((a, b) => a.time - b.time)
}

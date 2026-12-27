import { watchEffect } from "vue"
import { useTheme } from "./useTheme"

/**
 * 品牌色注入。
 *
 * 站点设置里的 `main_color`（或部署注入的 `OPENLIST_CONFIG.main_color`）是唯一真源，
 * 这里把它换算成整套 `--ol-brand*` 变量（主色 + 深色档 + 浅 3/5/7/8/9 档）。
 * 不这么做的话，只有「主色」变了，hover / 边框 / 浅底色仍是默认色，观感割裂。
 */
function parseHex(hex: string): [number, number, number] {
  const raw = hex.replace("#", "").trim()
  const full =
    raw.length === 3
      ? raw
          .split("")
          .map((c) => c + c)
          .join("")
      : raw
  const int = Number.parseInt(full.slice(0, 6), 16)
  return [(int >> 16) & 255, (int >> 8) & 255, int & 255]
}

function toHex([r, g, b]: [number, number, number]): string {
  return `#${[r, g, b].map((v) => Math.round(v).toString(16).padStart(2, "0")).join("")}`
}

/** 按权重把 from 混向 to（weight=0 取 from，1 取 to）。 */
function mix(from: string, to: string, weight: number): string {
  const a = parseHex(from)
  const b = parseHex(to)
  return toHex([
    a[0] + (b[0] - a[0]) * weight,
    a[1] + (b[1] - a[1]) * weight,
    a[2] + (b[2] - a[2]) * weight,
  ])
}

/** 主色淡染：暗色海拔上直接叠透明紫，不再铺不透明紫阶（会显脏）。 */
function tint(hex: string, alpha: number): string {
  const [r, g, b] = parseHex(hex)
  return `rgba(${r}, ${g}, ${b}, ${alpha})`
}

const LIGHT_STEPS = [3, 5, 7, 8, 9] as const

/** 暗色下 7/8/9 档的淡染透明度：极淡底 / 次级淡染 / 选中淡染。 */
const DARK_TINTS: Record<number, number> = { 7: 0.26, 8: 0.16, 9: 0.12 }

/** 站点没配 `main_color` 时的兜底：烟霞紫 #9D8EC7（配暮霭深紫字，5.52:1）。 */
export const DEFAULT_BRAND = "#7664a0"

/**
 * 历史默认值（antd purple-6 / 上一版长春花紫 / 上一版靛蓝紫 / 上一版紫罗兰）：
 * 老库里存的是它们，仍映射到内置调色板，「雾白紫」升级后不会留一批亮紫站点。
 */
const LEGACY_BRANDS = ["#9d8ec7", "#722ed1", "#7d61ca", "#6564df", "#7c4dff", "#8b5cf6"]

/**
 * 内置品牌色的浅/深两套阶梯（与 tokens.scss 的兜底值一一对应）。
 * 默认色走这张表，自定义色才退回混色。
 *
 * - 浅色 3/5 档是「逐级提亮」：深紫字能配的最深填充约 #8E7EBB，
 *   所以按下态只能提亮不能压暗；7/8/9 档是纯淡紫底；
 * - 深色主色映射为晴岚紫 #B3A4DB（暗底上不发灰），7/8/9 档改用透明紫淡染，
 *   不再写实色紫阶 —— 设计系统 v2.2 起暗色基底是「极淡紫调海拔」（彩度
 *   0.011~0.014），整块暗紫底仍会与它「打架」，只是不再像压在中性黑上那么刺。
 */
interface BrandPalette {
  primary: string
  dark2: string
  steps: Record<number, string>
}

const BUILTIN_LIGHT: BrandPalette = {
  primary: "#7664a0",
  dark2: "#8776b5",
  steps: { 3: "#68558f", 5: "#c4b7de", 7: "#dcd7e8", 8: "#ede9f3", 9: "#f6f5f8" },
}

const BUILTIN_DARK: BrandPalette = {
  primary: "#c0b2e5",
  dark2: "#9d8ec7",
  steps: {
    3: "#c4b7e6",
    5: "#dcd7e8",
    7: "rgba(179, 164, 219, 0.26)",
    8: "rgba(179, 164, 219, 0.16)",
    9: "rgba(179, 164, 219, 0.12)",
  },
}

/** WCAG 相对亮度（用于判断主色该配深字还是白字）。 */
function luminance(hex: string): number {
  const [r, g, b] = parseHex(hex).map((v) => {
    const c = v / 255
    return c <= 0.03928 ? c / 12.92 : ((c + 0.055) / 1.055) ** 2.4
  })
  return 0.2126 * r + 0.7152 * g + 0.0722 * b
}

function contrast(a: string, b: string): number {
  const [hi, lo] = [luminance(a), luminance(b)].sort((x, y) => y - x)
  return (hi + 0.05) / (lo + 0.05)
}

export function applyBrandColor(color: string, dark: boolean) {
  const root = document.documentElement.style
  const valid = /^#([0-9a-f]{3}|[0-9a-f]{6})$/i.test(color)
  const seed = valid ? color : DEFAULT_BRAND
  const palette =
    seed.toLowerCase() === DEFAULT_BRAND || LEGACY_BRANDS.includes(seed.toLowerCase())
      ? dark
        ? BUILTIN_DARK
        : BUILTIN_LIGHT
      : null
  // 自定义色没有官方阶梯，只能按主题混向容器底色（暗色取卡片海拔 #211F26）
  const base = dark ? "#211f26" : "#ffffff"
  const primary = palette ? palette.primary : seed

  root.setProperty("--ol-brand", primary)
  root.setProperty(
    "--ol-brand-dark",
    palette ? palette.dark2 : mix(seed, "#000000", 0.2),
  )

  for (const step of LIGHT_STEPS) {
    root.setProperty(
      `--ol-brand-light-${step}`,
      palette
        ? palette.steps[step]
        : dark && DARK_TINTS[step]
          ? tint(seed, DARK_TINTS[step])
          : mix(seed, base, step / 10),
    )
  }

  /* 主色底上的文字色：烟霞紫上不能用纯白（仅 2.95:1），
     需要在「极夜黑 / 纯白」里挑对比度更高的那一个。
     这样自定义主色（比如站点换成深蓝或亮黄）也不会出现读不清的按钮。 */
  const deep = dark ? "#050505" : "#221d33"
  const onBrand = contrast(primary, deep) >= contrast(primary, "#ffffff") ? deep : "#ffffff"
  root.setProperty("--ol-text-on-brand", onBrand)

  /* 主色作为「文字」时的取值：浅色要压到 violet-700 档（约 5:1），
     深色向白提亮；自定义色按同一规则现算，内置色交给 tokens.scss 的精确值。 */
  if (palette) {
    root.removeProperty("--ol-brand-text")
  } else {
    root.setProperty(
      "--ol-brand-text",
      dark ? mix(seed, "#ffffff", 0.45) : mix(seed, "#221d33", 0.45),
    )
  }
}

/** 在 App 根部调用一次：品牌色 / 深浅色变化时自动重算变量。 */
export function useBrandColor(getColor: () => string) {
  const { isDark } = useTheme()
  watchEffect(() => {
    applyBrandColor(getColor(), isDark.value)
  })
}

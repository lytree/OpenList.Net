import { watchEffect } from "vue"
import { useTheme } from "./useTheme"

/**
 * 品牌色注入。
 *
 * 站点设置里的 `main_color`（或部署注入的 `OPENLIST_CONFIG.main_color`）是唯一真源，
 * 这里把它换算成整套 `--ol-brand*` 变量（主色 + 深色档 + 浅 3/5/7/8/9 档），
 * 并按主色亮度决定「主色底上的前景色」（--ol-text-on-brand）。
 * 不这么做的话，只有「主色」变了，hover / 边框 / 浅底色仍是默认色，观感割裂；
 * 而前景色写死的话，站点换个浅主色就会出现「浅底白字」读不出来的情况。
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

/** WCAG 相对亮度（0 黑 → 1 白），用来判断该配深字还是浅字。 */
function luminance(hex: string): number {
  const [r, g, b] = parseHex(hex).map((v) => {
    const c = v / 255
    return c <= 0.03928 ? c / 12.92 : ((c + 0.055) / 1.055) ** 2.4
  })
  return 0.2126 * r + 0.7152 * g + 0.0722 * b
}

function contrast(a: string, b: string): number {
  const la = luminance(a)
  const lb = luminance(b)
  return (Math.max(la, lb) + 0.05) / (Math.min(la, lb) + 0.05)
}

/**
 * 主色底上的前景：深紫字（#221D33）与白字取对比度更高的一侧。
 * 方案里烟霞紫 #9D8EC7 配深紫是 5.52:1、配白只有 2.95:1，所以默认走深字；
 * 站点换成深主色时自动退回白字。
 */
const ON_BRAND_DARK = "#221d33"
const ON_BRAND_LIGHT = "#ffffff"

const LIGHT_STEPS = [3, 5, 7, 8, 9] as const

/** 站点没配 `main_color` 时的兜底：烟霞紫 #9D8EC7（配深紫字 5.52:1）。 */
export const DEFAULT_BRAND = "#9d8ec7"

/** 历史默认值（旧版紫罗兰 / 上一版亮紫 / antd purple-6 / 长春花紫 / 靛蓝紫 / 上游 AList 蓝）：老库里存的是它们，仍映射到内置调色板。 */
const LEGACY_BRANDS = [
  "#7c4dff",
  "#8b5cf6",
  "#722ed1",
  "#7d61ca",
  "#6564df",
  // 上游 AList/OpenList 的出厂主色：存量库里几乎都是它，从没被人主动选过，
  // 跟着新版「雾白紫」一起换掉，老站点升级后才不会一半新一半旧。
  "#1890ff",
]

/**
 * 内置品牌色的浅/深两套阶梯（与 tokens.scss 的兜底值一一对应）。
 * 默认色走这张表，自定义色才退回混色。
 *
 * - 浅色 3/5 档压在中浅区间（主按钮渐变要保证「深紫字」可读），7/8/9 档是纯淡紫底；
 * - 深色填充取晴岚紫、亮紫只出现在文字与描边上，7/8/9 档改用中性深灰，
 *   避免深色界面里出现整块深紫（v2.0 起暗色基底去紫）。
 */
interface BrandPalette {
  primary: string
  dark2: string
  steps: Record<number, string>
  focus: string
}

const BUILTIN_LIGHT: BrandPalette = {
  primary: "#9d8ec7",
  dark2: "#8776b5",
  steps: { 3: "#b3a4db", 5: "#c4b7de", 7: "#dcd7e8", 8: "#ede9f3", 9: "#f6f5f8" },
  focus: "#6f5fa0",
}

const BUILTIN_DARK: BrandPalette = {
  primary: "#b3a4db",
  dark2: "#9d8ec7",
  steps: { 3: "#c4b7e6", 5: "#dcd7e8", 7: "#2e2e2e", 8: "#262626", 9: "#1f1f1f" },
  focus: "#b3a4db",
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
  // 自定义色没有官方阶梯，只能按主题混向容器底色
  const base = dark ? "#171717" : "#ffffff"
  const primary = palette ? palette.primary : seed

  root.setProperty("--ol-brand", primary)
  root.setProperty(
    "--ol-brand-dark",
    palette ? palette.dark2 : mix(seed, "#000000", 0.2),
  )

  for (const step of LIGHT_STEPS) {
    root.setProperty(
      `--ol-brand-light-${step}`,
      palette ? palette.steps[step] : mix(seed, base, step / 10),
    )
  }

  // 前景色按实际填充色的亮度选，浅主色配深字、深主色配白字
  const onBrand =
    contrast(primary, ON_BRAND_DARK) >= contrast(primary, ON_BRAND_LIGHT)
      ? ON_BRAND_DARK
      : ON_BRAND_LIGHT
  root.setProperty("--ol-text-on-brand", onBrand)

  // 焦点环要压得住底：浅色下取主色压暗两档，深色下取主色提亮
  root.setProperty(
    "--ol-focus-ring",
    palette ? palette.focus : dark ? mix(seed, "#ffffff", 0.35) : mix(seed, "#000000", 0.45),
  )
}

/** 在 App 根部调用一次：品牌色 / 深浅色变化时自动重算变量。 */
export function useBrandColor(getColor: () => string) {
  const { isDark } = useTheme()
  watchEffect(() => {
    applyBrandColor(getColor(), isDark.value)
  })
}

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

const LIGHT_STEPS = [3, 5, 7, 8, 9] as const

/** 站点没配 `main_color` 时的兜底：紫罗兰 #7C4DFF（白字可读）。 */
export const DEFAULT_BRAND = "#7c4dff"

/** 历史默认值（antd purple-6 / 上一版长春花紫 / 上一版靛蓝紫）：老库里存的是它们，仍映射到内置调色板。 */
const LEGACY_BRANDS = ["#722ed1", "#7d61ca", "#6564df"]

/**
 * 内置品牌色的浅/深两套阶梯（与 tokens.scss 的兜底值一一对应）。
 * 默认色走这张表，自定义色才退回混色。
 *
 * - 浅色 3/5 档压在中深区间（主按钮渐变起点要保证白字可读），7/8/9 档是纯淡紫底；
 * - 深色填充取中深紫、亮紫只出现在文字与描边上，7/8/9 档改用中性深灰紫，
 *   避免深色界面里出现整块深紫。
 */
interface BrandPalette {
  primary: string
  dark2: string
  steps: Record<number, string>
}

const BUILTIN_LIGHT: BrandPalette = {
  primary: "#7c4dff",
  dark2: "#6a3fe0",
  steps: { 3: "#a879ff", 5: "#c6aeff", 7: "#e7dcff", 8: "#eee6ff", 9: "#f6f1ff" },
}

const BUILTIN_DARK: BrandPalette = {
  primary: "#8b5cf6",
  dark2: "#7343e6",
  steps: { 3: "#b18cff", 5: "#c9b0ff", 7: "#2e2540", 8: "#261f35", 9: "#221c2e" },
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
  const base = dark ? "#1e1a27" : "#ffffff"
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
}

/** 在 App 根部调用一次：品牌色 / 深浅色变化时自动重算变量。 */
export function useBrandColor(getColor: () => string) {
  const { isDark } = useTheme()
  watchEffect(() => {
    applyBrandColor(getColor(), isDark.value)
  })
}

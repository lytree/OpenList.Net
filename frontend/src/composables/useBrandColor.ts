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

// 历史默认值随内置主题升级，其他站点配置仍优先。
export const DEFAULT_BRAND = "#0062ce"
const LEGACY_BRANDS = ["#7664a0", "#9d8ec7", "#722ed1", "#7d61ca", "#6564df", "#7c4dff", "#8b5cf6"]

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
  if (seed.toLowerCase() === DEFAULT_BRAND || LEGACY_BRANDS.includes(seed.toLowerCase())) {
    // 移除自定义覆盖，让首帧和运行时共用 tokens.scss 的双主题色板。
    for (const key of ["brand", "brand-text", "brand-dark", "brand-light-3", "brand-light-7", "brand-light-8", "text-on-brand"]) {
      root.removeProperty(`--ol-${key}`)
    }
    return
  }

  const base = dark ? "#2c2c2e" : "#ffffff"
  const deep = "#101012"
  const onBrand = contrast(seed, deep) >= contrast(seed, "#ffffff") ? deep : "#ffffff"
  const toward = onBrand === deep ? "#ffffff" : "#000000"
  root.setProperty("--ol-brand", seed)
  root.setProperty("--ol-text-on-brand", onBrand)
  root.setProperty("--ol-brand-dark", mix(seed, toward, 0.2))
  root.setProperty("--ol-brand-light-3", mix(seed, toward, 0.1))
  root.setProperty("--ol-brand-light-7", mix(seed, base, dark ? 0.7 : 0.84))
  root.setProperty("--ol-brand-light-8", mix(seed, base, dark ? 0.82 : 0.9))
  let ink = seed
  for (let step = 1; step <= 10 && contrast(ink, dark ? base : "#f2f2f7") < 4.5; step++) {
    ink = mix(seed, dark ? "#ffffff" : deep, step / 10)
  }
  root.setProperty("--ol-brand-text", ink)
}

/** 在 App 根部调用一次：品牌色 / 深浅色变化时自动重算变量。 */
export function useBrandColor(getColor: () => string) {
  const { isDark } = useTheme()
  watchEffect(() => {
    applyBrandColor(getColor(), isDark.value)
  })
}

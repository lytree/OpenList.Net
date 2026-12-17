/** 字幕字体预设。 */
export const SUBTITLE_FONTS = ["default", "sans", "serif", "kai", "mono"] as const
export type SubtitleFont = (typeof SUBTITLE_FONTS)[number]

/** 字幕背景预设（none = 不铺底，只靠描边/阴影保证可读）。 */
export const SUBTITLE_BACKGROUNDS = ["none", "translucent", "solid", "light"] as const
export type SubtitleBackground = (typeof SUBTITLE_BACKGROUNDS)[number]

const FONT_STACKS: Record<SubtitleFont, string> = {
  default: '"PingFang SC", "Microsoft YaHei", "Noto Sans SC", sans-serif',
  sans: 'Arial, "Helvetica Neue", "Microsoft YaHei", "Noto Sans SC", sans-serif',
  serif: 'Georgia, "Times New Roman", "SimSun", "Songti SC", serif',
  kai: '"Kaiti SC", "STKaiti", "KaiTi", "Noto Serif CJK SC", serif',
  mono: '"SFMono-Regular", Consolas, "Courier New", monospace',
}

interface BackgroundStyle {
  background: string
  color: string
}

const BACKGROUNDS: Record<SubtitleBackground, BackgroundStyle> = {
  none: { background: "transparent", color: "#ffffff" },
  translucent: { background: "rgba(0, 0, 0, 0.55)", color: "#ffffff" },
  solid: { background: "rgba(0, 0, 0, 0.9)", color: "#ffffff" },
  light: { background: "rgba(255, 255, 255, 0.88)", color: "#111111" },
}

export function parseSubtitleFont(value: unknown): SubtitleFont {
  return (typeof value === "string" && (SUBTITLE_FONTS as readonly string[]).includes(value)
    ? value
    : "default") as SubtitleFont
}

export function parseSubtitleBackground(value: unknown): SubtitleBackground {
  return (typeof value === "string" &&
    (SUBTITLE_BACKGROUNDS as readonly string[]).includes(value)
    ? value
    : "translucent") as SubtitleBackground
}

/** 把当前字体/背景选择映射成播放器外壳上的 CSS 变量。 */
export function subtitleCssVars(
  font: SubtitleFont,
  background: SubtitleBackground,
): Record<string, string> {
  const bg = BACKGROUNDS[background] ?? BACKGROUNDS.translucent
  return {
    "--subtitle-font": FONT_STACKS[font] ?? FONT_STACKS.default,
    "--subtitle-bg": bg.background,
    "--subtitle-color": bg.color,
  }
}

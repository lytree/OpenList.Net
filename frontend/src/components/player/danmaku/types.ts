/**
 * 弹幕数据模型。
 *
 * 只有「播放器要画的东西」这一层抽象，不掺来源：B 站 XML、本地 JSON、以后可能的
 * 自建弹幕，全都先归一化成 `DanmakuItem[]` 再交给引擎。这样引擎不必知道格式差异，
 * 解析器也不必知道轨道怎么排。
 */

/** 弹幕模式（与 B 站 XML 的 `p` 第 2 段对齐：1/2/3 滚动，4 底部，5 顶部）。 */
export const DANMAKU_SCROLL = 1
export const DANMAKU_BOTTOM = 4
export const DANMAKU_TOP = 5

/** 一条弹幕。 */
export interface DanmakuItem {
  /** 出现时间（秒，浮点）。 */
  time: number
  /** 文本（已去掉首尾空白）。 */
  text: string
  /** 模式：1 滚动 / 4 底部 / 5 顶部。 */
  mode: number
  /** `#rrggbb`；B 站 XML 里是十进制整数，解析时已转换。 */
  color: string
  /** 大字号（B 站 `size=36`）。 */
  big: boolean
}

/** 用户可见的弹幕偏好（localStorage 持久化，两个播放器共用一份）。 */
export interface DanmakuSettings {
  /** 总开关。关掉时开关按钮变灰、画布不渲染，但数据还在。 */
  enabled: boolean
  /** 不透明度 0.1–1。 */
  opacity: number
  /** 字号倍率 0.6–1.6。 */
  scale: number
  /** 速度倍率 0.5–2（越大穿屏越快、同屏越稀疏）。 */
  speed: number
  /** 显示区域（占画面高度的比例）0.25–1，用来给字幕/影片主体让位。 */
  area: number
  /** 密度 0.2–1：按内容确定性抽样，1 = 全部显示，越小同屏越清爽。 */
  density: number
  /** 屏蔽词：命中即不显示（大小写不敏感）。 */
  blocked: string[]
}

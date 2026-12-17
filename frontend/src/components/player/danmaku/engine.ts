import {
  DANMAKU_BOTTOM,
  DANMAKU_TOP,
  type DanmakuItem,
  type DanmakuSettings,
} from "./types"

/**
 * 弹幕引擎：纯 Canvas，一帧一次全量重绘。
 *
 * 为什么不用 DOM：一部剧几万条弹幕，每条一个绝对定位的 div，光是把它们塞进
 * 排版树就足够掉帧；Canvas 一条 `fillText` 便宜得多，而且天然不会挡住控制条的点击。
 *
 * 三层结构：
 * 1. **排布（layout）**：按时间顺序给每条弹幕分配轨道，记下 `enter/leave`。只在
 *    「数据/尺寸/字号/速度/显示区域」变化时重算，播放过程中零成本。
 * 2. **游标（cursor）**：渲染只看当前时间窗内的一小段（`placed[enter >= t - window]` 之后），
 *    支持二分重置，所以拖进度条不会从头扫几万条。
 * 3. **绘制（draw）**：位置由 `时间 - enter` 线性插值，不依赖 `timeupdate` 的频率。
 */

/** 滚动弹幕穿屏时间（秒）：数值越大越慢。B 站约 8 秒。 */
const SCROLL_SECONDS = 8

/** 顶部/底部弹幕停留时间（秒）。 */
const FIXED_SECONDS = 4

/** 同轨道前后两条之间留的像素间隙。 */
const LANE_GAP_PX = 12

/** 控制条高度预留：底部弹幕不要压在全屏/倍速那排按钮上。 */
const CONTROL_RESERVE_PX = 56

/** 画布字体：与站点正文同族，避免弹幕里的中文回退成宋体。 */
const FONT_STACK =
  '"Helvetica Neue", Helvetica, Arial, "PingFang SC", "Hiragino Sans GB", "Microsoft YaHei", sans-serif'

/** 一条已排布好的弹幕。 */
interface Placed {
  item: DanmakuItem
  /** 轨道序号（从 0 开始）。 */
  lane: number
  /** 出现时间（秒）。 */
  enter: number
  /** 消失时间（秒）。 */
  leave: number
  /** 文本宽度（CSS 像素，排布时测一次）。 */
  width: number
}

/** 默认偏好：与 `settings.ts` 里的默认值取一致。 */
const DEFAULT_SETTINGS: DanmakuSettings = {
  enabled: true,
  opacity: 0.9,
  scale: 1,
  speed: 1,
  area: 1,
  density: 1,
  blocked: [],
}

/**
 * 密度抽样：用内容哈希做确定性抽样。
 * 这样缩放 / 改尺寸触发重排时，留下的仍是同一批弹幕，不会「换一批人出现」。
 */
function keepByDensity(item: DanmakuItem, density: number): boolean {
  let hash = Math.floor(item.time * 1000) ^ (item.mode * 7919)
  for (let i = 0; i < item.text.length; i++) hash = (hash * 31 + item.text.charCodeAt(i)) | 0
  return ((hash >>> 0) % 1000) / 1000 < density
}

export class DanmakuEngine {
  private readonly canvas: HTMLCanvasElement
  private readonly ctx: CanvasRenderingContext2D | null

  private width = 0
  private height = 0
  private dpr = 1

  private items: DanmakuItem[] = []
  private settings: DanmakuSettings = { ...DEFAULT_SETTINGS }

  private placed: Placed[] = []
  private cursor = 0
  private lastTime = 0
  private window = SCROLL_SECONDS

  private fontPx = 16
  private lineHeight = 22
  private dirty = true

  constructor(canvas: HTMLCanvasElement) {
    this.canvas = canvas
    this.ctx = canvas.getContext("2d")
  }

  /** 换一份弹幕数据（本地文件 / 在线拉取的结果都走这里）。 */
  setItems(items: DanmakuItem[]): void {
    this.items = [...items].sort((a, b) => a.time - b.time)
    this.dirty = true
  }

  /** 更新偏好。只有影响排布的那几项才会触发重排。 */
  setSettings(settings: DanmakuSettings): void {
    const prev = this.settings
    this.settings = { ...settings }
    const changed =
      prev.scale !== settings.scale ||
      prev.speed !== settings.speed ||
      prev.area !== settings.area ||
      prev.density !== settings.density ||
      prev.enabled !== settings.enabled ||
      prev.blocked.join("\u0000") !== settings.blocked.join("\u0000")
    if (changed) this.dirty = true
  }

  /** 画布尺寸变化（窗口缩放 / 进全屏）。只改位图尺寸时不重排。 */
  resize(width: number, height: number, dpr: number): void {
    if (width <= 0 || height <= 0) return
    const nextDpr = Math.min(Math.max(dpr, 1), 3)
    if (width === this.width && height === this.height && nextDpr === this.dpr) return

    this.width = width
    this.height = height
    this.dpr = nextDpr
    this.canvas.width = Math.round(width * nextDpr)
    this.canvas.height = Math.round(height * nextDpr)
    this.canvas.style.width = "100%"
    this.canvas.style.height = "100%"
    this.ctx?.setTransform(nextDpr, 0, 0, nextDpr, 0, 0)
    // 宽度变了轨道可用长度就变了，必须重排
    this.dirty = true
  }

  /** 清屏（关闭弹幕 / 换片源时调用，避免残留最后一帧）。 */
  clear(): void {
    this.ctx?.clearRect(0, 0, this.width, this.height)
  }

  /** 渲染一帧。`time` 是播放器的当前时间（秒），由调用方按帧插值。 */
  render(time: number): void {
    const ctx = this.ctx
    if (!ctx || this.width <= 0 || this.height <= 0) return

    if (this.dirty) {
      this.layout()
      this.cursor = this.cursorFor(time)
      this.lastTime = time
    }

    ctx.clearRect(0, 0, this.width, this.height)

    if (!this.settings.enabled || this.placed.length === 0) {
      this.lastTime = time
      return
    }

    // 时间跳变（拖进度条 / 切集 / 长时间卡帧）时按二分重新定位游标，
    // 正常播放时游标只往前走。
    if (time < this.lastTime - 0.4 || time > this.lastTime + 1.5) {
      this.cursor = this.cursorFor(time)
    }
    this.lastTime = time

    const from = time - this.window
    while (this.cursor < this.placed.length && this.placed[this.cursor]!.enter < from) this.cursor++

    ctx.globalAlpha = this.settings.opacity
    ctx.textBaseline = "middle"
    ctx.lineJoin = "round"
    ctx.lineWidth = Math.max(2, this.fontPx / 7)
    ctx.strokeStyle = "rgba(0, 0, 0, 0.55)"

    const normalFont = `500 ${this.fontPx}px ${FONT_STACK}`
    const bigFont = `500 ${Math.round(this.fontPx * 1.3)}px ${FONT_STACK}`
    const usableHeight = Math.max(this.lineHeight, this.height - CONTROL_RESERVE_PX)

    let font = ""
    for (let i = this.cursor; i < this.placed.length; i++) {
      const placed = this.placed[i]!
      if (placed.enter > time) break
      if (placed.leave < time) continue

      const { item } = placed
      const wanted = item.big ? bigFont : normalFont
      if (wanted !== font) {
        ctx.font = wanted
        font = wanted
      }
      ctx.fillStyle = item.color

      const centerY = placed.lane * this.lineHeight + this.lineHeight / 2 + 4
      if (item.mode === DANMAKU_TOP) {
        ctx.textAlign = "center"
        ctx.strokeText(item.text, this.width / 2, centerY)
        ctx.fillText(item.text, this.width / 2, centerY)
      } else if (item.mode === DANMAKU_BOTTOM) {
        ctx.textAlign = "center"
        const y = usableHeight - centerY + 4
        ctx.strokeText(item.text, this.width / 2, y)
        ctx.fillText(item.text, this.width / 2, y)
      } else {
        ctx.textAlign = "left"
        const velocity = (this.width + placed.width) / (placed.leave - placed.enter)
        const x = this.width - (time - placed.enter) * velocity
        ctx.strokeText(item.text, x, centerY)
        ctx.fillText(item.text, x, centerY)
      }
    }

    ctx.globalAlpha = 1
  }

  /** 按当前尺寸/偏好重排全部弹幕。 */
  private layout(): void {
    this.dirty = false
    this.placed = []
    const ctx = this.ctx
    if (!ctx || this.width <= 0 || this.height <= 0 || this.items.length === 0) return

    // B 站 720p 用 25px，这里按高度等比缩，再把偏好倍率乘上去
    this.fontPx = Math.min(48, Math.max(12, Math.round((25 * this.height * this.settings.scale) / 720)))
    this.lineHeight = Math.round(this.fontPx * 1.35)
    const usableHeight = Math.max(this.lineHeight, this.height - CONTROL_RESERVE_PX)
    const laneCount = Math.max(1, Math.floor((usableHeight * this.settings.area) / this.lineHeight))

    const travel = SCROLL_SECONDS / Math.max(0.5, this.settings.speed)
    this.window = Math.max(travel, FIXED_SECONDS)

    ctx.font = `500 ${this.fontPx}px ${FONT_STACK}`

    const blocked = this.settings.blocked.map((w) => w.trim().toLowerCase()).filter(Boolean)
    const scrollReady = new Array<number>(laneCount).fill(Number.NEGATIVE_INFINITY)
    const topBusy = new Array<number>(laneCount).fill(Number.NEGATIVE_INFINITY)
    const bottomBusy = new Array<number>(laneCount).fill(Number.NEGATIVE_INFINITY)

    for (const item of this.items) {
      if (this.settings.density < 1 && !keepByDensity(item, this.settings.density)) continue
      if (blocked.length > 0) {
        const text = item.text.toLowerCase()
        if (blocked.some((word) => text.includes(word))) continue
      }
      const width = ctx.measureText(item.text).width

      if (item.mode === DANMAKU_TOP || item.mode === DANMAKU_BOTTOM) {
        const lanes = item.mode === DANMAKU_TOP ? topBusy : bottomBusy
        const lane = lanes.findIndex((until) => item.time >= until)
        // 轨道满了就丢掉这条：B 站同屏也有上限，堆叠重叠比丢更难看
        if (lane < 0) continue
        lanes[lane] = item.time + FIXED_SECONDS
        this.placed.push({
          item,
          lane,
          enter: item.time,
          leave: item.time + FIXED_SECONDS,
          width,
        })
        continue
      }

      const lane = scrollReady.findIndex((readyAt) => item.time >= readyAt)
      if (lane < 0) continue
      // 这条弹幕的尾巴完全离开右边界之后，同轨道才能进下一条
      scrollReady[lane] = item.time + ((width + LANE_GAP_PX) * travel) / (this.width + width)
      this.placed.push({ item, lane, enter: item.time, leave: item.time + travel, width })
    }

    this.placed.sort((a, b) => a.enter - b.enter)
  }

  /** 二分定位：第一条「可能还在屏幕上」的弹幕。 */
  private cursorFor(time: number): number {
    const from = time - this.window
    let low = 0
    let high = this.placed.length
    while (low < high) {
      const mid = (low + high) >> 1
      if (this.placed[mid]!.enter < from) low = mid + 1
      else high = mid
    }
    return low
  }
}

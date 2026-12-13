import type videojs from "video.js"

/**
 * 播放器皮肤：控制条组件与排列。
 *
 * 只做三件 Video.js 原生没有的事：
 * 1. **弹幕开关**（B 站那颗「弹」字按钮）；
 * 2. **宽屏**（剧院模式）—— 这是页面级布局，播放器只负责把意图抛出去；
 * 3. **全屏**替换掉原生 `fullscreenToggle` —— 原因见 `VideoJsStage` 的注释：
 *    原生那颗调的是 `player.requestFullscreen()`，全屏元素里没有弹幕画布。
 *
 * 三个按钮都不自己改状态，只 `trigger` 事件，状态留在 Vue 一侧：
 * 否则「按钮内存了一份、组件里又一份」，切集/换页之后必然对不上。
 */

/** 剧院模式图标（与 `TheaterIcon.tsx` 同一份路径，Video.js 里拿不到 Vue 组件）。 */
const THEATER_PATH =
  "M160 256a64 64 0 0 0-64 64v384a64 64 0 0 0 64 64h704a64 64 0 0 0 64-64V320a64 64 0 0 0-64-64zm32 64h640v384H192z"

const THEATER_SVG = `<svg viewBox="128 224 768 512" fill="currentColor" aria-hidden="true"><path fill="currentColor" fill-rule="evenodd" d="${THEATER_PATH}"></path></svg>`

const FULLSCREEN_SVG = `<svg viewBox="2 2 20 20" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><path d="M4 9V4h5"></path><path d="M20 9V4h-5"></path><path d="M4 15v5h5"></path><path d="M20 15v5h-5"></path></svg>`

const GEAR_SVG = `<svg viewBox="2 2 20 20" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" aria-hidden="true"><path d="M4 7h9M19 7h1M4 17h3M13 17h7"></path><circle cx="16" cy="7" r="2.2"></circle><circle cx="9.5" cy="17" r="2.2"></circle></svg>`

const PREV_SVG = `<svg viewBox="3 3 18 18" fill="currentColor" aria-hidden="true"><path d="M6 5.5a1 1 0 0 1 2 0v13a1 1 0 1 1-2 0z"></path><path d="M19.2 5.7a1 1 0 0 1 1.6.8v11a1 1 0 0 1-1.6.8l-8-5.5a1 1 0 0 1 0-1.6z"></path></svg>`

const NEXT_SVG = `<svg viewBox="3 3 18 18" fill="currentColor" aria-hidden="true"><path d="M18 5.5a1 1 0 0 0-2 0v13a1 1 0 1 0 2 0z"></path><path d="M4.8 5.7A1 1 0 0 0 3.2 6.5v11a1 1 0 0 0 1.6.8l8-5.5a1 1 0 0 0 0-1.6z"></path></svg>`

/**
 * 控制条从左到右的排列（B 站观感）。
 *
 * 与 Video.js 默认值的差别：时间合并成「当前 / 总长」、弹幕开关插在进度条之后、
 * 宽屏紧挨全屏。没有列出来的组件（`remainingTimeDisplay`、原生 `fullscreenToggle`）
 * 就等于移除 —— `children` 是白名单语义。
 */
export const CONTROL_BAR_CHILDREN = [
  "OlPrevToggle",
  "playToggle",
  "OlNextToggle",
  "currentTimeDisplay",
  "timeDivider",
  "durationDisplay",
  "progressControl",
  "customControlSpacer",
  "OlDanmakuToggle",
  "OlDanmakuSettingsToggle",
  "OlQualityToggle",
  "playbackRateMenuButton",
  "volumePanel",
  "subsCapsButton",
  "pictureInPictureToggle",
  "OlTheaterToggle",
  "OlFullscreenToggle",
]

/**
 * `registerComponent` 的类型要求传入的类带上 Video.js 挂在构造器上的静态成员
 * （`registerComponent` / `getComponent`），而我们继承出来的子类没有这些 ——
 * 运行时不需要，这里把签名放松成 `unknown`。
 */
function register(vjs: typeof videojs, name: string, component: unknown): void {
  ;(vjs.registerComponent as unknown as (n: string, c: unknown) => void)(name, component)
}

/** 带图标的按钮基类：Video.js 的 Button 默认只有一个 control-text。 */
function iconButton(
  vjs: typeof videojs,
  componentName: string,
  className: string,
  svg: string,
  text: string,
  event: string,
) {
  const Button = vjs.getComponent("Button") as any

  const Component = class extends Button {
    constructor(player: unknown, options?: unknown) {
      super(player, options)
      this.controlText(text)
      const holder = document.createElement("span")
      holder.className = "ol-vjs-icon"
      holder.setAttribute("aria-hidden", "true")
      holder.innerHTML = svg
      this.el()?.appendChild(holder)
    }

    buildCSSClass() {
      return `vjs-control vjs-button ${className}`
    }

    /** 只抛意图，真正的动作在 `VideoJsStage`（按钮里存状态必然和 Vue 那份对不上）。 */
    handleClick() {
      this.player()?.trigger(event)
    }

    /** 由 `VideoJsStage` 同步「当前是否处于该模式」，只改类名。 */
    syncActive(active: boolean) {
      this.el()?.classList.toggle("is-active", active)
    }

    /** 上/下一集没有目标时置灰；保留按钮位置，避免切集时控制条跳动。 */
    syncAvailable(available: boolean) {
      this.el()?.classList.toggle("is-disabled", !available)
      this.el()?.setAttribute("aria-disabled", String(!available))
      if (available) this.el()?.removeAttribute("tabindex")
      else this.el()?.setAttribute("tabindex", "-1")
    }
  }

  register(vjs, componentName, Component)
  return Component
}

let installed = false

/** 幂等：多个播放器实例共用同一份组件注册。 */
export function installPlayerSkin(vjs: typeof videojs): void {
  if (installed) return
  installed = true

  iconButton(vjs, "OlTheaterToggle", "vjs-ol-theater", THEATER_SVG, "宽屏", "oltheater:toggle")
  iconButton(vjs, "OlFullscreenToggle", "vjs-ol-fullscreen", FULLSCREEN_SVG, "全屏", "olfullscreen:toggle")
  iconButton(vjs, "OlPrevToggle", "vjs-ol-prev", PREV_SVG, "上一集", "olprev:click")
  iconButton(vjs, "OlNextToggle", "vjs-ol-next", NEXT_SVG, "下一集", "olnext:click")

  const Button = vjs.getComponent("Button") as any

  class OlDanmakuToggle extends Button {
    isOn = true

    constructor(player: unknown, options?: unknown) {
      super(player, options)
      this.controlText("弹幕")
      const label = document.createElement("span")
      label.className = "ol-vjs-dm-label"
      label.setAttribute("aria-hidden", "true")
      label.textContent = "弹"
      this.el()?.appendChild(label)
    }

    buildCSSClass() {
      return "vjs-control vjs-button vjs-ol-danmaku is-on"
    }

    handleClick() {
      this.player()?.trigger("oldanmaku:toggle")
    }

    /** 由 `VideoJsStage` 同步开关态（状态源在 Vue，不在按钮里）。 */
    syncState(on: boolean) {
      this.isOn = on
      this.el()?.classList.toggle("is-on", on)
    }
  }

  register(vjs, "OlDanmakuToggle", OlDanmakuToggle)

  /** 弹幕设置：只负责开面板，面板本身是 Vue 渲染的浮层。 */
  class OlDanmakuSettingsToggle extends Button {
    constructor(player: unknown, options?: unknown) {
      super(player, options)
      this.controlText("弹幕设置")
      const holder = document.createElement("span")
      holder.className = "ol-vjs-icon"
      holder.setAttribute("aria-hidden", "true")
      holder.innerHTML = GEAR_SVG
      this.el()?.appendChild(holder)
    }

    buildCSSClass() {
      return "vjs-control vjs-button vjs-ol-danmaku-settings"
    }

    handleClick() {
      this.player()?.trigger("oldanmaku:settings")
    }
  }

  register(vjs, "OlDanmakuSettingsToggle", OlDanmakuSettingsToggle)

  /**
   * 清晰度（转码档位）：只负责开面板，面板本身是 Vue 渲染的浮层。
   * 没有可用档位时由 `syncAvailable(false)` 置灰 —— 保留按钮位置，避免控制条跳动。
   */
  class OlQualityToggle extends Button {
    constructor(player: unknown, options?: unknown) {
      super(player, options)
      this.controlText("清晰度")
      const label = document.createElement("span")
      label.className = "ol-vjs-quality-label"
      label.setAttribute("aria-hidden", "true")
      label.textContent = "HD"
      this.el()?.appendChild(label)
    }

    buildCSSClass() {
      return "vjs-control vjs-button vjs-ol-quality is-disabled"
    }

    handleClick() {
      this.player()?.trigger("olquality:toggle")
    }

    /** 由 `VideoJsStage` 同步「当前文件有没有可转档位」。 */
    syncAvailable(available: boolean) {
      this.el()?.classList.toggle("is-disabled", !available)
      this.el()?.setAttribute("aria-disabled", String(!available))
      if (available) this.el()?.removeAttribute("tabindex")
      else this.el()?.setAttribute("tabindex", "-1")
    }

    /** 按钮上显示当前档位的短标签（原画 / 1080P）。 */
    syncLabel(text: string) {
      const label = this.el()?.querySelector(".ol-vjs-quality-label")
      if (label) label.textContent = text
    }
  }

  register(vjs, "OlQualityToggle", OlQualityToggle)
}

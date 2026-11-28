import { defineComponent, h } from "vue"
import type { VNode } from "vue"

/**
 * 组件库内置图标（lucide 几何，stroke 风格）。
 *
 * 为什么不直接复用 `@element-plus/icons-vue`：
 *   自研组件的图标是「结构的一部分」（Alert 的语义色、Select 的箭头），
 *   跟着 Element Plus 走会在移除该依赖时一起断。这里只用 path 手写，
 *   字形统一 24×24、stroke-width 2、currentColor —— 与 shadcn 的 lucide 一致。
 */

function createIcon(name: string, paths: VNode[]) {
  return defineComponent({
    name,
    setup() {
      return () =>
        h(
          "svg",
          {
            xmlns: "http://www.w3.org/2000/svg",
            viewBox: "0 0 24 24",
            fill: "none",
            stroke: "currentColor",
            "stroke-width": 2,
            "stroke-linecap": "round",
            "stroke-linejoin": "round",
            "aria-hidden": "true",
            focusable: "false",
          },
          paths,
        )
    },
  })
}

export const InfoIcon = createIcon("UiInfoIcon", [h("circle", { cx: 12, cy: 12, r: 10 }), h("path", { d: "M12 16v-4" }), h("path", { d: "M12 8h.01" })])

export const SuccessIcon = createIcon("UiSuccessIcon", [h("circle", { cx: 12, cy: 12, r: 10 }), h("path", { d: "m9 12 2 2 4-4" })])

export const WarningIcon = createIcon("UiWarningIcon", [
  h("path", { d: "m21.73 18-8-14a2 2 0 0 0-3.48 0l-8 14A2 2 0 0 0 4 21h16a2 2 0 0 0 1.73-3" }),
  h("path", { d: "M12 9v4" }),
  h("path", { d: "M12 17h.01" }),
])

export const DangerIcon = createIcon("UiDangerIcon", [h("circle", { cx: 12, cy: 12, r: 10 }), h("path", { d: "m15 9-6 6" }), h("path", { d: "m9 9 6 6" })])

export const CloseIcon = createIcon("UiCloseIcon", [h("path", { d: "M18 6 6 18" }), h("path", { d: "m6 6 12 12" })])

export const ChevronDownIcon = createIcon("UiChevronDownIcon", [h("path", { d: "m6 9 6 6 6-6" })])

export const ChevronRightIcon = createIcon("UiChevronRightIcon", [h("path", { d: "m9 18 6-6-6-6" })])

export const ChevronUpIcon = createIcon("UiChevronUpIcon", [h("path", { d: "m18 15-6-6-6 6" })])

export const SearchIcon = createIcon("UiSearchIcon", [
  h("circle", { cx: 11, cy: 11, r: 7 }),
  h("path", { d: "m20 20-3.5-3.5" }),
])

export const CheckIcon = createIcon("UiCheckIcon", [h("path", { d: "M20 6 9 17l-5-5" })])

/** 半选（indeterminate）用的一横。 */
export const MinusIcon = createIcon("UiMinusIcon", [h("path", { d: "M5 12h14" })])

export const EyeIcon = createIcon("UiEyeIcon", [
  h("path", { d: "M2.06 12.35a1 1 0 0 1 0-.7 10.75 10.75 0 0 1 19.88 0 1 1 0 0 1 0 .7 10.75 10.75 0 0 1-19.88 0" }),
  h("circle", { cx: 12, cy: 12, r: 3 }),
])

export const EyeOffIcon = createIcon("UiEyeOffIcon", [
  h("path", { d: "M10.73 5.08A10.74 10.74 0 0 1 12 5c4.5 0 8.2 2.6 10 6.5a11 11 0 0 1-2.05 3.1" }),
  h("path", { d: "M6.6 6.6A10.9 10.9 0 0 0 2 11.5c1.8 3.9 5.5 6.5 10 6.5a10.6 10.6 0 0 0 5.4-1.4" }),
  h("path", { d: "M9.9 9.9a3 3 0 0 0 4.2 4.2" }),
  h("path", { d: "M2 2l20 20" }),
])

export const MoreIcon = createIcon("UiMoreIcon", [
  h("circle", { cx: 5, cy: 12, r: 1 }),
  h("circle", { cx: 12, cy: 12, r: 1 }),
  h("circle", { cx: 19, cy: 12, r: 1 }),
])

export const InboxIcon = createIcon("UiInboxIcon", [
  h("polyline", { points: "22 12 16 12 14 15 10 15 8 12 2 12" }),
  h("path", { d: "M5.45 5.11 2 12v6a2 2 0 0 0 2 2h16a2 2 0 0 0 2-2v-6l-3.45-6.89A2 2 0 0 0 16.76 4H7.24a2 2 0 0 0-1.79 1.11z" }),
])

import { defineComponent, h, type VNode } from "vue"

/**
 * 剧院模式图标（自绘，不进 `ui/icons` 的 vendored 集合）。
 *
 * 形状取「宽幅画框」，与 YouTube 剧院模式按钮的语义一致；写法刻意对齐 vendored 图标：
 * 1024×1024 viewBox、`currentColor`、尺寸与颜色由外层 `UiIcon` 控制。
 * 中间的镂空靠 `fill-rule="evenodd"`，这样在深浅两种主题下都只有一个色块。
 */
const FRAME =
  "M160 256a64 64 0 0 0-64 64v384a64 64 0 0 0 64 64h704a64 64 0 0 0 64-64V320a64 64 0 0 0-64-64zm32 64h640v384H192z"

export default defineComponent({
  name: "IconTheater",
  inheritAttrs: false,
  setup(_props, { attrs }) {
    return (): VNode =>
      h("svg", {
        xmlns: "http://www.w3.org/2000/svg",
        viewBox: "0 0 1024 1024",
        fill: "currentColor",
        "aria-hidden": "true",
        ...attrs,
        innerHTML: `<path fill="currentColor" fill-rule="evenodd" d="${FRAME}"></path>`,
      })
  },
})

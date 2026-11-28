import { computed, defineComponent, h } from "vue"
import type { PropType, StyleValue } from "vue"
import { cn } from "../lib/cn"
import { extractStyle, splitClass } from "../lib/attrs"
import "./progress.scss"

/**
 * Progress —— 进度条（线形）。
 *
 * 只做线形：这个项目里进度只出现在「打包下载」「扫描」这类确定任务上，
 * 环形进度没有任何调用点，先不加一个没人用的分支。
 *
 * 与 Element Plus 的 `<ElProgress>` 保持同样的 `percentage` / `status` /
 * `stroke-width` 口径，替换时不用改数值与判断。
 *
 *   <UiProgress percentage={pct} striped={busy} />
 *   <UiProgress percentage={100} status="success" />
 */

export type ProgressStatus = "default" | "success" | "warning" | "error"

export const UiProgress = defineComponent({
  name: "UiProgress",
  inheritAttrs: false,
  props: {
    /** 0–100；超出范围自动夹住。 */
    percentage: { type: Number, default: 0 },
    type: { type: String as PropType<"line">, default: "line" },
    /** 轨道高度（px）。 */
    strokeWidth: { type: Number, default: 8 },
    status: { type: String as PropType<ProgressStatus>, default: "default" },
    /** 是否在右侧显示百分比文案。 */
    showText: { type: Boolean, default: true },
    /** 斜纹动画：用于「正在处理、进度未知具体形状」的阶段。 */
    striped: { type: Boolean, default: false },
    /** 不定长进度（例如扫描总数未知）：忽略 percentage，跑循环动画。 */
    indeterminate: { type: Boolean, default: false },
  },
  setup(props, { attrs }) {
    const value = computed(() => {
      const raw = Number.isFinite(props.percentage) ? props.percentage : 0
      return Math.min(100, Math.max(0, Math.round(raw)))
    })

    return () => {
      const [attrsClass, rest] = splitClass(attrs)
      const style = extractStyle(rest)
      const merged = [
        { "--ui-progress-h": `${props.strokeWidth}px` },
        style,
      ] as StyleValue

      return h(
        "div",
        {
          ...rest,
          style: merged,
          class: cn(
            "ui-progress",
            `ui-progress--${props.status}`,
            {
              "is-striped": props.striped,
              "is-indeterminate": props.indeterminate,
            },
            attrsClass,
          ),
          "data-slot": "progress",
          "data-status": props.status,
        },
        [
          h(
            "div",
            {
              class: "ui-progress__track",
              role: "progressbar",
              "aria-valuemin": 0,
              "aria-valuemax": 100,
              // 不定长时不报具体值，读屏会读成「进行中」而不是假的 0%
              "aria-valuenow": props.indeterminate ? undefined : value.value,
              "aria-valuetext": props.indeterminate ? "进行中" : `${value.value}%`,
            },
            [h("div", { class: "ui-progress__bar", style: { width: `${value.value}%` } })],
          ),
          props.showText ? h("span", { class: "ui-progress__text" }, `${value.value}%`) : null,
        ],
      )
    }
  },
})

export default UiProgress

import type { StyleValue } from "vue"
import type { ClassValue } from "./cn"

/**
 * 把 Vue 的 `attrs` 拆成「class」与「其余属性」两半。
 *
 * 为什么需要它：`useAttrs()` 的类型是 `Data`（`Record<string, unknown>`），
 * 直接从里面解构出来的 `class` 是 `unknown`，拼不进 `cn()`。
 * 每个组件的根元素都要「合并调用方 class + 透传其余 attrs」，
 * 所以把这个收窄放在一处，组件里只写一行。
 */
export function splitClass(attrs: Record<string, unknown>): [ClassValue | undefined, Record<string, unknown>] {
  const { class: className, ...rest } = attrs
  return [className as ClassValue | undefined, rest]
}

/**
 * 取走 `style` 并从 `rest` 里删掉它。
 *
 * 组件要注入自己的 CSS 变量时（`--ui-space-gap` 之类），不能直接写
 * `style: { … }` —— 那会覆盖调用方的 `style`。正确做法是先取出来，再合并成数组。
 */
export function extractStyle(rest: Record<string, unknown>): StyleValue | undefined {
  const style = rest.style as StyleValue | undefined
  delete rest.style
  return style
}

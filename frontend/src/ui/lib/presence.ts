import { onBeforeUnmount, ref, watch } from "vue"
import type { Ref } from "vue"

/**
 * 「退场还要占用一帧」的存在感管理（base-ui 的 `useRender` + `data-ending-style`）。
 *
 * 问题：Vue 里浮层习惯写成 `v-if`，组件一关就立刻从 DOM 上摘掉，
 * 退场动画根本没有机会播。CSS 的 `animation` 不会阻止卸载，`transition` 也不会
 * （除非用 `<Transition>`，但那套类是字符串约定，和本库「状态走 data 属性」的
 * 约定打架）。
 *
 * 所以这里只做一件事：把「逻辑上的 open」翻译成「实际要不要留在 DOM 上」——
 *
 *   open=true            → present=true,  state="open"   （样式播入场动画）
 *   open=false（当前在场）→ present=true,  state="closed" （样式播退场动画）
 *   --ui-dur 之后        → present=false                 （真正卸载）
 *
 * 组件把 `state` 写到 `data-state` 上，scss 用
 * `&[data-state="closed"] { animation: … forwards }` 即可，不需要任何 JS 类名。
 */

/** 与 `--ui-dur` 同口径：退场动画时长。两条路都写 150ms，改的时候一起改。 */
export const PRESENCE_DURATION = 150

export interface UsePresenceReturn {
  /** 是否还应该渲染在 DOM 上。 */
  present: Ref<boolean>
  /** 逻辑状态，直接写进 `data-state`。 */
  state: Ref<"open" | "closed">
}

/**
 * @param isOpen 读取打开状态的函数（用 getter 而不是 Ref，调用方可以传 computed）
 * @param duration 退场保留时长，默认 150ms
 */
export function usePresence(isOpen: () => boolean, duration = PRESENCE_DURATION): UsePresenceReturn {
  const present = ref(isOpen())
  const state = ref<"open" | "closed">(isOpen() ? "open" : "closed")

  let timer: ReturnType<typeof setTimeout> | undefined

  function clear() {
    if (timer !== undefined) {
      clearTimeout(timer)
      timer = undefined
    }
  }

  watch(isOpen, (open) => {
    clear()

    if (open) {
      // 关闭中途被重新打开：打断退场计时，原地回到 open，动画重新播一遍。
      present.value = true
      state.value = "open"
      return
    }

    if (!present.value) return
    state.value = "closed"
    timer = setTimeout(() => {
      present.value = false
      timer = undefined
    }, duration)
  })

  onBeforeUnmount(clear)

  return { present, state }
}

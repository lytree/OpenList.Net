import { createApp, defineComponent, h, ref, TransitionGroup } from "vue"
import type { VNode } from "vue"
import { DangerIcon, InfoIcon, SuccessIcon, WarningIcon, CloseIcon } from "../lib/icons"
import "./toast.scss"

/**
 * Toast —— shadcn/ui 的 sonner 视觉（右下角堆叠、1px 描边、lg 阴影、语义色图标）。
 *
 * 为什么是「函数」而不是「组件」：提示是**事件的结果**，不是页面的结构。
 *
 *   await upload(); toast.success("已上传 3 个文件")
 *   toast.error(resp.message)
 *
 * 组件写法要在每个页面挂一个 `<UiToaster />`、再传一组状态进去，而这套页面有
 * 二十多个，漏挂一个就静默不显示。所以这里用单例：第一次调用时把宿主挂到 body，
 * 之后所有调用共用一个队列。
 *
 * 与 Element Plus 的 `ElMessage` 的差异只在视觉：位置从顶部居中改为右下角
 * （shadcn/sonner 的默认，且不会盖住页面顶部的工具栏），其余语义一一对应。
 */

export type ToastVariant = "default" | "success" | "info" | "warning" | "error"

export interface ToastOptions {
  /** 第二行说明（可选）。 */
  description?: string
  /** 停留毫秒；`0` 表示不自动关闭。 */
  duration?: number
}

interface ToastItem {
  id: number
  message: string
  description?: string
  variant: ToastVariant
  duration: number
}

const DEFAULT_DURATION = 2600
/** 同屏最多几条；再多就把最老的挤掉，避免遮挡右下角的操作区。 */
const MAX_VISIBLE = 4

const items = ref<ToastItem[]>([])
const timers = new Map<number, ReturnType<typeof setTimeout>>()
/** 鼠标悬停时暂停：记下「还剩多少毫秒」，离开再续上。 */
const remaining = new Map<number, number>()
let seq = 0
let hostMounted = false

function ensureHost() {
  if (hostMounted || typeof document === "undefined") return
  hostMounted = true
  const container = document.createElement("div")
  container.className = "ui-toaster-host"
  document.body.appendChild(container)
  createApp(UiToaster).mount(container)
}

function clearTimer(id: number) {
  const timer = timers.get(id)
  if (timer !== undefined) {
    clearTimeout(timer)
    timers.delete(id)
  }
}

function remove(id: number) {
  clearTimer(id)
  remaining.delete(id)
  items.value = items.value.filter((item) => item.id !== id)
}

function schedule(item: ToastItem, ms: number) {
  clearTimer(item.id)
  if (ms <= 0) return
  timers.set(
    item.id,
    setTimeout(() => remove(item.id), ms),
  )
}

function pause(id: number) {
  const item = items.value.find((entry) => entry.id === id)
  if (!item) return
  const left = remaining.get(id) ?? item.duration
  clearTimer(id)
  remaining.set(id, Math.max(600, left))
}

function resume(id: number) {
  const item = items.value.find((entry) => entry.id === id)
  if (!item) return
  const left = remaining.get(id) ?? item.duration
  schedule(item, left)
}

function push(variant: ToastVariant, message: string, options: ToastOptions = {}): number {
  ensureHost()
  seq += 1
  const item: ToastItem = {
    id: seq,
    message,
    description: options.description,
    variant,
    duration: options.duration ?? DEFAULT_DURATION,
  }

  items.value = [...items.value, item]
  if (items.value.length > MAX_VISIBLE) {
    const overflow = items.value.slice(0, items.value.length - MAX_VISIBLE)
    for (const stale of overflow) remove(stale.id)
  }

  remaining.set(item.id, item.duration)
  schedule(item, item.duration)
  return item.id
}

/**
 * 提示。`toast("已保存")` 等价于 `toast.default`。
 * 返回 id，可以传给 `toast.dismiss(id)` 手动收掉（比如「上传中」改成「已完成」）。
 */
export const toast = Object.assign((message: string, options?: ToastOptions) => push("default", message, options), {
  success: (message: string, options?: ToastOptions) => push("success", message, options),
  error: (message: string, options?: ToastOptions) => push("error", message, options),
  warning: (message: string, options?: ToastOptions) => push("warning", message, options),
  info: (message: string, options?: ToastOptions) => push("info", message, options),
  /** 不带 id 时清空全部。 */
  dismiss: (id?: number) => {
    if (id === undefined) {
      for (const item of [...items.value]) remove(item.id)
      return
    }
    remove(id)
  },
  clear: () => {
    for (const item of [...items.value]) remove(item.id)
  },
})

const VARIANT_ICON = {
  success: SuccessIcon,
  info: InfoIcon,
  warning: WarningIcon,
  error: DangerIcon,
} as const

/**
 * 宿主：只负责把队列画出来。挂载位置在 body 末尾，靠 `position: fixed` 定位，
 * 所以不受任何 `overflow:hidden` / `transform` 祖先影响。
 */
export const UiToaster = defineComponent({
  name: "UiToaster",
  setup() {
    return () =>
      h(
        TransitionGroup,
        {
          tag: "div",
          class: "ui-toaster",
          role: "status",
          "aria-live": "polite",
          "data-slot": "toaster",
        },
        {
          default: () =>
            items.value.map((item): VNode => {
              const Icon = VARIANT_ICON[item.variant as keyof typeof VARIANT_ICON]

              return h(
                "div",
                {
                  key: item.id,
                  class: "ui-toast",
                  "data-slot": "toast",
                  "data-variant": item.variant,
                  onMouseenter: () => pause(item.id),
                  onMouseleave: () => resume(item.id),
                },
                [
                  Icon ? h("span", { class: "ui-toast__icon", "aria-hidden": "true" }, [h(Icon)]) : null,
                  h("div", { class: "ui-toast__content" }, [
                    h("span", { class: "ui-toast__message" }, item.message),
                    item.description
                      ? h("span", { class: "ui-toast__desc" }, item.description)
                      : null,
                  ]),
                  h(
                    "button",
                    {
                      type: "button",
                      class: "ui-toast__x",
                      "aria-label": "关闭",
                      onClick: () => remove(item.id),
                    },
                    [h(CloseIcon)],
                  ),
                ],
              )
            }),
        },
      )
  },
})

import { createApp, defineComponent, h, nextTick, ref, shallowRef } from "vue"
import type { Ref, VNode } from "vue"
import {
  UiDialog,
  UiDialogBackdrop,
  UiDialogBody,
  UiDialogDescription,
  UiDialogFooter,
  UiDialogHeader,
  UiDialogPopup,
  UiDialogPortal,
  UiDialogTitle,
} from "./Dialog"
import { UiButton } from "../button/Button"
import { UiInput } from "../input/Input"
import "./dialog.scss"

/**
 * 命令式确认框：`confirm()` / `prompt()`。
 *
 * 为什么组件库还要带一套「函数调用」的 API：确认框是**流程里的一句话**，不是页面结构。
 *
 *   async function remove(objs) {
 *     if (!(await confirm({ title: "删除 3 项？", danger: true, confirmText: "删除" }))) return
 *     await api.remove(objs)
 *   }
 *
 * 写成组件就得在页面 setup 里多一个 `visible` ref、一个 `resolve` ref、外加一段模板，
 * 十处删除就有十份这样的样板 —— 这正是 Element Plus 的 `ElMessageBox` 被人依赖的原因。
 * 所以这里保留同样的调用体验，但内部是上面那套 `UiDialog` 组合，样式、焦点、动画全一致。
 *
 * 实现要点：
 *   · 宿主组件只挂载一次（懒挂载到 body），后续请求排队，一次只显示一个；
 *   · 关闭时先让 `presence` 播完退场动画（180ms）再换下一个，不会「闪断」；
 *   · `prompt` 的输入框是 UiInput，Enter 提交、Esc 取消，打开即聚焦。
 */

export interface ConfirmOptions {
  /** 主标题，一句话说清「要做什么」。 */
  title: string
  /** 副标题/解释；可以放具体数量、路径、后果。 */
  description?: string
  confirmText?: string
  cancelText?: string
  /** 危险操作：确认按钮走红色实心。 */
  danger?: boolean
}

export interface PromptOptions extends ConfirmOptions {
  defaultValue?: string
  placeholder?: string
  /** 输入为空时是否允许提交，默认不允许（按钮置灰）。 */
  allowEmpty?: boolean
}

type Kind = "confirm" | "prompt"

interface DialogRequest {
  kind: Kind
  options: ConfirmOptions & PromptOptions
  open: Ref<boolean>
  value: Ref<string>
  resolve: (result: unknown) => void
  settled: boolean
}

const DEFAULT_CONFIRM = "确定"
const DEFAULT_CANCEL = "取消"
/** 退场动画时长（dialog.scss 里 pop-out 是 150ms，留一点余量）。 */
const EXIT_DELAY = 180

const queue: DialogRequest[] = []
// shallowRef：DialogRequest 里带着 Ref，普通 ref 会把它们递归拆包（UnwrapRef），类型全塌
const current = shallowRef<DialogRequest | null>(null)
let hostMounted = false

function ensureHost() {
  if (hostMounted || typeof document === "undefined") return
  hostMounted = true
  const container = document.createElement("div")
  container.className = "ui-dialog-host"
  document.body.appendChild(container)
  createApp(DialogHost).mount(container)
}

function settle(request: DialogRequest, result: unknown) {
  if (request.settled) return
  request.settled = true
  // 先关（触发退场动画），再兑现 Promise —— 调用方恢复流程时动画已经在走了。
  request.open.value = false
  request.resolve(result)

  window.setTimeout(() => {
    if (current.value === request) current.value = null
    startNext()
  }, EXIT_DELAY)
}

function startNext() {
  if (current.value) return
  const next = queue.shift()
  if (!next) return
  current.value = next
  // 从 false → true 地打开，进场动画才会播（直接挂载一个 open=true 的树是「瞬现」）。
  void nextTick(() => {
    next.open.value = true
  })
}

function enqueue(request: DialogRequest) {
  queue.push(request)
  ensureHost()
  startNext()
}

/**
 * 确认框。
 * @returns 点确认 → `true`；点取消 / Esc / 关闭 → `false`
 */
export function confirm(options: ConfirmOptions): Promise<boolean> {
  return new Promise<boolean>((resolve) => {
    enqueue({
      kind: "confirm",
      options,
      open: ref(false),
      value: ref(""),
      resolve: (result) => resolve(result === true),
      settled: false,
    })
  })
}

/**
 * 输入框对话框。
 * @returns 提交 → 输入内容；取消 → `null`
 */
export function prompt(options: PromptOptions): Promise<string | null> {
  return new Promise<string | null>((resolve) => {
    enqueue({
      kind: "prompt",
      options,
      open: ref(false),
      value: ref(options.defaultValue ?? ""),
      resolve: (result) => resolve(typeof result === "string" ? result : null),
      settled: false,
    })
  })
}

/** 宿主：把 `current` 渲染成一棵 UiDialog 组合树，本身不产生可见 DOM。 */
const DialogHost = defineComponent({
  name: "UiDialogHost",
  setup() {
    return (): VNode | null => {
      const request = current.value
      if (!request) return null

      const { options, kind } = request
      const isPrompt = kind === "prompt"
      const canSubmit = () => !isPrompt || options.allowEmpty || request.value.value.trim().length > 0

      // 用箭头函数（不是 function 声明）：函数声明会被提升，TS 在闭包里就
      // 认不出上面那次 null 收窄，`request` 会退化成 `DialogRequest | null`。
      const submit = () => {
        if (!canSubmit()) return
        settle(request, isPrompt ? request.value.value : true)
      }

      const cancel = () => {
        settle(request, isPrompt ? null : false)
      }

      return h(
        UiDialog,
        {
          open: request.open.value,
          role: "alertdialog",
          dismissible: false,
          onOpenChange: (open: boolean) => {
            if (!open) cancel()
          },
        },
        {
          default: () => [
            h(UiDialogPortal, null, {
              default: () => [
                h(UiDialogBackdrop),
                h(
                  UiDialogPopup,
                  {
                    closable: false,
                    class: "ui-dialog__popup--alert",
                    style: { "--ui-dialog-width": "440px" },
                    onKeydown: (event: KeyboardEvent) => {
                      if (event.key !== "Enter" || event.isComposing) return
                      event.preventDefault()
                      submit()
                    },
                  },
                  {
                    default: () => [
                      h(UiDialogHeader, null, {
                        default: () => [
                          h(UiDialogTitle, null, { default: () => options.title }),
                          options.description
                            ? h(UiDialogDescription, null, { default: () => options.description })
                            : null,
                        ],
                      }),
                      isPrompt
                        ? h(UiDialogBody, null, {
                            default: () =>
                              h(UiInput, {
                                modelValue: request.value.value,
                                placeholder: options.placeholder ?? "",
                                "data-autofocus": "",
                                "onUpdate:modelValue": (value: string | number | null | undefined) => {
                                  request.value.value = String(value ?? "")
                                },
                              }),
                          })
                        : null,
                      h(UiDialogFooter, null, {
                        default: () => [
                          h(
                            UiButton,
                            { variant: "outline", onClick: cancel },
                            { default: () => options.cancelText ?? DEFAULT_CANCEL },
                          ),
                          h(
                            UiButton,
                            {
                              variant: options.danger ? "destructive" : "default",
                              // 没有输入框时焦点落在「确定」上：回车即确认，符合确认框的心理预期。
                              "data-autofocus": isPrompt ? undefined : "",
                              onClick: submit,
                            },
                            { default: () => options.confirmText ?? DEFAULT_CONFIRM },
                          ),
                        ],
                      }),
                    ],
                  },
                ),
              ],
            }),
          ],
        },
      )
    }
  },
})

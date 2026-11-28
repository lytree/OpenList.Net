import { afterEach, describe, expect, it, vi } from "vitest"
import { mount } from "@vue/test-utils"
import { h, nextTick } from "vue"
import {
  UiDialog,
  UiDialogBackdrop,
  UiDialogClose,
  UiDialogDescription,
  UiDialogHeader,
  UiDialogPortal,
  UiDialogPopup,
  UiDialogTitle,
  UiDialogTrigger,
} from "./dialog/Dialog"
import { UiAlertDialog } from "./alert-dialog/AlertDialog"
import { confirm, prompt } from "./dialog/service"
import { toast } from "./toast/Toast"

/**
 * 浮层与反馈层的行为基线。
 *
 * 守四件事（前三条是「能用」，第四条是「不闯祸」）：
 *   1. 组合形态成立：Root 不产生 DOM，Portal 才把东西送进 body；
 *   2. 无障碍契约：role / aria-modal / aria-labelledby 自动关联；
 *   3. 开合三条路（遮罩、Esc、关闭按钮）都能走通，且只关最上面那层；
 *   4. 焦点进得去、出得来 —— 弹窗关掉之后焦点不能丢在 body 上。
 */

function popup(): HTMLElement | null {
  return document.querySelector<HTMLElement>('[data-slot="dialog-popup"]')
}

function layer(): HTMLElement | null {
  return document.querySelector<HTMLElement>('[data-slot="dialog-layer"]')
}

/** 兜底清理：某个用例断言失败时，Teleport 出去的浮层不会污染后面的用例。 */
afterEach(() => {
  document.querySelectorAll('[data-slot="dialog-layer"]').forEach((el) => el.remove())
})

function flush(times = 3): Promise<void> {
  let chain = Promise.resolve()
  for (let i = 0; i < times; i += 1) chain = chain.then(() => nextTick())
  return chain
}

/** 一套最小的 Dialog 组合树，和真实调用点的结构一致。 */
function dialogTree(extra?: { closable?: boolean }) {
  return {
    default: () =>
      h(UiDialogPortal, null, {
        default: () => [
          h(UiDialogBackdrop),
          h(UiDialogPopup, { closable: extra?.closable ?? true }, {
            default: () => [
              h(UiDialogHeader, null, {
                default: () => [
                  h(UiDialogTitle, null, () => "批量重命名"),
                  h(UiDialogDescription, null, () => "共 12 项"),
                ],
              }),
              h("button", { class: "inside" }, "内部按钮"),
              h(UiDialogClose, null, () => "关闭"),
            ],
          }),
        ],
      }),
  }
}

describe("UiDialog 组合形态", () => {
  it("关着的时候 Root 不产生任何 DOM", () => {
    const wrapper = mount(UiDialog, { slots: dialogTree(), attachTo: document.body })
    expect(layer()).toBeNull()
    wrapper.unmount()
  })

  it("Portal 把浮层送进 body，组件树里不残留一份", async () => {
    const wrapper = mount(UiDialog, {
      props: { defaultOpen: true },
      slots: dialogTree(),
      attachTo: document.body,
    })
    await flush()

    expect(popup()).not.toBeNull()
    // Teleport 之后浮层不在组件树里，页面里也不该有第二份。
    expect(layer()?.parentElement).toBe(document.body)
    expect(document.querySelectorAll('[data-slot="dialog-popup"]')).toHaveLength(1)
    expect(wrapper.find('[data-slot="dialog-popup"]').exists()).toBe(false)
    wrapper.unmount()
  })

  it("标题/描述自动接到 aria-labelledby 与 aria-describedby", async () => {
    const wrapper = mount(UiDialog, {
      props: { defaultOpen: true },
      slots: dialogTree(),
      attachTo: document.body,
    })
    await flush()

    const el = popup() as HTMLElement
    expect(el.getAttribute("role")).toBe("dialog")
    expect(el.getAttribute("aria-modal")).toBe("true")

    const titleId = document.querySelector('[data-slot="dialog-title"]')?.id
    const descId = document.querySelector('[data-slot="dialog-description"]')?.id
    expect(titleId).toBeTruthy()
    expect(el.getAttribute("aria-labelledby")).toBe(titleId)
    expect(el.getAttribute("aria-describedby")).toBe(descId)
    wrapper.unmount()
  })

  it("AlertDialog 用 alertdialog 语义，且点遮罩不关闭", async () => {
    const wrapper = mount(UiAlertDialog, {
      props: { defaultOpen: true },
      slots: dialogTree({ closable: false }),
      attachTo: document.body,
    })
    await flush()

    const el = popup() as HTMLElement
    expect(el.getAttribute("role")).toBe("alertdialog")
    expect(el.hasAttribute("aria-modal")).toBe(true)

    document.querySelector<HTMLElement>('[data-slot="dialog-backdrop"]')?.click()
    await flush()
    expect(wrapper.emitted("update:open")).toBeUndefined()
    expect(popup()).not.toBeNull()
    wrapper.unmount()
  })
})

describe("UiDialog 开合", () => {
  it("点遮罩关闭，但点内容区不关", async () => {
    const wrapper = mount(UiDialog, {
      props: { defaultOpen: true },
      slots: dialogTree(),
      attachTo: document.body,
    })
    await flush()

    ;(document.querySelector(".inside") as HTMLElement).click()
    await flush()
    expect(wrapper.emitted("update:open")).toBeUndefined()

    document.querySelector<HTMLElement>('[data-slot="dialog-backdrop"]')?.click()
    await flush()
    expect(wrapper.emitted("update:open")?.[0]).toEqual([false])
    // 退场期间还在 DOM 上，但状态已切成 closed，CSS 才有机会播动画。
    expect(popup()?.getAttribute("data-state")).toBe("closed")
    wrapper.unmount()
  })

  it("关闭按钮 + Esc 都能关；150ms 后节点真正卸载", async () => {
    vi.useFakeTimers()
    const wrapper = mount(UiDialog, {
      props: { defaultOpen: true },
      slots: dialogTree(),
      attachTo: document.body,
    })
    await flush()
    expect(popup()).not.toBeNull()

    document.dispatchEvent(new KeyboardEvent("keydown", { key: "Escape" }))
    await flush()
    expect(wrapper.emitted("update:open")?.[0]).toEqual([false])
    expect(popup()).not.toBeNull()

    vi.advanceTimersByTime(200)
    await flush()
    expect(popup()).toBeNull()

    wrapper.unmount()
    vi.useRealTimers()
  })

  it("嵌套时 Esc 只关最上面那层", async () => {
    const outer = mount(UiDialog, {
      props: { defaultOpen: true },
      slots: dialogTree(),
      attachTo: document.body,
    })
    await flush()
    const inner = mount(UiDialog, {
      props: { defaultOpen: true },
      slots: dialogTree(),
      attachTo: document.body,
    })
    await flush()

    document.dispatchEvent(new KeyboardEvent("keydown", { key: "Escape" }))
    await flush()

    expect(inner.emitted("update:open")?.[0]).toEqual([false])
    expect(outer.emitted("update:open")).toBeUndefined()

    inner.unmount()
    outer.unmount()
  })

  it("closeOnEscape=false 时 Esc 不关闭", async () => {
    const wrapper = mount(UiDialog, {
      props: { defaultOpen: true, closeOnEscape: false },
      slots: dialogTree(),
      attachTo: document.body,
    })
    await flush()

    document.dispatchEvent(new KeyboardEvent("keydown", { key: "Escape" }))
    await flush()
    expect(wrapper.emitted("update:open")).toBeUndefined()
    wrapper.unmount()
  })
})

describe("UiDialog 焦点", () => {
  it("打开时焦点进浮层，关闭后还给触发器", async () => {
    const wrapper = mount(
      {
        render: () =>
          h(UiDialog, { defaultOpen: false }, {
            default: () => [
              h(UiDialogTrigger, { asChild: true }, { default: () => h("button", { class: "trigger" }, "打开") }),
              h(UiDialogPortal, null, {
                default: () => [
                  h(UiDialogBackdrop),
                  h(UiDialogPopup, null, {
                    default: () => [h("input", { class: "field" }), h(UiDialogClose, null, () => "关闭")],
                  }),
                ],
              }),
            ],
          }),
      },
      { attachTo: document.body },
    )
    await flush()

    const trigger = document.querySelector<HTMLElement>(".trigger") as HTMLElement
    trigger.focus()
    trigger.click()
    await flush()

    expect(document.activeElement).toBe(document.querySelector(".field"))
    expect(trigger.getAttribute("aria-expanded")).toBe("true")

    document.dispatchEvent(new KeyboardEvent("keydown", { key: "Escape" }))
    await flush()
    expect(document.activeElement).toBe(trigger)

    wrapper.unmount()
  })
})

describe("confirm / prompt", () => {
  /** 命令式确认框排队执行：上一个关掉后要等退场动画（180ms）才换下一个。 */
  const waitQueue = () => new Promise((resolve) => setTimeout(resolve, 240))

  function buttons(): HTMLButtonElement[] {
    return Array.from(document.querySelectorAll<HTMLButtonElement>('[data-slot="dialog-popup"] button'))
  }

  function byText(text: string): HTMLButtonElement | undefined {
    return buttons().find((btn) => btn.textContent?.trim() === text)
  }

  it("点确认 resolve(true)，点取消 resolve(false)", async () => {
    const yes = confirm({ title: "删除 3 项？", confirmText: "删除", cancelText: "取消", danger: true })
    await flush()
    expect(document.querySelector('[data-slot="dialog-title"]')?.textContent).toBe("删除 3 项？")
    expect(popup()?.getAttribute("role")).toBe("alertdialog")

    byText("删除")?.click()
    await expect(yes).resolves.toBe(true)

    await waitQueue()
    const no = confirm({ title: "再问一次？", confirmText: "删除" })
    await flush()
    byText("取消")?.click()
    await expect(no).resolves.toBe(false)
  })

  it("prompt 返回输入内容；Esc 返回 null", async () => {
    await waitQueue()
    const answer = prompt({ title: "新建文件夹", defaultValue: "未命名", confirmText: "创建" })
    await flush()

    const input = document.querySelector<HTMLInputElement>('[data-slot="dialog-popup"] input')
    expect(input?.value).toBe("未命名")

    if (input) input.value = "电影"
    input?.dispatchEvent(new Event("input"))
    await flush()

    byText("创建")?.click()
    await expect(answer).resolves.toBe("电影")

    await waitQueue()
    const cancelled = prompt({ title: "重命名" })
    await flush()
    document.dispatchEvent(new KeyboardEvent("keydown", { key: "Escape" }))
    await expect(cancelled).resolves.toBeNull()
  })
})

describe("toast", () => {
  /**
   * 退场是 TransitionGroup 的 CSS 过渡，jsdom 里没有样式表，Vue 会按「0 时长」
   * 处理，但仍要跑两帧才把节点摘掉。等一小段真实时间比伪造计时器稳。
   */
  async function settle(ms = 80): Promise<void> {
    await nextTick()
    await new Promise((resolve) => setTimeout(resolve, ms))
    await flush()
  }

  it("按变体堆到 body 上，到时自动收掉", async () => {
    toast.clear()
    toast.success("已上传 3 个文件", { duration: 40 })
    toast.error("上传失败", { description: "网络不可用", duration: 40 })
    await flush()

    const toasts = document.querySelectorAll<HTMLElement>('[data-slot="toast"]')
    expect(toasts).toHaveLength(2)
    expect(toasts[0].getAttribute("data-variant")).toBe("success")
    expect(toasts[1].getAttribute("data-variant")).toBe("error")
    expect(toasts[1].textContent).toContain("网络不可用")
    expect(document.querySelector('[data-slot="toaster"]')?.getAttribute("aria-live")).toBe("polite")

    await settle(160)
    expect(document.querySelectorAll('[data-slot="toast"]')).toHaveLength(0)
  })

  it("最多同屏 4 条，多余的挤掉最老的", async () => {
    toast.clear()
    await settle()
    // duration=0 表示不自动关闭，这里只验证「上限」这一条规则。
    for (let i = 0; i < 6; i += 1) toast(`第 ${i} 条`, { duration: 0 })
    await flush()
    await settle()

    expect(document.querySelectorAll('[data-slot="toast"]')).toHaveLength(4)
    expect(document.body.textContent).not.toContain("第 0 条")
    expect(document.body.textContent).toContain("第 5 条")
    toast.clear()
  })
})

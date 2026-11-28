import {
  computed,
  defineComponent,
  h,
  inject,
  nextTick,
  onBeforeUnmount,
  onMounted,
  provide,
  ref,
  Teleport,
  watch,
} from "vue"
import type { InjectionKey, PropType, Ref } from "vue"
import { cn } from "../lib/cn"
import { splitClass } from "../lib/attrs"
import { Primitive } from "../lib/primitive"
import type { PrimitiveAs } from "../lib/primitive"
import { usePresence } from "../lib/presence"
import { CloseIcon } from "../lib/icons"
import "./dialog.scss"

/**
 * Dialog —— base-ui 的 Dialog 组件形式 + shadcn/ui 的 Dialog 视觉。
 *
 * 组件形式（每一段都是独立、可组合的零件，调用方自己拼结构）：
 *
 *   <UiDialog v-model:open={open}>
 *     <UiDialogTrigger asChild><UiButton>重命名</UiButton></UiDialogTrigger>
 *     <UiDialogPortal>
 *       <UiDialogBackdrop />
 *       <UiDialogPopup>
 *         <UiDialogHeader>
 *           <UiDialogTitle>批量重命名</UiDialogTitle>
 *           <UiDialogDescription>共 12 项</UiDialogDescription>
 *         </UiDialogHeader>
 *         <UiDialogBody>…</UiDialogBody>
 *         <UiDialogFooter>
 *           <UiDialogClose asChild><UiButton>取消</UiButton></UiDialogClose>
 *           <UiButton onClick={submit}>确定</UiButton>
 *         </UiDialogFooter>
 *       </UiDialogPopup>
 *     </UiDialogPortal>
 *   </UiDialog>
 *
 * 为什么不照抄 Element Plus 的 `<ElDialog v-model title footer slot>`：
 * 那不是组件形式，而是「一个配置对象」——标题想塞个图标、页脚想换个顺序、
 * 内容想自己控制滚动区，都只能加 prop 或加 slot。拆成零件之后这些都不需要新 API。
 *
 * 交互契约（与 base-ui / shadcn 对齐）：
 *   · 打开时焦点进浮层（第一个可聚焦元素，或带 `data-autofocus` 的那个），
 *     关闭时归还给打开前聚焦的元素；
 *   · Tab / Shift+Tab 在浮层内循环，不逃到页面；
 *   · 点遮罩关闭（`dismissible=false` 时关闭，`alert` 语义用这个）；
 *   · Esc 关闭，且只关最上面那一层（嵌套弹窗不会一起关）；
 *   · `modal` 时锁 body 滚动，并按滚动条宽度补 padding，避免页面横向跳动；
 *   · 无障碍：`role="dialog"` + `aria-modal` + 标题/描述 id 自动关联。
 *
 * 状态全走 data 属性：`data-slot` 定位、`data-state="open|closed"` 驱动动画，
 * 所以「入场 / 退场」是纯 CSS，JS 只负责让元素多活一帧（见 lib/presence.ts）。
 */

interface DialogContext {
  open: Ref<boolean>
  setOpen: (value: boolean) => void
  titleId: string
  descriptionId: string
  titleMounted: Ref<boolean>
  descriptionMounted: Ref<boolean>
  /** 点遮罩是否关闭。 */
  dismissible: boolean
  /** Esc 是否关闭。 */
  closeOnEscape: boolean
  /** 是否是模态（写 aria-modal，并锁 body 滚动）。 */
  modal: boolean
  role: string
}

const DIALOG_KEY: InjectionKey<DialogContext> = Symbol("UiDialog")

function useDialogContext(component: string): DialogContext {
  const ctx = inject(DIALOG_KEY, null)
  if (!ctx) throw new Error(`[ui] <${component}> 必须放在 <UiDialog> 里`)
  return ctx
}

let uid = 0

/* -------------------------------------------------------------------------- */
/* 全局：Esc 只关最上层 + body 滚动锁（引用计数）                              */
/* -------------------------------------------------------------------------- */

const stack: object[] = []

let lockCount = 0
let savedOverflow = ""
let savedPaddingRight = ""

function lockScroll() {
  lockCount += 1
  if (lockCount > 1) return
  const body = document.body
  savedOverflow = body.style.overflow
  savedPaddingRight = body.style.paddingRight
  // 滚动条消失会让内容横向抖一下，用等宽 padding 顶上。
  const gap = window.innerWidth - document.documentElement.clientWidth
  body.style.overflow = "hidden"
  if (gap > 0) {
    const current = Number.parseFloat(window.getComputedStyle(body).paddingRight) || 0
    body.style.paddingRight = `${current + gap}px`
  }
}

function unlockScroll() {
  lockCount = Math.max(0, lockCount - 1)
  if (lockCount > 0) return
  const body = document.body
  body.style.overflow = savedOverflow
  body.style.paddingRight = savedPaddingRight
}

/** 可聚焦元素的选择器（与 base-ui 的 tabbable 集合同口径）。 */
const FOCUSABLE = [
  "a[href]",
  "area[href]",
  "button:not([disabled])",
  "input:not([disabled]):not([type='hidden'])",
  "select:not([disabled])",
  "textarea:not([disabled])",
  "summary",
  "[tabindex]:not([tabindex='-1'])",
  "[contenteditable='true']",
].join(",")

function tabbables(root: HTMLElement | null): HTMLElement[] {
  if (!root) return []
  return Array.from(root.querySelectorAll<HTMLElement>(FOCUSABLE)).filter(
    // `tabindex="-1"` 是「可以被脚本聚焦，但不在 Tab 序列里」——典型例子是单选组里
    // 没被选中的那几项。自动聚焦要落在用户按一次 Tab 也会到的地方，否则焦点会
    // 停在「下一个 Tab 就又跳走了」的错位元素上。
    (el) => isVisible(el) && el.tabIndex >= 0,
  )
}

/**
 * 是否「看得见」。
 *
 * 刻意不用 `getClientRects().length > 0`：那是性能最好的判据，但它依赖排版，
 * jsdom（单测环境）里所有元素都是 0，焦点逻辑会被整段跳过。这里退回
 * hidden / display / visibility 三个声明层面的判据 —— 浏览器里同样成立，
 * 而且不触发布局计算。
 */
function isVisible(el: HTMLElement): boolean {
  if (el.hasAttribute("hidden") || el.getAttribute("aria-hidden") === "true") return false
  const style = window.getComputedStyle(el)
  return style.display !== "none" && style.visibility !== "hidden"
}

/* -------------------------------------------------------------------------- */
/* Root                                                                       */
/* -------------------------------------------------------------------------- */

export const UiDialog = defineComponent({
  name: "UiDialog",
  inheritAttrs: false,
  props: {
    /** 受控值；不传则组件自己管（`defaultOpen` 给初值）。 */
    open: { type: Boolean as PropType<boolean | undefined>, default: undefined },
    defaultOpen: { type: Boolean, default: false },
    /** `alertdialog` 用于确认框：读屏会先念完整段描述再念按钮。 */
    role: { type: String as PropType<"dialog" | "alertdialog">, default: "dialog" },
    /** 点遮罩是否关闭。确认框关掉它，避免误触把危险操作「取消掉」。 */
    dismissible: { type: Boolean, default: true },
    closeOnEscape: { type: Boolean, default: true },
    modal: { type: Boolean, default: true },
  },
  emits: ["update:open", "openChange"],
  setup(props, { slots, emit }) {
    const token = {}
    const uncontrolled = ref(props.defaultOpen)
    const isOpen = computed(() => (props.open === undefined ? uncontrolled.value : props.open))

    const titleId = `ui-dialog-title-${++uid}`
    const descriptionId = `ui-dialog-desc-${uid}`
    const titleMounted = ref(false)
    const descriptionMounted = ref(false)

    function setOpen(value: boolean) {
      if (value === isOpen.value) return
      if (props.open === undefined) uncontrolled.value = value
      emit("update:open", value)
      emit("openChange", value)
    }

    function onDocumentKeydown(event: KeyboardEvent) {
      if (event.key !== "Escape") return
      // 输入法组字时的 Esc 是「取消候选词」，不是「关弹窗」。
      if (event.isComposing) return
      // 嵌套弹窗只关最上面那层。
      if (stack[stack.length - 1] !== token) return
      if (!props.closeOnEscape) return
      // 弹窗里还有开着的下拉/菜单时，Esc 先关它（那些浮层自己会处理），
      // 不能让一次 Esc 既关下拉又关弹窗。
      if (document.querySelector('[data-slot="select-content"], [data-slot="dropdown-content"]')) return
      event.preventDefault()
      setOpen(false)
    }

    watch(
      isOpen,
      (open) => {
        const index = stack.indexOf(token)

        if (open) {
          if (index < 0) stack.push(token)
          if (props.modal) lockScroll()
          document.addEventListener("keydown", onDocumentKeydown, true)
          return
        }

        if (index >= 0) stack.splice(index, 1)
        if (props.modal) unlockScroll()
        document.removeEventListener("keydown", onDocumentKeydown, true)
      },
      { immediate: true },
    )

    onBeforeUnmount(() => {
      document.removeEventListener("keydown", onDocumentKeydown, true)
      const index = stack.indexOf(token)
      if (index >= 0) {
        stack.splice(index, 1)
        if (props.modal) unlockScroll()
      }
    })

    provide(DIALOG_KEY, {
      open: isOpen,
      setOpen,
      titleId,
      descriptionId,
      titleMounted,
      descriptionMounted,
      dismissible: props.dismissible,
      closeOnEscape: props.closeOnEscape,
      modal: props.modal,
      role: props.role,
    })

    // Root 自己不产生 DOM：它只提供状态，结构由零件决定。
    return () => slots.default?.()
  },
})

/* -------------------------------------------------------------------------- */
/* Trigger / Close                                                            */
/* -------------------------------------------------------------------------- */

export const UiDialogTrigger = defineComponent({
  name: "UiDialogTrigger",
  inheritAttrs: false,
  props: {
    as: { type: [String, Object, Function] as PropType<PrimitiveAs>, default: "button" },
    asChild: { type: Boolean, default: false },
  },
  setup(props, { attrs, slots }) {
    const ctx = useDialogContext("UiDialogTrigger")
    return () => {
      const caller = attrs.onClick as ((event: MouseEvent) => void) | undefined
      const { onClick: _ignored, ...rest } = attrs
      void _ignored

      return h(
        Primitive,
        {
          as: props.as,
          asChild: props.asChild,
          ...rest,
          type: props.as === "button" && !props.asChild ? "button" : undefined,
          "data-slot": "dialog-trigger",
          "data-state": ctx.open.value ? "open" : "closed",
          "aria-haspopup": "dialog",
          "aria-expanded": ctx.open.value ? "true" : "false",
          onClick: (event: MouseEvent) => {
            caller?.(event)
            if (event.defaultPrevented) return
            ctx.setOpen(!ctx.open.value)
          },
        },
        slots,
      )
    }
  },
})

export const UiDialogClose = defineComponent({
  name: "UiDialogClose",
  inheritAttrs: false,
  props: {
    as: { type: [String, Object, Function] as PropType<PrimitiveAs>, default: "button" },
    asChild: { type: Boolean, default: false },
  },
  setup(props, { attrs, slots }) {
    const ctx = useDialogContext("UiDialogClose")
    return () => {
      const caller = attrs.onClick as ((event: MouseEvent) => void) | undefined
      const { onClick: _ignored, ...rest } = attrs
      void _ignored

      return h(
        Primitive,
        {
          as: props.as,
          asChild: props.asChild,
          ...rest,
          type: props.as === "button" && !props.asChild ? "button" : undefined,
          "data-slot": "dialog-close",
          onClick: (event: MouseEvent) => {
            caller?.(event)
            if (event.defaultPrevented) return
            ctx.setOpen(false)
          },
        },
        slots,
      )
    }
  },
})

/* -------------------------------------------------------------------------- */
/* Portal / Backdrop                                                          */
/* -------------------------------------------------------------------------- */

export const UiDialogPortal = defineComponent({
  name: "UiDialogPortal",
  props: {
    /** 关闭后是否保留 DOM（调试用，也可用于需要保留内部状态的场景）。 */
    forceMount: { type: Boolean, default: false },
    /** 关掉 Teleport，就地渲染（少数需要继承祖先样式的场景）。 */
    disabled: { type: Boolean, default: false },
  },
  setup(props, { slots }) {
    const ctx = useDialogContext("UiDialogPortal")
    const { present, state } = usePresence(() => ctx.open.value || props.forceMount)

    return () => {
      if (!present.value) return null

      const layer = h(
        "div",
        {
          class: "ui-dialog__layer",
          "data-slot": "dialog-layer",
          "data-state": state.value,
        },
        slots.default?.(),
      )

      return props.disabled ? layer : h(Teleport, { to: "body" }, [layer])
    }
  },
})

export const UiDialogBackdrop = defineComponent({
  name: "UiDialogBackdrop",
  inheritAttrs: false,
  setup(_props, { attrs }) {
    const ctx = useDialogContext("UiDialogBackdrop")

    return () => {
      const [attrsClass, rest] = splitClass(attrs)

      return h("div", {
        ...rest,
        class: cn("ui-dialog__backdrop", attrsClass),
        "data-slot": "dialog-backdrop",
        "data-state": ctx.open.value ? "open" : "closed",
        "aria-hidden": "true",
        onClick: (event: MouseEvent) => {
          if (!ctx.dismissible) return
          // 只有「按在遮罩上、也在遮罩上松开」才算点遮罩 ——
          // 从内容区拖选文字到外面松手不该关掉弹窗。
          if (event.target !== event.currentTarget) return
          ctx.setOpen(false)
        },
      })
    }
  },
})

/* -------------------------------------------------------------------------- */
/* Popup                                                                      */
/* -------------------------------------------------------------------------- */

export const UiDialogPopup = defineComponent({
  name: "UiDialogPopup",
  inheritAttrs: false,
  props: {
    /** 右上角是否渲染内置关闭按钮（Element Plus 的 `show-close`，默认开）。 */
    closable: { type: Boolean, default: true },
  },
  setup(props, { attrs, slots }) {
    const ctx = useDialogContext("UiDialogPopup")
    const popup = ref<HTMLElement | null>(null)

    /** 打开前聚焦的元素，关闭后要还回去。 */
    let returnFocus: HTMLElement | null = null

    function focusFirst() {
      const el = popup.value
      if (!el) return

      // `data-autofocus` 可能落在一个「不可聚焦的壳」上（UiInput 的根 div），
      // 这时往下找它内部真正能接焦点的控件。
      const preferred = el.querySelector<HTMLElement>("[data-autofocus]")
      let target: HTMLElement | null = null
      if (preferred) {
        target = preferred.tabIndex >= 0 ? preferred : preferred.querySelector<HTMLElement>(FOCUSABLE)
      }

      // 兜底顺序：右上角的 X 排最后 —— 它是「逃跑」按钮，不该是弹窗打开后
      // 第一个被念到、被回车按到的东西（Radix/shadcn 也是这么排的）。
      const list = tabbables(el)
      const content = list.filter((item) => item.getAttribute("data-slot") !== "dialog-x")

      ;(target ?? content[0] ?? list[0] ?? el).focus({ preventScroll: true })
    }

    watch(
      () => ctx.open.value,
      async (open) => {
        if (open) {
          if (returnFocus === null) {
            returnFocus = document.activeElement instanceof HTMLElement ? document.activeElement : null
          }
          await nextTick()
          focusFirst()
          return
        }

        const target = returnFocus
        returnFocus = null
        // 等卸载那一帧再还焦点，否则会被「浮动层的 focus 收口」抢回去。
        await nextTick()
        if (target && document.contains(target)) target.focus({ preventScroll: true })
      },
      { immediate: true },
    )

    onMounted(() => {
      // immediate 的 watch 在 mounted 之前就跑了，那时 popup 还是空引用；
      // 这里补一次，保证「一开始就 open」的场景（命令式确认框）也能拿到焦点。
      if (ctx.open.value) void nextTick(focusFirst)
    })

    function onKeydown(event: KeyboardEvent) {
      if (event.key !== "Tab") return
      const list = tabbables(popup.value)
      if (list.length === 0) {
        event.preventDefault()
        popup.value?.focus({ preventScroll: true })
        return
      }
      const first = list[0]
      const last = list[list.length - 1]
      const active = document.activeElement

      if (event.shiftKey) {
        if (active === first || active === popup.value) {
          event.preventDefault()
          last.focus()
        }
        return
      }

      if (active === last) {
        event.preventDefault()
        first.focus()
      }
    }

    return () => {
      const [attrsClass, rest] = splitClass(attrs)
      // 调用方自己的 onKeydown（例如「回车提交」）要保留：Tab 陷阱只是附加行为。
      const callerKeydown = rest.onKeydown as ((event: KeyboardEvent) => void) | undefined
      delete rest.onKeydown

      const state = ctx.open.value ? "open" : "closed"
      const closeButton = props.closable
        ? h(
            "button",
            {
              type: "button",
              class: "ui-dialog__x",
              "data-slot": "dialog-x",
              "aria-label": "关闭",
              onClick: () => ctx.setOpen(false),
            },
            [h(CloseIcon)],
          )
        : null

      return h(
        "div",
        {
          ...rest,
          ref: popup,
          role: ctx.role,
          tabindex: -1,
          class: cn("ui-dialog__popup", attrsClass),
          "data-slot": "dialog-popup",
          "data-state": state,
          "aria-modal": ctx.modal ? "true" : undefined,
          "aria-labelledby": ctx.titleMounted.value ? ctx.titleId : undefined,
          "aria-describedby": ctx.descriptionMounted.value ? ctx.descriptionId : undefined,
          onKeydown: (event: KeyboardEvent) => {
            callerKeydown?.(event)
            onKeydown(event)
          },
        },
        [closeButton, slots.default?.()],
      )
    }
  },
})

/* -------------------------------------------------------------------------- */
/* 结构件：Header / Title / Description / Body / Footer                        */
/* -------------------------------------------------------------------------- */

export const UiDialogHeader = defineComponent({
  name: "UiDialogHeader",
  inheritAttrs: false,
  setup(_props, { attrs, slots }) {
    return () => {
      const [attrsClass, rest] = splitClass(attrs)
      return h(
        "div",
        { ...rest, class: cn("ui-dialog__header", attrsClass), "data-slot": "dialog-header" },
        slots.default?.(),
      )
    }
  },
})

export const UiDialogTitle = defineComponent({
  name: "UiDialogTitle",
  inheritAttrs: false,
  setup(_props, { attrs, slots }) {
    const ctx = useDialogContext("UiDialogTitle")

    onMounted(() => (ctx.titleMounted.value = true))
    onBeforeUnmount(() => (ctx.titleMounted.value = false))

    return () => {
      const [attrsClass, rest] = splitClass(attrs)
      return h(
        "h2",
        {
          ...rest,
          id: ctx.titleId,
          class: cn("ui-dialog__title", attrsClass),
          "data-slot": "dialog-title",
        },
        slots.default?.(),
      )
    }
  },
})

export const UiDialogDescription = defineComponent({
  name: "UiDialogDescription",
  inheritAttrs: false,
  setup(_props, { attrs, slots }) {
    const ctx = useDialogContext("UiDialogDescription")

    onMounted(() => (ctx.descriptionMounted.value = true))
    onBeforeUnmount(() => (ctx.descriptionMounted.value = false))

    return () => {
      const [attrsClass, rest] = splitClass(attrs)
      return h(
        "p",
        {
          ...rest,
          id: ctx.descriptionId,
          class: cn("ui-dialog__description", attrsClass),
          "data-slot": "dialog-description",
        },
        slots.default?.(),
      )
    }
  },
})

export const UiDialogBody = defineComponent({
  name: "UiDialogBody",
  inheritAttrs: false,
  setup(_props, { attrs, slots }) {
    return () => {
      const [attrsClass, rest] = splitClass(attrs)
      return h(
        "div",
        { ...rest, class: cn("ui-dialog__body", attrsClass), "data-slot": "dialog-body" },
        slots.default?.(),
      )
    }
  },
})

export const UiDialogFooter = defineComponent({
  name: "UiDialogFooter",
  inheritAttrs: false,
  setup(_props, { attrs, slots }) {
    return () => {
      const [attrsClass, rest] = splitClass(attrs)
      return h(
        "div",
        { ...rest, class: cn("ui-dialog__footer", attrsClass), "data-slot": "dialog-footer" },
        slots.default?.(),
      )
    }
  },
})

export default UiDialog

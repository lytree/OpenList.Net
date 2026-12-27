import { defineComponent, h, inject, nextTick, onBeforeUnmount, provide, ref, Teleport, watch } from "vue"
import type { InjectionKey, PropType } from "vue"
import { cn } from "../lib/cn"
import { splitClass } from "../lib/attrs"
import { useFloating } from "../lib/floating"
import type { FloatingPlacement } from "../lib/floating"
import "./dropdown.scss"

/**
 * Dropdown —— base-ui 的 Menu 形态：触发器 + 菜单 + 菜单项三段式，
 * 视觉取 shadcn/ui 的 DropdownMenu（1px 描边 + 6px 圆角 + 4px 内边距 + 8px 项内边距）。
 *
 * 与 Element Plus 的关系是「同名同 props」：
 *
 *   <UiDropdown trigger="click" onCommand={(cmd) => run(cmd)}
 *     v-slots={{
 *       default: () => <UiButton>更多</UiButton>,
 *       dropdown: () => (
 *         <UiDropdownMenu>
 *           <UiDropdownItem command="new-file">新建文件</UiDropdownItem>
 *         </UiDropdownMenu>
 *       ),
 *     }} />
 *
 * 于是迁移只是换 import；但内部完全是自己的实现：
 *   · 浮层 Teleport 到 body + fixed 定位（不会被表格的滚动容器裁掉）；
 *   · 键盘：↑/↓ 循环、Home/End、Esc 关闭并把焦点还给触发器；
 *   · 语义：`role="menu"` / `role="menuitem"`，触发器 `aria-haspopup` + `aria-expanded`；
 *   · 状态：`data-state="open|closed"`，菜单项 `data-divided` / `data-disabled`。
 */

interface DropdownContext {
  close: () => void
  select: (command?: string | number | object) => void
}

const DROPDOWN_KEY: InjectionKey<DropdownContext> = Symbol("UiDropdown")

let uid = 0

export const UiDropdown = defineComponent({
  name: "UiDropdown",
  inheritAttrs: false,
  props: {
    /** 触发方式；EP 的默认值是 hover，这里沿用，但项目里基本都是显式 click。 */
    trigger: { type: String as PropType<"click" | "hover" | "contextmenu">, default: "click" },
    placement: { type: String as PropType<FloatingPlacement>, default: "bottom-end" },
    offset: { type: Number, default: 6 },
    disabled: { type: Boolean, default: false },
    /** 点菜单项后是否关闭（EP 的 hide-on-click，默认开）。 */
    hideOnClick: { type: Boolean, default: true },
    /** hover 触发的展开延迟。 */
    showTimeout: { type: Number, default: 120 },
    hideTimeout: { type: Number, default: 180 },
  },
  emits: ["command", "visible-change"],
  setup(props, { attrs, slots, emit }) {
    const open = ref(false)
    const reference = ref<HTMLElement | null>(null)
    const floating = ref<HTMLElement | null>(null)
    const menuId = `ui-menu-${++uid}`

    const { style, resolvedPlacement, layer } = useFloating({
      open,
      reference,
      floating,
      placement: () => props.placement,
      offset: () => props.offset,
    })

    let timer: ReturnType<typeof setTimeout> | undefined

    function cancel() {
      if (timer !== undefined) {
        clearTimeout(timer)
        timer = undefined
      }
    }

    function setOpen(value: boolean) {
      if (props.disabled || open.value === value) return
      open.value = value
      emit("visible-change", value)
    }

    function openMenu() {
      cancel()
      setOpen(true)
    }

    function close(restoreFocus = false) {
      cancel()
      if (!open.value) return
      open.value = false
      emit("visible-change", false)
      if (restoreFocus) {
        // 焦点回到触发器里的第一个可聚焦元素（通常就是那颗按钮）
        const trigger = reference.value?.querySelector<HTMLElement>("button, a[href], [tabindex]")
        trigger?.focus({ preventScroll: true })
      }
    }

    function select(command?: string | number | object) {
      emit("command", command)
      if (props.hideOnClick) close(true)
    }

    provide(DROPDOWN_KEY, { close: () => close(true), select })

    function onDocumentPointerDown(event: PointerEvent) {
      const target = event.target as Node | null
      if (!target) return
      if (reference.value?.contains(target) || floating.value?.contains(target)) return
      close()
    }

    function onDocumentKeydown(event: KeyboardEvent) {
      if (event.key === "Escape") close(true)
    }

    watch(open, async (value) => {
      if (value) {
        document.addEventListener("pointerdown", onDocumentPointerDown, true)
        document.addEventListener("keydown", onDocumentKeydown)
        await nextTick()
        const first = floating.value?.querySelector<HTMLElement>(
          '[role="menuitem"]:not([data-disabled="true"])',
        )
        first?.focus({ preventScroll: true })
      } else {
        document.removeEventListener("pointerdown", onDocumentPointerDown, true)
        document.removeEventListener("keydown", onDocumentKeydown)
      }
    })

    onBeforeUnmount(() => {
      cancel()
      document.removeEventListener("pointerdown", onDocumentPointerDown, true)
      document.removeEventListener("keydown", onDocumentKeydown)
    })

    /**
     * 注意：这个处理器挂在**捕获阶段**（见下面的 `onClickCapture`）。
     *
     * 表格行、手机列表行里的「更多」按钮都要 `event.stopPropagation()` 阻止
     * 冒泡到「点整行 = 打开文件」—— 如果监听冒泡阶段，这次点击永远到不了这里，
     * 菜单就打不开。捕获阶段从外向内，先于子节点的 stopPropagation。
     */
    function onClick(event: MouseEvent) {
      if (props.disabled) return
      // 点菜单内部（理论上不会冒泡到这里，菜单在 body 下）也按「不处理」对待
      if (floating.value?.contains(event.target as Node)) return
      if (open.value) close(true)
      else openMenu()
    }

    function onMouseenter() {
      if (props.trigger !== "hover" || props.disabled) return
      cancel()
      timer = setTimeout(openMenu, props.showTimeout)
    }

    function onMouseleave() {
      if (props.trigger !== "hover") return
      cancel()
      timer = setTimeout(() => close(), props.hideTimeout)
    }

    return () => {
      const [attrsClass, rest] = splitClass(attrs)
      const style_ = rest.style
      delete rest.style

      const content = open.value
        ? h(Teleport, { to: "body" }, [
            h(
              "div",
              {
                ref: floating,
                class: "ui-dropdown__content",
                style: style.value,
                id: menuId,
                "data-slot": "dropdown-content",
                "data-placement": resolvedPlacement.value,
                "data-layer": layer.value,
                "data-state": "open",
              },
              slots.dropdown?.(),
            ),
          ])
        : null

      return h(
        "span",
        {
          ...rest,
          ref: reference,
          class: cn("ui-dropdown", attrsClass),
          style: style_,
          "data-slot": "dropdown",
          "data-state": open.value ? "open" : "closed",
          "aria-haspopup": "menu",
          "aria-expanded": open.value ? "true" : "false",
          "aria-controls": open.value ? menuId : undefined,
          onClickCapture: onClick,
          onMouseenter,
          onMouseleave,
          onContextmenu: props.trigger === "contextmenu" ? (e: MouseEvent) => { e.preventDefault(); openMenu() } : undefined,
        },
        [slots.default?.(), content],
      )
    }
  },
})

export const UiDropdownMenu = defineComponent({
  name: "UiDropdownMenu",
  inheritAttrs: false,
  setup(_props, { attrs, slots }) {
    const ctx = inject(DROPDOWN_KEY, null)
    const menu = ref<HTMLElement | null>(null)

    function items(): HTMLElement[] {
      return Array.from(
        menu.value?.querySelectorAll<HTMLElement>('[role="menuitem"]:not([data-disabled="true"])') ?? [],
      )
    }

    function onKeydown(event: KeyboardEvent) {
      const list = items()
      if (list.length === 0) return
      const index = list.indexOf(document.activeElement as HTMLElement)

      switch (event.key) {
        case "ArrowDown":
          event.preventDefault()
          list[(index + 1) % list.length]?.focus()
          break
        case "ArrowUp":
          event.preventDefault()
          list[(index - 1 + list.length) % list.length]?.focus()
          break
        case "Home":
          event.preventDefault()
          list[0]?.focus()
          break
        case "End":
          event.preventDefault()
          list[list.length - 1]?.focus()
          break
        case "Tab":
          // 菜单是「一次选择就结束」的浮层，Tab 离开即收起（base-ui 同行为）
          ctx?.close()
          break
        default:
          break
      }
    }

    return () => {
      const [attrsClass, rest] = splitClass(attrs)
      return h(
        "div",
        {
          ...rest,
          ref: menu,
          role: "menu",
          class: cn("ui-dropdown__menu", attrsClass),
          "data-slot": "dropdown-menu",
          onKeydown,
        },
        slots.default?.(),
      )
    }
  },
})

export const UiDropdownItem = defineComponent({
  name: "UiDropdownItem",
  inheritAttrs: false,
  props: {
    /** 选中后随 `command` 事件抛给父组件；EP 同语义。 */
    command: { type: [String, Number, Object] as PropType<string | number | object>, default: undefined },
    disabled: { type: Boolean, default: false },
    /** 上方加一条分隔线（EP 的 divided）。 */
    divided: { type: Boolean, default: false },
  },
  setup(props, { attrs, slots }) {
    const ctx = inject(DROPDOWN_KEY, null)
    return () => {
      const [attrsClass, rest] = splitClass(attrs)
      return h(
        "button",
        {
          ...rest,
          type: "button",
          role: "menuitem",
          tabindex: -1,
          class: cn("ui-dropdown__item", attrsClass),
          "data-slot": "dropdown-item",
          "data-divided": props.divided ? "true" : undefined,
          "data-disabled": props.disabled ? "true" : undefined,
          disabled: props.disabled,
          onClick: (event: MouseEvent) => {
            event.stopPropagation()
            if (props.disabled) return
            ctx?.select(props.command)
          },
        },
        slots.default?.(),
      )
    }
  },
})

export default UiDropdown

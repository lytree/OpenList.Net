import { cloneVNode, computed, defineComponent, h, nextTick, onBeforeUnmount, ref, Teleport, watch } from "vue"
import type { PropType, VNode } from "vue"
import { cn } from "../lib/cn"
import { splitClass } from "../lib/attrs"
import { useFloating } from "../lib/floating"
import { CheckIcon, ChevronDownIcon } from "../lib/icons"
import "./select.scss"

/**
 * Select —— base-ui 的 Select（触发器 + listbox）+ shadcn/ui 的 Select 视觉。
 *
 * 与 Element Plus 保持同一套调用方式，所以迁移只换 import：
 *
 *   <UiSelect modelValue={size} size="small" onUpdate:modelValue={(v) => (size = Number(v))}>
 *     {PAGE_SIZES.map((n) => <UiSelectOption key={n} label={`${n} 条/页`} value={n} />)}
 *   </UiSelect>
 *
 * 实现上有三处刻意的选择：
 *
 *   1. **选项从插槽的 vnode 里收集，而不是靠子组件注册**。
 *      注册要等子组件 setup/mount，触发器第一次渲染时拿不到当前值的文案，
 *      会先闪一下 placeholder；而且「浮层关闭时子组件不挂载」会让文案丢档。
 *      这里在渲染时读一次 `slots.default()`，直接从 vnode props 里取 value/label，
 *      文案从一开始就正确，浮层也就可以放心用 v-if。
 *
 *   2. **焦点始终留在触发器上**，用 `aria-activedescendant` 指向高亮项。
 *      这是 WAI-ARIA combobox 的标准做法：焦点不跳进浮层，读屏也能一直播报
 *      「第几项、共几项」。Tab 离开即关闭并回到原位。
 *
 *   3. **浮层 Teleport 到 body + fixed 定位**（与 Dropdown 共用 useFloating），
 *      不会被对话框的 `overflow` 或表格滚动容器裁掉，宽度至少与触发器相同。
 */

/** 从插槽 vnode 里收集到的选项（渲染浮层时直接用这份顺序）。 */
interface CollectedOption {
  vnode: VNode
  value: unknown
  label: string
  disabled: boolean
}

/** 取 vnode 的纯文本子节点（`<UiSelectOption>20 条/页</UiSelectOption>` 这种写法）。 */
function textOfVNode(vnode: VNode): string {
  const children = vnode.children
  if (typeof children === "string") return children
  if (Array.isArray(children)) {
    return children.map((child) => (typeof child === "string" ? child : "")).join("")
  }
  return ""
}

function valueEquals(a: unknown, b: unknown): boolean {
  if (a === b) return true
  if (a === null || a === undefined || b === null || b === undefined) return false
  // 页码/条数是数字，表单里是字符串 —— 用字符串口径比较，避免 20 与 "20" 互不认。
  return String(a) === String(b)
}

export type SelectSize = "xs" | "sm" | "md" | "lg"
/** Element Plus 的尺寸写法。 */
export type LegacySelectSize = "small" | "default" | "large"

export function resolveSelectSize(size: SelectSize | LegacySelectSize | undefined): SelectSize {
  switch (size) {
    case "xs":
      return "xs"
    case "small":
    case "sm":
      return "sm"
    case "large":
    case "lg":
      return "lg"
    case "default":
    case "md":
      return "md"
    default:
      return "sm"
  }
}

let uid = 0

export const UiSelect = defineComponent({
  name: "UiSelect",
  inheritAttrs: false,
  props: {
    // 不用 `default: undefined`：那会把推导出来的类型收窄成 undefined
    modelValue: {
      type: [String, Number, Boolean, Object] as PropType<string | number | boolean | object | null | undefined>,
    },
    placeholder: { type: String, default: "请选择" },
    disabled: { type: Boolean, default: false },
    size: { type: String as PropType<SelectSize | LegacySelectSize>, default: undefined },
    /** 空值时显示的文案（EP 的 no-data-text 语义，这里只在没有选项时用）。 */
    emptyText: { type: String, default: "无选项" },
  },
  emits: ["update:modelValue", "change", "visible-change"],
  setup(props, { attrs, slots, emit }) {
    const open = ref(false)
    const highlighted = ref(-1)
    const listId = `ui-select-${++uid}`
    const trigger = ref<HTMLButtonElement | null>(null)
    const floating = ref<HTMLElement | null>(null)

    const { style, resolvedPlacement, layer } = useFloating({
      open,
      reference: trigger,
      floating,
      placement: () => "bottom-start",
      offset: () => 4,
      matchWidth: () => true,
    })

    /** 每次渲染收集一次；浮层与触发器文案共用，保证两边看到的是同一份选项。 */
    let options: CollectedOption[] = []

    function collect(): CollectedOption[] {
      const out: CollectedOption[] = []
      const walk = (vnodes: VNode[]) => {
        for (const vnode of vnodes) {
          // 插槽里 `{list.map(…)}` 有时会原样保留成嵌套数组（没被 Vue 折成 Fragment）
          if (Array.isArray(vnode)) {
            walk(vnode as unknown as VNode[])
            continue
          }
          if (!vnode || typeof vnode !== "object") continue
          if (vnode.type === UiSelectOption) {
            const p = (vnode.props ?? {}) as Record<string, unknown>
            const label = p.label !== undefined && p.label !== null ? String(p.label) : textOfVNode(vnode)
            out.push({
              vnode,
              value: p.value,
              label: label || String(p.value ?? ""),
              disabled: p.disabled === "" || p.disabled === true,
            })
            continue
          }
          // 片段（`<>{list.map(…)}</>`）与数组子节点要拆开看，否则整段选项会漏掉。
          if (Array.isArray(vnode.children)) walk(vnode.children as VNode[])
        }
      }
      walk(slots.default?.() ?? [])
      options = out
      return out
    }

    // 刻意不用 computed：options 是「本次渲染收集到的结果」，不是响应式状态。
    // 写成 computed 会因为依赖不到它而缓存住旧文案（例如归档里的文件列表变了）。
    function indexOfValue(value: unknown): number {
      return options.findIndex((opt) => valueEquals(opt.value, value))
    }

    const size = computed(() => resolveSelectSize(props.size))

    function emitVisible(value: boolean) {
      emit("visible-change", value)
    }

    function openMenu(focusIndex?: number) {
      if (props.disabled || open.value) return
      collect()
      const target = focusIndex ?? (indexOfValue(props.modelValue) >= 0 ? indexOfValue(props.modelValue) : firstEnabled())
      highlighted.value = target
      open.value = true
      emitVisible(true)
      void nextTick(() => scrollToHighlighted())
    }

    function close(restoreFocus = false) {
      if (!open.value) return
      open.value = false
      highlighted.value = -1
      emitVisible(false)
      if (restoreFocus) trigger.value?.focus({ preventScroll: true })
    }

    function firstEnabled(): number {
      return options.findIndex((opt) => !opt.disabled)
    }

    function lastEnabled(): number {
      for (let i = options.length - 1; i >= 0; i -= 1) if (!options[i].disabled) return i
      return -1
    }

    /** 从当前高亮项往前后找下一个可用项，到头回绕（与原生 select、base-ui 一致）。 */
    function move(step: 1 | -1) {
      if (options.length === 0) return
      let index = highlighted.value
      for (let guard = 0; guard < options.length; guard += 1) {
        index = (index + step + options.length) % options.length
        if (!options[index].disabled) {
          highlighted.value = index
          scrollToHighlighted()
          return
        }
      }
    }

    function scrollToHighlighted() {
      const el = floating.value?.querySelector<HTMLElement>(`[data-index="${highlighted.value}"]`)
      // jsdom 没有实现 scrollIntoView，测试环境里跳过（浏览器里必有）
      if (el && typeof el.scrollIntoView === "function") el.scrollIntoView({ block: "nearest" })
    }

    function choose(index: number) {
      const opt = options[index]
      if (!opt || opt.disabled) return
      emit("update:modelValue", opt.value)
      emit("change", opt.value)
      close(true)
    }

    function chooseHighlighted() {
      if (highlighted.value >= 0) choose(highlighted.value)
    }

    function toggle() {
      if (props.disabled) return
      if (open.value) close(true)
      else openMenu()
    }

    /** 输入首字母跳项：列表长了以后，键盘用户不用一路按 ↓。 */
    let typeahead = ""
    let typeTimer: ReturnType<typeof setTimeout> | undefined

    function onTypeahead(char: string) {
      if (typeTimer) clearTimeout(typeTimer)
      typeahead += char.toLowerCase()
      typeTimer = setTimeout(() => (typeahead = ""), 500)

      const start = highlighted.value >= 0 ? highlighted.value : -1
      for (let offset = 1; offset <= options.length; offset += 1) {
        const index = (start + offset + options.length) % options.length
        const opt = options[index]
        if (!opt.disabled && opt.label.toLowerCase().startsWith(typeahead)) {
          highlighted.value = index
          scrollToHighlighted()
          return
        }
      }
    }

    function onKeydown(event: KeyboardEvent) {
      if (props.disabled) return

      switch (event.key) {
        case "ArrowDown":
          event.preventDefault()
          if (!open.value) openMenu()
          else move(1)
          break
        case "ArrowUp":
          event.preventDefault()
          if (!open.value) openMenu()
          else move(-1)
          break
        case "Home":
          if (!open.value) return
          event.preventDefault()
          highlighted.value = firstEnabled()
          scrollToHighlighted()
          break
        case "End":
          if (!open.value) return
          event.preventDefault()
          highlighted.value = lastEnabled()
          scrollToHighlighted()
          break
        case "Enter":
        case " ":
          // 阻止按钮的默认 click：否则同一次按键既 open 又 toggle，菜单会开了立刻关。
          event.preventDefault()
          if (open.value) chooseHighlighted()
          else openMenu()
          break
        case "Escape":
          if (!open.value) return
          event.preventDefault()
          close(true)
          break
        case "Tab":
          close()
          break
        default:
          if (event.key.length === 1 && !event.metaKey && !event.ctrlKey && !event.altKey) onTypeahead(event.key)
          break
      }
    }

    function onDocumentPointerDown(event: PointerEvent) {
      const target = event.target as Node | null
      if (!target) return
      if (trigger.value?.contains(target) || floating.value?.contains(target)) return
      close()
    }

    function onDocumentKeydown(event: KeyboardEvent) {
      if (event.key === "Escape") close(true)
    }

    watch(open, (value) => {
      if (value) {
        document.addEventListener("pointerdown", onDocumentPointerDown, true)
        document.addEventListener("keydown", onDocumentKeydown)
      } else {
        document.removeEventListener("pointerdown", onDocumentPointerDown, true)
        document.removeEventListener("keydown", onDocumentKeydown)
      }
    })

    onBeforeUnmount(() => {
      if (typeTimer) clearTimeout(typeTimer)
      document.removeEventListener("pointerdown", onDocumentPointerDown, true)
      document.removeEventListener("keydown", onDocumentKeydown)
    })

    return () => {
      const [attrsClass, rest] = splitClass(attrs)
      const callerStyle = rest.style
      delete rest.style
      // aria-label 属于触发器（combobox 本身），留在外层 div 上没有意义
      const ariaLabel = rest["aria-label"]
      delete rest["aria-label"]

      const list = collect()
      const selectedValueIndex = list.findIndex((opt) => valueEquals(opt.value, props.modelValue))
      const selectedLabel = selectedValueIndex >= 0 ? list[selectedValueIndex].label : ""

      const content = open.value
        ? h(Teleport, { to: "body" }, [
            h(
              "div",
              {
                ref: floating,
                id: listId,
                role: "listbox",
                class: "ui-select__content",
                style: style.value,
                "data-slot": "select-content",
                "data-placement": resolvedPlacement.value,
                "data-layer": layer.value,
                "aria-label": undefined,
              },
              list.length === 0
                ? [h("div", { class: "ui-select__empty" }, props.emptyText)]
                : list.map((opt, index) =>
                    cloneVNode(opt.vnode, {
                      id: `${listId}-opt-${index}`,
                      index,
                      selected: valueEquals(opt.value, props.modelValue),
                      highlighted: highlighted.value === index,
                      onChoose: () => choose(index),
                      onHighlight: () => (highlighted.value = index),
                    }),
                  ),
            ),
          ])
        : null

      return h(
        "div",
        {
          ...rest,
          class: cn("ui-select", `ui-select--${size.value}`, attrsClass),
          style: callerStyle,
          "data-slot": "select",
          "data-state": open.value ? "open" : "closed",
          "data-disabled": props.disabled ? "true" : undefined,
        },
        [
          h(
            "button",
            {
              ref: trigger,
              type: "button",
              class: "ui-select__trigger",
              role: "combobox",
              "aria-haspopup": "listbox",
              "aria-expanded": open.value ? "true" : "false",
              "aria-controls": open.value ? listId : undefined,
              "aria-activedescendant":
                open.value && highlighted.value >= 0 ? `${listId}-opt-${highlighted.value}` : undefined,
              "aria-label": ariaLabel as string | undefined,
              disabled: props.disabled,
              onClick: toggle,
              onKeydown,
            },
            [
              h(
                "span",
                {
                  class: cn("ui-select__value", !selectedLabel && "is-placeholder"),
                  "data-slot": "select-value",
                },
                selectedLabel || props.placeholder,
              ),
              h("span", { class: "ui-select__chevron", "aria-hidden": "true" }, [h(ChevronDownIcon)]),
            ],
          ),
          content,
        ],
      )
    }
  },
})

export const UiSelectOption = defineComponent({
  name: "UiSelectOption",
  inheritAttrs: false,
  props: {
    value: { type: [String, Number, Boolean, Object] as PropType<unknown>, required: true },
    /** 触发器上显示、以及键盘首字母匹配用的文案；不写则取默认插槽的文本。 */
    label: { type: String, default: undefined },
    disabled: { type: Boolean, default: false },
    /* ---- 以下由 UiSelect 通过 cloneVNode 注入，调用方不用写 ---- */
    index: { type: Number, default: -1 },
    selected: { type: Boolean, default: false },
    highlighted: { type: Boolean, default: false },
    onChoose: { type: Function as PropType<() => void>, default: undefined },
    onHighlight: { type: Function as PropType<() => void>, default: undefined },
  },
  setup(props, { attrs, slots }) {
    return () => {
      const [attrsClass, rest] = splitClass(attrs)

      return h(
        "div",
        {
          ...rest,
          role: "option",
          "aria-selected": props.selected ? "true" : "false",
          "aria-disabled": props.disabled ? "true" : undefined,
          class: cn("ui-select__option", attrsClass),
          "data-slot": "select-option",
          "data-index": props.index >= 0 ? String(props.index) : undefined,
          "data-state": props.selected ? "checked" : "unchecked",
          "data-highlighted": props.highlighted ? "true" : undefined,
          "data-disabled": props.disabled ? "true" : undefined,
          onMousemove: () => {
            if (!props.disabled) props.onHighlight?.()
          },
          onClick: (event: MouseEvent) => {
            event.stopPropagation()
            if (props.disabled) return
            props.onChoose?.()
          },
        },
        [
          h("span", { class: "ui-select__check", "aria-hidden": "true" }, [
            props.selected ? h(CheckIcon) : null,
          ]),
          // 兜底：只给了 label 没给插槽时，仍然渲染出文字
          h("span", { class: "ui-select__option-label" }, slots.default ? slots.default() : props.label),
        ],
      )
    }
  },
})

export default UiSelect

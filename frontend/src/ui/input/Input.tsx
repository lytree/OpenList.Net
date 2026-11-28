import { computed, defineComponent, h, ref } from "vue"
import type { Component, PropType, VNode } from "vue"
import { cn } from "../lib/cn"
import { splitClass } from "../lib/attrs"
import { CloseIcon, EyeIcon, EyeOffIcon } from "../lib/icons"
import "./input.scss"

/**
 * Input —— shadcn/ui 的 Input 视觉 + base-ui 的形态，兼容 Element Plus 的用法。
 *
 * 形态要点：
 *   · 根元素是一个「壳」（`.ui-input`），原生 `<input>` / `<textarea>` 在壳里 ——
 *     这样前缀图标、清除按钮、密码可见切换都能摆在输入框内部，而不必叠绝对定位；
 *   · `class` / `style` 落在**壳**上（EP 同语义，`.ol-files-search { width: 160px }`
 *     这类页面级规则不用改），其余属性（`autocomplete` / `aria-*` / 事件）落在
 *     **原生控件**上 —— 它们本来就该属于那里；
 *   · 状态走 `data-focus` / `data-disabled` / `data-size`，样式与 e2e 都靠它。
 *
 *   <UiInput v-model={kw} size="sm" placeholder="在当前目录筛选" clearable />
 *   <UiInput v-model={pwd} type="password" showPassword />
 *   <UiInput v-model={text} type="textarea" :rows="4" />
 */

export type InputSize = "sm" | "md" | "lg"
/** Element Plus 的尺寸写法。 */
export type LegacyInputSize = "small" | "default" | "large"

/** 尺寸归一：EP 的 small/default/large ↔ 自研的 sm/md/lg。 */
export function resolveInputSize(size: InputSize | LegacyInputSize | undefined): InputSize {
  switch (size) {
    case "small":
      return "sm"
    case "large":
      return "lg"
    case "default":
      return "md"
    case "sm":
    case "md":
    case "lg":
      return size
    default:
      return "sm"
  }
}

/**
 * 属于**原生控件**的属性：这些落到壳上毫无意义（浏览器只认控件上的），
 * 所以显式挑出来转发。其余属性（`data-*`、`title`、`role`…）留在壳上。
 */
const NATIVE_ATTRS = new Set([
  "autocomplete",
  "autocapitalize",
  "autocorrect",
  "spellcheck",
  "inputmode",
  "enterkeyhint",
  "maxlength",
  "minlength",
  "min",
  "max",
  "step",
  "pattern",
  "name",
  "id",
  "tabindex",
  "required",
  "autofocus",
  "aria-label",
  "aria-labelledby",
  "aria-describedby",
  "aria-invalid",
])

export const UiInput = defineComponent({
  name: "UiInput",
  inheritAttrs: false,
  props: {
    modelValue: { type: [String, Number] as PropType<string | number | null | undefined>, default: "" },
    /** 原生 type；`"textarea"` 渲染多行控件。 */
    type: { type: String, default: "text" },
    placeholder: { type: String, default: undefined },
    size: { type: String as PropType<InputSize | LegacyInputSize>, default: undefined },
    disabled: { type: Boolean, default: false },
    readonly: { type: Boolean, default: false },
    /** 有值时显示清除按钮（EP 语义）。 */
    clearable: { type: Boolean, default: false },
    /** 密码框右侧的「眼睛」切换（EP 语义）。 */
    showPassword: { type: Boolean, default: false },
    /** 输入框左侧图标（替代 EP 的 prefix-icon）。 */
    prefixIcon: { type: [Object, Function] as PropType<Component>, default: undefined },
    /** 原生 name：密码管理器与表单自动填充依赖它。 */
    name: { type: String, default: undefined },
    autocomplete: { type: String, default: undefined },
    maxlength: { type: Number, default: undefined },
    autofocus: { type: Boolean, default: false },
    /** textarea 行数。 */
    rows: { type: Number, default: 3 },
  },
  emits: ["update:modelValue", "input", "change", "clear", "keydown", "enter", "focus", "blur"],
  setup(props, { attrs, slots, emit, expose }) {
    const control = ref<HTMLInputElement | HTMLTextAreaElement | null>(null)
    const focused = ref(false)
    const revealed = ref(false)
    /** 中文输入法组字期间不回写 v-model，否则候选词会被父组件的重渲染打断。 */
    const composing = ref(false)

    const text = computed(() => (props.modelValue === null || props.modelValue === undefined ? "" : String(props.modelValue)))
    const hasValue = computed(() => text.value.length > 0 && !props.disabled && !props.readonly)
    const isTextarea = computed(() => props.type === "textarea")
    const nativeType = computed(() => {
      if (isTextarea.value) return undefined
      if (props.type === "password") return revealed.value ? "text" : "password"
      return props.type
    })

    function onInput(event: Event) {
      if (composing.value) return
      const value = (event.target as HTMLInputElement).value
      emit("update:modelValue", value)
      emit("input", value)
    }

    function onCompositionEnd(event: CompositionEvent) {
      composing.value = false
      const value = (event.target as HTMLInputElement).value
      emit("update:modelValue", value)
      emit("input", value)
    }

    function onChange(event: Event) {
      emit("change", (event.target as HTMLInputElement).value)
    }

    function clear() {
      emit("update:modelValue", "")
      emit("input", "")
      emit("clear")
      control.value?.focus()
    }

    function toggleReveal() {
      revealed.value = !revealed.value
      // 切换 type 后光标会跑到末尾，这里恢复到末尾并保持焦点（和 EP 一致的手感）。
      void Promise.resolve().then(() => control.value?.focus())
    }

    expose({
      focus: () => control.value?.focus(),
      blur: () => control.value?.blur(),
      /** 原生控件，给需要量宽/选区的调用方。 */
      input: control,
    })

    return () => {
      const [attrsClass, rest] = splitClass(attrs)
      const style = rest.style
      delete rest.style

      // 一份属性只落一个元素：原生属性和事件给控件，其余（data-*、title…）给壳。
      const native: Record<string, unknown> = {}
      const shell: Record<string, unknown> = {}
      for (const [key, value] of Object.entries(rest)) {
        if (NATIVE_ATTRS.has(key) || key.startsWith("on")) native[key] = value
        else shell[key] = value
      }

      const size = resolveInputSize(props.size)

      const children: (VNode | null)[] = [
        props.prefixIcon
          ? h("span", { class: "ui-input__prefix" }, [h(props.prefixIcon)])
          : slots.prefix
            ? h("span", { class: "ui-input__prefix" }, slots.prefix())
            : null,
        h(isTextarea.value ? "textarea" : "input", {
          ...native,
          ref: control,
          class: "ui-input__control",
          value: text.value,
          type: nativeType.value,
          name: props.name,
          autocomplete: props.autocomplete,
          maxlength: props.maxlength,
          autofocus: props.autofocus,
          rows: isTextarea.value ? props.rows : undefined,
          placeholder: props.placeholder,
          disabled: props.disabled,
          readonly: props.readonly,
          onInput,
          onChange,
          onCompositionstart: () => (composing.value = true),
          onCompositionend: onCompositionEnd,
          onFocus: (event: FocusEvent) => {
            focused.value = true
            emit("focus", event)
          },
          onBlur: (event: FocusEvent) => {
            focused.value = false
            emit("blur", event)
          },
          onKeydown: (event: KeyboardEvent) => {
            emit("keydown", event)
            if (event.key === "Enter" && !isTextarea.value) emit("enter", event)
          },
        }),
        hasValue.value && props.clearable
          ? h(
              "button",
              {
                type: "button",
                class: "ui-input__action",
                tabindex: -1,
                "aria-label": "清除",
                onClick: clear,
              },
              [h(CloseIcon)],
            )
          : null,
        props.type === "password" && props.showPassword
          ? h(
              "button",
              {
                type: "button",
                class: "ui-input__action",
                tabindex: -1,
                "aria-label": revealed.value ? "隐藏密码" : "显示密码",
                onClick: toggleReveal,
              },
              [h(revealed.value ? EyeOffIcon : EyeIcon)],
            )
          : null,
        slots.suffix ? h("span", { class: "ui-input__suffix" }, slots.suffix()) : null,
      ]

      return h(
        "div",
        {
          ...shell,
          class: cn(
            "ui-input",
            `ui-input--${size}`,
            isTextarea.value && "ui-input--textarea",
            attrsClass,
          ),
          style,
          "data-slot": "input",
          "data-size": size,
          "data-focus": focused.value ? "true" : undefined,
          "data-disabled": props.disabled ? "true" : undefined,
        },
        children,
      )
    }
  },
})

export default UiInput

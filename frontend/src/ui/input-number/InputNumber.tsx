import { computed, defineComponent, h, ref, watch } from "vue"
import type { PropType } from "vue"
import { cn } from "../lib/cn"
import { splitClass } from "../lib/attrs"
import { ChevronDownIcon, ChevronUpIcon } from "../lib/icons"
import { resolveInputSize, type InputSize, type LegacyInputSize } from "../input/Input"
import "./input-number.scss"

/**
 * InputNumber —— 数字输入框（带步进按钮）。
 *
 * 与 Element Plus 的 `<ElInputNumber>` 语义一致，但实现上做了一处关键取舍：
 * **输入中的文本不立刻回写 v-model**。
 *   用户在「1」后面想输「0」，中间那一瞬间的值是「10」而不是「1」——
 *   如果每次按键都 clamp 一次，`min=5` 的框里就永远打不出 10（先被打成 5）。
 *   所以输入期间只改本地草稿，失焦/回车时才校验并提交。
 *   步进按钮相反：它本身就是「确定值」，立刻提交。
 *
 *   <UiInputNumber v-model={start} min={1} step={1} />
 *   <UiInputNumber v-model={padding} min={0} max={10} controls={false} />
 */

export type InputNumberSize = InputSize
export type LegacyInputNumberSize = LegacyInputSize

export const UiInputNumber = defineComponent({
  name: "UiInputNumber",
  inheritAttrs: false,
  props: {
    modelValue: { type: Number as PropType<number | null | undefined>, default: undefined },
    min: { type: Number, default: undefined },
    max: { type: Number, default: undefined },
    step: { type: Number, default: 1 },
    /** 小数位数；给 0 就是整数框。 */
    precision: { type: Number, default: undefined },
    /** 是否显示步进按钮。 */
    controls: { type: Boolean, default: true },
    disabled: { type: Boolean, default: false },
    readonly: { type: Boolean, default: false },
    placeholder: { type: String, default: undefined },
    size: { type: String as PropType<InputNumberSize | LegacyInputNumberSize>, default: undefined },
  },
  emits: ["update:modelValue", "change", "focus", "blur"],
  setup(props, { attrs, emit, expose }) {
    const input = ref<HTMLInputElement | null>(null)
    /** 编辑中的草稿：非 null 时优先显示它，失焦/回车后清空。 */
    const draft = ref<string | null>(null)
    const focused = ref(false)

    function clamp(value: number): number {
      let next = value
      if (props.min !== undefined && next < props.min) next = props.min
      if (props.max !== undefined && next > props.max) next = props.max
      if (props.precision !== undefined) {
        const factor = 10 ** props.precision
        next = Math.round(next * factor) / factor
      }
      return next
    }

    const display = computed(() => {
      if (draft.value !== null) return draft.value
      if (props.modelValue === null || props.modelValue === undefined) return ""
      return String(props.modelValue)
    })

    const canDec = computed(
      () => !props.disabled && !props.readonly && (props.min === undefined || (props.modelValue ?? props.min) > props.min),
    )
    const canInc = computed(
      () => !props.disabled && !props.readonly && (props.max === undefined || (props.modelValue ?? props.max) < props.max),
    )

    function commit(value: number | undefined) {
      const next = value === undefined ? undefined : clamp(value)
      draft.value = null
      if (next === props.modelValue) return
      emit("update:modelValue", next)
      emit("change", next)
    }

    /** 把草稿解析成数字；空串/纯符号视为「未填」，交回调用方判定。 */
    function parse(text: string): number | undefined {
      const trimmed = text.trim()
      if (trimmed === "") return undefined
      const parsed = Number(trimmed)
      return Number.isFinite(parsed) ? parsed : undefined
    }

    function steal(delta: number) {
      const base = props.modelValue ?? (delta > 0 ? (props.min ?? 0) - props.step : (props.max ?? 0) + props.step)
      commit(base + delta * props.step)
    }

    function onInput(event: Event) {
      draft.value = (event.target as HTMLInputElement).value
    }

    function onBlur() {
      focused.value = false
      // 草稿非法时回到上一次的有效值，而不是把框留空。
      commit(parse(draft.value ?? "") ?? props.modelValue ?? undefined)
      emit("blur")
    }

    function onKeydown(event: KeyboardEvent) {
      if (props.disabled || props.readonly) return
      if (event.key === "Enter") {
        commit(parse(draft.value ?? display.value) ?? props.modelValue ?? undefined)
        input.value?.select()
        return
      }
      // ↑/↓ 是数字框的本能操作，不该让用户去够按钮。
      if (event.key === "ArrowUp") {
        event.preventDefault()
        commit((props.modelValue ?? 0) + props.step)
        return
      }
      if (event.key === "ArrowDown") {
        event.preventDefault()
        commit((props.modelValue ?? 0) - props.step)
      }
    }

    // 外部改了值（比如「恢复默认」）时丢掉草稿，否则显示会僵在旧文本上。
    watch(
      () => props.modelValue,
      () => {
        if (!focused.value) draft.value = null
      },
    )

    expose({ focus: () => input.value?.focus(), select: () => input.value?.select() })

    return () => {
      const [attrsClass, rest] = splitClass(attrs)

      return h(
        "div",
        {
          ...rest,
          class: cn(
            "ui-input-number",
            `ui-input-number--${resolveInputSize(props.size)}`,
            attrsClass,
          ),
          "data-slot": "input-number",
          "data-focus": focused.value ? "true" : undefined,
          "data-disabled": props.disabled ? "true" : undefined,
        },
        [
          h("input", {
            ref: input,
            class: "ui-input-number__control",
            type: "text",
            inputmode: props.precision === 0 ? "numeric" : "decimal",
            autocomplete: "off",
            value: display.value,
            placeholder: props.placeholder,
            disabled: props.disabled,
            readonly: props.readonly,
            onInput,
            onFocus: () => {
              focused.value = true
              emit("focus")
            },
            onBlur,
            onKeydown,
          }),
          props.controls
            ? h("span", { class: "ui-input-number__steppers" }, [
                h(
                  "button",
                  {
                    type: "button",
                    class: "ui-input-number__step",
                    "data-step": "up",
                    "aria-label": "增加",
                    tabindex: -1,
                    disabled: !canInc.value,
                    onClick: () => steal(1),
                  },
                  [h(ChevronUpIcon)],
                ),
                h(
                  "button",
                  {
                    type: "button",
                    class: "ui-input-number__step",
                    "data-step": "down",
                    "aria-label": "减少",
                    tabindex: -1,
                    disabled: !canDec.value,
                    onClick: () => steal(-1),
                  },
                  [h(ChevronDownIcon)],
                ),
              ])
            : null,
        ],
      )
    }
  },
})

export default UiInputNumber

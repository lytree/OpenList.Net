import { afterEach, describe, expect, it } from "vitest"
import { mount } from "@vue/test-utils"
import { defineComponent, h, ref } from "vue"
import { UiInputNumber } from "./input-number/InputNumber"
import { UiProgress } from "./progress/Progress"
import { UiRadioGroup, UiRadioGroupItem } from "./radio-group/RadioGroup"

/**
 * 表单控件层（RadioGroup / InputNumber）与反馈控件（Progress）的行为守则。
 *
 * 这一层最容易被「看起来能用」骗过去：圆点画对了、数字显示对了，但
 * 键盘罗盘、整组单 Tab 位、输入中途不 clamp 这些规则一旦破掉，
 * 只有键盘用户和手快的人会踩到。测试全按可观察行为写，不碰内部状态。
 */

/** 兜底清理：某个用例断言失败时，留在 body 上的组件会污染后面的用例。 */
afterEach(() => {
  document.body.innerHTML = ""
})

function radios(): HTMLButtonElement[] {
  return Array.from(document.querySelectorAll<HTMLButtonElement>('[data-slot="radio-group-item"]'))
}

describe("UiRadioGroup", () => {
  function mountGroup(options: { disabled?: string[]; model?: string } = {}) {
    const model = ref(options.model ?? "a")
    const wrapper = mount(
      defineComponent({
        setup() {
          return () =>
            h(
              UiRadioGroup,
              {
                modelValue: model.value,
                "onUpdate:modelValue": (v: string | number | boolean) => (model.value = String(v)),
              },
              () => [
                h(UiRadioGroupItem, { value: "a", disabled: options.disabled?.includes("a") }, () => "正则"),
                h(UiRadioGroupItem, { value: "b", disabled: options.disabled?.includes("b") }, () => "序号"),
                h(UiRadioGroupItem, { value: "c", disabled: options.disabled?.includes("c") }, () => "替换"),
              ],
            )
        },
      }),
      { attachTo: document.body },
    )
    return { wrapper, model }
  }

  it("渲染成 radiogroup/radio，选中项靠 aria-checked 与 data-state 表达", async () => {
    const { wrapper } = mountGroup()
    await wrapper.vm.$nextTick()

    expect(document.querySelector('[data-slot="radio-group"]')?.getAttribute("role")).toBe("radiogroup")
    expect(radios()).toHaveLength(3)
    expect(radios()[0].getAttribute("aria-checked")).toBe("true")
    expect(radios()[0].getAttribute("data-state")).toBe("checked")
    expect(radios()[1].getAttribute("data-state")).toBe("unchecked")
    wrapper.unmount()
  })

  it("整组只占一个 Tab 位：选中项 0，其余 -1", async () => {
    const { wrapper } = mountGroup({ model: "b" })
    await wrapper.vm.$nextTick()

    expect(radios().map((el) => el.getAttribute("tabindex"))).toEqual(["-1", "0", "-1"])
    wrapper.unmount()
  })

  it("一项都没选中时，第一个可用项接焦", async () => {
    const { wrapper } = mountGroup({ disabled: ["a"], model: "" })
    await wrapper.vm.$nextTick()

    expect(radios().map((el) => el.getAttribute("tabindex"))).toEqual(["-1", "0", "-1"])
    wrapper.unmount()
  })

  it("点一下就选中并回写 model", async () => {
    const { wrapper, model } = mountGroup()
    await wrapper.vm.$nextTick()

    radios()[2].click()
    await wrapper.vm.$nextTick()

    expect(model.value).toBe("c")
    expect(radios()[2].getAttribute("aria-checked")).toBe("true")
    wrapper.unmount()
  })

  it("方向键移动即选中，跳过禁用项，并在末尾回绕", async () => {
    const { wrapper, model } = mountGroup({ disabled: ["b"] })
    await wrapper.vm.$nextTick()

    radios()[0].focus()
    await radios()[0].dispatchEvent(new KeyboardEvent("keydown", { key: "ArrowRight", bubbles: true }))
    await wrapper.vm.$nextTick()

    // b 被禁用 → 直接跳到 c
    expect(model.value).toBe("c")

    await radios()[2].dispatchEvent(new KeyboardEvent("keydown", { key: "ArrowRight", bubbles: true }))
    await wrapper.vm.$nextTick()

    // 末尾回绕到 a
    expect(model.value).toBe("a")
    wrapper.unmount()
  })

  it("Home/End 跳首尾", async () => {
    const { wrapper, model } = mountGroup({ model: "b" })
    await wrapper.vm.$nextTick()

    radios()[1].dispatchEvent(new KeyboardEvent("keydown", { key: "End", bubbles: true }))
    await wrapper.vm.$nextTick()
    expect(model.value).toBe("c")

    radios()[2].dispatchEvent(new KeyboardEvent("keydown", { key: "Home", bubbles: true }))
    await wrapper.vm.$nextTick()
    expect(model.value).toBe("a")
    wrapper.unmount()
  })

  it("禁用项点不动", async () => {
    const { wrapper, model } = mountGroup({ disabled: ["c"] })
    await wrapper.vm.$nextTick()

    radios()[2].click()
    await wrapper.vm.$nextTick()

    expect(model.value).toBe("a")
    expect(radios()[2].disabled).toBe(true)
    wrapper.unmount()
  })
})

describe("UiInputNumber", () => {
  function mountNumber(props: Record<string, unknown> = {}) {
    const model = ref<number | undefined>(props.modelValue as number | undefined)
    const wrapper = mount(
      defineComponent({
        setup() {
          return () =>
            h(UiInputNumber, {
              ...props,
              modelValue: model.value,
              "onUpdate:modelValue": (v: number | undefined) => (model.value = v),
            })
        },
      }),
      { attachTo: document.body },
    )
    return { wrapper, model }
  }

  function input(): HTMLInputElement {
    return document.querySelector<HTMLInputElement>('[data-slot="input-number"] input')!
  }

  async function type(text: string) {
    input().value = text
    input().dispatchEvent(new Event("input"))
  }

  it("输入过程中不 clamp，失焦才提交", async () => {
    const { wrapper, model } = mountNumber({ modelValue: 1, min: 5 })
    await wrapper.vm.$nextTick()

    // 想把 1 改成 10：中间态是 "1"，若每次按键都 clamp 就永远打不出 10
    await type("10")
    await wrapper.vm.$nextTick()
    expect(model.value).toBe(1)
    expect(input().value).toBe("10")

    input().dispatchEvent(new FocusEvent("blur"))
    await wrapper.vm.$nextTick()

    expect(model.value).toBe(10)
    wrapper.unmount()
  })

  it("失焦时低于 min 的值被抬回 min", async () => {
    const { wrapper, model } = mountNumber({ modelValue: 8, min: 5 })
    await wrapper.vm.$nextTick()

    await type("2")
    input().dispatchEvent(new FocusEvent("blur"))
    await wrapper.vm.$nextTick()

    expect(model.value).toBe(5)
    wrapper.unmount()
  })

  it("步进按钮按 step 加减并夹在 max", async () => {
    const { wrapper, model } = mountNumber({ modelValue: 9, max: 10, step: 2 })
    await wrapper.vm.$nextTick()

    const up = document.querySelector<HTMLButtonElement>('[data-step="up"]')!
    up.click()
    await wrapper.vm.$nextTick()

    expect(model.value).toBe(10)
    // 已经顶到 max，按钮自己禁用
    expect(document.querySelector<HTMLButtonElement>('[data-step="up"]')!.disabled).toBe(true)
    wrapper.unmount()
  })

  it("↑/↓ 键直接步进，Enter 提交草稿", async () => {
    const { wrapper, model } = mountNumber({ modelValue: 3, step: 1 })
    await wrapper.vm.$nextTick()

    input().dispatchEvent(new KeyboardEvent("keydown", { key: "ArrowUp", bubbles: true }))
    await wrapper.vm.$nextTick()
    expect(model.value).toBe(4)

    await type("7")
    input().dispatchEvent(new KeyboardEvent("keydown", { key: "Enter", bubbles: true }))
    await wrapper.vm.$nextTick()
    expect(model.value).toBe(7)
    wrapper.unmount()
  })

  it("precision 会按位数取整", async () => {
    const { wrapper, model } = mountNumber({ modelValue: 1, precision: 2, step: 0.335 })
    await wrapper.vm.$nextTick()

    document.querySelector<HTMLButtonElement>('[data-step="up"]')!.click()
    await wrapper.vm.$nextTick()

    expect(model.value).toBe(1.34)
    wrapper.unmount()
  })
})

describe("UiProgress", () => {
  it("aria 与填充宽度都夹在 0–100", () => {
    const wrapper = mount(UiProgress, { props: { percentage: 137, showText: false } })
    const track = wrapper.find('[role="progressbar"]')

    expect(track.attributes("aria-valuenow")).toBe("100")
    expect(wrapper.find(".ui-progress__bar").attributes("style")).toContain("width: 100%")
    wrapper.unmount()
  })

  it("百分比文案与语义色", () => {
    const wrapper = mount(UiProgress, { props: { percentage: 42.6, status: "error" } })

    expect(wrapper.find('[data-slot="progress"]').attributes("data-status")).toBe("error")
    expect(wrapper.find(".ui-progress__text").text()).toBe("43%")
    wrapper.unmount()
  })

  it("不定长进度不报具体值，读屏读「进行中」", () => {
    const wrapper = mount(UiProgress, { props: { percentage: 0, indeterminate: true } })
    const track = wrapper.find('[role="progressbar"]')

    expect(track.attributes("aria-valuenow")).toBeUndefined()
    expect(track.attributes("aria-valuetext")).toBe("进行中")
    wrapper.unmount()
  })
})

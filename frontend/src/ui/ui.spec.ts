import { describe, expect, it } from "vitest"
import { mount } from "@vue/test-utils"
import { defineComponent, h, nextTick, ref, withDirectives } from "vue"
import { cn } from "./lib/cn"
import { variants } from "./lib/variants"
import { UiButton, resolveButtonVariant } from "./button/Button"
import { UiTag } from "./tag/Tag"
import { UiAlert } from "./alert/Alert"
import { UiCard, UiCardContent, UiCardHeader } from "./card/Card"
import { UiEmpty } from "./empty/Empty"
import { UiSkeleton } from "./skeleton/Skeleton"
import { UiSpace } from "./space/Space"
import { UiInput, resolveInputSize } from "./input/Input"
import { UiToggleGroup, UiToggleGroupItem } from "./toggle-group/ToggleGroup"
import { UiDropdown, UiDropdownItem, UiDropdownMenu } from "./dropdown/Dropdown"
import { UiTooltip } from "./tooltip/Tooltip"
import { UiCheckbox } from "./checkbox/Checkbox"
import { UiSelect, UiSelectOption } from "./select/Select"
import { UiBreadcrumb, UiBreadcrumbItem } from "./breadcrumb/Breadcrumb"
import { UiForm, UiFormField } from "./form/Form"

/**
 * 自研组件库的行为基线。
 *
 * 重点守三件事：
 *   1. Element Plus 的 props 语义被正确归一（否则批量替换 import 会静默变样）；
 *   2. base-ui 形态成立（as / asChild 能换根元素，属性合并而不是覆盖）；
 *   3. 状态走 data 属性（data-slot / data-variant / data-disabled），
 *      这样 e2e 与样式都有稳定抓手。
 */

describe("cn", () => {
  it("拍平数组、丢弃假值、拼接对象条件", () => {
    expect(cn("a", ["b", null, false], { c: true, d: false }, undefined, 0)).toBe("a b c 0")
  })
})

describe("variants", () => {
  const button = variants({
    base: "ui-button",
    variants: {
      variant: { default: "ui-button--default", ghost: "ui-button--ghost" },
      size: { sm: "ui-button--sm", md: "ui-button--md" },
    },
    defaultVariants: { variant: "default", size: "md" },
    compoundVariants: [{ variant: "ghost", size: "sm", class: "ui-button--ghost-sm" }],
  })

  it("没传的维度用默认值", () => {
    expect(button({})).toBe("ui-button ui-button--default ui-button--md")
  })

  it("显式取值覆盖默认值", () => {
    expect(button({ variant: "ghost" })).toBe("ui-button ui-button--ghost ui-button--md")
  })

  it("组合变体只在所有维度命中时追加", () => {
    expect(button({ variant: "ghost", size: "sm" })).toBe(
      "ui-button ui-button--ghost ui-button--sm ui-button--ghost-sm",
    )
  })
})

describe("resolveButtonVariant（Element Plus → shadcn 归一）", () => {
  it("显式 variant 优先级最高", () => {
    expect(resolveButtonVariant({ variant: "ghost", type: "primary" })).toBe("ghost")
  })

  it.each([
    ["primary", "default"],
    ["danger", "destructive"],
    ["error", "destructive"],
    ["success", "success"],
    ["warning", "warning"],
    ["info", "secondary"],
  ] as const)("type=%s 映射为 %s", (type, expected) => {
    expect(resolveButtonVariant({ type })).toBe(expected)
  })

  it("text / link 走幽灵与链接形态", () => {
    expect(resolveButtonVariant({ text: true })).toBe("ghost")
    expect(resolveButtonVariant({ link: true })).toBe("link")
  })

  it("什么都没传时落到 outline（EP 默认按钮的样子）", () => {
    expect(resolveButtonVariant({})).toBe("outline")
  })
})

describe("UiButton", () => {
  it("默认渲染 button，带 data-slot 与默认变体", () => {
    const wrapper = mount(UiButton, { slots: { default: () => "保存" } })

    expect(wrapper.element.tagName).toBe("BUTTON")
    expect(wrapper.attributes("data-slot")).toBe("button")
    expect(wrapper.attributes("data-variant")).toBe("outline")
    expect(wrapper.classes()).toContain("ui-button")
    expect(wrapper.text()).toBe("保存")
  })

  it("原生 type 默认是 button，不会被当成 EP 的类型", () => {
    const wrapper = mount(UiButton)
    expect(wrapper.attributes("type")).toBe("button")
  })

  it("EP 的 type=primary 得到主色实心，且原生 type 仍是 button", () => {
    const wrapper = mount(UiButton, { props: { type: "primary" } })

    expect(wrapper.attributes("data-variant")).toBe("default")
    expect(wrapper.attributes("type")).toBe("button")
    expect(wrapper.classes()).toContain("ui-button--default")
  })

  it("loading 时进入 loading 态：有 spinner、禁用、aria-busy", () => {
    const wrapper = mount(UiButton, { props: { loading: true } })

    expect(wrapper.find(".ui-button__spinner").exists()).toBe(true)
    expect(wrapper.attributes("data-loading")).toBe("true")
    expect(wrapper.attributes("disabled")).toBeDefined()
    expect(wrapper.attributes("aria-busy")).toBe("true")
  })

  it("circle 等价于 icon 尺寸", () => {
    const wrapper = mount(UiButton, { props: { circle: true } })
    expect(wrapper.attributes("data-size")).toBe("icon")
    expect(wrapper.classes()).toContain("ui-button--icon")
  })

  it("asChild 把属性合并到子节点，而不是套一层按钮", () => {
    const wrapper = mount(UiButton, {
      props: { asChild: true },
      slots: { default: () => h("a", { href: "/x" }, "去") },
    })

    expect(wrapper.element.tagName).toBe("A")
    expect(wrapper.attributes("href")).toBe("/x")
    expect(wrapper.classes()).toContain("ui-button")
    // asChild 下不该出现原生 disabled（<a> 上是无效属性）
    expect(wrapper.attributes("disabled")).toBeUndefined()
  })

  it("调用方自己的 class 会与组件类合并", () => {
    const wrapper = mount(UiButton, { attrs: { class: "my-own" } })
    expect(wrapper.classes()).toContain("ui-button")
    expect(wrapper.classes()).toContain("my-own")
  })
})

describe("UiTag", () => {
  it("EP 的 type=danger 归一为 destructive", () => {
    const wrapper = mount(UiTag, { props: { type: "danger" } })
    expect(wrapper.attributes("data-variant")).toBe("destructive")
    expect(wrapper.classes()).toContain("ui-tag--destructive")
  })

  it("effect 通过 data 属性下发，样式不必再拼类名", () => {
    const wrapper = mount(UiTag, { props: { effect: "dark" } })
    expect(wrapper.attributes("data-effect")).toBe("dark")
  })

  it("closable 渲染关闭按钮并派发 close", async () => {
    const wrapper = mount(UiTag, { props: { closable: true }, slots: { default: () => "标签" } })

    const close = wrapper.find(".ui-tag__close")
    expect(close.exists()).toBe(true)
    await close.trigger("click")
    expect(wrapper.emitted("close")).toHaveLength(1)
  })

  it("没写 type 时按 EP 默认（primary）落到 default，而不是中性灰", () => {
    const wrapper = mount(UiTag)
    expect(wrapper.attributes("data-variant")).toBe("default")
  })

  it("EP 的 size 命名（small/default/large）归一为 sm/md/lg", () => {
    expect(mount(UiTag, { props: { size: "small" } }).attributes("data-size")).toBe("sm")
    expect(mount(UiTag, { props: { size: "large" } }).attributes("data-size")).toBe("lg")

    const md = mount(UiTag, { props: { size: "default" } })
    expect(md.attributes("data-size")).toBe("md")
    expect(md.classes()).toContain("ui-tag--md")
  })

  it("onClick 这类事件属性直接透传到根元素", async () => {
    let clicked = 0
    const wrapper = mount(UiTag, { props: { onClick: () => (clicked += 1) } })
    await wrapper.trigger("click")
    expect(clicked).toBe(1)
  })
})

describe("UiAlert", () => {
  it("type=error 归一为 destructive，且默认 role=alert", () => {
    const wrapper = mount(UiAlert, { props: { type: "error", title: "出错了" } })

    expect(wrapper.attributes("data-variant")).toBe("destructive")
    expect(wrapper.attributes("role")).toBe("alert")
    expect(wrapper.find(".ui-alert__title").text()).toBe("出错了")
    // 默认带图标
    expect(wrapper.find(".ui-alert__icon").exists()).toBe(true)
  })

  it("showIcon=false 时不渲染图标", () => {
    const wrapper = mount(UiAlert, { props: { showIcon: false } })
    expect(wrapper.find(".ui-alert__icon").exists()).toBe(false)
  })

  it("closable 派发 close", async () => {
    const wrapper = mount(UiAlert, { props: { closable: true } })
    await wrapper.find(".ui-alert__close").trigger("click")
    expect(wrapper.emitted("close")).toHaveLength(1)
  })
})

describe("UiCard", () => {
  it("shadow=never 去掉投影", () => {
    const wrapper = mount(UiCard, { props: { shadow: "never" } })
    expect(wrapper.classes()).toContain("ui-card--flush")
  })

  it("EP 的 header 字符串被渲染成头部", () => {
    const wrapper = mount(UiCard, { props: { header: "媒体库" } })
    expect(wrapper.find(".ui-card__header").text()).toContain("媒体库")
  })

  it("裸内容默认包一层带内边距的 body —— 对齐 ElCard 的 .el-card__body", () => {
    const wrapper = mount(UiCard, { slots: { default: () => "内容" } })
    expect(wrapper.find(".ui-card__body").exists()).toBe(true)
    expect(wrapper.find(".ui-card__body").text()).toBe("内容")
    expect(wrapper.attributes("data-structure")).toBe("flat")
  })

  it("组合式子组件已自带内边距，不再二次包裹", () => {
    const wrapper = mount(UiCard, {
      slots: {
        default: () => [h(UiCardHeader, () => "标题"), h(UiCardContent, () => "内容")],
      },
    })
    expect(wrapper.find(".ui-card__body").exists()).toBe(false)
    expect(wrapper.attributes("data-structure")).toBe("compound")
  })

  it("body-style 落到 body 上（EP 用它把内边距改成 0）", () => {
    const wrapper = mount(UiCard, { props: { bodyStyle: { padding: "0" } } })
    expect(wrapper.find(".ui-card__body").attributes("style")).toContain("padding: 0")
  })

  it("v-loading 这类指令能穿透到根元素（大量页面依赖它）", () => {
    const applied: string[] = []
    const loading = {
      mounted(el: HTMLElement, binding: { value: unknown }) {
        applied.push(String(binding.value))
        el.setAttribute("data-probe", "loading")
      },
    }

    const Host = defineComponent({
      setup: () => () => withDirectives(h(UiCard, { shadow: "never" }, () => "x"), [[loading, true]]),
    })

    const wrapper = mount(Host)
    expect(applied).toEqual(["true"])
    expect(wrapper.attributes("data-probe")).toBe("loading")
  })
})

describe("UiEmpty / UiSkeleton / UiSpace", () => {
  it("UiEmpty 渲染描述与插图", () => {
    const wrapper = mount(UiEmpty, { props: { description: "没有文件" } })
    expect(wrapper.find(".ui-empty__description").text()).toBe("没有文件")
    expect(wrapper.find(".ui-empty__media").exists()).toBe(true)
  })

  it("UiSkeleton 的 rows 展开为标题 + N 行", () => {
    const wrapper = mount(UiSkeleton, { props: { rows: 3 } })
    // 标题 1 + 3 行
    expect(wrapper.findAll(".ui-skeleton__item")).toHaveLength(4)
  })

  it("UiSkeleton 单块形态不包行容器", () => {
    const wrapper = mount(UiSkeleton, { props: { width: 120, height: 8 } })
    expect(wrapper.classes()).toContain("ui-skeleton--block")
    expect(wrapper.find(".ui-skeleton__row").exists()).toBe(false)
    expect(wrapper.attributes("style")).toContain("width: 120px")
  })

  it("UiSpace 把 size 数字转成 gap 变量", () => {
    const wrapper = mount(UiSpace, { props: { size: 18 } })
    expect(wrapper.attributes("style")).toContain("--ui-space-gap: 18px")
  })

  // 组件自己的 style 是「注入 CSS 变量」，不能把调用方的 style 顶掉。
  // 真实调用里 `<UiSpace style={{marginBottom:"8px"}}>` 这种写法很常见。
  it("UiSpace 保留调用方传入的 style", () => {
    const wrapper = mount(UiSpace, { props: { size: 8 }, attrs: { style: "margin-bottom: 8px" } })
    const style = wrapper.attributes("style") ?? ""
    expect(style).toContain("margin-bottom: 8px")
    expect(style).toContain("--ui-space-gap: 8px")
  })

  it("UiSkeleton 单块形态同样保留调用方的 style", () => {
    const wrapper = mount(UiSkeleton, { props: { width: 120 }, attrs: { style: "margin-top: 4px" } })
    const style = wrapper.attributes("style") ?? ""
    expect(style).toContain("margin-top: 4px")
    expect(style).toContain("width: 120px")
  })
})

/**
 * 迁移第二批：Input / ToggleGroup / Dropdown / Tooltip。
 *
 * 这一批的共同点是「带状态」——输入框有值、分段控件有选中项、菜单有开合、
 * 提示有延迟。所以测试只守三件最容易回归的事：
 *   1. v-model / command 这些「对外契约」抛得对不对；
 *   2. data-state / aria 是否随状态走（样式与 e2e 都靠它）；
 *   3. 键盘与关闭路径（Esc、点外部、点项后自动收起）。
 */

describe("UiInput", () => {
  it("EP 尺寸写法归一成 sm/md/lg", () => {
    expect(resolveInputSize("small")).toBe("sm")
    expect(resolveInputSize("default")).toBe("md")
    expect(resolveInputSize("large")).toBe("lg")
    expect(resolveInputSize(undefined)).toBe("sm")
  })

  it("原生 input 拿到 placeholder，输入后抛 update:modelValue", async () => {
    const wrapper = mount(UiInput, { props: { modelValue: "", placeholder: "在当前目录筛选" } })
    const input = wrapper.get("input")
    expect(input.attributes("placeholder")).toBe("在当前目录筛选")
    expect(wrapper.attributes("data-slot")).toBe("input")

    await input.setValue("abc")
    expect(wrapper.emitted("update:modelValue")?.[0]).toEqual(["abc"])
    expect(wrapper.emitted("input")?.[0]).toEqual(["abc"])
  })

  it("class / style 落在壳上，不落到原生控件（页面级宽度规则靠这个）", () => {
    const wrapper = mount(UiInput, {
      props: { modelValue: "" },
      attrs: { class: "ol-files-search", style: "width: 160px" },
    })
    expect(wrapper.classes()).toContain("ol-files-search")
    expect(wrapper.attributes("style")).toContain("width: 160px")
    expect(wrapper.get("input").attributes("style")).toBeUndefined()
  })

  it("clearable 只在有值时出现，点击抛空串与 clear", async () => {
    const empty = mount(UiInput, { props: { modelValue: "", clearable: true } })
    expect(empty.find(".ui-input__action").exists()).toBe(false)

    const filled = mount(UiInput, { props: { modelValue: "x", clearable: true } })
    await filled.get(".ui-input__action").trigger("click")
    expect(filled.emitted("update:modelValue")?.[0]).toEqual([""])
    expect(filled.emitted("clear")).toHaveLength(1)
  })

  it("showPassword 在 password / text 之间切换", async () => {
    const wrapper = mount(UiInput, { props: { modelValue: "p", type: "password", showPassword: true } })
    expect(wrapper.get("input").attributes("type")).toBe("password")
    await wrapper.get(".ui-input__action").trigger("click")
    expect(wrapper.get("input").attributes("type")).toBe("text")
  })

  it("type=textarea 渲染多行控件", () => {
    const wrapper = mount(UiInput, { props: { modelValue: "", type: "textarea", rows: 4 } })
    expect(wrapper.find("textarea").exists()).toBe(true)
    expect(wrapper.classes()).toContain("ui-input--textarea")
  })
})

describe("UiToggleGroup", () => {
  const items = () => [
    h(UiToggleGroupItem, { value: "list" }, () => "列表"),
    h(UiToggleGroupItem, { value: "grid" }, () => "网格"),
    h(UiToggleGroupItem, { value: "gallery", disabled: true }, () => "画廊"),
  ]

  it("单选：role=radiogroup，选中项 data-state=on 且独占 Tab 停点", () => {
    const wrapper = mount(UiToggleGroup, { props: { modelValue: "list" }, slots: { default: items } })
    expect(wrapper.attributes("role")).toBe("radiogroup")
    const buttons = wrapper.findAll('[role="radio"]')
    expect(buttons).toHaveLength(3)
    expect(buttons[0].attributes("aria-checked")).toBe("true")
    expect(buttons[0].attributes("tabindex")).toBe("0")
    expect(buttons[1].attributes("aria-checked")).toBe("false")
    expect(buttons[1].attributes("tabindex")).toBe("-1")
  })

  it("点未选中项切换，点当前项不产生事件", async () => {
    const wrapper = mount(UiToggleGroup, { props: { modelValue: "list" }, slots: { default: items } })
    await wrapper.findAll('[role="radio"]')[1].trigger("click")
    expect(wrapper.emitted("update:modelValue")?.[0]).toEqual(["grid"])

    const again = mount(UiToggleGroup, { props: { modelValue: "list" }, slots: { default: items } })
    await again.findAll('[role="radio"]')[0].trigger("click")
    expect(again.emitted("update:modelValue")).toBeUndefined()
  })

  it("方向键在组内移动并立即切换（radio 的肌肉记忆）", async () => {
    const wrapper = mount(UiToggleGroup, {
      props: { modelValue: "list" },
      slots: { default: items },
      attachTo: document.body,
    })
    const first = wrapper.findAll('[role="radio"]')[0]
    ;(first.element as HTMLElement).focus()
    await wrapper.trigger("keydown", { key: "ArrowRight" })
    expect(wrapper.emitted("update:modelValue")?.[0]).toEqual(["grid"])
    wrapper.unmount()
  })

  it("多选：role=checkbox，点击是「增删」而不是「替换」", async () => {
    const wrapper = mount(UiToggleGroup, {
      props: { modelValue: ["list"], type: "multiple" },
      slots: { default: items },
    })
    const buttons = wrapper.findAll('[role="checkbox"]')
    expect(buttons).toHaveLength(3)

    await buttons[1].trigger("click")
    expect(wrapper.emitted("update:modelValue")?.[0]).toEqual([["list", "grid"]])
  })
})

describe("UiDropdown", () => {
  function mountMenu() {
    return mount(UiDropdown, {
      slots: {
        default: () => h("button", { class: "trigger" }, "更多"),
        dropdown: () => h(UiDropdownMenu, null, () => [
          h(UiDropdownItem, { command: "new-file" }, () => "新建文件"),
          h(UiDropdownItem, { command: "remove-empty-dir", divided: true }, () => "删除空目录"),
          h(UiDropdownItem, { command: "offline", disabled: true }, () => "离线下载"),
        ]),
      },
      attachTo: document.body,
    })
  }

  const clean = () => document.querySelectorAll('[data-slot="dropdown-content"]').forEach((el) => el.remove())

  it("点击触发器打开菜单，aria-expanded 跟随", async () => {
    const wrapper = mountMenu()
    expect(wrapper.attributes("aria-expanded")).toBe("false")
    await wrapper.get("button.trigger").trigger("click")
    await nextTick()
    expect(wrapper.attributes("aria-expanded")).toBe("true")
    expect(document.querySelector('[role="menu"]')).not.toBeNull()
    expect(document.querySelectorAll('[role="menuitem"]')).toHaveLength(3)
    clean()
    wrapper.unmount()
  })

  it("点菜单项抛 command，收起后焦点回到触发器", async () => {
    const wrapper = mountMenu()
    await wrapper.get("button.trigger").trigger("click")
    await nextTick()
    const items = document.querySelectorAll<HTMLElement>('[role="menuitem"]')
    items[1].click()
    await nextTick()
    expect(wrapper.emitted("command")?.[0]).toEqual(["remove-empty-dir"])
    expect(document.querySelector('[role="menu"]')).toBeNull()
    expect(document.activeElement).toBe(wrapper.get("button.trigger").element)
    clean()
    wrapper.unmount()
  })

  it("disabled 项不抛 command；Esc 收起", async () => {
    const wrapper = mountMenu()
    await wrapper.get("button.trigger").trigger("click")
    await nextTick()
    document.querySelectorAll<HTMLElement>('[role="menuitem"]')[2].click()
    await nextTick()
    expect(wrapper.emitted("command")).toBeUndefined()
    expect(document.querySelector('[role="menu"]')).not.toBeNull()

    document.dispatchEvent(new KeyboardEvent("keydown", { key: "Escape" }))
    await nextTick()
    expect(document.querySelector('[role="menu"]')).toBeNull()
    clean()
    wrapper.unmount()
  })
})

describe("UiTooltip", () => {
  it("hover 立即显示（delay=0），离开即收起", async () => {
    const wrapper = mount(UiTooltip, {
      props: { content: "刷新", delay: 0 },
      slots: { default: () => h("button", null, "↻") },
      attachTo: document.body,
    })

    await wrapper.trigger("mouseenter")
    await nextTick()
    const tip = document.querySelector('[role="tooltip"]')
    expect(tip?.textContent).toBe("刷新")

    await wrapper.trigger("mouseleave")
    await nextTick()
    expect(document.querySelector('[role="tooltip"]')).toBeNull()

    wrapper.unmount()
  })

  it("disabled 时永不显示", async () => {
    const wrapper = mount(UiTooltip, {
      props: { content: "刷新", delay: 0, disabled: true },
      slots: { default: () => h("button", null, "↻") },
      attachTo: document.body,
    })
    await wrapper.trigger("mouseenter")
    await nextTick()
    expect(document.querySelector('[role="tooltip"]')).toBeNull()
    wrapper.unmount()
  })
})

/**
 * 迁移第三批：Checkbox / Select / Breadcrumb。
 *
 * 这一批替换的是「表格与列表里的勾选」「分页里的下拉」「工具条上的路径」——
 * 三处都是高频交互，回归成本比前两批更高，所以这里只守最关键的四条：
 * 值怎么出去（v-model / change）、键盘能不能走完一次选择、语义属性对不对。
 */

const pickOptions = (values: number[], suffix = "") => () =>
  values.map((n) => h(UiSelectOption, { key: n, value: n, label: `${n}${suffix}` }))

describe("UiCheckbox", () => {
  it("点击抛新值，data-state 跟随三态", async () => {
    const wrapper = mount(UiCheckbox, { props: { modelValue: false, label: "覆盖同名文件" } })
    expect(wrapper.attributes("data-state")).toBe("unchecked")
    expect(wrapper.attributes("aria-checked")).toBe("false")

    await wrapper.trigger("click")
    expect(wrapper.emitted("update:modelValue")?.[0]).toEqual([true])
    // EP 的 change 抛的就是新值，调用点不用改
    expect(wrapper.emitted("change")?.[0]).toEqual([true])

    const indeterminate = mount(UiCheckbox, { props: { modelValue: false, indeterminate: true } })
    expect(indeterminate.attributes("data-state")).toBe("indeterminate")
    expect(indeterminate.attributes("aria-checked")).toBe("mixed")
  })

  it("disabled 时点击不抛事件", async () => {
    const wrapper = mount(UiCheckbox, { props: { modelValue: false, disabled: true } })
    await wrapper.trigger("click")
    expect(wrapper.emitted("update:modelValue")).toBeUndefined()
  })
})

describe("UiSelect", () => {
  function mountSelect() {
    return mount(
      defineComponent({
        setup() {
          const size = ref(20)
          return () =>
            h(
              UiSelect,
              { modelValue: size.value, "onUpdate:modelValue": (v: unknown) => (size.value = Number(v)) },
              pickOptions([10, 20, 50], " 条/页"),
            )
        },
      }),
      { attachTo: document.body },
    )
  }

  it("触发器显示当前值文案；打开后渲染 listbox，点选回抛并收起", async () => {
    const wrapper = mountSelect()
    expect(wrapper.get('[role="combobox"]').text()).toContain("20 条/页")

    await wrapper.get('[role="combobox"]').trigger("click")
    await nextTick()
    const options = document.querySelectorAll<HTMLElement>('[role="option"]')
    expect(options).toHaveLength(3)
    expect(document.querySelector('[role="listbox"]')).not.toBeNull()

    options[2].click()
    await nextTick()
    expect(wrapper.get('[role="combobox"]').text()).toContain("50 条/页")
    expect(document.querySelector('[role="listbox"]')).toBeNull()
    wrapper.unmount()
  })

  it("键盘 ↓↓ + Enter 完成一次选择", async () => {
    const wrapper = mountSelect()
    const trigger = wrapper.get('[role="combobox"]')
    await trigger.trigger("keydown", { key: "ArrowDown" })
    await nextTick()
    expect(document.querySelector('[role="listbox"]')).not.toBeNull()

    await trigger.trigger("keydown", { key: "ArrowDown" })
    await trigger.trigger("keydown", { key: "Enter" })
    await nextTick()
    expect(wrapper.get('[role="combobox"]').text()).toBe("50 条/页")
    wrapper.unmount()
  })

  /**
   * 浮层的层级：`--ui-z-popover`(1900) 低于 EP 的遮罩（2001 起），
   * 从对话框里弹出的列表会被压住。浮层 Teleport 到 body 之后判不出祖先，
   * 只能靠触发器 closest() 的结果写到 data-layer，样式据此抬高 z-index。
   */
  it("在对话框里打开时 data-layer=dialog，页面上则是 page", async () => {
    const host = document.createElement("div")
    host.setAttribute("role", "dialog")
    document.body.appendChild(host)

    const inside = mount(UiSelect, {
      props: { modelValue: 10 },
      slots: { default: () => [h(UiSelectOption, { value: 10, label: "10" })] },
      attachTo: host,
    })
    await inside.get('[role="combobox"]').trigger("click")
    await nextTick()
    expect(document.querySelector('[data-slot="select-content"]')?.getAttribute("data-layer")).toBe("dialog")
    inside.unmount()

    const outside = mount(UiSelect, {
      props: { modelValue: 10 },
      slots: { default: () => [h(UiSelectOption, { value: 10, label: "10" })] },
      attachTo: document.body,
    })
    await outside.get('[role="combobox"]').trigger("click")
    await nextTick()
    expect(document.querySelector('[data-slot="select-content"]')?.getAttribute("data-layer")).toBe("page")
    outside.unmount()
    host.remove()
  })
})

describe("UiBreadcrumb", () => {
  it("渲染 nav/ol 语义与分隔符", () => {
    const wrapper = mount(UiBreadcrumb, {
      slots: {
        default: () => [h(UiBreadcrumbItem, null, () => "根目录"), h(UiBreadcrumbItem, null, () => "电影")],
      },
    })
    expect(wrapper.get("nav").attributes("aria-label")).toBe("面包屑")
    expect(wrapper.findAll(".ui-breadcrumb__separator")).toHaveLength(2)
    expect(wrapper.findAll(".ui-breadcrumb__item")).toHaveLength(2)
  })
})

/**
 * 迁移第四批：Form / FormField。
 *
 * 这一对的作用是替掉 `ElForm` + `ElFormItem`，而项目里的 ElFormItem 只用
 * `label` 与 `required`（没有任何 rules），所以测试只守三件事：
 * 布局参数有没有落到 CSS 变量 / 修饰类、必填与错误的状态属性、无标签时是否占满整行。
 */
describe("UiForm / UiFormField", () => {
  it("labelWidth 写成 CSS 变量，labelPosition 写成修饰类", () => {
    const wrapper = mount(UiForm, {
      props: { labelWidth: 140, labelPosition: "top" },
      slots: { default: () => h(UiFormField, { label: "名称" }, () => h("input")) },
    })
    expect((wrapper.element as HTMLElement).style.getPropertyValue("--ui-form-label-width")).toBe("140px")
    expect(wrapper.classes()).toContain("ui-form--top")
  })

  it("必填与错误走 data 属性，错误文案带 role=alert", () => {
    const wrapper = mount(UiFormField, {
      props: { label: "端口", required: true, error: "必须大于 0", description: "默认 5244" },
      slots: { default: () => h("input") },
    })
    expect(wrapper.attributes("data-slot")).toBe("form-field")
    expect(wrapper.attributes("data-required")).toBe("true")
    expect(wrapper.attributes("data-invalid")).toBe("true")
    expect(wrapper.get(".ui-form-field__label").attributes("data-required")).toBe("true")
    expect(wrapper.get(".ui-form-field__error").attributes("role")).toBe("alert")
    expect(wrapper.get(".ui-form-field__description").text()).toBe("默认 5244")
  })

  it("没有标签时整行占满（不留空标签列）", () => {
    const wrapper = mount(UiFormField, { slots: { default: () => h("button", "选择目录") } })
    expect(wrapper.classes()).toContain("ui-form-field--labelless")
    expect(wrapper.find(".ui-form-field__label").exists()).toBe(false)
  })
})

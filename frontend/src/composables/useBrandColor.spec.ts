import { afterEach, describe, expect, it, vi } from "vitest"
import { applyBrandColor, DEFAULT_BRAND } from "./useBrandColor"

vi.mock("./useTheme", () => ({ useTheme: vi.fn() }))

const value = (key: string) => document.documentElement.style.getPropertyValue("--ol-" + key)

describe("站点主色", () => {
  afterEach(() => applyBrandColor(DEFAULT_BRAND, false))

  it.each([DEFAULT_BRAND, "#9D8EC7", "#7664a0", "invalid"])("切回 %s 后由样式表控制明暗主题", color => {
    applyBrandColor("#ff0", false)
    expect(value("brand")).toBe("#ff0")
    applyBrandColor(color, true)
    for (const key of ["brand", "brand-text", "brand-dark", "brand-light-3", "brand-light-7", "brand-light-8", "text-on-brand"]) {
      expect(value(key)).toBe("")
    }
  })

  it("自定义主色在深浅主题保持原值，并更新文字和选中背景", () => {
    applyBrandColor("#123456", false)
    const light = value("brand-light-8")
    expect(value("text-on-brand")).toBe("#ffffff")
    applyBrandColor("#123456", true)
    expect(value("brand")).toBe("#123456")
    expect(value("brand-light-8")).not.toBe(light)
    expect(value("brand-text")).not.toBe("#123456")
    applyBrandColor("#fff", false)
    expect(value("text-on-brand")).toBe("#101012")
  })
})

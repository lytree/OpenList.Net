// @vitest-environment jsdom
import { describe, expect, it } from "vitest"
import { createApp, h } from "vue"
import { ArrowLeft, StarFilled } from "~/ui/icons"

function mountIcon(icon: unknown) {
  const host = document.createElement("div")
  document.body.appendChild(host)
  const app = createApp({ render: () => h(icon as never, { class: "probe" }) })
  app.mount(host)
  return { host, app }
}

describe("vendored icons", () => {
  it("渲染出带 viewBox 的 svg 与 path", () => {
    const { host, app } = mountIcon(ArrowLeft)
    const svg = host.querySelector("svg")
    expect(svg?.getAttribute("viewBox")).toBe("0 0 1024 1024")
    expect(svg?.getAttribute("class")).toContain("probe")
    expect(svg?.querySelectorAll("path").length ?? 0).toBeGreaterThan(0)
    app.unmount()
    host.remove()
  })

  it("多路径图标完整注入", () => {
    const { host, app } = mountIcon(StarFilled)
    expect(host.querySelectorAll("path").length).toBeGreaterThan(0)
    app.unmount()
    host.remove()
  })
})

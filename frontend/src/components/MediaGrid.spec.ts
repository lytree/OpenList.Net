import { describe, expect, it, vi } from "vitest"
import { flushPromises, mount } from "@vue/test-utils"
import MediaGrid from "~/components/MediaGrid"
import type { MediaItem } from "~/api/media"

vi.mock("~/api/media", async importOriginal => ({
  ...await importOriginal<typeof import("~/api/media")>(),
  mediaImageLink: () => "about:blank",
}))
vi.mock("vue-router", async importOriginal => ({
  ...await importOriginal<typeof import("vue-router")>(),
  useRoute: () => ({ fullPath: "/media/library?library=1" }),
}))

describe("媒体卡片返回定位", () => {
  it("标题支持键盘打开，并在同一路由重新挂载后恢复焦点", async () => {
    const item = { id: 12, title: "Example" } as MediaItem
    const options = { attachTo: document.body, props: { items: [item] } }
    const first = mount(MediaGrid, options)
    await flushPromises()
    await first.get("[data-media-title='12']").trigger("click")
    expect(first.emitted("open")?.[0]).toEqual([item])
    expect(sessionStorage.getItem("openlist.media.focus:/media/library?library=1")).toBe("12")
    first.unmount()
    const returned = mount(MediaGrid, options)
    await flushPromises()
    expect(sessionStorage.getItem("openlist.media.focus:/media/library?library=1")).toBeNull()
    expect(document.activeElement).toBe(returned.get("[data-media-title='12']").element)
    returned.unmount()
  })
})

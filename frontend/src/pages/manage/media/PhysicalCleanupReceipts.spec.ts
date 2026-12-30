import { beforeEach, describe, expect, it, vi } from "vitest"
import { flushPromises, mount } from "@vue/test-utils"
import { setLocale, t } from "~/i18n"
import PhysicalCleanupReceipts from "./PhysicalCleanupReceipts"

const api = vi.hoisted(() => ({ list: vi.fn(), detail: vi.fn() }))
vi.mock("~/api/media/cleanup", () => ({ mediaListPhysicalReceipts: api.list, mediaGetPhysicalReceipt: api.detail }))

const row = { id: 12, libraryId: 5, targetId: 9, action: "item", path: "/test/movies", permanent: false,
  fileCount: 2, directoryCount: 0, status: "review_required", createdAt: "2026-12-30T20:00:00Z" }
const entries = [
  { kind: "file", path: "/test/a.mkv", destination: "/trash/a.mkv", size: 3, status: "verified" },
  { kind: "file", path: "/test/b.mkv", destination: "/trash/b.mkv", size: 3, status: "uncertain" },
]
const ok = (data: unknown) => ({ code: 200, data })
function button(wrapper: ReturnType<typeof mount>, key: string) {
  const match = wrapper.findAll("button").find(b => b.text() === t("media." + key))
  if (!match) throw new Error("missing button " + key)
  return match
}
describe("Physical cleanup receipt history", () => {
  beforeEach(() => {
    setLocale("en")
    api.list.mockReset()
    api.detail.mockReset()
  })
  it("opens explicitly and presents current library history with read-only uncertain outcomes", async () => {
    api.list.mockResolvedValue(ok({ content: [row], nextBeforeId: null }))
    api.detail.mockResolvedValue(ok({ summary: row, entries }))
    const wrapper = mount(PhysicalCleanupReceipts, { props: { libraryId: 5 } })
    expect(api.list).not.toHaveBeenCalled()
    await button(wrapper, "physical_receipt_open").trigger("click")
    await flushPromises()
    expect(api.list).toHaveBeenCalledWith(5, undefined)
    expect(wrapper.text()).toContain(t("media.physical_receipt_review_required"))
    await button(wrapper, "physical_receipt_details").trigger("click")
    await flushPromises()
    expect(api.detail).toHaveBeenCalledWith(5, 12)
    expect(wrapper.text()).toContain("/test/a.mkv")
    expect(wrapper.text()).toContain("/trash/a.mkv")
    expect(wrapper.text()).toContain(t("media.physical_receipt_uncertain"))
    expect(wrapper.findAll("button").map(b => b.text())).not.toContain("Retry")
    wrapper.unmount()
  })
  it("loads older rows without replacing current evidence", async () => {
    api.list.mockResolvedValueOnce(ok({ content: [row], nextBeforeId: 12 }))
      .mockResolvedValueOnce(ok({ content: [{ ...row, id: 7, status: "completed" }], nextBeforeId: null }))
    const wrapper = mount(PhysicalCleanupReceipts, { props: { libraryId: 5 } })
    await button(wrapper, "physical_receipt_open").trigger("click")
    await flushPromises()
    await button(wrapper, "physical_receipt_more").trigger("click")
    await flushPromises()
    expect(api.list).toHaveBeenLastCalledWith(5, 12)
    expect(wrapper.text()).toContain("#12")
    expect(wrapper.text()).toContain("#7")
    expect(wrapper.text()).toContain(t("media.physical_receipt_completed"))
    wrapper.unmount()
  })
  it("distinguishes unavailable from empty and ignores an old response after closing", async () => {
    api.list.mockResolvedValueOnce({ code: 409 })
    const wrapper = mount(PhysicalCleanupReceipts, { props: { libraryId: 5 } })
    await button(wrapper, "physical_receipt_open").trigger("click")
    await flushPromises()
    expect(wrapper.text()).toContain(t("media.physical_receipt_unavailable"))
    expect(wrapper.text()).not.toContain(t("media.physical_receipt_empty"))
    let resolve: (value: unknown) => void = () => {}
    api.list.mockImplementationOnce(() => new Promise(r => { resolve = r }))
    await button(wrapper, "physical_receipt_refresh").trigger("click")
    await button(wrapper, "physical_receipt_close").trigger("click")
    resolve(ok({ content: [row], nextBeforeId: null }))
    await flushPromises()
    expect(wrapper.text()).not.toContain(row.path)
    wrapper.unmount()
  })
})

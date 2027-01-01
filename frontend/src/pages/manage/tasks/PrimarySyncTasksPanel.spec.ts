import { afterEach, beforeEach, describe, expect, it, vi } from "vitest"
import { flushPromises, mount } from "@vue/test-utils"
import { setToken } from "~/api/client"
import { setLocale } from "~/i18n"
import PrimarySyncTasksPanel from "./PrimarySyncTasksPanel"

const api = vi.hoisted(() => ({ list: vi.fn() }))
vi.mock("~/api/media/primarySyncTasks", async importOriginal => ({
  ...await importOriginal<typeof import("~/api/media/primarySyncTasks")>(),
  listPrimarySyncTasks: api.list,
}))
const base = { id: "receipt-1", itemId: 10, title: "Fixture work", targetId: "11111111-1111-4111-8111-111111111111",
  kind: "poster", targetEnabled: true, state: "success", metadataRevision: 2, authorityRevision: 3, policyRevision: 4,
  targetRevision: 5, currentTargetRevision: 6, receiptRevision: 7, attempts: 1, updatedAt: "2027-01-01T00:00:00Z",
  hasExpectedVersion: true, hasActualVersion: false }
const response = (page=1, total=21, rows: unknown[]=[base]) => ({ code: 200, data: { rows, total, page, pageSize: 20 } })
let wrapper: ReturnType<typeof mount> | undefined
const click = async (label: string) => { await wrapper!.findAll("button").find(b => b.text() === label)!.trigger("click"); await flushPromises() }

beforeEach(() => { setLocale("en"); setToken("fixture-token"); api.list.mockReset().mockResolvedValue(response()) })
afterEach(() => { wrapper?.unmount(); wrapper = undefined; setToken(null) })

describe("read-only primary metadata sync receipts", () => {
  it("uses backend pagination and applies work/target filters without actions", async () => {
    wrapper = mount(PrimarySyncTasksPanel); await flushPromises()
    expect(api.list).toHaveBeenLastCalledWith({ page: 1, pageSize: 20 })
    expect(wrapper.text()).toContain("Page 1/2 · 21 records")
    api.list.mockResolvedValue(response(2))
    await click("Next")
    expect(api.list).toHaveBeenLastCalledWith({ page: 2, pageSize: 20 })
    await wrapper.get('input[aria-label="Work ID"]').setValue("10")
    await wrapper.get('input[aria-label="Target ID (UUID)"]').setValue(base.targetId)
    api.list.mockResolvedValue(response(1, 1))
    await click("Filter")
    expect(api.list).toHaveBeenLastCalledWith(expect.objectContaining({ page: 1, workId: 10, targetId: base.targetId }))
    expect(wrapper.text()).toContain("Page 1/1 · 1 records")
    expect(wrapper.findAll("button").some(b => /retry|execute|confirm|resolve/i.test(b.text()))).toBe(false)
    await click("Clear")
    expect(api.list).toHaveBeenLastCalledWith(expect.objectContaining({ page: 1, workId: undefined, targetId: undefined }))
  })
  it("displays closed, empty, unavailable separately and refreshes", async () => {
    api.list.mockResolvedValue({ code: 403 })
    wrapper = mount(PrimarySyncTasksPanel); await flushPromises()
    expect(wrapper.text()).toContain("Primary metadata is not enabled.")
    api.list.mockResolvedValue(response(1, 0, [])); await click("Refresh")
    expect(wrapper.text()).toContain("Page 1/1 · 0 records")
    api.list.mockResolvedValue({ code: 409 }); await click("Refresh")
    expect(wrapper.text()).toContain("Sync receipts could not be loaded.")
  })
})
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest"
import { flushPromises, mount } from "@vue/test-utils"
import { setLocale } from "~/i18n"
import { UiSelect } from "~/ui"
import { setToken } from "~/api/client"
import ResourceGraphDialog from "./ResourceGraphDialog"
import type { GraphStatus, GraphPreview } from "~/api/media/resourceGraph"

const api = vi.hoisted(() => ({ status: vi.fn(), preview: vi.fn(), confirm: vi.fn() }))
vi.mock("~/api/media/resourceGraph", () => ({
  previewGraphIdentity:vi.fn(),confirmGraphIdentity:vi.fn(),
  getResourceGraph: (...a: unknown[]) => api.status(...a),
  previewGraphAssociation: (...a: unknown[]) => api.preview(...a),
  confirmGraphAssociation: (...a: unknown[]) => api.confirm(...a),
  getGraphMembershipTargets: vi.fn(), previewGraphMembership: vi.fn(), confirmGraphMembership: vi.fn(), previewGraphOwnership: vi.fn(), confirmGraphOwnership: vi.fn(),
}))
const resp = (data: unknown) => ({ code: 200, message: "", data })
const base: GraphStatus = { itemId: 9, title: "Synthetic work", enabled: true, visibility: "shadow_only",
  primaryLibraryId: 1, primaryLibraryName: "QA primary", legacyLibraryId: 1,
  memberships: [{ libraryId: 1, status: "included", plannedFileIds: [] }],
  units: [{ unitId: "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa", versionLabel: "Edition one" }],
  files: [
    { fileId: 8, path: "/qa/old.mp4", size: 32, availability: "Available", resourceId: "old" },
    { fileId: 12, path: "/qa/new.mp4", size: 64, availability: "Available" },
  ] }
const plan: GraphPreview = { itemId: 9, fileId: 12, path: "/qa/new.mp4", size: 64,
  previewId: "11111111-1111-1111-1111-111111111111", expiresAt: "2027-01-01T12:00:00Z",
  primaryLibraryId: 1, visibility: "shadow_only", warnings: [], mode: "new_unit" }

let wrapper: ReturnType<typeof mount> | undefined
beforeEach(() => {
  setLocale("en"); setToken("synthetic-session")
  vi.clearAllMocks()
  api.status.mockResolvedValue(resp(base)); api.preview.mockResolvedValue(resp(plan))
})
afterEach(() => {
  wrapper?.unmount(); wrapper = undefined
  document.querySelectorAll('[data-slot="dialog-layer"]').forEach(el => el.remove())
  setToken(null)
})
function button(text: string): HTMLButtonElement {
  const b = [...document.querySelectorAll<HTMLButtonElement>('[data-slot="dialog-popup"] button')].find(x => x.textContent?.trim() === text)
  if (!b) throw Error("button not found: " + text)
  return b
}
async function show() {
  const close = vi.fn()
  wrapper = mount(ResourceGraphDialog, { props: { itemId: 9, open: true, onClose: close }, attachTo: document.body })
  await flushPromises()
  return { wrapper, close }
}

describe("resource graph management dialog", () => {
  it("shows actual view-only primary and legacy states without write controls when disabled", async () => {
    api.status.mockResolvedValue(resp({ ...base, enabled: false, reason: "resource_graph_writes_closed" }))
    const { close } = await show()
    expect(document.body.textContent).toContain("QA primary")
    expect(document.body.textContent).toContain("Production writes are not enabled")
    expect(document.body.textContent).toContain("/qa/old.mp4")
    expect(document.body.textContent).not.toContain("Verify and preview")
    button("Close").click(); expect(close).toHaveBeenCalledOnce()
    expect(api.preview).not.toHaveBeenCalled(); expect(api.confirm).not.toHaveBeenCalled()
  })
  it("explicitly previews and confirms, preserving the exact request after an unknown response", async () => {
    const { wrapper: w, close } = await show()
    expect(button("Verify and preview").disabled).toBe(true)
    w.findAllComponents(UiSelect)[0].vm.$emit("update:modelValue", 12); await flushPromises()
    button("Verify and preview").click(); await flushPromises()
    expect(api.preview).toHaveBeenCalledWith(9, 12, "")
    expect(document.body.textContent).toContain("Review this association")
    expect(api.confirm).not.toHaveBeenCalled()
    api.confirm.mockResolvedValueOnce({ code: undefined, message: "network" }).mockResolvedValueOnce(resp({ itemId: 9, fileId: 12, resourceId: "new", unitId: "unit" }))
    button("Confirm association").click(); await flushPromises()
    expect(button("Close").disabled).toBe(true)
    expect(document.body.textContent).toContain("Confirmation outcome is unknown")
    button("Close").click(); expect(close).not.toHaveBeenCalled()
    expect(api.confirm).toHaveBeenCalledTimes(1)
    button("Retry same request").click(); await flushPromises()
    expect(api.confirm).toHaveBeenCalledTimes(2)
    expect(api.confirm.mock.calls[0]).toEqual(api.confirm.mock.calls[1])
    expect(api.status).toHaveBeenCalledTimes(2)
    expect(document.body.textContent).toContain("Association confirmed")
  })
  it("does not reuse a preview or uncertain request across a new authentication session", async () => {
    const { wrapper: w } = await show()
    w.findAllComponents(UiSelect)[0].vm.$emit("update:modelValue", 12); await flushPromises()
    button("Verify and preview").click(); await flushPromises()
    api.confirm.mockResolvedValue({ code: undefined, message: "network" })
    button("Confirm association").click(); await flushPromises()
    setToken("different-session"); await flushPromises()
    expect(document.body.textContent).toContain("sign-in session changed")
    expect(document.body.textContent).not.toContain("Retry same request")
    expect(api.confirm).toHaveBeenCalledTimes(1)
  })
  it("shows history but offers actions only for included secondary libraries", async () => {
    api.status.mockResolvedValue(resp({ ...base, ownershipRevision: 3, memberships: [
      { libraryId: 1, libraryName: "QA primary", status: "included", plannedFileIds: [8] },
      { libraryId: 2, libraryName: "QA secondary", status: "included", plannedFileIds: [8] },
      { libraryId: 3, libraryName: "Blocked secondary", status: "included", plannedFileIds: [], reason: "resource_graph_target_visibility_conflict" },
      { libraryId: 4, libraryName: "Former secondary", status: "excluded", plannedFileIds: [] },
    ] }))
    await show()
    const buttons = [...document.querySelectorAll<HTMLButtonElement>('[data-slot="dialog-popup"] button')].map(x=>x.getAttribute("aria-label"))
    expect(buttons).toContain("Change planned sources QA secondary")
    expect(buttons).toContain("Remove library inclusion QA secondary")
    expect(buttons).toContain("Remove library inclusion Blocked secondary")
    expect(buttons).not.toContain("Change planned sources Blocked secondary")
    expect(buttons).not.toContain("Remove library inclusion QA primary")
    expect(buttons).not.toContain("Remove library inclusion Former secondary")
    expect(document.body.textContent).toContain("Removed (history) Former secondary")
  })
})

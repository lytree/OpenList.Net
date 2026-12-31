import { afterEach, beforeEach, describe, expect, it, vi } from "vitest"
import { flushPromises, mount } from "@vue/test-utils"
import { setLocale } from "~/i18n"
import { UiCheckbox, UiSelect } from "~/ui"
import { setToken } from "~/api/client"
import ResourceGraphMembershipDialog from "./ResourceGraphMembershipDialog"
import type { GraphFile, GraphMembershipPreview, GraphMembershipAction, GraphMembership } from "~/api/media/resourceGraph"

const api = vi.hoisted(() => ({ targets: vi.fn(), preview: vi.fn(), confirm: vi.fn() }))
vi.mock("~/api/media/resourceGraph", () => ({
  previewGraphIdentity:vi.fn(),confirmGraphIdentity:vi.fn(),
  getGraphMembershipTargets: (...a: unknown[]) => api.targets(...a),
  previewGraphMembership: (...a: unknown[]) => api.preview(...a),
  confirmGraphMembership: (...a: unknown[]) => api.confirm(...a),
}))
const resp = (data: unknown) => ({ code: 200, message: "", data })
const files: GraphFile[] = [
  { fileId: 11, path: "/qa/one.mp4", size: 4, availability: "Available", resourceId: "r1" },
  { fileId: 12, path: "/qa/two.mp4", size: 4, availability: "Available", resourceId: "r2" },
  { fileId: 13, path: "/qa/no-link.mp4", size: 4, availability: "Available" },
]
const preview: GraphMembershipPreview = { previewId: "22222222-2222-2222-2222-222222222222",
  expiresAt: "2027-01-01T00:00:00Z", itemId: 9, primaryLibraryId: 1, primaryLibraryName: "QA primary",
  targetLibraryId: 2, targetLibraryName: "QA target", targetPrivate: true, mode: "metadata_only", operation: "include",
  sources: [], visibility: "shadow_only" }

let wrapper: ReturnType<typeof mount> | undefined
beforeEach(() => {
  vi.clearAllMocks(); setLocale("en"); setToken("membership-session")
  api.targets.mockResolvedValue(resp({ visibility: "shadow_only", primaryLibraryId: 1, targets: [
    { libraryId: 2, name: "QA target", private: true },
    { libraryId: 3, name: "Blocked target", private: false, reason: "resource_graph_target_visibility_conflict" },
  ] }))
})
afterEach(() => {
  wrapper?.unmount(); wrapper = undefined
  document.querySelectorAll('[data-slot="dialog-layer"]').forEach(el => el.remove()); setToken(null)
})
function button(label: string) {
  const element = [...document.querySelectorAll<HTMLButtonElement>('[data-slot="dialog-popup"] button')].find(el=>el.textContent?.trim()===label)
  if (!element) throw Error("button missing: " + label)
  return element
}
async function show(operation: GraphMembershipAction = "include", membership: GraphMembership | null = null) {
  const close = vi.fn(), changed = vi.fn().mockResolvedValue(undefined)
  const w = mount(ResourceGraphMembershipDialog, { props: { itemId: 9, files, operation, membership, onClose: close, onChanged: changed }, attachTo: document.body })
  wrapper = w; await flushPromises(); return { w, close, changed }
}

describe("resource graph inclusion confirmation", () => {
  it("requires an explicit target and scope, and metadata-only submits no source IDs", async () => {
    const { w, changed } = await show()
    expect(button("Verify and preview").disabled).toBe(true)
    w.findAllComponents(UiSelect)[0].vm.$emit("update:modelValue", 2); await flushPromises()
    expect(button("Verify and preview").disabled).toBe(true)
    w.findAllComponents(UiSelect)[1].vm.$emit("update:modelValue", "metadata_only"); await flushPromises()
    api.preview.mockResolvedValue(resp(preview))
    button("Verify and preview").click(); await flushPromises()
    expect(api.preview).toHaveBeenCalledWith(9, 2, [], "include")
    expect(document.body.textContent).toContain("QA primary")
    expect(document.body.textContent).toContain("QA target")
    expect(document.body.textContent).toContain("Metadata only (0 sources)")
    expect(api.confirm).not.toHaveBeenCalled()
    api.confirm.mockResolvedValue(resp({ itemId: 9, libraryId: 2, ownershipRevision: 2 }))
    button("Confirm inclusion").click(); await flushPromises()
    expect(changed).toHaveBeenCalledOnce()
    expect(document.body.textContent).toContain("Primary ownership is unchanged")
  })
  it("only selects linked sources and retries the exact receipt after a lost response", async () => {
    const { w, close } = await show()
    w.findAllComponents(UiSelect)[0].vm.$emit("update:modelValue", 3); await flushPromises()
    w.findAllComponents(UiSelect)[1].vm.$emit("update:modelValue", "explicit_sources"); await flushPromises()
    expect(button("Verify and preview").disabled).toBe(true)
    expect(w.findAllComponents(UiCheckbox)).toHaveLength(2)
    w.findAllComponents(UiCheckbox)[0].vm.$emit("update:modelValue", true); await flushPromises()
    expect(button("Verify and preview").disabled).toBe(true) // blocked target
    w.findAllComponents(UiSelect)[0].vm.$emit("update:modelValue", 2); await flushPromises()
    api.preview.mockResolvedValue(resp({ ...preview, mode: "explicit_sources", sources: [{ fileId: 11, path: files[0].path, size: 4 }] }))
    button("Verify and preview").click(); await flushPromises()
    expect(api.preview).toHaveBeenCalledWith(9, 2, [11], "include")
    api.confirm.mockResolvedValueOnce({ code: undefined, message: "network" }).mockResolvedValueOnce(resp({ itemId: 9, libraryId: 2, ownershipRevision: 2 }))
    button("Confirm inclusion").click(); await flushPromises()
    expect(button("Close").disabled).toBe(true)
    button("Close").click(); expect(close).not.toHaveBeenCalled()
    button("Retry same request").click(); await flushPromises()
    expect(api.confirm.mock.calls[0]).toEqual(api.confirm.mock.calls[1])
  })
  it("changes only the fixed target scope after an explicit replacement preview", async () => {
    const { w, changed } = await show("replace_sources", { libraryId: 2, libraryName: "QA target", status: "included", plannedFileIds: [11] })
    expect(api.targets).not.toHaveBeenCalled()
    expect(document.body.textContent).toContain("Change planned sources")
    expect(button("Verify and preview").disabled).toBe(true)
    expect(w.findAllComponents(UiSelect)).toHaveLength(1)
    w.findAllComponents(UiSelect)[0].vm.$emit("update:modelValue", "metadata_only"); await flushPromises()
    api.preview.mockResolvedValue(resp({ ...preview, operation: "replace_sources" }))
    button("Verify and preview").click(); await flushPromises()
    expect(api.preview).toHaveBeenCalledWith(9, 2, [], "replace_sources")
    api.confirm.mockResolvedValue(resp({ itemId: 9, libraryId: 2, ownershipRevision: 3 }))
    button("Confirm scope change").click(); await flushPromises()
    expect(api.confirm.mock.calls[0][3]).toBe("replace_sources")
    expect(changed).toHaveBeenCalledOnce()
    expect(document.body.textContent).toContain("Planned sources changed")
  })
  it("reviews logical removal without source selection and preserves the remove action after an unknown reply", async () => {
    const { w, changed } = await show("remove", { libraryId: 2, libraryName: "QA target", status: "included", plannedFileIds: [11] })
    expect(w.findAllComponents(UiSelect)).toHaveLength(0)
    expect(document.body.textContent).toContain("Original work, files, other libraries, favorites and viewing history")
    api.preview.mockResolvedValue(resp({ ...preview, mode: "remove", operation: "remove", plannedSourceCount: 1 }))
    button("Review removal impact").click(); await flushPromises()
    expect(api.preview).toHaveBeenCalledWith(9, 2, [], "remove")
    api.confirm.mockResolvedValueOnce({ code: undefined, message: "lost" })
      .mockResolvedValueOnce(resp({ itemId: 9, libraryId: 2, ownershipRevision: 4, status: "excluded" }))
    button("Confirm removal").click(); await flushPromises()
    expect(button("Close").disabled).toBe(true)
    button("Retry same request").click(); await flushPromises()
    expect(api.confirm.mock.calls[0]).toEqual(api.confirm.mock.calls[1])
    expect(api.confirm.mock.calls[0][3]).toBe("remove")
    expect(changed).toHaveBeenCalledOnce()
    expect(document.body.textContent).toContain("Target library logically removed")
  })
})

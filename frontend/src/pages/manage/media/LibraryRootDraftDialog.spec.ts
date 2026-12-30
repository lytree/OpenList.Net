import { afterEach, beforeEach, describe, expect, it, vi } from "vitest"
import { enableAutoUnmount, flushPromises, mount } from "@vue/test-utils"
import { createPinia, setActivePinia } from "pinia"
import { setLocale } from "~/i18n"
import LibraryRootDraftDialog from "~/pages/manage/media/LibraryRootDraftDialog"

const api = vi.hoisted(() => ({ list: vi.fn(), preview: vi.fn(), confirm: vi.fn() }))
vi.mock("~/api/media/roots", () => ({
  mediaListRootDrafts: (...args: unknown[]) => api.list(...args),
  mediaPreviewRootDrafts: (...args: unknown[]) => api.preview(...args),
  mediaConfirmRootDrafts: (...args: unknown[]) => api.confirm(...args),
}))
vi.mock("~/components/FolderPickerDialog", () => ({ default: { render: () => null } }))
enableAutoUnmount(afterEach)
const state = (valid: boolean) => ({
  libraryId: 1,
  primary: { key: "primary:1", path: "/qa/primary", identity: "a".repeat(32), version: 7, valid, active: true },
  drafts: [], canActivate: false,
})
describe("primary root version diagnostics", () => {
  beforeEach(() => {
    setActivePinia(createPinia())
    setLocale("en")
    Object.values(api).forEach(mock => mock.mockReset())
  })
  afterEach(() => { document.body.innerHTML = "" })
  it("shows the persistent primary version, never an activation switch", async () => {
    api.list.mockResolvedValue({ code: 200, message: "", data: state(true) })
    const wrapper = mount(LibraryRootDraftDialog, { props: { id: 1, name: "QA" }, attachTo: document.body })
    await flushPromises()
    const popup = document.body.querySelector('[data-slot="dialog-popup"]')!
    expect(popup.textContent).toContain("/qa/primary")
    expect(popup.textContent).toContain("Root version 7")
    expect(popup.querySelector('[title="' + "a".repeat(32) + '"]')).toBeTruthy()
    expect(api.preview).not.toHaveBeenCalled()
    wrapper.unmount()
  })
  it("invalid identity is visible and saving a new root draft is disabled", async () => {
    api.list.mockResolvedValue({ code: 200, message: "", data: state(false) })
    const wrapper = mount(LibraryRootDraftDialog, { props: { id: 1, name: "QA" }, attachTo: document.body })
    await flushPromises()
    const popup = document.body.querySelector('[data-slot="dialog-popup"]')!
    expect(popup.textContent).toContain("Root identity needs review")
    const preview = Array.from(popup.querySelectorAll("button")).find(b => (b.textContent ?? "").trim() === "Preview changes")!
    expect(preview).toBeTruthy()
    expect(preview.disabled).toBe(true)
    expect(api.preview).not.toHaveBeenCalled()
    wrapper.unmount()
  })
})

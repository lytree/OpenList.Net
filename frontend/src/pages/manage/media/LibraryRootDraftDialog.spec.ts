import { afterEach, beforeEach, describe, expect, it, vi } from "vitest"
import { enableAutoUnmount, flushPromises, mount } from "@vue/test-utils"
import { createPinia, setActivePinia } from "pinia"
import { setLocale } from "~/i18n"
import LibraryRootDraftDialog from "~/pages/manage/media/LibraryRootDraftDialog"

const api = vi.hoisted(() => ({ list: vi.fn(), preview: vi.fn(), confirm: vi.fn(), reservePreview: vi.fn(), reserveConfirm: vi.fn() }))
vi.mock("~/api/media/roots", () => ({
  mediaListRootDrafts: (...args: unknown[]) => api.list(...args),
  mediaPreviewRootDrafts: (...args: unknown[]) => api.preview(...args),
  mediaConfirmRootDrafts: (...args: unknown[]) => api.confirm(...args),
  mediaPreviewRootReservation: (...args: unknown[]) => api.reservePreview(...args),
  mediaConfirmRootReservation: (...args: unknown[]) => api.reserveConfirm(...args),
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
  it("requires a separate explicit confirmation to reserve and never shows activation", async () => {
    const draft = { id: 19, path: "/qa/additional", active: false, conflict: false, reserved: false, reservationVersion: 0 }
    api.list.mockResolvedValue({ code: 200, message: "", data: { ...state(true), drafts: [draft] } })
    api.reservePreview.mockResolvedValue({ code: 200, data: { previewId: "preview", libraryId: 1, draftId: 19, path: draft.path, action: "reserve", reserved: false, reservationVersion: 0, canActivate: false } })
    api.reserveConfirm.mockResolvedValue({ code: 200, data: { ...state(true), drafts: [{ ...draft, reserved: true, reservationVersion: 1 }] } })
    const wrapper = mount(LibraryRootDraftDialog, { props: { id: 1, name: "QA" }, attachTo: document.body })
    await flushPromises()
    const popup = document.body.querySelector('[data-slot="dialog-popup"]')!
    const button = (name: string) => Array.from(popup.querySelectorAll("button")).find(b => b.textContent?.trim() === name)!
    button("Reserve root").click()
    await flushPromises()
    expect(api.reservePreview).toHaveBeenCalledWith(1, 19, "reserve")
    expect(api.reserveConfirm).not.toHaveBeenCalled()
    expect(button("Confirm reservation change")).toBeTruthy()
    button("Confirm reservation change").click()
    await flushPromises()
    expect(api.reserveConfirm).toHaveBeenCalledWith(1, 19, "preview", expect.any(String))
    expect(popup.textContent).toContain("Reserved · inactive")
    expect(button("Remove draft").disabled).toBe(true)
    expect(button("Release reservation")).toBeTruthy()
    wrapper.unmount()
  })
  it("allows cancelling release without changing the reserved draft", async () => {
    const draft = { id: 19, path: "/qa/additional", active: false, conflict: false, reserved: true, reservationVersion: 1 }
    api.list.mockResolvedValue({ code: 200, message: "", data: { ...state(true), drafts: [draft] } })
    api.reservePreview.mockResolvedValue({ code: 200, data: { previewId: "release", libraryId: 1, draftId: 19, path: draft.path, action: "release", reserved: true, reservationVersion: 1, canActivate: false } })
    const wrapper = mount(LibraryRootDraftDialog, { props: { id: 1, name: "QA" }, attachTo: document.body })
    await flushPromises()
    const popup = document.body.querySelector('[data-slot="dialog-popup"]')!
    Array.from(popup.querySelectorAll("button")).find(b => b.textContent?.trim() === "Release reservation")!.click()
    await flushPromises()
    expect(api.reservePreview).toHaveBeenCalledWith(1, 19, "release")
    expect(popup.querySelector('[aria-label="Review reservation"]')).toBeTruthy()
    Array.from(popup.querySelectorAll("button")).find(b => b.textContent?.trim() === "Cancel")!.click()
    await flushPromises()
    expect(api.reserveConfirm).not.toHaveBeenCalled()
    expect(popup.textContent).toContain("Reserved · inactive")
    wrapper.unmount()
  })

})

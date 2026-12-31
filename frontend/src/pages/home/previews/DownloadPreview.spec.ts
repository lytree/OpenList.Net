import { expect, it, vi } from "vitest"
import { mount, flushPromises } from "@vue/test-utils"
import { ObjType, type FsGetData } from "~/api/types"
import DownloadPreview from "./DownloadPreview"
import { t } from "~/i18n"

const { probe, render, token } = vi.hoisted(() => ({ probe: vi.fn(), render: vi.fn(), token: vi.fn() }))
vi.mock("~/api/fs", () => ({ fsPluginPreviewAvailability: probe, fsPluginPreview: render }))
vi.mock("~/api/client", () => ({ getToken: token }))
const obj = { name: "sample.txt", size: 12, type: ObjType.UNKNOWN } as FsGetData

it("keeps ordinary download fallback, previews only on explicit action and escapes text", async () => {
  token.mockReturnValue("fixture")
  probe.mockResolvedValue({ code: 200, data: { available: true } })
  render.mockResolvedValue({ code: 200, data: { available: true, kind: "text", contentBase64: btoa("<b>safe text</b>") } })
  const wrapper = mount(DownloadPreview, { props: { obj, path: "/fixture/sample.txt", download_url: "/fixture/raw" } })
  await flushPromises()
  expect(probe).toHaveBeenCalledTimes(1); expect(render).not.toHaveBeenCalled()
  const button = wrapper.findAll("button").find(el => el.text() === t("home.preview.plugin_preview"))
  await button!.trigger("click"); await flushPromises()
  expect(render).toHaveBeenCalledTimes(1)
  expect(wrapper.get("pre").text()).toBe("<b>safe text</b>")
  expect(wrapper.find("pre b").exists()).toBe(false)
  await wrapper.setProps({ path: "/fixture/another.txt" }); await flushPromises()
  expect(wrapper.find("pre").exists()).toBe(false)
  wrapper.unmount()
  probe.mockClear(); render.mockClear()
})

it("does not probe guest browsing or remove the normal fallback", async () => {
  token.mockReturnValue("")
  const wrapper = mount(DownloadPreview, { props: { obj, path: "/fixture/sample.txt", download_url: "/fixture/raw" } })
  await flushPromises()
  expect(probe).not.toHaveBeenCalled()
  expect(wrapper.text()).toContain(t("home.preview.no_inline_preview"))
  expect(wrapper.text()).not.toContain(t("home.preview.plugin_preview"))
  wrapper.unmount()
})
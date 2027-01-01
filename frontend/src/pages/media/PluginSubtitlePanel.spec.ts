import { expect, it, vi } from "vitest"
import { mount, flushPromises } from "@vue/test-utils"
import type { MediaFile } from "~/api/media"
import { t } from "~/i18n"
import { setToken } from "~/api/client"
import PluginSubtitlePanel from "./PluginSubtitlePanel"

const { enabled, search, verify } = vi.hoisted(() => ({ enabled: vi.fn(), search: vi.fn(), verify: vi.fn() }))
vi.mock("~/api/media", () => ({ mediaPluginSubtitleEnabled: enabled, mediaPluginSubtitleSearch: search, mediaPluginSubtitleVerify: verify }))
const files = [{ id: 4, path: "/fixture/episode.mp4" }] as MediaFile[]

it("requires an explicit plugin candidate search and exact media file selection", async () => {
  enabled.mockResolvedValue({ code: 200, data: true })
  search.mockResolvedValue({ code: 200, data: [{ ticket: "fixture", language: "en", format: "srt", version: "v1", season: 2, episode: 3 }] })
  const wrapper = mount(PluginSubtitlePanel, { props: { itemId: 7, files, language: "en", active: true } })
  await flushPromises()
  expect(search).not.toHaveBeenCalled()
  const button = wrapper.findAll("button").find(el => el.text() === t("media.subtitle_plugin_search"))
  await button!.trigger("click"); await flushPromises()
  expect(search).toHaveBeenCalledTimes(1)
  expect(search.mock.calls[0]!.slice(0, 3)).toEqual([7, 4, "en"])
  expect(wrapper.text()).toContain("S2 E3")
  expect(verify).not.toHaveBeenCalled()
  await wrapper.setProps({ active: false }); await flushPromises()
  expect(wrapper.text()).not.toContain("S2 E3")
  wrapper.unmount()
  search.mockClear(); enabled.mockClear()
})

it("keeps the optional subtitle path hidden when default gate is off", async () => {
  enabled.mockResolvedValue({ code: 200, data: false })
  const wrapper = mount(PluginSubtitlePanel, { props: { itemId: 7, files, language: "en", active: true } })
  await flushPromises()
  expect(wrapper.text()).not.toContain(t("media.subtitle_plugin_search"))
  expect(search).not.toHaveBeenCalled()
  wrapper.unmount()
})
it("binds the selected library and drops earlier account results rather than downloading a stale candidate", async () => {
  setToken("synthetic-session")
  enabled.mockResolvedValue({ code: 200, data: true })
  let resolve!: (value: unknown) => void
  search.mockReset().mockReturnValueOnce(new Promise(ok => { resolve = ok }))
  const wrapper = mount(PluginSubtitlePanel, { props: { itemId: 7, libraryId: 12, files, language: "en", active: true } })
  try {
    await flushPromises()
    await wrapper.findAll("button").find(el => el.text() === t("media.subtitle_plugin_search"))!.trigger("click")
    expect(search.mock.calls[0]![4]).toBe(12)
    setToken("another-session")
    resolve({ code: 200, data: [{ ticket: "private", language: "en", format: "srt", version: "Private previous account" }] })
    await flushPromises()
    expect(wrapper.text()).not.toContain("Private previous account")
    expect(verify).not.toHaveBeenCalled()
  } finally {
    wrapper.unmount(); setToken(null)
  }
})
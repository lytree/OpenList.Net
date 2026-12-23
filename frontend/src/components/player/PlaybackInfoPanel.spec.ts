// @vitest-environment jsdom
import { afterEach, beforeAll, describe, expect, it, vi } from "vitest"
import { enableAutoUnmount, mount } from "@vue/test-utils"
import { nextTick } from "vue"
import { setLocale, t } from "~/i18n"
import PlaybackInfoPanel from "./PlaybackInfoPanel"
import { type PlaybackInfoSnapshot } from "./playbackInfo"

setLocale("zh")
enableAutoUnmount(afterEach)
beforeAll(() => {
  ;(globalThis as unknown as { ResizeObserver: unknown }).ResizeObserver = class {
    observe() {}
    unobserve() {}
    disconnect() {}
  }
})

function snapshot(overrides: Partial<PlaybackInfoSnapshot> = {}): PlaybackInfoSnapshot {
  return {
    mode: "video_transcode",
    modeLabelKey: "media.playback_mode_hls",
    qualityId: "720p",
    qualityLabel: "720P",
    container: "hls",
    reasons: ["container-unsupported", "video-transcode"],
    bitrate: 2_000_000,
    video: { codec: "hevc", width: 3840, height: 2160, fps: 24000 / 1001 },
    audio: { codec: "ac3", label: "English", channels: 6, language: "eng" },
    subtitle: { label: "简体", language: "chi" },
    actions: [{ id: "retry", labelKey: "media.playback_action_retry" }],
    failure: { code: "timeout", labelKey: "media.fail_timeout" },
    retries: { used: 2, max: 3 },
    sessionId: "sess-1",
    metrics: { firstFrame: [1200, 800, 900], seek: [300], resume: [0.4] },
    ...overrides,
  }
}

describe("PlaybackInfoPanel", () => {
  afterEach(() => {
    vi.restoreAllMocks()
  })

  it("关闭时不渲染；打开后显示方式、原因、轨道、重试与采样原值 / 中位数", () => {
    const closed = mount(PlaybackInfoPanel, {
      props: { open: false, info: snapshot(), diagnostics: "OpenList playback diagnostics" },
    })
    expect(closed.find(".ol-playback-info-panel").exists()).toBe(false)

    const wrapper = mount(PlaybackInfoPanel, {
      props: { open: true, info: snapshot(), diagnostics: "OpenList playback diagnostics" },
    })
    const text = wrapper.text()
    expect(text).toContain(t("media.playback_info_title"))
    expect(text).toContain(t("media.playback_mode_hls"))
    expect(text).toContain("720P · hls")
    expect(text).toContain(t("media.play_reason_container_unsupported"))
    expect(text).toContain(t("media.play_reason_video_transcode"))
    expect(text).toContain("hevc · 3840×2160 · 23.98 fps")
    expect(text).toContain("ac3 · English / eng · 6ch")
    expect(text).toContain("简体 / chi")
    expect(text).toContain("2/3")
    expect(text).toContain("1200ms / 800ms / 900ms")
    expect(text).toContain("中位数 900ms")
    expect(text).toContain("300ms")
    expect(text).toContain("0.4s")
    expect(wrapper.get(".ol-playback-info-failure").text()).toContain(t("media.fail_timeout"))
  })

  it("点击操作按钮向父组件发出 action，关闭按钮发出 close", async () => {
    const wrapper = mount(PlaybackInfoPanel, {
      props: { open: true, info: snapshot(), diagnostics: "diag" },
    })
    await wrapper.get('[data-action="retry"]').trigger("click")
    await wrapper.get(".ol-playback-info-head button").trigger("click")
    expect(wrapper.emitted("action")).toEqual([["retry"]])
    expect(wrapper.emitted("close")).toHaveLength(1)
  })

  it("复制诊断调用剪贴板并显示已复制；无采样时给出提示", async () => {
    const writeText = vi.fn().mockResolvedValue(undefined)
    Object.defineProperty(navigator, "clipboard", { value: { writeText }, configurable: true })
    const wrapper = mount(PlaybackInfoPanel, {
      props: {
        open: true,
        info: snapshot({ failure: null, metrics: { firstFrame: [], seek: [], resume: [] } }),
        diagnostics: "OpenList playback diagnostics\nmode: video_transcode",
      },
    })
    expect(wrapper.text()).toContain(t("media.playback_info_no_samples"))
    const copy = wrapper.get(".ol-playback-info-copy")
    expect(copy.text()).toBe(t("media.playback_info_copy"))
    await copy.trigger("click")
    await nextTick()
    expect(writeText).toHaveBeenCalledWith("OpenList playback diagnostics\nmode: video_transcode")
    expect(wrapper.get(".ol-playback-info-copy").text()).toBe(t("media.playback_info_copied"))
  })
})

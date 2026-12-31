// @vitest-environment jsdom
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest"
import { enableAutoUnmount, flushPromises, mount } from "@vue/test-utils"
import { nextTick } from "vue"
import { setLocale, t } from "~/i18n"
import MediaPlayer from "./MediaPlayer"
import { http, setToken } from "~/api/client"

vi.mock("~/components/player/VideoJsStage", () => ({
  default: { name: "VideoJsStage", props: ["command", "reloadKey", "restrictedSource", "compatibilitySource"], render: () => null },
}))

enableAutoUnmount(afterEach)
beforeEach(() => {
  vi.stubGlobal("innerWidth", 1440)
  localStorage.removeItem("media.panel.folded")
})
afterEach(() => vi.unstubAllGlobals())

const props = {
  src: "/video.webm", itemId: 12, filePath: "/b.mp4",
  episodes: ["a", "b"].map(name => ({ name, path: "/" + name + ".mp4", size: 1024 })),
  queueItems: [{ id: 12, name: "Alpha" }, { id: 31, name: "Bravo" }],
}

describe("共享播放器侧栏", () => {
  it("单文件作品也能从片单切换，倒序后仍按作品 id 导航", async () => {
    const player = mount(MediaPlayer, { props: { ...props, episodes: props.episodes.slice(1) } })
    expect(player.get('[aria-current="true"]').text()).toContain("Alpha")
    await player.get(".ol-episode-tools button").trigger("click")
    await player.get(".ol-player-episode").trigger("click")
    expect(player.emitted("queueItem")).toEqual([[31]])
    expect(player.emitted("episode")).toBeUndefined()
  })

  it("片单和文件搜索分开，切集发送原始路径，换作品回到片单", async () => {
    const player = mount(MediaPlayer, { props })
    await player.get('input[type="search"]').setValue("missing")
    expect(player.find(".ol-list-empty").exists()).toBe(true)
    await player.findAll(".ol-player-list-tabs button")[1]!.trigger("click")
    expect(player.get('[aria-current="true"]').text()).toContain("b")
    await player.get(".ol-player-episode").trigger("click")
    expect(player.emitted("episode")).toEqual([["/a.mp4"]])
    await player.setProps({ itemId: 31 })
    expect(player.get('[aria-current="true"]').text()).toContain("Bravo")
  })

  it("手机选集打开后焦点进入面板，Esc 收起并恢复焦点", async () => {
    vi.stubGlobal("innerWidth", 390)
    const player = mount(MediaPlayer, { props, attachTo: document.body })
    const toggle = player.get("button.ol-player-action[aria-expanded]")
    await toggle.trigger("click")
    expect(document.activeElement).toBe(player.get(".ol-list-close").element)
    await player.get(".ol-list-close").trigger("keydown", { key: "Escape" })
    expect(player.find(".ol-player-episodes").exists()).toBe(false)
    expect(document.activeElement).toBe(toggle.element)
  })

  it("窄屏默认折叠，选中后收起，不改变桌面偏好", async () => {
    vi.stubGlobal("innerWidth", 390)
    const player = mount(MediaPlayer, { props })
    const toggle = player.get("button.ol-player-action[aria-expanded]")
    expect(toggle.attributes("aria-expanded")).toBe("false")
    await toggle.trigger("click")
    await player.findAll(".ol-player-episode")[1]!.trigger("click")
    expect(player.emitted("queueItem")).toEqual([[31]])
    expect(toggle.attributes("aria-expanded")).toBe("false")
    expect(localStorage.getItem("media.panel.folded")).toBeNull()
  })
})

describe("附加根站内受限播放", () => {
  it("保留站内源和重试，不出现外部播放器或转码备选", async () => {
    const player = mount(MediaPlayer, { props: { ...props, fileId: 9, restrictedSource: true } })
    const stage = player.findComponent({ name: "VideoJsStage" })
    expect(stage.props("restrictedSource")).toBe(true)
    expect(player.find(".ol-player-external").exists()).toBe(false)
    stage.vm.$emit("error", "network", ["remux", "auto"])
    await nextTick()
    expect(player.emitted("sourceError")).toHaveLength(1)
    expect(player.findAll(".ol-mediaplayer-problem-actions button")).toHaveLength(1)
    expect(player.findAll(".ol-mediaplayer-problem-actions button")[0]!.text()).toBe(t("media.retry"))
    await player.setProps({ restrictedSource: false })
    expect(player.find(".ol-player-external").exists()).toBe(true)
  })
})

describe("受控短片兼容转码", () => {
  const scoped = {...props, fileId: 9, restrictedSource: true, protectedTransportAvailable: true, protectedTranscodeAvailable: true}
  const grant = "a".repeat(64)
  const url = "/api/media/playback/protected/transcode-stream?grant=" + grant
  const response = () => ({code:200,message:"",data:{url,expiresAt:new Date(Date.now()+60_000).toISOString()}})
  beforeEach(() => setToken("isolated-test-user"))
  afterEach(() => setToken(""))

  it("大型媒体仅有 HLS 证据时不启用直链或 mpv，并在撤销时清除会话", async () => {
    const hls = "/api/media/playback/protected/hls/index.m3u8?grant="+grant
    const post = vi.spyOn(http,"post").mockResolvedValue({code:200,message:"",data:{url:hls,expiresAt:new Date(Date.now()+60_000).toISOString()}})
    const wrapper = mount(MediaPlayer,{props:{...scoped,protectedTransportAvailable:false,protectedTranscodeAvailable:false,protectedHlsAvailable:true}})
    const stage=wrapper.findComponent({name:"VideoJsStage"})
    expect(wrapper.find(".ol-player-external").exists()).toBe(false)
    await wrapper.get(".ol-player-compatibility").trigger("click");await flushPromises()
    expect(stage.props("compatibilitySource")).toBe(hls)
    expect(post).toHaveBeenCalledWith("/media/playback/protected/hls",{itemId:12,fileId:9})
    await wrapper.setProps({protectedHlsAvailable:false})
    expect(stage.props("compatibilitySource")).toBe("")
    expect(wrapper.find(".ol-player-compatibility").exists()).toBe(false)
    expect(post).toHaveBeenCalledWith("/media/playback/protected/revoke",{token:grant})
  })

  it("仅证据可用时显式换源，回原画时撤销能力且不触碰父组件原源", async () => {
    const post = vi.spyOn(http,"post").mockResolvedValue(response())
    const wrapper = mount(MediaPlayer, {props:scoped})
    const stage = wrapper.findComponent({name:"VideoJsStage"})
    const toggle = wrapper.get(".ol-player-compatibility")
    await toggle.trigger("click");await flushPromises()
    expect(stage.props("compatibilitySource")).toBe(url)
    expect(toggle.attributes("aria-pressed")).toBe("true")
    expect(post).toHaveBeenCalledWith("/media/playback/protected/transcode",{itemId:12,fileId:9})
    await toggle.trigger("click");await flushPromises()
    expect(stage.props("compatibilitySource")).toBe("")
    expect(post).toHaveBeenCalledWith("/media/playback/protected/revoke",{token:grant})
    expect(wrapper.emitted("sourceError")).toBeUndefined()
    await wrapper.setProps({protectedTranscodeAvailable:false})
    expect(wrapper.find(".ol-player-compatibility").exists()).toBe(false)
  })

  it("中短视频仅有HLS证据时显式使用分片源，并保持原视频地址", async () => {
    const hls = "/api/media/playback/protected/hls/index.m3u8?grant="+grant
    const post = vi.spyOn(http,"post").mockResolvedValue({code:200,message:"",data:{url:hls,expiresAt:new Date(Date.now()+60_000).toISOString()}})
    const wrapper = mount(MediaPlayer,{props:{...scoped,protectedTranscodeAvailable:false,protectedHlsAvailable:true}})
    const stage=wrapper.findComponent({name:"VideoJsStage"})
    await wrapper.get(".ol-player-compatibility").trigger("click");await flushPromises()
    expect(stage.props("compatibilitySource")).toBe(hls)
    expect(post).toHaveBeenCalledWith("/media/playback/protected/hls",{itemId:12,fileId:9})
    await wrapper.get(".ol-player-compatibility").trigger("click")
    expect(stage.props("compatibilitySource")).toBe("")
  })

  it("晚到授权随换集被丢弃并撤销，不给下一文件使用", async () => {
    let finish: (value: ReturnType<typeof response>)=>void = () => {}
    const pending = new Promise<ReturnType<typeof response>>(resolve => {finish=resolve})
    const post = vi.spyOn(http,"post").mockReturnValueOnce(pending).mockResolvedValue(response())
    const wrapper = mount(MediaPlayer, {props:scoped})
    const stage = wrapper.findComponent({name:"VideoJsStage"})
    await wrapper.get(".ol-player-compatibility").trigger("click")
    await wrapper.setProps({fileId:10,src:"/other.mp4",filePath:"/other.mp4"})
    finish(response());await flushPromises()
    expect(stage.props("compatibilitySource")).toBe("")
    expect(post).toHaveBeenCalledWith("/media/playback/protected/revoke",{token:grant})
  })

  it("兼容播放错误撤销并回退；更换账号立即移除会话，不用新账号撤销旧授权", async () => {
    const post = vi.spyOn(http,"post").mockResolvedValue(response())
    const wrapper = mount(MediaPlayer, {props:scoped})
    const stage = wrapper.findComponent({name:"VideoJsStage"})
    await wrapper.get(".ol-player-compatibility").trigger("click");await flushPromises()
    stage.vm.$emit("compatibilityError");await nextTick()
    expect(stage.props("compatibilitySource")).toBe("")
    expect(post).toHaveBeenCalledWith("/media/playback/protected/revoke",{token:grant})
    await wrapper.get(".ol-player-compatibility").trigger("click");await flushPromises()
    post.mockClear()
    setToken("another-account")
    await nextTick()
    expect(stage.props("compatibilitySource")).toBe("")
    expect(post).not.toHaveBeenCalled()
    setToken("")
    await nextTick()
    expect(wrapper.find(".ol-player-compatibility").exists()).toBe(false)
  })
})

describe("播放失败横幅与换版本", () => {
  it("最终失败时展示具体原因、重试与可用备用方案，并能多版本切换", async () => {
    setLocale("zh")
    const player = mount(MediaPlayer, {
      props: {
        ...props,
        versions: [
          { id: 12, label: "alpha-1080p.mp4 · 1080p" },
          { id: 13, label: "alpha-720p.mp4 · 720p" },
        ],
      },
    })
    const stage = player.findComponent({ name: "VideoJsStage" })

    stage.vm.$emit("error", "network", ["remux", "auto"])
    await nextTick()

    const problem = player.get(".ol-mediaplayer-problem")
    expect(problem.classes()).toContain("is-fatal")
    expect(problem.text()).toContain(t("media.play_failed_reason", { reason: t("media.fail_network") }))

    const actions = player.findAll(".ol-mediaplayer-problem-actions button")
    expect(actions.map((button) => button.text())).toEqual([
      t("media.retry"),
      t("media.playback_action_remux"),
      t("media.playback_action_hls"),
    ])

    // 点备用方案：横幅收起，命令转发给播放器（父组件负责重新加载 / 换档）
    await actions[1]!.trigger("click")
    await nextTick()
    expect(player.find(".ol-mediaplayer-problem").exists()).toBe(false)
    expect((stage.props("command") as { id: string; seq: number }).id).toBe("remux")

    // 再失败一次，从横幅里的版本下拉切换其它版本
    stage.vm.$emit("error", "decode", [])
    await nextTick()
    const select = player.get(".ol-mediaplayer-problem-version")
    expect(select.findAll("option").map((option) => option.text())).toEqual([
      t("media.switch_version"),
      "alpha-1080p.mp4 · 1080p",
      "alpha-720p.mp4 · 720p",
    ])
    await select.setValue("13")
    expect(player.emitted("versionChange")).toEqual([[13]])
  })

  it("没有多版本且无备用方案时只提供重试，重试递增 reloadKey", async () => {
    setLocale("zh")
    const player = mount(MediaPlayer, { props })
    const stage = player.findComponent({ name: "VideoJsStage" })
    stage.vm.$emit("error", "timeout", [])
    await nextTick()
    expect(player.find(".ol-mediaplayer-problem-version").exists()).toBe(false)
    const buttons = player.findAll(".ol-mediaplayer-problem-actions button")
    expect(buttons).toHaveLength(1)
    const before = Number(stage.props("reloadKey"))
    await buttons[0]!.trigger("click")
    await nextTick()
    expect(player.find(".ol-mediaplayer-problem").exists()).toBe(false)
    expect(Number(stage.props("reloadKey"))).toBe(before + 1)
    expect(player.emitted("retry")).toHaveLength(1)
  })
})

describe("移除自动联播", () => {
  it.each([true, false])("文件结束只记完成、不跳转或关闭（hasNext=%s）", async (hasNext) => {
    localStorage.setItem("media.autoNext", "true")
    localStorage.setItem("preview_video_auto_next", "true")
    vi.useFakeTimers()
    try {
      const player = mount(MediaPlayer, { props: { ...props, hasNext, hasPrev: true } })
      const stage = player.findComponent({ name: "VideoJsStage" })
      expect(player.find(".ol-player-action input[type=checkbox]").exists()).toBe(false)
      stage.vm.$emit("ended")
      await nextTick()
      vi.advanceTimersByTime(15000)
      await nextTick()
      expect(player.emitted("completed")).toEqual([[]])
      expect(player.emitted("ended")).toBeUndefined()
      expect(player.emitted("next")).toBeUndefined()
      expect(player.emitted("close")).toBeUndefined()
      expect(player.find(".ol-next-countdown").exists()).toBe(false)
      stage.vm.$emit("ended")
      expect(player.emitted("completed")).toHaveLength(1)
      stage.vm.$emit("next")
      stage.vm.$emit("prev")
      expect(player.emitted("next")).toEqual([[]])
      expect(player.emitted("prev")).toEqual([[]])
    } finally {
      vi.useRealTimers()
      localStorage.removeItem("media.autoNext")
      localStorage.removeItem("preview_video_auto_next")
    }
  })
})

import { mount, flushPromises } from "@vue/test-utils"
import { defineComponent, ref } from "vue"
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest"
import type { MediaFile } from "~/api/media"
import { mediaTrackPolicy, useMediaTracks } from "./useMediaTracks"

const api = vi.hoisted(() => ({
  subtitles: vi.fn(), danmaku: vi.fn(),
  subtitleUrl: vi.fn((id, key) => "/subtitle/" + id + "/" + key),
  danmakuUrl: vi.fn((id, key) => "/danmaku/" + id + "/" + key),
}))
vi.mock("~/api/media", () => ({
  mediaListItemSubtitles: api.subtitles, mediaListItemDanmaku: api.danmaku,
  mediaSubtitleRawUrl: api.subtitleUrl, mediaDanmakuRawUrl: api.danmakuUrl,
}))

const file = { id: 9, item_id: 1, path: "/test/movie.mp4" } as MediaFile
const id = "published:" + "a".repeat(32)
const row = (path = id, video_path: string | null = file.path, format = "srt") => ({ path, video_path, format, name: "movie.en." + format })
const policy = mediaTrackPolicy({content_protected: true, published_subtitles_available: true, published_danmaku_available: true})
const vtt = "WEBVTT\n\n00:01.000 --> 00:02.000\nFirst\n"
let harness: ReturnType<typeof useMediaTracks>, wrapper: ReturnType<typeof mount>
const item = ref(1)
const create = vi.fn(() => "blob:fixture")
const revoke = vi.fn()
const fetchMock = vi.fn()
function mountTracks() {
  wrapper=mount(defineComponent({setup() {harness=useMediaTracks(item);return () => null}}))
}
beforeEach(() => {
  vi.clearAllMocks()
  item.value=1
  api.subtitles.mockResolvedValue({code:200,data:[]})
  api.danmaku.mockResolvedValue({code:200,data:[]})
  fetchMock.mockResolvedValue({ok:true,headers:new Headers({"content-type":"text/plain"}),text:async()=>vtt})
  vi.stubGlobal("fetch",fetchMock)
  vi.stubGlobal("URL",class extends URL {static createObjectURL=create;static revokeObjectURL=revoke})
})
afterEach(() => {wrapper?.unmount();vi.unstubAllGlobals()})

describe("published player tracks", () => {
  it("requires explicit published capability; legacy attached roots stay closed", () => {
    expect(mediaTrackPolicy({additional_read_only:true,published_subtitles_available:true})).toEqual({restricted:true,subtitles:false,danmaku:false})
    expect(mediaTrackPolicy({content_protected:true})).toEqual({restricted:true,subtitles:false,danmaku:false})
    expect(mediaTrackPolicy({})).toEqual({restricted:false,subtitles:true,danmaku:true})
  })
  it("accepts only opaque evidence for the exact file and supported kind; no fallback", async () => {
    mountTracks()
    api.subtitles.mockResolvedValue({code:200,data:[row("/test/raw.srt"),row(id,null),row(id,"/other.mp4"),row(id,file.path,"ass"),row(id,file.path,"vtt")]})
    api.danmaku.mockResolvedValue({code:200,data:[row("https://unsafe",file.path,"xml"),row(id,null,"xml"),row(id,file.path,"json")]})
    fetchMock.mockImplementation(async (url) => ({ok:true,headers:new Headers({"content-type":"text/plain"}),text:async()=>String(url).includes("danmaku") ? '[{"c":"1,1,25,16777215","m":"Synthetic"}]' : vtt}))
    harness.loadTracks(file,policy)
    await flushPromises()
    expect(api.subtitleUrl).toHaveBeenCalledExactlyOnceWith(1,id)
    expect(api.danmakuUrl).toHaveBeenCalledExactlyOnceWith(1,id)
    expect(fetchMock.mock.calls.every(call => call[1]?.redirect==="error" && call[1]?.cache==="no-store")).toBe(true)
    expect(harness.subtitleTracks.value).toHaveLength(1)
    expect(harness.danmakuItems.value.map(x=>x.text)).toEqual(["Synthetic"])
    item.value=2
    expect(harness.subtitleTracks.value).toEqual([])
    expect(harness.danmakuItems.value).toEqual([])
    expect(revoke).toHaveBeenCalledWith("blob:fixture")
  })
  it("ignores stale responses on switch and suppresses unavailable lists", async () => {
    mountTracks()
    api.subtitles.mockResolvedValue({code:200,data:[row(id,file.path,"vtt")]})
    let finish!: (v:unknown)=>void
    fetchMock.mockImplementationOnce(()=>new Promise(resolve=>{finish=resolve}))
    harness.loadTracks(file,{...policy,danmaku:false})
    await flushPromises()
    harness.loadTracks({...file,path:"/test/new.mp4"},{restricted:true,subtitles:false,danmaku:false})
    finish({ok:true,headers:new Headers({"content-type":"text/plain"}),text:async()=>vtt})
    await flushPromises()
    expect(api.subtitles).toHaveBeenCalledTimes(1)
    expect(api.danmaku).not.toHaveBeenCalled()
    expect(fetchMock.mock.calls[0]?.[1]?.signal.aborted).toBe(true)
    expect(create).not.toHaveBeenCalled()
    expect(harness.subtitleTracks.value).toEqual([])
  })
  it("does not retain tracks for denied raw evidence; legacy resource paths still work", async () => {
    mountTracks()
    api.subtitles.mockResolvedValue({code:200,data:[row(id,file.path,"vtt")]})
    fetchMock.mockResolvedValueOnce({ok:false})
    await harness.loadSubtitles(file,true)
    expect(harness.subtitleTracks.value).toEqual([])
    api.subtitles.mockResolvedValue({code:200,data:[row("/local/sub.vtt",null,"vtt")]})
    await harness.loadSubtitles(file)
    expect(api.subtitleUrl).toHaveBeenLastCalledWith(1,"/local/sub.vtt")
    expect(harness.subtitleTracks.value).toHaveLength(1)
  })
})

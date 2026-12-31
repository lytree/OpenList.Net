import { describe, expect, it, vi, beforeEach, afterEach } from "vitest"
import { useSpritePreview } from "./useSpritePreview"

const api = vi.hoisted(() => ({ meta: vi.fn(), url: vi.fn(), getToken: vi.fn() }))
vi.mock("~/api/media", () => ({ mediaSpriteMeta: api.meta, mediaSpriteUrl: api.url }))
vi.mock("~/api/client", () => ({ getToken: api.getToken }))

describe("protected video sprite preview", () => {
  let host: HTMLElement, skin: HTMLElement, slider: HTMLElement
  let create: ReturnType<typeof vi.fn>, revoke: ReturnType<typeof vi.fn>
  let originalCreate: PropertyDescriptor | undefined, originalRevoke: PropertyDescriptor | undefined
  function mount(available = true, restricted = true, duration = 10) {
    const sprite = useSpritePreview(() => host, () => duration, () => 3, () => 7, () => restricted, () => available)
    sprite.ensure()
    return sprite
  }
  function response(extra: Record<string,string> = {}) {
    return new Response(new Uint8Array([255,216,255,0,255,217]), {headers: {
      "content-type":"image/jpeg","x-sprite-columns":"10","x-sprite-rows":"10",
      "x-sprite-frame-width":"160","x-sprite-frame-height":"90","x-sprite-interval-seconds":"0.1", ...extra,
    }})
  }
  beforeEach(() => {
    vi.clearAllMocks(); api.getToken.mockReturnValue("test-token")
    host = document.createElement("div")
    skin = document.createElement("ol-video-skin")
    slider = document.createElement("media-time-slider")
    skin.attachShadow({mode:"open"}).append(slider);host.append(skin);document.body.append(host)
    const rect = {x:0,y:100,left:0,top:100,right:200,bottom:120,width:200,height:20,toJSON:()=>({})}
    vi.spyOn(slider,"getBoundingClientRect").mockReturnValue(rect)
    vi.spyOn(skin,"getBoundingClientRect").mockReturnValue(rect)
    originalCreate = Object.getOwnPropertyDescriptor(URL,"createObjectURL")
    originalRevoke = Object.getOwnPropertyDescriptor(URL,"revokeObjectURL")
    create = vi.fn().mockReturnValue("blob:protected-sprite");revoke = vi.fn()
    Object.defineProperty(URL,"createObjectURL",{value:create,configurable:true})
    Object.defineProperty(URL,"revokeObjectURL",{value:revoke,configurable:true})
  })
  afterEach(() => {
    host.remove();vi.unstubAllGlobals()
    if(originalCreate)Object.defineProperty(URL,"createObjectURL",originalCreate)
    else Reflect.deleteProperty(URL,"createObjectURL")
    if(originalRevoke)Object.defineProperty(URL,"revokeObjectURL",originalRevoke)
    else Reflect.deleteProperty(URL,"revokeObjectURL")
  })
  it("makes one same-origin no-store request only on eligible hover; revokes on leave", async () => {
    const fetcher = vi.fn().mockResolvedValue(response())
    vi.stubGlobal("fetch",fetcher)
    const sprite=mount()
    await sprite.load()
    expect(fetcher).not.toHaveBeenCalled()
    await sprite.load(true)
    expect(fetcher).toHaveBeenCalledTimes(1)
    expect(fetcher).toHaveBeenCalledWith("/api/media/items/3/sprite?file_id=7",expect.objectContaining({
      redirect:"error",cache:"no-store",headers:{Authorization:"test-token"},
    }))
    expect(create).toHaveBeenCalledTimes(1)
    slider.dispatchEvent(new MouseEvent("mousemove",{clientX:100}))
    expect(skin.querySelector<HTMLElement>(".ol-vjs-sprite")?.style.backgroundImage).toContain("blob:protected-sprite")
    expect(api.url).not.toHaveBeenCalled();expect(api.meta).not.toHaveBeenCalled()
    slider.dispatchEvent(new MouseEvent("mouseleave"))
    expect(revoke).toHaveBeenCalledWith("blob:protected-sprite")
    sprite.reset()
  })
  it("uses the extraction interval for a short video rather than blank trailing cells", async () => {
    vi.stubGlobal("fetch",vi.fn().mockResolvedValue(response()))
    const sprite=mount(true,true,5)
    await sprite.load(true)
    slider.dispatchEvent(new MouseEvent("mousemove",{clientX:100}))
    expect(skin.querySelector<HTMLElement>(".ol-vjs-sprite")?.style.backgroundPosition).toBe("-800px -180px")
    sprite.reset()
  })
  it("never requests a protected source without per-file evidence", async () => {
    const fetcher=vi.fn();vi.stubGlobal("fetch",fetcher)
    const sprite=mount(false)
    await sprite.load(true)
    expect(fetcher).not.toHaveBeenCalled();expect(api.meta).not.toHaveBeenCalled()
    sprite.reset()
  })
  it("ignores a late response after reset", async () => {
    let resolve!: (value: Response)=>void
    const fetcher=vi.fn().mockReturnValue(new Promise<Response>(r=>resolve=r))
    vi.stubGlobal("fetch",fetcher)
    const sprite=mount()
    const pending=sprite.load(true);sprite.reset()
    resolve(response());await pending
    expect(create).not.toHaveBeenCalled()
    expect(fetcher.mock.calls[0][1].signal.aborted).toBe(true)
  })
  it("fails closed on invalid image metadata and revoked authentication", async () => {
    const fetcher=vi.fn().mockResolvedValue(response({"x-sprite-rows":"100000"}))
    vi.stubGlobal("fetch",fetcher)
    const sprite=mount();await sprite.load(true)
    expect(create).not.toHaveBeenCalled()
    sprite.reset();sprite.ensure()
    let resolve!: (value:Response)=>void
    fetcher.mockReturnValueOnce(new Promise<Response>(r=>resolve=r))
    const pending=sprite.load(true);api.getToken.mockReturnValue("new-token")
    resolve(response());await pending
    expect(create).not.toHaveBeenCalled();sprite.reset()
  })
  it("preserves the existing unprotected meta and image route", async () => {
    api.meta.mockResolvedValue({code:200,data:{columns:10,rows:10,frame_width:160,frame_height:90,interval_seconds:0.1,url:"unused"}})
    api.url.mockReturnValue("/legacy/sprite")
    const sprite=mount(true,false);await sprite.load()
    slider.dispatchEvent(new MouseEvent("mousemove",{clientX:100}))
    expect(api.meta).toHaveBeenCalledWith(3,7);expect(api.url).toHaveBeenCalledWith(3,7)
    expect(skin.querySelector<HTMLElement>(".ol-vjs-sprite")?.style.backgroundImage).toContain("/legacy/sprite")
    sprite.reset()
  })
})

import { afterEach,beforeEach,describe,expect,it,vi } from "vitest"
import { posterReadCapability,preparePosterRead,confirmPosterRead,type PosterReadScope } from "./standalonePosterRead"
const config=vi.hoisted(()=>({base:""}))
vi.mock("../config",()=>({get apiBase(){return config.base}}))
const transport=vi.fn()
const scope:PosterReadScope={libraryId:7,itemId:42,textRevision:3,assetRevision:1,kind:"poster"}
const nonce="12345678-1234-1234-1234-123456789012"
const signal=()=>new AbortController().signal
const preview=()=>({...scope,nonce,expiresAt:new Date(Date.now()+30_000).toISOString()})
function reply(url:string,body:BodyInit,kind:string,status=200,extra:Record<string,string>={}){
  const response=new Response(body,{status,headers:{"Content-Type":kind,"Cache-Control":"no-store","X-Content-Type-Options":"nosniff","Cross-Origin-Resource-Policy":"same-origin","Referrer-Policy":"no-referrer",...extra}})
  Object.defineProperty(response,"url",{value:url});return response
}
beforeEach(()=>{config.base=location.origin;transport.mockReset();vi.stubGlobal("fetch",transport)})
afterEach(()=>vi.unstubAllGlobals())
describe("restricted standalone poster transport",()=>{
  it("fail closes with missing capability or cross-origin base without sending a token",async()=>{
    config.base="https://example.invalid";expect(await posterReadCapability("synthetic",signal())).toBe(false);expect(transport).not.toHaveBeenCalled()
    config.base=location.origin;transport.mockImplementation((url:string)=>reply(url,"{}","application/json",404));expect(await posterReadCapability("synthetic",signal())).toBe(false)
    transport.mockImplementation((url:string)=>reply(url,'{"enabled":true,"extra":0}',"application/json"));expect(await posterReadCapability("synthetic",signal())).toBe(false)
    transport.mockImplementation((url:string)=>reply(url,'{"enabled":true}',"application/json"));expect(await posterReadCapability("synthetic",signal())).toBe(true)
  })
  it("uses exact POST body only, explicit approve, and restricted fetch options",async()=>{
    config.base=location.origin+"/isolated"
    transport.mockImplementationOnce((url:string)=>reply(url,JSON.stringify(preview()),"application/json; charset=utf-8"))
    const p=await preparePosterRead(scope,"synthetic",signal());expect(p.nonce).toBe(nonce)
    const image=new Uint8Array([137,80,78,71,13,10,26,10,1])
    transport.mockImplementationOnce((url:string)=>reply(url,image,"image/png",200,{"Content-Length":String(image.length)}))
    const blob=await confirmPosterRead(p,"synthetic",signal());expect(blob.type).toBe("image/png");expect(blob.size).toBe(image.length)
    const [prepareUrl,prepareOptions]=transport.mock.calls[0]!, [confirmUrl,confirmOptions]=transport.mock.calls[1]!
    expect(prepareUrl).toBe(location.origin+"/isolated/api/media/manage/standalone-works/libraries/7/works/42/metadata/poster-read/prepare")
    expect(confirmUrl.endsWith("/confirm")).toBe(true);expect(confirmUrl).not.toContain(nonce)
    expect(JSON.parse(prepareOptions.body)).toEqual({textRevision:3,assetRevision:1,kind:"poster"})
    expect(JSON.parse(confirmOptions.body)).toEqual({textRevision:3,assetRevision:1,kind:"poster",nonce,approved:true})
    for(const options of [prepareOptions,confirmOptions])expect(options).toMatchObject({method:"POST",credentials:"omit",cache:"no-store",redirect:"error",referrerPolicy:"no-referrer",headers:{Authorization:"synthetic"}})
  })
  it("rejects mismatched scope, stale approval, unsafe headers and oversized streamed data",async()=>{
    transport.mockImplementationOnce((url:string)=>reply(url,JSON.stringify({...preview(),itemId:99}),"application/json"))
    await expect(preparePosterRead(scope,"synthetic",signal())).rejects.toThrow()
    await expect(confirmPosterRead({...preview(),expiresAt:new Date(Date.now()-1).toISOString()},"synthetic",signal())).rejects.toThrow()
    transport.mockImplementationOnce((url:string)=>reply(url,new Uint8Array([137,80,78,71,13,10,26,10]),"image/png",200,{"Content-Range":"bytes 0-7/8"}))
    await expect(confirmPosterRead(preview(),"synthetic",signal())).rejects.toThrow()
    transport.mockImplementationOnce((url:string)=>reply(url,new Uint8Array(2*1024*1024+1),"image/png"))
    await expect(confirmPosterRead(preview(),"synthetic",signal())).rejects.toThrow()
    transport.mockImplementationOnce((url:string)=>reply(url,new Uint8Array([1,2,3,4,5,6,7,8]),"image/png"))
    await expect(confirmPosterRead(preview(),"synthetic",signal())).rejects.toThrow()
  })
})

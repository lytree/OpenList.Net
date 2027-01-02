import { apiBase } from "../config"

export type PosterReadScope = { libraryId:number; itemId:number; textRevision:number; assetRevision:1; kind:"poster" }
export type PosterReadPreview = PosterReadScope & { nonce:string; expiresAt:string }
const maxJson = 1024
const maxPng = 2 * 1024 * 1024
const uuid = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i
const safeId = (n:number) => Number.isSafeInteger(n) && n > 0
export function validPosterScope(s:PosterReadScope):boolean {
  return safeId(s.libraryId) && safeId(s.itemId) && Number.isInteger(s.textRevision) && s.textRevision >= 2 && s.textRevision <= 130 && s.assetRevision === 1 && s.kind === "poster"
}
export function posterScopeEqual(a:PosterReadScope,b:PosterReadScope):boolean {
  return a.libraryId===b.libraryId&&a.itemId===b.itemId&&a.textRevision===b.textRevision&&a.assetRevision===b.assetRevision&&a.kind===b.kind
}
function endpoint(suffix:string):URL {
  const base = new URL(apiBase,window.location.origin)
  if (base.origin!==window.location.origin||!['http:','https:'].includes(base.protocol)||base.username||base.password||base.search||base.hash)
    throw new Error("poster-read-unavailable")
  return new URL(`${base.pathname.replace(/\/$/,"")}/api/media/manage/standalone-works${suffix}`,base.origin)
}
function route(scope:PosterReadScope, action:"prepare"|"confirm"):URL {
  if(!validPosterScope(scope))throw new Error("poster-read-unavailable")
  return endpoint(`/libraries/${scope.libraryId}/works/${scope.itemId}/metadata/poster-read/${action}`)
}
function safeHeaders(response:Response):boolean {
  return /(?:^|,)\s*no-store\s*(?:,|$)/i.test(response.headers.get("Cache-Control")??"")&&
    response.headers.get("X-Content-Type-Options")==="nosniff"&&response.headers.get("Cross-Origin-Resource-Policy")==="same-origin"&&
    response.headers.get("Referrer-Policy")==="no-referrer"&&!response.headers.has("Content-Range")&&!response.headers.has("Content-Disposition")&&
    !response.headers.has("Access-Control-Allow-Origin")&&!response.headers.has("Location")
}
async function readBounded(response:Response,max:number,signal:AbortSignal):Promise<Uint8Array> {
  const declared=response.headers.get("Content-Length")
  if(declared!==null&&(!/^\d+$/.test(declared)||Number(declared)>max||Number(declared)<1))throw new Error("poster-read-unavailable")
  if(!response.body||signal.aborted)throw new Error("poster-read-unavailable")
  const reader=response.body.getReader(), bytes=new Uint8Array(max);let count=0
  try {
    while(true){
      const {done,value}=await reader.read();if(signal.aborted)throw new Error("poster-read-unavailable")
      if(done)break
      if(value.byteLength>max-count)throw new Error("poster-read-unavailable")
      bytes.set(value,count);count+=value.byteLength
    }
    if(count<1||(declared!==null&&Number(declared)!==count))throw new Error("poster-read-unavailable")
    return bytes.slice(0,count)
  }finally{try{await reader.cancel()}catch{/* No retry. */}reader.releaseLock()}
}
async function request(url:URL,token:string,signal:AbortSignal,body?:object):Promise<Response> {
  if(!token||signal.aborted||url.origin!==window.location.origin)throw new Error("poster-read-unavailable")
  const response=await fetch(url.href,{method:body?"POST":"GET",headers:{Authorization:token,...(body?{"Content-Type":"application/json"}:{})},
    credentials:"omit",cache:"no-store",redirect:"error",referrerPolicy:"no-referrer",signal,...(body?{body:JSON.stringify(body)}:{})})
  if(signal.aborted||response.status!==200||response.redirected||response.url!==url.href||!safeHeaders(response)){
    try{await response.body?.cancel()}catch{/* No retry. */}throw new Error("poster-read-unavailable")
  }
  return response
}
async function json(response:Response,signal:AbortSignal):Promise<unknown> {
  if((response.headers.get("Content-Type")??"").split(";")[0]?.trim().toLowerCase()!=="application/json"){
    await response.body?.cancel();throw new Error("poster-read-unavailable")
  }
  return JSON.parse(new TextDecoder("utf-8",{fatal:true}).decode(await readBounded(response,maxJson,signal)))
}
function exactKeys(value:unknown,keys:string[]):value is Record<string,unknown>{
  return !!value&&typeof value==="object"&&!Array.isArray(value)&&Object.keys(value).length===keys.length&&keys.every(k=>Object.prototype.hasOwnProperty.call(value,k))
}
export async function posterReadCapability(token:string,signal:AbortSignal):Promise<boolean>{
  try{const value=await json(await request(endpoint("/poster-read/capability"),token,signal),signal);return exactKeys(value,["enabled"])&&value.enabled===true}
  catch{return false}
}
export async function preparePosterRead(scope:PosterReadScope,token:string,signal:AbortSignal):Promise<PosterReadPreview>{
  const value=await json(await request(route(scope,"prepare"),token,signal,{textRevision:scope.textRevision,assetRevision:scope.assetRevision,kind:scope.kind}),signal)
  if(!exactKeys(value,["libraryId","itemId","textRevision","assetRevision","kind","nonce","expiresAt"])||
    typeof value.nonce!=="string"||!uuid.test(value.nonce)||value.nonce==="00000000-0000-0000-0000-000000000000"||typeof value.expiresAt!=="string")throw new Error("poster-read-unavailable")
  if(value.libraryId!==scope.libraryId||value.itemId!==scope.itemId||value.textRevision!==scope.textRevision||value.assetRevision!==scope.assetRevision||value.kind!==scope.kind)throw new Error("poster-read-unavailable")
  const p:PosterReadPreview={...scope,nonce:value.nonce,expiresAt:value.expiresAt}, remaining=Date.parse(p.expiresAt)-Date.now()
  if(!posterScopeEqual(p,scope)||!Number.isFinite(remaining)||remaining<=0||remaining>60_000)throw new Error("poster-read-unavailable")
  return p
}
export async function confirmPosterRead(preview:PosterReadPreview,token:string,signal:AbortSignal):Promise<Blob>{
  if(!uuid.test(preview.nonce)||!Number.isFinite(Date.parse(preview.expiresAt))||Date.parse(preview.expiresAt)<=Date.now()||Date.parse(preview.expiresAt)-Date.now()>60_000)throw new Error("poster-read-unavailable")
  const response=await request(route(preview,"confirm"),token,signal,{textRevision:preview.textRevision,assetRevision:preview.assetRevision,kind:preview.kind,nonce:preview.nonce,approved:true})
  if(response.headers.get("Content-Type")?.trim().toLowerCase()!=="image/png"){
    await response.body?.cancel();throw new Error("poster-read-unavailable")
  }
  const bytes=await readBounded(response,maxPng,signal)
  if(bytes.length<8||![137,80,78,71,13,10,26,10].every((v,i)=>bytes[i]===v))throw new Error("poster-read-unavailable")
  return new Blob([bytes.buffer as ArrayBuffer],{type:"image/png"})
}

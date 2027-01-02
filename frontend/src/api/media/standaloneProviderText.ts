// P3-U1: an isolated UI contract, not an HTTP adapter or an authority issuer.
// There is deliberately no default gateway, route registration, or provider client.
import type { StandaloneWork } from "./standaloneWorks"

export const PROVIDER_TEXT_FIELDS = ["title", "original_title", "year", "overview"] as const
export type ProviderField = typeof PROVIDER_TEXT_FIELDS[number]
export type ProviderWritableField = Exclude<ProviderField,"title">
export type ProviderSource = "tmdb" | "code"
export type ProviderScope = { libraryId:number; itemId:number; itemRevision:number; policyRevision:number }
export type ProviderValues = {title:string;original_title:string|null;year:number|null;overview:string|null}
export type ProviderSourceState = "configured"|"notConfigured"|"unavailable"
export type ProviderCapability = {scope:ProviderScope;mode:"isolatedSynthetic";enabled:true;sources:readonly {source:ProviderSource;state:ProviderSourceState}[]}
export type ProviderCandidate = ProviderValues & {candidateId:string}
export type ProviderSearch = {scope:ProviderScope;source:ProviderSource;searchId:string;expiresAt:string;candidates:readonly ProviderCandidate[]}
export type ProviderPreview = {scope:ProviderScope;source:ProviderSource;searchId:string;candidateId:string;operationId:string;expiresAt:string;
  current:ProviderValues;proposed:ProviderValues;availableFields:readonly ProviderWritableField[];protectedFields:readonly ProviderField[]}
export type ProviderConfirmation = {scope:ProviderScope;source:ProviderSource;operationId:string;requestId:string;selectedFields:readonly ProviderWritableField[]}
export type ProviderApplied = ProviderConfirmation & {outcome:"applied";work:ProviderValues;resultItemRevision:number;historyRevision:number;fileCount:0;sourceGrant:false}
export type ProviderReadback = ProviderApplied | (ProviderConfirmation & {outcome:"unknown"|"pending"|"notFound"})
export type ProviderHistoryRow = {historyRevision:number;itemRevision:number;kind:"manual"|"provider";source:ProviderSource|null;changedFields:readonly ProviderField[];recordedAt:string}
export type ProviderHistory = {scope:ProviderScope;rows:readonly ProviderHistoryRow[];nextAfterRevision:number|null;fileCount:0;sourceGrant:false}
// Unknown and malformed response bodies are never considered success, including HTTP 200.
export type ProviderReply = {code?:number;data?:unknown}
export interface IsolatedProviderTextGateway {
  readonly mode:"isolatedSynthetic"
  capability(scope:ProviderScope,signal:AbortSignal):Promise<ProviderReply>
  search(scope:ProviderScope,source:ProviderSource,signal:AbortSignal):Promise<ProviderReply>
  preview(scope:ProviderScope,source:ProviderSource,searchId:string,candidateId:string,signal:AbortSignal):Promise<ProviderReply>
  confirm(command:ProviderConfirmation,signal:AbortSignal):Promise<ProviderReply>
  // Read-only exact receipt lookup. An implementation must not delegate to confirm.
  readback(command:ProviderConfirmation,signal:AbortSignal):Promise<ProviderReply>
  history(scope:ProviderScope,afterRevision:number,signal:AbortSignal):Promise<ProviderReply>
}
export const providerPositive=(v:unknown):v is number=>Number.isSafeInteger(v)&&Number(v)>0
const record=(v:unknown):v is Record<string,unknown>=>v!==null&&typeof v==="object"&&!Array.isArray(v)
const shape=(v:unknown,keys:readonly string[]):v is Record<string,unknown>=>record(v)&&Object.keys(v).length===keys.length&&keys.every(k=>Object.hasOwn(v,k))
const uuid=(v:unknown):v is string=>typeof v==="string"&&/^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/.test(v)&&v!=="00000000-0000-0000-0000-000000000000"
const time=(v:unknown):v is string=>typeof v==="string"&&/^\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d(?:\.\d{1,7})?Z$/.test(v)&&Number.isFinite(Date.parse(v))
const safe=(v:unknown,max:number,multiline=false):v is string=>typeof v==="string"&&v.length<=max&&
  !(multiline?/[\u0000-\u0008\u000b\u000c\u000e-\u001f\u007f]/:/[\u0000-\u001f\u007f]/).test(v)&&
  !/:\/\/|\\|(?:data|blob|file):/i.test(v)&&!v.trimStart().startsWith("/")
const nullable=(v:unknown,max:number,multiline=false)=>v===null||safe(v,max,multiline)
const year=(v:unknown)=>v===null||providerPositive(v)&&v>=1800&&v<=2100
const valuesKeys=["title","original_title","year","overview"]
const isValues=(v:unknown):v is ProviderValues=>shape(v,valuesKeys)&&safe(v.title,200)&&!!v.title.trim()&&nullable(v.original_title,200)&&year(v.year)&&nullable(v.overview,4000,true)
const scopeKeys=["libraryId","itemId","itemRevision","policyRevision"]
export const validProviderScope=(v:unknown):v is ProviderScope=>shape(v,scopeKeys)&&scopeKeys.every(k=>providerPositive(v[k]))
export function providerScopeEqual(a:unknown,b:ProviderScope):boolean{
  return validProviderScope(a)&&a.libraryId===b.libraryId&&a.itemId===b.itemId&&a.itemRevision===b.itemRevision&&a.policyRevision===b.policyRevision
}
export const providerValues=(work:StandaloneWork):ProviderValues=>({title:work.title,original_title:work.originalTitle,year:work.year,overview:work.overview})
const sameValues=(a:ProviderValues,b:ProviderValues)=>PROVIDER_TEXT_FIELDS.every(k=>a[k]===b[k])
const writable=(v:unknown):v is ProviderWritableField=>v==="original_title"||v==="year"||v==="overview"
const field=(v:unknown):v is ProviderField=>v==="title"||writable(v)
const source=(v:unknown):v is ProviderSource=>v==="tmdb"||v==="code"
function list<T>(v:unknown,predicate:(value:unknown)=>value is T,max:number,minimum=0):v is T[]{
  return Array.isArray(v)&&v.length>=minimum&&v.length<=max&&v.every(predicate)&&new Set(v).size===v.length
}
const equalFields=(a:readonly ProviderField[],b:readonly ProviderField[])=>a.length===b.length&&a.every((x,i)=>x===b[i])
export function validProviderCapability(v:unknown,expected:ProviderScope,type:StandaloneWork["type"]):v is ProviderCapability{
  if(!shape(v,["scope","mode","enabled","sources"])||!providerScopeEqual(v.scope,expected)||v.mode!=="isolatedSynthetic"||v.enabled!==true||!Array.isArray(v.sources)||v.sources.length>2)return false
  const seen=new Set<string>()
  return v.sources.every(s=>shape(s,["source","state"])&&source(s.source)&&!seen.has(s.source)&&!!seen.add(s.source)&&
    (s.source==="code"?type===3:type===0||type===1)&&typeof s.state==="string"&&["configured","notConfigured","unavailable"].includes(s.state))
}
const candidatesKeys=["candidateId",...valuesKeys]
const isCandidate=(v:unknown):v is ProviderCandidate=>shape(v,candidatesKeys)&&uuid(v.candidateId)&&
  isValues({title:v.title,original_title:v.original_title,year:v.year,overview:v.overview})
// UTC and monotonic expiry are both enforced by the component; never extend a plan's original deadline.
export const providerRemaining=(expiresAt:string,started:number,now=Date.now(),stamp=performance.now())=>
  time(expiresAt)&&stamp>=started?Math.min(Date.parse(expiresAt)-now,300_000-(stamp-started)):0
export function validProviderSearch(v:unknown,expected:ProviderScope,expectedSource:ProviderSource):v is ProviderSearch{
  return shape(v,["scope","source","searchId","expiresAt","candidates"])&&providerScopeEqual(v.scope,expected)&&v.source===expectedSource&&uuid(v.searchId)&&time(v.expiresAt)&&
    Array.isArray(v.candidates)&&v.candidates.length<=50&&v.candidates.every(isCandidate)&&new Set(v.candidates.map(x=>x.candidateId)).size===v.candidates.length
}
export function validProviderPreview(v:unknown,search:ProviderSearch,candidateId:string,expected:ProviderValues):v is ProviderPreview{
  if(!shape(v,["scope","source","searchId","candidateId","operationId","expiresAt","current","proposed","availableFields","protectedFields"])||
    !providerScopeEqual(v.scope,search.scope)||v.source!==search.source||v.searchId!==search.searchId||v.candidateId!==candidateId||
    !search.candidates.some(c=>c.candidateId===candidateId)||!uuid(v.operationId)||!time(v.expiresAt)||Date.parse(v.expiresAt)>Date.parse(search.expiresAt)||
    !isValues(v.current)||!isValues(v.proposed)||!sameValues(v.current,expected)||!list(v.availableFields,writable,3,1)||!list(v.protectedFields,field,4,1))return false
  const current=v.current,proposed=v.proposed,available=v.availableFields,protectedFields=v.protectedFields
  return protectedFields.includes("title")&&available.every(k=>!protectedFields.includes(k)&&current[k]===null&&proposed[k]!==null&&proposed[k]!=="")&&
    PROVIDER_TEXT_FIELDS.every(k=>available.includes(k as ProviderWritableField)||current[k]===proposed[k])
}
export function providerSelection(preview:ProviderPreview,selected:readonly ProviderWritableField[]):ProviderWritableField[]{
  return PROVIDER_TEXT_FIELDS.filter((k):k is ProviderWritableField=>writable(k)&&preview.availableFields.includes(k)&&selected.includes(k))
}
const confirmationKeys=["scope","source","operationId","requestId","selectedFields"]
function matchesConfirmation(v:Record<string,unknown>,cmd:ProviderConfirmation):boolean{
  return providerScopeEqual(v.scope,cmd.scope)&&v.source===cmd.source&&uuid(v.operationId)&&v.operationId===cmd.operationId&&
    uuid(v.requestId)&&v.requestId===cmd.requestId&&list(v.selectedFields,writable,3,1)&&equalFields(v.selectedFields,cmd.selectedFields)
}
export function validProviderApplied(v:unknown,cmd:ProviderConfirmation,preview:ProviderPreview):v is ProviderApplied{
  if(!shape(v,[...confirmationKeys,"outcome","work","resultItemRevision","historyRevision","fileCount","sourceGrant"])||!matchesConfirmation(v,cmd)||
    v.outcome!=="applied"||!isValues(v.work)||v.resultItemRevision!==cmd.scope.itemRevision+1||v.historyRevision!==cmd.scope.itemRevision||v.fileCount!==0||v.sourceGrant!==false)return false
  const result=v.work
  return PROVIDER_TEXT_FIELDS.every(k=>result[k]===(cmd.selectedFields.includes(k as ProviderWritableField)?preview.proposed[k]:preview.current[k]))
}
export function validProviderReadback(v:unknown,cmd:ProviderConfirmation,preview:ProviderPreview):v is ProviderReadback{
  return validProviderApplied(v,cmd,preview)||shape(v,[...confirmationKeys,"outcome"])&&matchesConfirmation(v,cmd)&&
    (v.outcome==="unknown"||v.outcome==="pending"||v.outcome==="notFound")
}
export function validProviderHistory(v:unknown,scope:ProviderScope,after:number):v is ProviderHistory{
  if(!shape(v,["scope","rows","nextAfterRevision","fileCount","sourceGrant"])||!providerScopeEqual(v.scope,scope)||v.fileCount!==0||v.sourceGrant!==false||
    !Array.isArray(v.rows)||v.rows.length>50)return false
  let last=after
  for(const row of v.rows){
    if(!shape(row,["historyRevision","itemRevision","kind","source","changedFields","recordedAt"])||
      !providerPositive(row.historyRevision)||row.historyRevision<=last||row.itemRevision!==row.historyRevision+1||row.itemRevision>scope.itemRevision||
      (row.kind==="manual"?row.source!==null:row.kind!=="provider"||!source(row.source))||
      !list(row.changedFields,field,4,1)||row.kind==="provider"&&row.changedFields.includes("title")||!time(row.recordedAt))return false
    last=row.historyRevision
  }
  return v.nextAfterRevision===null||v.rows.length>0&&v.nextAfterRevision===last
}

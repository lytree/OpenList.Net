
import { http } from "../client"
import type { Resp } from "../types"

export const GRAPH_EMPTY_UNIT = "00000000-0000-0000-0000-000000000000"
export type ReaderGrantScope = "library" | "work" | "unit" | "source"
export interface ReaderGrantKey { userId:number;libraryId:number;itemId:number;unitId:string;fileId:number }
export interface ReaderGrant extends ReaderGrantKey { allowed:boolean;revision:number;changedBy:number;changedAt:string }
export interface ReaderGrantRequest extends ReaderGrantKey { allowed:boolean;expectedRevision:number|null;requestId:string }
const path="/media/manage/resource-graph/reader-grants"
export const readReaderGrants=(libraryId:number)=>http.get<ReaderGrant[]>(path,{params:{libraryId}}) as Promise<Resp<ReaderGrant[]>>
export const writeReaderGrant=(request:ReaderGrantRequest)=>http.post<ReaderGrant>(path,request) as Promise<Resp<ReaderGrant>>
export function sameGrant(a:ReaderGrantKey,b:ReaderGrantKey):boolean {
  return a.userId===b.userId&&a.libraryId===b.libraryId&&a.itemId===b.itemId&&a.unitId.toLowerCase()===b.unitId.toLowerCase()&&a.fileId===b.fileId
}
export function isReaderGrant(value:unknown):value is ReaderGrant {
  if(!value||typeof value!=="object")return false
  const x=value as ReaderGrant
  return [x.userId,x.libraryId,x.itemId,x.fileId,x.revision,x.changedBy].every(Number.isSafeInteger)
    &&x.userId>=0&&x.libraryId>0&&x.itemId>=0&&x.fileId>=0&&x.revision>0&&x.changedBy>=0
    &&typeof x.unitId==="string"&&/^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i.test(x.unitId)
    &&typeof x.allowed==="boolean"&&typeof x.changedAt==="string"
    &&(x.itemId>0||x.unitId===GRAPH_EMPTY_UNIT&&x.fileId===0)&&(x.fileId===0||x.unitId!==GRAPH_EMPTY_UNIT)
}

export interface ReaderGrantWorkPage {works:Array<{itemId:number;title:string}>;nextAfterId:number|null}
export const readReaderGrantWorks=(afterId?:number)=>http.get<ReaderGrantWorkPage>(path+"/works",{params:{afterId}}) as Promise<Resp<ReaderGrantWorkPage>>

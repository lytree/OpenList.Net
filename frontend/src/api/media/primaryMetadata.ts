import { http } from "~/api/client"
import type { Resp } from "~/api/types"
export interface PrimaryPolicy { libraryId: number; revision: number; mode: string; sources: string[]; language: string }
export interface PrimaryCandidate { id: string; title: string; year?: number; overview?: string }
export interface PrimaryPreview { source: string; operationId?: string; candidate?: PrimaryCandidate; candidates?: PrimaryCandidate[]; protectedFields?: string[] }
export interface PrimaryReceipt { id: string; targetId: string; state: string; metadataRevision: number; actualVersion?: string; actualDigest?: string; error?: string }
export interface PrimarySync { targets: Array<{id:string; path:string; kind:string}>; receipts: PrimaryReceipt[] }
const policy = (id:number) => "/media/manage/library/"+id+"/primary-metadata-policy"
const work = (id:number) => "/media/manage/works/"+id
export const readPrimaryPolicy = (id:number) => http.get<PrimaryPolicy>(policy(id)) as Promise<Resp<PrimaryPolicy>>
export const savePrimaryPolicy = (id:number,p:PrimaryPolicy) => http.put(policy(id),{expectedRevision:p.revision,mode:p.mode,sources:p.sources,language:p.language})
export const previewPrimary = (id:number,source?:string,externalId?:string) => http.post<PrimaryPreview>(work(id)+"/scrape/preview",{source,externalId}) as Promise<Resp<PrimaryPreview>>
export const applyPrimary = (id:number,operationId:string) => http.post(work(id)+"/scrape/apply",{operationId})
export const refreshPrimary = (id:number) => http.post(work(id)+"/scrape/refresh",{})
export const readPrimarySync = (id:number) => http.get<PrimarySync>(work(id)+"/sync") as Promise<Resp<PrimarySync>>
export const addPrimaryTarget = (id:number,resourceId:string,kind:string) => http.post(work(id)+"/sync/target",{resourceId,kind})
export const resolvePrimary = (receipt:PrimaryReceipt,action:string) => http.post("/media/manage/sync/"+receipt.id+"/resolve",
  {action, observedVersion:action==="overwrite"?receipt.actualVersion:undefined,observedDigest:action==="overwrite"?receipt.actualDigest:undefined})

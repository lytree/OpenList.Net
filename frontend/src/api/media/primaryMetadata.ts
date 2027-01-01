import { http } from "~/api/client"
import { apiUrl } from "~/api/config"
import type { Resp } from "~/api/types"
export interface PrimarySourceStatus { source: string; status: string }
export interface PrimaryPolicy { libraryId: number; revision: number; mode: string; sources: string[]; language: string; sourceCatalog?: PrimarySourceStatus[] | null }
export interface PrimaryFields { title?: string | null; originalTitle?: string | null; year?: number | null; overview?: string | null; rating?: number | null }
export interface PrimaryCandidate extends PrimaryFields { id: string; title: string }
export interface PrimaryPreview { source: string; operationId?: string; candidate?: PrimaryCandidate; candidates?: PrimaryCandidate[]; protectedFields?: string[]; current?: PrimaryFields }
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

// Only these documented display fields are consumed. Raw snapshot/operation evidence is
// never rendered directly; the history endpoint's existing response remains unchanged.
export interface PrimaryHistoryRevision { revision: number; provider: string; metadataJson: string; createdAt: string }
export type PrimaryAssetKind = "poster" | "backdrop"
export interface PrimaryHistoryImage { revision: number; kind: string; contentType: string; source: string }
export interface PrimaryHistoryOperation { id: string; state: string; source: string; appliedRevision?: number | null; createdAt: string }
export interface PrimaryHistory { revisions: PrimaryHistoryRevision[]; images: PrimaryHistoryImage[]; operations: PrimaryHistoryOperation[] }
export const readPrimaryHistory = (id: number, signal?: AbortSignal) =>
  http.get<PrimaryHistory>(work(id) + "/metadata-history", { signal })

/** The endpoint only supplies the latest accepted independent bytes. Never use provider
 * paths or an auth token in an image URL, or follow an unverified redirect. */
export async function readPrimaryAsset(id: number, kind: PrimaryAssetKind, token: string, signal: AbortSignal): Promise<Blob | null> {
  const response = await fetch(apiUrl("/api" + work(id) + "/metadata-asset/" + kind), {
    headers: { Authorization: token }, signal, cache: "no-store", credentials: "omit", redirect: "error",
  })
  if (response.status === 404) return null
  if (!response.ok) throw new Error("primary asset unavailable")
  const type = response.headers.get("Content-Type")?.split(";")[0].trim().toLowerCase()
  if (type !== "image/jpeg" && type !== "image/png") throw new Error("unexpected primary asset type")
  const max = 16 * 1024 * 1024
  const length = response.headers.get("Content-Length")
  if (length !== null && Number(length) > max) throw new Error("primary asset exceeds limit")
  const blob = await response.blob()
  if (!blob.size || blob.size > max || blob.type !== type) throw new Error("unexpected primary asset")
  return blob
}
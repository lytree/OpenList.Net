import { http } from "../client"
import type { Resp } from "../types"

export interface GraphFile {
  fileId: number
  path: string
  size: number
  availability: string
  resourceId?: string | null
  unitId?: string | null
  nativeIdentity?: boolean
}
export interface GraphUnit { unitId: string; versionLabel?: string; season?: number | null; episode?: number | null; segment?: number | null }
export interface GraphMembership { libraryId: number; libraryName?: string | null; status: string; reason?: string | null; plannedFileIds: number[]; validation?: string }
export interface GraphStatus {
  itemId: number
  enabled: boolean
  reason?: string | null
  visibility: "shadow_only"
  title?: string
  legacyLibraryId?: number
  legacyLibraryName?: string
  transferEnabled?: boolean
  identityEnabled?: boolean
  readerGrantsEnabled?: boolean
  consumerStatus?: "legacy_authority" | "shadow_only_not_migrated"
  primaryLibraryId?: number | null
  primaryLibraryName?: string
  ownershipRevision?: number | null
  ownershipArchived?: boolean
  memberships?: GraphMembership[]
  units?: GraphUnit[]
  files?: GraphFile[]
}
export interface GraphPreview {
  previewId: string
  expiresAt: string
  itemId: number
  fileId: number
  primaryLibraryId: number
  path: string
  size: number
  unitId?: string | null
  mode: "new_unit" | "same_unit"
  visibility: "shadow_only"
  warnings: string[]
}
export interface GraphReceipt { itemId: number; fileId: number; resourceId: string; unitId: string }

const root = (itemId: number) => "/media/manage/works/" + itemId + "/resource-graph"
export const getResourceGraph = (itemId: number) => http.get<GraphStatus>(root(itemId)) as Promise<Resp<GraphStatus>>
export const previewGraphAssociation = (itemId: number, fileId: number, existingUnitId?: string) =>
  http.post<GraphPreview>(root(itemId) + "/association/preview", { fileId, existingUnitId: existingUnitId || null }) as Promise<Resp<GraphPreview>>
export const confirmGraphAssociation = (itemId: number, previewId: string, requestId: string) =>
  http.post<GraphReceipt>(root(itemId) + "/association/confirm", { previewId, requestId }) as Promise<Resp<GraphReceipt>>

export interface GraphMembershipTarget { libraryId: number; name: string; private: boolean; reason?: string | null; reinclude?: boolean }
export interface GraphMembershipTargets { targets: GraphMembershipTarget[]; visibility: "shadow_only"; primaryLibraryId: number }
export type GraphMembershipAction = "include" | "replace_sources" | "remove"
export interface GraphMembershipPreview {
  previewId: string
  expiresAt: string
  itemId: number
  primaryLibraryId: number
  primaryLibraryName: string
  targetLibraryId: number
  targetLibraryName: string
  targetPrivate?: boolean | null
  sources: Array<{ fileId: number; path: string; size: number }>
  mode: "metadata_only" | "explicit_sources" | "remove"
  operation?: "include" | "reinclude" | "replace_sources" | "remove"
  plannedSourceCount?: number
  visibility: "shadow_only"
}
export interface GraphMembershipReceipt { itemId: number; libraryId: number; ownershipRevision: number; status?: string }

export const getGraphMembershipTargets = (itemId: number) =>
  http.get<GraphMembershipTargets>(root(itemId) + "/membership-targets") as Promise<Resp<GraphMembershipTargets>>
export const previewGraphMembership = (itemId: number, libraryId: number, fileIds: number[], action: GraphMembershipAction = "include") =>
  http.post<GraphMembershipPreview>(root(itemId) + "/memberships/preview", { libraryId, fileIds, action }) as Promise<Resp<GraphMembershipPreview>>
export const confirmGraphMembership = (itemId: number, previewId: string, requestId: string, action: GraphMembershipAction = "include") =>
  http.post<GraphMembershipReceipt>(root(itemId) + "/memberships/confirm", { previewId, requestId, action }) as Promise<Resp<GraphMembershipReceipt>>

export interface GraphOwnershipPreview {
  previewId: string; expiresAt: string; itemId: number; legacyLibraryId: number;
  fromLibraryId: number; fromLibraryName: string; targetLibraryId: number; targetLibraryName: string;
  ownershipRevision: number; targetPlannedSourceCount: number; visibility: "shadow_only";
  productionAuthorityUnchanged: true; consumerStatus: "legacy_authority" | "shadow_only_not_migrated";
}
export interface GraphOwnershipReceipt {
  itemId: number; fromLibraryId: number; primaryLibraryId: number; legacyLibraryId: number;
  ownershipRevision: number; consumerStatus: "legacy_authority" | "shadow_only_not_migrated";
}
export const previewGraphOwnership = (itemId: number, targetLibraryId: number, expectedOwnershipRevision: number) =>
  http.post<GraphOwnershipPreview>(root(itemId) + "/ownership/transfer/preview", { targetLibraryId, expectedOwnershipRevision }) as Promise<Resp<GraphOwnershipPreview>>
export const confirmGraphOwnership = (itemId: number, previewId: string, requestId: string) =>
  http.post<GraphOwnershipReceipt>(root(itemId) + "/ownership/transfer/confirm", { previewId, requestId }) as Promise<Resp<GraphOwnershipReceipt>>

export type GraphIdentityAction="seal"|"rebind"|"directory-rebind"
export interface GraphIdentityPreview {previewId:string;expiresAt:string;action:GraphIdentityAction;itemId:number;fileId?:number;resourceId?:string;oldPath:string;newPath:string;rows?:Array<{fileId:number;resourceId:string;oldPath:string;newPath:string}>;isolatedOnly:true;physicalWrite:false;playbackGrant:false}
export interface GraphIdentityReceipt {result:{itemId:number;fileId?:number;resourceId?:string;resourceRevision?:number;status:"sealed"|"rebound"|"directory_rebound";rows?:Array<{fileId:number;resourceId:string;resourceRevision:number}>};isolatedOnly:true;physicalWrite:false;playbackGrant:false}
export const previewGraphIdentity=(itemId:number,fileId:number,action:GraphIdentityAction,newPath?:string)=>http.post<GraphIdentityPreview>(root(itemId)+"/identity/"+action+"/preview",action==="directory-rebind"?{newDirectory:newPath}:{fileId,newPath:action==="rebind"?newPath:null})
export const confirmGraphIdentity=(itemId:number,action:GraphIdentityAction,previewId:string,requestId:string)=>http.post<GraphIdentityReceipt>(root(itemId)+"/identity/"+action+"/confirm",{previewId,requestId})
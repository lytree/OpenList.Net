import { http } from "../client"
import type { Resp } from "../types"

export interface GraphFile {
  fileId: number
  path: string
  size: number
  availability: string
  resourceId?: string | null
  unitId?: string | null
}
export interface GraphUnit { unitId: string; versionLabel?: string; season?: number | null; episode?: number | null; segment?: number | null }
export interface GraphMembership { libraryId: number; status: string; plannedFileIds: number[] }
export interface GraphStatus {
  itemId: number
  enabled: boolean
  reason?: string | null
  visibility: "shadow_only"
  title?: string
  legacyLibraryId?: number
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

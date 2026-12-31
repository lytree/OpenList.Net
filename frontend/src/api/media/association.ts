import { http } from "../client"
import type { Resp } from "../types"

/** Canonical management association API; old server aliases remain compatible. */
const ROOT = "/media/manage/association"
export interface MediaAssociationLink {
  libraryId: number
  revision: number
  hidden: boolean
  path: string
  fileId: number
  itemId: number
  title: string
  missing: boolean
}
export interface MediaAssociationCandidate {
  path: string
  size: number
  stamp: number
  reason?: string | null
}
export interface MediaAssociationPreview {
  previewId: string
  expiresAt: string
  original?: string | null
  rows: MediaAssociationCandidate[]
}
export interface MediaAssociationResult { applied: string[]; skipped: string[] }
export interface MediaRelinkCandidates { original: string; size: number; choices: MediaAssociationCandidate[]; incomplete: boolean }
export type MediaDisplayChange = Pick<MediaAssociationLink,"libraryId"|"itemId"|"path"|"revision"|"hidden"> & { requestId: string }
export const mediaQueryFileLinks = (paths: string[]): Promise<Resp<MediaAssociationLink[]>> =>
  http.post<MediaAssociationLink[]>(ROOT + "/files/links", { paths })
export const mediaPreviewSelection = (libraryId: number, paths: string[], fileId?: number, filesOnly = true, signal?: AbortSignal): Promise<Resp<MediaAssociationPreview>> =>
  signal ? http.post<MediaAssociationPreview>(ROOT + `/libraries/${libraryId}/selection/preview`, { paths, fileId, filesOnly }, { signal }) : http.post<MediaAssociationPreview>(ROOT + `/libraries/${libraryId}/selection/preview`, { paths, fileId, filesOnly })
export const mediaConfirmSelection = (libraryId: number, input: { previewId: string; requestId: string; paths: string[] }): Promise<Resp<MediaAssociationResult>> =>
  http.post<MediaAssociationResult>(ROOT + `/libraries/${libraryId}/selection/confirm`, input)
export const mediaListRelinkCandidates = (fileId: number, signal?: AbortSignal): Promise<Resp<MediaRelinkCandidates>> =>
  signal ? http.get<MediaRelinkCandidates>(ROOT + `/files/${fileId}/relink/candidates`, { signal }) : http.get<MediaRelinkCandidates>(ROOT + `/files/${fileId}/relink/candidates`)
export const mediaSetFileDisplay = (fileId: number, input: MediaDisplayChange): Promise<Resp<{ fileId: number; hidden: boolean }>> =>
  http.post<{ fileId: number; hidden: boolean }>(ROOT + `/files/${fileId}/display`, input)

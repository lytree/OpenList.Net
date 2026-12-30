import { http } from "../client"
import type { Resp } from "../types"

export interface RootDraft {
  id: number
  path: string
  active: false
  conflict: boolean
  reserved?: boolean
  reservationVersion?: number
  reservedAt?: string | null
}
export interface RootDrafts {
  libraryId: number
  primary: { key: string; path: string; active: true; identity?: string; version?: number; valid?: boolean }
  drafts: RootDraft[]
  canActivate: false
}
export interface RootDraftPreview {
  previewId: string
  add: string[]
  remove: string[]
  keep: string[]
  canActivate: false
}
const root = (id: number) => `/media/manage/library/libraries/${id}/roots`
export const mediaListRootDrafts = (id: number) =>
  http.get<RootDrafts>(root(id)) as Promise<Resp<RootDrafts>>
export const mediaPreviewRootDrafts = (id: number, paths: string[]) =>
  http.post<RootDraftPreview>(root(id) + "/preview", { paths }) as Promise<Resp<RootDraftPreview>>
export const mediaConfirmRootDrafts = (id: number, previewId: string, requestId: string) =>
  http.post<RootDrafts>(root(id) + "/confirm", { previewId, requestId }) as Promise<Resp<RootDrafts>>

export interface RootReservationPreview {
  previewId: string
  libraryId: number
  draftId: number
  path: string
  action: "reserve" | "release"
  reserved: boolean
  reservationVersion: number
  canActivate: false
}
export const mediaPreviewRootReservation = (id: number, draftId: number, action: "reserve" | "release") =>
  http.post<RootReservationPreview>(root(id) + "/" + draftId + "/reservation/preview", { action })
export const mediaConfirmRootReservation = (id: number, draftId: number, previewId: string, requestId: string) =>
  http.post<RootDrafts>(root(id) + "/" + draftId + "/reservation/confirm", { previewId, requestId })

export interface RootInspectionSummary {
  key: string
  path: string
  kind: "primary" | "reserved"
  directories: number
  entries: number
  videos: number
  bytes: number
  filteredVideos: number
  skippedBoundaries: number
}
export interface RootInspectionReport {
  id: string
  libraryId: number
  completedAt: string
  status: "complete_read_only" | "historical_read_only"
  roots: RootInspectionSummary[]
  canActivate: false
}
export const mediaInspectRoots = (id: number, signal?: AbortSignal) =>
  http.post<RootInspectionReport>(root(id) + "/inspection", {}, { signal })
export const mediaLatestRootInspection = (id: number, signal?: AbortSignal) =>
  http.get<RootInspectionReport | null>(root(id) + "/inspection/latest", { signal })

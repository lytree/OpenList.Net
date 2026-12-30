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
  pilotEligible?: boolean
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


export type RootPilotState = "not_indexed" | "ready" | "requires_reindex" | "disabled" | "restricted"
export interface RootPilotStatus {
  status: RootPilotState
  enabled: boolean
  generation?: string | null
  indexedAt?: string | null
  fileCount?: number | null
  bytes?: number | null
  canonical: boolean
  canonicalRetained?: boolean
  canSyncCanonical?: boolean
  readOnly: true
}
export interface RootPilotPreview {
  previewId: string
  draftId: number
  libraryId: number
  path: string
  refresh: boolean
  canonical: boolean
  readOnly: true
  maxFiles: number
}
export interface RootPilotFile {
  ordinal: number
  relativePath: string
  path: string
  size: number
  modifiedUtc: string
}
export interface RootPilotPage {
  page: number
  perPage: number
  total: number
  generation: string
  content: RootPilotFile[]
}
const pilot = (id: number, draftId: number) => root(id) + "/" + draftId + "/pilot"
export const mediaRootPilotStatus = (id: number, draftId: number, signal?: AbortSignal) =>
  http.get<RootPilotStatus>(pilot(id, draftId), { signal })
export const mediaPreviewRootPilot = (id: number, draftId: number, signal?: AbortSignal, syncCanonical = false) =>
  http.post<RootPilotPreview>(pilot(id, draftId) + "/preview", { syncCanonical }, { signal })
export const mediaConfirmRootPilot = (id: number, draftId: number, previewId: string, requestId: string, signal?: AbortSignal) =>
  http.post<RootPilotStatus>(pilot(id, draftId) + "/confirm", { previewId, requestId }, { signal })
export const mediaDisableRootPilot = (id: number, draftId: number, signal?: AbortSignal) =>
  http.post<RootPilotStatus>(pilot(id, draftId) + "/disable", {}, { signal })
export const mediaListRootPilotFiles = (id: number, draftId: number, generation: string, page: number, perPage: number, signal?: AbortSignal) =>
  http.get<RootPilotPage>(pilot(id, draftId) + "/files", { params: { generation, page, perPage }, signal })

export const mediaCanonicalizeRootPilot = (id: number, draftId: number, generation: string, signal?: AbortSignal) =>
  http.post<RootPilotStatus>(pilot(id, draftId) + "/canonical", { generation }, { signal })
export const mediaClearCanonicalRootPilot = (id: number, draftId: number, signal?: AbortSignal) =>
  http.post<RootPilotStatus>(pilot(id, draftId) + "/canonical/clear", {}, { signal })
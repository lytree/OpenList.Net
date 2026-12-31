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
export const mediaListRootDrafts = (id: number, signal?: AbortSignal) =>
  (signal ? http.get<RootDrafts>(root(id), { signal }) : http.get<RootDrafts>(root(id))) as Promise<Resp<RootDrafts>>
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


export type RootPilotState = "not_indexed" | "ready" | "requires_reindex" | "disabled" | "restricted" | "review_required"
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
export interface RootBatchCandidate {
  draftId: number
  path: string
  generation: string
  fileCount?: number
}
export interface RootBatchCandidates {
  maxRoots: number
  roots: RootBatchCandidate[]
  readOnly: true
}
export interface RootBatchPreview {
  previewId: string
  libraryId: number
  roots: RootBatchCandidate[]
  perRootAtomic: true
}
export interface RootBatchReceipt {
  libraryId: number
  requestId: string
  startedAt: string
  status: "completed" | "partial_or_review"
  perRootAtomic: true
  roots: { draftId: number; path: string; status: "completed" | "failed" | "needs_review" | "not_started"; generation?: string | null; message?: string | null }[]
}
const batch = (id: number) => root(id) + "/batch"
export const mediaRootBatchCandidates = (id: number, signal?: AbortSignal) =>
  http.get<RootBatchCandidates>(batch(id) + "/candidates", { signal })
export const mediaPreviewRootBatch = (id: number, draftIds: number[], signal?: AbortSignal) =>
  http.post<RootBatchPreview>(batch(id) + "/preview", { draftIds }, { signal })
export const mediaConfirmRootBatch = (id: number, previewId: string, requestId: string, signal?: AbortSignal) =>
  http.post<RootBatchReceipt>(batch(id) + "/confirm", { previewId, requestId }, { signal })
export const mediaLatestRootBatch = (id: number, signal?: AbortSignal) =>
  http.get<RootBatchReceipt | null>(batch(id) + "/latest", { signal })

export const mediaRootBatchReceipt = (id: number, requestId: string, signal?: AbortSignal) =>
  http.get<RootBatchReceipt | null>(batch(id) + "/receipts/" + encodeURIComponent(requestId), { signal })

export type RootOperationGate = "closed" | "test_only"
export type RootOperationKind = "metadata" | "rename" | "physicalWrite" | "scrape" | "download" | "intake" | "landing" | "publication"
export interface RootOperationHistory {
  kind: "intake" | "landing" | "scrape"
  historicalState: "reviewed_not_imported" | "observed_requires_reindex" | "reviewed_metadata_only"
  recordedAt: string
  historicalOnly: true
}
export interface RootOperations {
  access: "owner" | "restricted"
  readOnly: true
  formalWriteGrant: false
  gates: Record<RootOperationKind, RootOperationGate>
  currentReviewRequired: boolean
  history: RootOperationHistory[]
  historyTruncated: boolean
  invalidHistory: boolean
}
export const mediaRootOperations = (id: number, draftId: number, signal?: AbortSignal) =>
  http.get<RootOperations>(root(id) + "/" + draftId + "/operations", { signal })

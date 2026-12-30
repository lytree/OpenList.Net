import { http } from "../client"
import type { LibraryFieldConfig, LibraryProfile, LibraryProfileInput } from "./profileContracts"

const ROOT = "/media/manage/profile"
const library = (id: number) => ROOT + `/libraries/${id}`
const run = (id: number) => ROOT + `/extract/runs/${id}`
export interface ProfileSample { path: string; fields: { key: string; before?: string; after?: string; source?: string; error?: string }[] }
export interface ProfileIssue { id: number; runId: number; itemId: number; key: string; source: string; original?: string | null; candidate?: string | null; message: string; reviewed: boolean }
export interface ProfileRevision { version: number; offline: boolean; fields: LibraryFieldConfig[] }
export interface ProfileChanges { more: boolean; rows: { itemId: number; key: string; before?: string; after?: string }[] }
export interface ProfileRun { id: number; state: string; processed: number; errors: number; error?: string }
export const mediaGetLibraryProfile = (id: number) => http.get<LibraryProfileInput>(library(id) + "/profile")
export const mediaSaveLibraryProfile = (id: number, input: LibraryProfile) => http.post<number>(library(id) + "/profile", input)
export const mediaListProfileRevisions = (id: number) => http.get<ProfileRevision[]>(library(id) + "/rules")
export const mediaPreviewProfile = (id: number, input: LibraryProfile & { itemId: number | null; sampleCount: number }) =>
  http.post<ProfileSample[]>(library(id) + "/extract/preview", input)
export const mediaListExtractionRuns = (id: number) => http.get<ProfileRun[]>(library(id) + "/extract/runs")
export const mediaStartExtraction = (id: number) => http.post<ProfileRun>(library(id) + "/extract/run")
export const mediaControlExtraction = (id: number, action: string) => http.post(run(id) + "/" + encodeURIComponent(action))
export const mediaListExtractionChanges = (id: number, offset: number) => http.get<ProfileChanges>(run(id) + "/changes", { params: { offset } })
export const mediaListExtractionIssues = (id: number, offset: number) => http.get<ProfileIssue[]>(run(id) + "/issues", { params: { offset } })
export const mediaReviewExtractionIssue = (id: number, decision: "accept" | "keep") => http.post(ROOT + `/extract/issues/${id}/${decision}`, {})
export const mediaImportProfileFields = (id: number, rows: Record<string, string>[]) => http.post(library(id) + "/fields/import", rows)
export interface MediaPublicItemField { personId?: number; placement?: string; type: string; options?: string; key: string; label: string; value?: string; locked: boolean; visible: boolean; filterable: boolean }
export const mediaListPublicItemFields = (id: number) => http.get<MediaPublicItemField[]>(`/media/items/${id}/fields`)
export const mediaUpdateItemField = (id: number, input: { key: string; value: string; locked: boolean }) => http.post(ROOT + `/items/${id}/fields`, input)

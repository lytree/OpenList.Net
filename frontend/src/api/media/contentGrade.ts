import { http } from "../client"

export type GradeScope = "library" | "directory" | "file"
export type ContentGrade = "ungraded" | "ordinary" | "restricted"
export type ContentVisibility = "private" | "public"
export type ContentReview = "pending" | "approved" | "rejected"
export interface GradeCommand {
  expectedRevision: number
  scope: GradeScope
  rootDraftId: number
  relativePath?: string
  fileId?: number
  category?: string | null
  grade?: ContentGrade | null
  visibility?: ContentVisibility | null
  review?: ContentReview | null
  remove?: boolean
}
export interface GradeValues {
  category?: string | null
  grade: ContentGrade
  visibility: ContentVisibility
  review: ContentReview
  publicCandidate: boolean
  needsReview: boolean
}
export interface GradeDraftRule extends Omit<GradeCommand, "expectedRevision" | "remove"> {
  ruleKey: string
  needsReview: boolean
}
export interface GradeStatus {
  libraryId: number
  revision: number
  isDraft: true
  enforced: false
  stale: boolean
  incomplete: boolean
  maxFiles: number
  roots: { draftId: number; path: string }[]
  rules: GradeDraftRule[]
  hasUnverifiedRules: boolean
}
export interface GradeFilePage {
  page: number
  perPage: number
  total: number
  isDraft: true
  enforced: false
  content: {fileId: number; path: string; relativePath: string; size: number; effective: GradeValues}[]
}
export interface GradePreview {
  previewId: string
  libraryId: number
  revision: number
  indexedFiles: number
  changedFiles: number
  historicalFiles: number
  proposedPublicCandidates: number
  samples: {fileId: number; path: string; before: GradeValues; after: GradeValues}[]
  isDraft: true
  enforced: false
}
export interface GradeConfirmation {
  libraryId: number
  revision: number
  changedFiles: number
  isDraft: true
  enforced: false
}
const base = (id: number) => "/media/manage/content-grade/libraries/" + id
export const mediaContentGradeStatus = (id: number, signal?: AbortSignal) =>
  http.get<GradeStatus>(base(id), {signal})
export const mediaContentGradeFiles = (id: number, rootDraftId: number, page: number, search: string, signal?: AbortSignal) =>
  http.get<GradeFilePage>(base(id)+"/files", {params:{rootDraftId,page,search},signal})
export const mediaPreviewContentGrade = (id: number, command: GradeCommand, signal?: AbortSignal) =>
  http.post<GradePreview>(base(id)+"/preview",command,{signal})
export const mediaConfirmContentGrade = (id: number, previewId: string, requestId: string, signal?: AbortSignal) =>
  http.post<GradeConfirmation>(base(id)+"/confirm",{previewId,requestId},{signal})

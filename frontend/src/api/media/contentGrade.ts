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


export type ProjectionAudience = "public" | "authenticated" | "blocked"
export interface ProjectionCounts {
  draftRevision: number
  itemCount: number
  fileCount: number
  publicItems: number
  authenticatedItems: number
  blockedItems: number
  isCandidate: true
  enforced: false
}
export interface ProjectionRow {
  itemId: number
  fileId: number
  itemRevision: number
  path?: string | null
  candidate: ProjectionAudience
  reason: string
}
export type ProjectionStatus = (ProjectionCounts & {projectionId: string; current: boolean; createdAt: string}) |
  {projectionId: null; isCandidate: true; enforced: false}
export interface ProjectionPreview extends ProjectionCounts {
  previewId: string
  samples: ProjectionRow[]
}
export interface ProjectionPage {
  projectionId: string
  page: number
  perPage: number
  total: number
  content: ProjectionRow[]
  isCandidate: true
  enforced: false
}
export const mediaProjectionStatus = (id:number,signal?:AbortSignal) =>
  http.get<ProjectionStatus>(base(id)+"/projection",{signal})
export const mediaPreviewProjection = (id:number,expectedRevision:number,expectedProjectionId:string|null,signal?:AbortSignal) =>
  http.post<ProjectionPreview>(base(id)+"/projection/preview",{expectedRevision,expectedProjectionId},{signal})
export const mediaConfirmProjection = (id:number,previewId:string,requestId:string,signal?:AbortSignal) =>
  http.post<ProjectionStatus>(base(id)+"/projection/confirm",{previewId,requestId},{signal})
export const mediaProjectionRows = (id:number,projectionId:string,page:number,signal?:AbortSignal) =>
  http.get<ProjectionPage>(base(id)+"/projection/rows",{params:{projectionId,page},signal})

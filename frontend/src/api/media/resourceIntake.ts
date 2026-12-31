import { http } from "../client"
import type { Resp } from "../types"

export type IntakeOrigin = "scan_preview" | "manual_selection" | "completed_download"
export interface IntakeCandidate {
  candidateId: string; path: string; size: number; state: string; selectable: boolean;
  itemId?: number | null; fileId?: number | null; catalogPathObserved: boolean;
}
export interface IntakePreview {
  previewId: string; expiresAt: string; libraryId: number; origin: IntakeOrigin;
  candidates: IntakeCandidate[]; unavailableCount: number; readOnly: true; candidateOnly: true; associationAllowed: false;
}
export interface IntakeReview {
  libraryId: number; origin: IntakeOrigin; reviewed: IntakeCandidate[];
  readOnly: true; candidateOnly: true; associationAllowed: false; persisted: false; playbackGrant: false;
}
export interface IntakeDownload { id: number; targetDirectory: string; completedAt: string; alreadyIngested: boolean }
const root = "/media/manage/resource-intake"
const library = (id:number) => root + "/libraries/" + id
export const resourceIntakeStatus = () =>
  http.get<{enabled:boolean;readOnly:boolean;associationAllowed:boolean}>(root + "/status") as Promise<Resp<{enabled:boolean;readOnly:boolean;associationAllowed:boolean}>>
export const resourceIntakeDownloads = (id:number) =>
  http.get<{libraryId:number;downloads:IntakeDownload[];readOnly:true}>(library(id)+"/completed-downloads") as Promise<Resp<{libraryId:number;downloads:IntakeDownload[];readOnly:true}>>
export const resourceIntakePreview = (id:number,origin:IntakeOrigin,paths:string[],downloadId?:number) =>
  http.post<IntakePreview>(library(id)+"/preview",{origin,paths:origin==="manual_selection"?paths:[],downloadId:origin==="completed_download"?downloadId:null}) as Promise<Resp<IntakePreview>>
export const resourceIntakeReview = (id:number,previewId:string,candidateIds:string[]) =>
  http.post<IntakeReview>(library(id)+"/review",{previewId,candidateIds}) as Promise<Resp<IntakeReview>>

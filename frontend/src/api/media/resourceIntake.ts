import { http } from "../client"
import type { Resp } from "../types"

export type IntakeOrigin = "scan_preview" | "manual_selection" | "completed_download" | "legacy_backfill"
export interface IntakeCandidate {
  candidateId: string; path: string; size: number; state: string; selectable: boolean;
  itemId?: number | null; fileId?: number | null; catalogPathObserved: boolean;
}
export interface IntakePreview {
  previewId: string; expiresAt: string; libraryId: number; origin: IntakeOrigin;
  candidates: IntakeCandidate[]; unavailableCount: number; nextLegacyFileId?:number|null; readOnly: true; candidateOnly: true; associationAllowed: false;
}
export interface IntakeReview {
  libraryId: number; origin: IntakeOrigin; reviewed: IntakeCandidate[];
  readOnly: true; candidateOnly: true; associationAllowed: false; persisted: false; playbackGrant: false;
}
export interface IntakeDownload { id: number; targetDirectory: string; completedAt: string; alreadyIngested: boolean }
const root = "/media/manage/resource-intake"
const library = (id:number) => root + "/libraries/" + id
export const resourceIntakeStatus = () =>
  http.get<{enabled:boolean;readOnly:boolean;associationAllowed:boolean;queueAllowed?:boolean;decisionAllowed?:boolean}>(root + "/status") as Promise<Resp<{enabled:boolean;readOnly:boolean;associationAllowed:boolean;queueAllowed?:boolean;decisionAllowed?:boolean}>>
export const resourceIntakeDownloads = (id:number) =>
  http.get<{libraryId:number;downloads:IntakeDownload[];readOnly:true}>(library(id)+"/completed-downloads") as Promise<Resp<{libraryId:number;downloads:IntakeDownload[];readOnly:true}>>
export const resourceIntakePreview = (id:number,origin:IntakeOrigin,paths:string[],downloadId?:number,afterFileId?:number) =>
  http.post<IntakePreview>(library(id)+"/preview",{origin,paths:origin==="manual_selection"?paths:[],downloadId:origin==="completed_download"?downloadId:null,afterFileId:origin==="legacy_backfill"?afterFileId??0:null}) as Promise<Resp<IntakePreview>>
export const resourceIntakeReview = (id:number,previewId:string,candidateIds:string[]) =>
  http.post<IntakeReview>(library(id)+"/review",{previewId,candidateIds}) as Promise<Resp<IntakeReview>>

export interface IntakeQueueCandidate { id:number; revision:number; origin:IntakeOrigin; observedAt:string; status:string; verified:boolean; path:string|null; size:number|null; state:string }
export interface IntakeQueue { libraryId:number; candidates:IntakeQueueCandidate[]; next:number|null; persisted:true; associationAllowed:false; playbackGrant:false }
export interface IntakeQueueResult { result:{libraryId:number;candidateIds:string[];rows:{id:number;revision:number;disposition:string}[]};persisted:true;associationAllowed:false;playbackGrant:false }
export const resourceIntakeQueue=(id:number,after=0)=>
  http.get<IntakeQueue>(library(id)+"/queue",{params:{after,limit:20}}) as Promise<Resp<IntakeQueue>>
export const resourceIntakeEnqueue=(id:number,previewId:string,requestId:string,candidateIds:string[])=>
  http.post<IntakeQueueResult>(library(id)+"/queue/enqueue",{previewId,requestId,candidateIds}) as Promise<Resp<IntakeQueueResult>>

export type IntakeDecisionAction="attach"|"create"|"reject"|"acknowledge"
export interface IntakeDecisionUnit {unitId:string;versionLabel:string;season:number|null;episode:number|null;segment:number|null}
export interface IntakeDecisionWork {itemId:number;title:string;type:number;units:IntakeDecisionUnit[]}
export interface IntakeDecisionTargets {libraryId:number;queueId:number;revision:number;targets:IntakeDecisionWork[];next:number|null;createAllowed:boolean;acknowledgeAllowed:boolean;legacyItemId:number|null;playbackGrant:false}
export interface IntakeDecisionInput {queueId:number;expectedRevision:number;action:IntakeDecisionAction;itemId?:number;title?:string;type?:number;unitId?:string;versionLabel?:string;season?:number;episode?:number;segment?:number;reason?:string}
export interface IntakeDecisionPreview {previewId:string;expiresAt:string;libraryId:number;queueId:number;action:IntakeDecisionAction;path:string;size:number;itemId:number|null;title:string|null;unitId:string|null;unit:{label:string;season:number|null;episode:number|null;segment:number|null}|null;reason:string|null;isolatedOnly:true;playbackGrant:false}
export interface IntakeDecisionResult {result:{libraryId:number;queueId:number;revision:number;status:string;itemId:number|null;fileId:number|null;resourceId:string|null;unitId:string|null;reason:string|null};isolatedOnly:true;playbackGrant:false}
export const resourceIntakeDecisionTargets=(id:number,rowId:number,title="",after=0)=>
  http.get<IntakeDecisionTargets>(library(id)+"/queue/"+rowId+"/targets",{params:{title,after}})
export const resourceIntakeDecisionPreview=(id:number,input:IntakeDecisionInput)=>http.post<IntakeDecisionPreview>(library(id)+"/queue/decision/preview",input)
export const resourceIntakeDecisionConfirm=(id:number,previewId:string,requestId:string)=>http.post<IntakeDecisionResult>(library(id)+"/queue/decision/confirm",{previewId,requestId})
export interface PluginLandingStatus { enabled:boolean; targets:{libraryId:number;name:string;root:string}[]; transferEnabled:boolean }
export interface PluginLandingPreview {previewId:string;expiresAt:string;libraryId:number;taskId:string;artifact:string;size:number;sha256:string;targetPath:string;state:"awaiting_authorization";transfer:false}
export interface PluginLandingAuthorization {requestId:string;previewId:string;libraryId:number;taskId:string;artifact:string;targetPath:string;state:"authorized_not_transferred";replay:boolean;transfer:false;candidateCreated:false}
export const pluginLandingStatus=()=>http.get<PluginLandingStatus>("/media/manage/resource-intake/plugin-download/status")
export const pluginLandingPreview=(libraryId:number,input:{requestId:string;taskId:string;artifact:string;targetDirectory:string})=>
  http.post<PluginLandingPreview>(library(libraryId)+"/plugin-download/preview",input)
export const pluginLandingConfirm=(libraryId:number,previewId:string,requestId:string)=>
  http.post<PluginLandingAuthorization>(library(libraryId)+"/plugin-download/confirm",{previewId,requestId})

export type PluginLandingReviewState = "attempt_recorded_review_required"|"transfer_review_required"|"landed_verified_review_required"|"isolated_pending_review"|"isolated_resource_candidate"|"evidence_changed_review_required"
export interface PluginLandingReviewRow {attemptId:string;libraryId:number;libraryName:string;state:PluginLandingReviewState;currentVerified:boolean;isolatedPending:boolean;recordedAt:string}
export interface PluginLandingReviewStatus {enabled:boolean;readOnly:true;transferEnabled:false;reviewEnabled:false;candidateAdmissionEnabled?:boolean;rows:PluginLandingReviewRow[]}
export const pluginLandingReviewStatus=(taskId:string)=>
  http.get<PluginLandingReviewStatus>(root+"/plugin-download/review-status",{params:{taskId}})
export interface PluginLandingAdmissionPreview {previewId:string;expiresAt:string;libraryId:number;attemptId:string;size:number;state:"isolated_candidate_admission_review";workAssociated:false;playbackGrant:false;transfer:false}
export interface PluginLandingAdmissionResult {requestId:string;previewId:string;attemptId:string;libraryId:number;resourceId:string;state:"isolated_resource_candidate";replay:boolean;createdNow:boolean;currentVerified:boolean;workAssociated:false;playbackGrant:false;transfer:false}
export const pluginLandingAdmissionPreview=(libraryId:number,attemptId:string,requestId:string)=>
  http.post<PluginLandingAdmissionPreview>(library(libraryId)+"/plugin-download/admission/preview",{attemptId,requestId})
export const pluginLandingAdmissionConfirm=(libraryId:number,previewId:string,requestId:string)=>
  http.post<PluginLandingAdmissionResult>(library(libraryId)+"/plugin-download/admission/confirm",{previewId,requestId})
export interface AdmissionEventRow {queueId:number;eventId:string;occurredAt:string;reviewable:boolean}
export interface AdmissionEventPage {enabled:boolean;rows:AdmissionEventRow[];next:string|null;dispatchAllowed:false}
export interface AdmissionEventReview {previewId:string;eventId:string;resourceId:string;workId:string;library:number;work:number;unit:number;file:number;target:{kind:string;pluginId:string;providerId:string;version:string;instanceId:string;configurationRevision:number};state:"preview-only"|"recorded-review-only"|"historical-review-only";expiresAt:string;correlationId:string;proposalCount:0;executionAllowed:false;dispatchAllowed:false}
export interface AdmissionEventRequest {previewId:string;requestId:string;eventId:string}
const admissionEvent=(id:number,queueId:number)=>library(id)+"/queue/"+queueId+"/event-review"
export const admissionEventList=(id:number,cursor?:string)=>http.get<AdmissionEventPage>(library(id)+"/event-reviews",{params:{cursor}})
export const admissionEventPreview=(id:number,queueId:number)=>http.post<AdmissionEventReview>(admissionEvent(id,queueId)+"/preview",{})
export const admissionEventConfirm=(id:number,queueId:number,request:AdmissionEventRequest)=>http.post<AdmissionEventReview>(admissionEvent(id,queueId)+"/confirm",request)
export const admissionEventHistory=(id:number,queueId:number,request:AdmissionEventRequest)=>http.post<AdmissionEventReview>(admissionEvent(id,queueId)+"/history",request)

import { http } from "../client"
import type { Resp } from "../types"
import type { StandaloneMetadata, StandaloneWork, StandaloneCommand } from "./standaloneWorks"

export interface StandaloneManualInput {expectedRevision:number;title:string;originalTitle:string|null;year:number|null;overview:string|null}
export interface StandaloneManualRevision extends StandaloneMetadata {revision:number;itemRevision:number;previousItemRevision:number;fieldOwners:Record<string,string>;recordedAt:string}
export interface StandaloneManualHistory {current:StandaloneWork;creation:StandaloneWork;fields:Record<string,string>;revisions:StandaloneManualRevision[];nextAfterRevision:number|null;fileCount:0;sourceGrant:false}
export interface StandaloneManualPreview {previewId:string;expiresAt:string;current:StandaloneWork;proposed:StandaloneMetadata;fileCount:0;sourceGrant:false}
export interface StandaloneManualResult {work:StandaloneWork;historyRevision:number;fileCount:0;sourceGrant:false}

const path=(libraryId:number,itemId:number)=>`/media/manage/standalone-works/libraries/${libraryId}/works/${itemId}/metadata`
export const standaloneManualHistory=(libraryId:number,itemId:number,afterRevision?:number)=>http.get<StandaloneManualHistory>(path(libraryId,itemId)+"/history",{params:{afterRevision}}) as Promise<Resp<StandaloneManualHistory>>
export const previewStandaloneManual=(libraryId:number,itemId:number,input:StandaloneManualInput)=>http.post<StandaloneManualPreview>(path(libraryId,itemId)+"/preview",input) as Promise<Resp<StandaloneManualPreview>>
export const confirmStandaloneManual=(libraryId:number,itemId:number,input:StandaloneCommand)=>http.post<StandaloneManualResult>(path(libraryId,itemId)+"/confirm",input) as Promise<Resp<StandaloneManualResult>>

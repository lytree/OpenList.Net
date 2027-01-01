import { http } from "../client"
import type { Resp } from "../types"

export type StandaloneType = 0 | 1 | 3
export interface StandaloneLibrary {id:number;name:string;type:0|1|2|3}
export interface StandaloneMetadata {title:string;type:StandaloneType;originalTitle:string|null;year:number|null;overview:string|null}
export interface StandaloneWork extends StandaloneMetadata {itemId:number;libraryId:number;revision:number;createdAt:string}
export interface StandalonePreview {previewId:string;expiresAt:string;libraryId:number;libraryName:string;metadata:StandaloneMetadata;origin:"standalone";directoryPath:null;fileCount:0;playbackGrant:false}
export interface StandaloneConfirmation {result:StandaloneWork;origin:"standalone";directoryPath:null;fileCount:0;playbackGrant:false}
export interface StandaloneCommand {previewId:string;requestId:string}
const path="/media/manage/standalone-works"
export const standaloneCapability=()=>http.get<{enabled:boolean;isolatedOnly:boolean;manualMetadataEnabled?:boolean}>(path+"/capability") as Promise<Resp<{enabled:boolean;isolatedOnly:boolean;manualMetadataEnabled?:boolean}>>
export const standaloneLibraries=(afterId?:number)=>http.get<{libraries:StandaloneLibrary[];nextAfterId:number|null}>(path+"/libraries",{params:{afterId}}) as Promise<Resp<{libraries:StandaloneLibrary[];nextAfterId:number|null}>>
export const standaloneWorks=(libraryId:number,afterId?:number)=>http.get<{works:StandaloneWork[];nextAfterId:number|null}>(path+`/libraries/${libraryId}`,{params:{afterId}}) as Promise<Resp<{works:StandaloneWork[];nextAfterId:number|null}>>
export const previewStandalone=(libraryId:number,input:StandaloneMetadata)=>http.post<StandalonePreview>(path+`/libraries/${libraryId}/preview`,input) as Promise<Resp<StandalonePreview>>
export const confirmStandalone=(libraryId:number,input:StandaloneCommand)=>http.post<StandaloneConfirmation>(path+`/libraries/${libraryId}/confirm`,input) as Promise<Resp<StandaloneConfirmation>>

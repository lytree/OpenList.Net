import { http } from "../client"

export interface StandaloneMetadataWork {
  itemId:number
  libraryId:number
  revision:number
  title:string
  type:0|1|3
  originalTitle:string|null
  year:number|null
  overview:string|null
  fileCount:0
  hasSource:false
}
export interface StandaloneMetadataPage {works:StandaloneMetadataWork[];nextAfterId:number|null}
export interface StandaloneMetadataDetail {work:StandaloneMetadataWork;files:[];fileCount:0;sourceGrant:false}

const root=(libraryId:number)=>`/media/standalone-metadata/libraries/${libraryId}/works`
export const standaloneMetadataList=(libraryId:number,afterId?:number,signal?:AbortSignal)=>
  http.get<StandaloneMetadataPage>(root(libraryId),{params:{afterId},signal})
export const standaloneMetadataDetail=(libraryId:number,itemId:number,signal?:AbortSignal)=>
  http.get<StandaloneMetadataDetail>(root(libraryId)+`/${itemId}`,{signal})

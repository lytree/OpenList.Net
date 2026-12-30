import { http } from "../client"
import type { RootPilotPage } from "./roots"

export interface AdditionalMediaSource {
  draftId: number
  generation: string
  path: string
  fileCount: number
  bytes: number
  indexedAt: string
  canonical: false
  readOnly: true
}
const root=(id:number)=>"/media/libraries/"+id+"/additional-sources"
export const mediaAdditionalSources=(id:number,signal?:AbortSignal)=>
  http.get<AdditionalMediaSource[]>(root(id),{signal})
export const mediaAdditionalSourceFiles=(id:number,draftId:number,generation:string,page:number,perPage:number,signal?:AbortSignal)=>
  http.get<RootPilotPage>(root(id)+"/"+draftId+"/files",{params:{generation,page,perPage},signal})

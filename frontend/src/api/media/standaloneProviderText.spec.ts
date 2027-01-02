import {describe,expect,it} from "vitest"
import {providerRemaining,providerSelection,validProviderApplied,validProviderCapability,validProviderHistory,validProviderPreview,validProviderReadback,validProviderSearch,
  type ProviderConfirmation,type ProviderPreview,type ProviderScope,type ProviderSearch,type ProviderValues} from "./standaloneProviderText"
const id="11111111-1111-4111-8111-111111111111",operationId="22222222-2222-4222-8222-222222222222",requestId="33333333-3333-4333-8333-333333333333"
const scope:ProviderScope={libraryId:7,itemId:42,itemRevision:3,policyRevision:2}
const current:ProviderValues={title:"Synthetic",original_title:null,year:null,overview:"Manual overview"}
const proposed:ProviderValues={...current,original_title:"New title",year:2024}
const expiry="2027-01-02T12:00:00Z"
const search:ProviderSearch={scope,source:"tmdb",searchId:id,expiresAt:expiry,candidates:[{...proposed,candidateId:id}]}
const preview:ProviderPreview={scope,source:"tmdb",searchId:id,candidateId:id,operationId,expiresAt:expiry,current,proposed,
  availableFields:["original_title","year"],protectedFields:["title","overview"]}
const command:ProviderConfirmation={scope,source:"tmdb",operationId,requestId,selectedFields:["year"]}
const applied={...command,outcome:"applied",work:{...current,year:2024},resultItemRevision:4,historyRevision:3,fileCount:0,sourceGrant:false}
describe("standalone provider isolated wire validation",()=>{
  it("requires explicit synthetic capability, correct scope/type and exact unique sources",()=>{
    const x={scope,mode:"isolatedSynthetic",enabled:true,sources:[{source:"tmdb",state:"configured"}]}
    expect(validProviderCapability(x,scope,0)).toBe(true)
    expect(validProviderCapability({...x,mode:"production"},scope,0)).toBe(false)
    expect(validProviderCapability({...x,enabled:false},scope,0)).toBe(false)
    expect(validProviderCapability({...x,scope:{...scope,itemId:43}},scope,0)).toBe(false)
    expect(validProviderCapability(x,scope,3)).toBe(false)
    expect(validProviderCapability({...x,sources:[...x.sources,...x.sources]},scope,0)).toBe(false)
    expect(validProviderCapability({...x,token:"not allowed"},scope,0)).toBe(false)
  })
  it("rejects duplicated candidates, excessive results, paths and unknown response properties",()=>{
    expect(validProviderSearch(search,scope,"tmdb")).toBe(true)
    expect(validProviderSearch({...search,candidates:[]},scope,"tmdb")).toBe(true)
    expect(validProviderSearch({...search,candidates:[search.candidates[0],search.candidates[0]]},scope,"tmdb")).toBe(false)
    expect(validProviderSearch({...search,candidates:Array(51).fill(search.candidates[0])},scope,"tmdb")).toBe(false)
    expect(validProviderSearch({...search,candidates:[{...search.candidates[0],overview:"https://not-forwarded.test"}]},scope,"tmdb")).toBe(false)
    expect(validProviderSearch({...search,candidates:[{...search.candidates[0],artwork:"not forwarded"}]},scope,"tmdb")).toBe(false)
    expect(validProviderSearch({...search,candidates:[{...search.candidates[0],candidateId:"123"}]},scope,"tmdb")).toBe(false)
    expect(validProviderSearch({...search,source:"code"},scope,"tmdb")).toBe(false)
  })
  it("compares only exact current metadata, never allows title/protected edits or extends expiry",()=>{
    expect(validProviderPreview(preview,search,id,current)).toBe(true)
    expect(validProviderPreview({...preview,availableFields:["title"]},search,id,current)).toBe(false)
    expect(validProviderPreview({...preview,proposed:{...proposed,overview:"overwrite"}},search,id,current)).toBe(false)
    expect(validProviderPreview({...preview,current:{...current,year:2020}},search,id,current)).toBe(false)
    expect(validProviderPreview({...preview,protectedFields:["title","year"]},search,id,current)).toBe(false)
    expect(validProviderPreview({...preview,expiresAt:"2027-01-02T12:01:00Z"},search,id,current)).toBe(false)
    expect(validProviderPreview(preview,search,requestId,current)).toBe(false)
    expect(providerSelection(preview,["year","original_title","overview","year"])).toEqual(["original_title","year"])
  })
  it("uses UTC and monotonic expiration and refuses backwards time",()=>{
    expect(providerRemaining(expiry,100,Date.parse(expiry)-1000,500)).toBe(1000)
    expect(providerRemaining(expiry,100,Date.parse(expiry)-1000,99)).toBe(0)
    expect(providerRemaining(expiry,100,Date.parse(expiry)-600000,299100)).toBe(1000)
    expect(providerRemaining(expiry,100,Date.parse(expiry)+1,500)).toBeLessThan(0)
  })
  it("requires the exact receipt, selected fields, committed values and no playback/file grant",()=>{
    expect(validProviderApplied(applied,command,preview)).toBe(true)
    expect(validProviderApplied({...applied,requestId:id},command,preview)).toBe(false)
    expect(validProviderApplied({...applied,historyRevision:2},command,preview)).toBe(false)
    expect(validProviderApplied({...applied,sourceGrant:true},command,preview)).toBe(false)
    expect(validProviderApplied({...applied,work:proposed},command,preview)).toBe(false)
    expect(validProviderReadback({...command,outcome:"pending"},command,preview)).toBe(true)
    expect(validProviderReadback({...command,outcome:"notFound",url:"not forwarded"},command,preview)).toBe(false)
  })
  it("accepts bounded ordered history only and excludes provider title edits or extra evidence",()=>{
    const row={historyRevision:1,itemRevision:2,kind:"provider",source:"tmdb",changedFields:["year"],recordedAt:expiry}
    const data={scope,rows:[row],nextAfterRevision:1,fileCount:0,sourceGrant:false}
    expect(validProviderHistory(data,scope,0)).toBe(true)
    expect(validProviderHistory(data,scope,1)).toBe(false)
    expect(validProviderHistory({...data,nextAfterRevision:2},scope,0)).toBe(false)
    expect(validProviderHistory({...data,rows:[{...row,changedFields:["title"]}]},scope,0)).toBe(false)
    expect(validProviderHistory({...data,rows:[{...row,token:"not forwarded"}]},scope,0)).toBe(false)
    expect(validProviderHistory({...data,fileCount:1},scope,0)).toBe(false)
  })
})

import { defineComponent, onBeforeUnmount, ref, watch } from "vue"
import { getToken } from "~/api/client"
import { standaloneMetadataDetail, standaloneMetadataList, type StandaloneMetadataDetail, type StandaloneMetadataPage, type StandaloneMetadataWork } from "~/api/media/standaloneMetadata"
import { t } from "~/i18n"
import { UiButton, UiTag } from "~/ui"

const positive=(x:unknown):x is number=>Number.isSafeInteger(x)&&Number(x)>0
const ownKeys=(x:unknown,keys:string[]):boolean=>!!x&&typeof x==="object"&&!Array.isArray(x)&&
  Object.keys(x).length===keys.length&&keys.every(key=>Object.prototype.hasOwnProperty.call(x,key))
const textOrNull=(x:unknown,max:number)=>x===null||typeof x==="string"&&x.length<=max
function validWork(value:unknown,libraryId:number):value is StandaloneMetadataWork {
  if(!ownKeys(value,["itemId","libraryId","revision","title","type","originalTitle","year","overview","fileCount","hasSource"]))return false
  const x=value as StandaloneMetadataWork
  return positive(x.itemId)&&x.libraryId===libraryId&&positive(x.revision)&&typeof x.title==="string"&&
    !!x.title.trim()&&x.title.length<=200&&[0,1,3].includes(x.type)&&textOrNull(x.originalTitle,200)&&
    textOrNull(x.overview,4000)&&(x.year===null||Number.isInteger(x.year)&&x.year>=1800&&x.year<=2100)&&x.fileCount===0&&x.hasSource===false
}
function validPage(value:unknown,libraryId:number,after:number):value is StandaloneMetadataPage {
  if(!ownKeys(value,["works","nextAfterId"]))return false
  const page=value as StandaloneMetadataPage
  return Array.isArray(page.works)&&page.works.length>0&&page.works.length<=100&&
    page.works.every((row,index,rows)=>validWork(row,libraryId)&&row.itemId>after&&(!index||row.itemId>rows[index-1].itemId))&&
    (page.nextAfterId===null||page.works.length===100&&page.nextAfterId===page.works[99].itemId)
}
function exactDetail(value:unknown,expected:StandaloneMetadataWork):value is StandaloneMetadataDetail {
  if(!ownKeys(value,["work","files","fileCount","sourceGrant"]))return false
  const x=value as StandaloneMetadataDetail
  return validWork(x.work,expected.libraryId)&&x.work.itemId===expected.itemId&&x.work.revision===expected.revision&&
    x.work.title===expected.title&&x.work.type===expected.type&&x.work.originalTitle===expected.originalTitle&&
    x.work.year===expected.year&&x.work.overview===expected.overview&&Array.isArray(x.files)&&x.files.length===0&&
    x.fileCount===0&&x.sourceGrant===false
}

export default defineComponent({
  name:"LibraryStandaloneMetadata",
  props:{libraryId:{type:Number,required:true}},
  setup(props){
    const visible=ref(false),expanded=ref(false),busy=ref(false)
    const rows=ref<StandaloneMetadataWork[]>([]),detail=ref<StandaloneMetadataWork|null>(null)
    const nextAfterId=ref<number|null>(null),cursor=ref(0),previous=ref<number[]>([])
    let activeToken="",controller:AbortController|undefined
    const tr=(k:string)=>t("media.standalone_metadata_"+k)
    function clearValues(){rows.value=[];detail.value=null;nextAfterId.value=null}
    function cancel(){controller?.abort();controller=undefined;busy.value=false;clearValues()}
    function hide(){cancel();visible.value=false;expanded.value=false;cursor.value=0;previous.value=[]}
    function reset(){hide();activeToken=""}
    function stillCurrent(ctl:AbortController,token:string,libraryId:number){
      return controller===ctl&&!ctl.signal.aborted&&!!token&&getToken()===token&&activeToken===token&&props.libraryId===libraryId
    }
    function begin(){cancel();const ctl=new AbortController();controller=ctl;busy.value=true;return ctl}
    function end(ctl:AbortController){if(controller===ctl&&!ctl.signal.aborted){controller=undefined;busy.value=false}}
    async function loadPage(after:number,probe=false){
      const token=activeToken,libraryId=props.libraryId
      if(!token||token!==getToken()||!positive(libraryId)){reset();return}
      const ctl=begin()
      try{
        const r=await standaloneMetadataList(libraryId,after||undefined,ctl.signal)
        if(!stillCurrent(ctl,token,libraryId))return
        if(r.code!==200||!validPage(r.data,libraryId,after)){hide();return}
        // A collapsed capability probe never retains a private work title,
        // identifier, cursor or other returned metadata in component state.
        visible.value=true
        if(!probe&&expanded.value){rows.value=r.data.works;nextAfterId.value=r.data.nextAfterId;cursor.value=after}
      }catch{if(stillCurrent(ctl,token,libraryId))hide()}
      finally{end(ctl)}
    }
    // Session replacement clears and suspends this instance; a new explicit
    // selected library (or a fresh parent instance) must establish new scope.
    watch(getToken,reset,{flush:"sync"})
    watch(()=>props.libraryId,libraryId=>{
      reset()
      if(positive(libraryId)&&getToken()){activeToken=getToken();void loadPage(0,true)}
    },{immediate:true,flush:"sync"})
    onBeforeUnmount(reset)
    function toggle(){
      if(!visible.value)return
      if(expanded.value){cancel();expanded.value=false;cursor.value=0;previous.value=[];return}
      expanded.value=true;cursor.value=0;previous.value=[];void loadPage(0)
    }
    function page(next:boolean){
      if(busy.value||!expanded.value)return
      if(next&&nextAfterId.value!==null){const nextId=nextAfterId.value;previous.value.push(cursor.value);void loadPage(nextId)}
      else if(!next&&previous.value.length)void loadPage(previous.value.pop()??0)
    }
    function refresh(){if(!busy.value&&expanded.value){cursor.value=0;previous.value=[];void loadPage(0)}}
    async function select(work:StandaloneMetadataWork){
      const token=activeToken,libraryId=props.libraryId
      if(busy.value||!expanded.value||!rows.value.some(row=>row===work)||!token||token!==getToken()||work.libraryId!==libraryId)return
      const expected={...work}
      const ctl=begin()
      try{
        const r=await standaloneMetadataDetail(libraryId,expected.itemId,ctl.signal)
        if(!stillCurrent(ctl,token,libraryId)||!expanded.value)return
        if(r.code!==200||!exactDetail(r.data,expected)){hide();return}
        detail.value=r.data.work
      }catch{if(stillCurrent(ctl,token,libraryId))hide()}
      finally{end(ctl)}
    }
    return()=>visible.value?<section data-standalone-metadata-panel aria-label={tr("title")} style={{border:"1px solid var(--ol-border)",borderRadius:"8px",padding:"8px",display:"grid",gap:"8px",marginBottom:"8px"}}>
      <div style={{display:"flex",gap:"8px",alignItems:"center",flexWrap:"wrap"}}>
        <UiButton size="small" aria-expanded={expanded.value} onClick={toggle}>{tr("title")}</UiButton>
        <UiTag>{tr("no_source")}</UiTag><span class="ol-field-help">{tr("hint")}</span>
      </div>
      {expanded.value&&<div data-standalone-metadata-body style={{display:"grid",gap:"8px"}}>
        {busy.value?<p class="ol-field-help" role="status">{t("global.loading")}</p>:detail.value?
          <div data-standalone-metadata-detail style={{display:"grid",gap:"8px",minWidth:"0",overflowWrap:"anywhere"}}>
            <div><UiButton size="small" onClick={()=>void loadPage(cursor.value)}>{tr("back")}</UiButton></div>
            <strong>{detail.value.title}</strong>
            <div style={{display:"flex",gap:"8px",flexWrap:"wrap"}}><UiTag>{t("standaloneWork.type_"+detail.value.type)}</UiTag><UiTag>{tr("no_source")}</UiTag></div>
            <div>{tr("original")}: {detail.value.originalTitle??tr("empty")}</div>
            <div>{tr("year")}: {detail.value.year??tr("empty")}</div>
            <div>{tr("overview")}: <span style={{whiteSpace:"pre-wrap"}}>{detail.value.overview??tr("empty")}</span></div>
          </div>:
          <>
            <div class="ol-library-actions"><UiButton size="small" onClick={refresh}>{tr("refresh")}</UiButton></div>
            {rows.value.map(work=><div key={work.itemId} data-standalone-metadata-row style={{borderTop:"1px solid var(--ol-border)",paddingTop:"8px",display:"flex",alignItems:"center",gap:"8px",flexWrap:"wrap",minWidth:"0"}}>
              <UiButton size="small" style={{whiteSpace:"normal",overflowWrap:"anywhere",maxWidth:"100%"}} onClick={()=>void select(work)}>{work.title}</UiButton>
              <UiTag>{tr("no_source")}</UiTag>
            </div>)}
            <div class="ol-library-actions">
              <UiButton size="small" disabled={!previous.value.length} onClick={()=>page(false)}>{tr("previous")}</UiButton>
              <UiButton size="small" disabled={nextAfterId.value===null} onClick={()=>page(true)}>{tr("next")}</UiButton>
            </div>
          </>}
      </div>}
    </section>:null
  },
})

import { computed, defineComponent, onBeforeUnmount, ref, watch, type PropType } from "vue"
import { getToken } from "~/api/client"
import { confirmStandaloneManual, previewStandaloneManual, standaloneManualHistory, type StandaloneManualHistory, type StandaloneManualInput, type StandaloneManualPreview } from "~/api/media/standaloneManualMetadata"
import type { StandaloneCommand, StandaloneMetadata, StandaloneWork } from "~/api/media/standaloneWorks"
import { t } from "~/i18n"
import { UiAlert, UiButton, UiInput, UiTag } from "~/ui"

const positive=(x:unknown):x is number=>Number.isSafeInteger(x)&&Number(x)>0
const optionalText=(x:unknown)=>x===null||typeof x==="string"
const metadata=(x:unknown):x is StandaloneMetadata=>{
  if(!x||typeof x!=="object")return false
  const m=x as StandaloneMetadata
  return typeof m.title==="string"&&!!m.title.trim()&&[0,1,3].includes(m.type)&&optionalText(m.originalTitle)&&optionalText(m.overview)&&
    (m.year===null||Number.isInteger(m.year)&&m.year>=1800&&m.year<=2100)
}
const sameMetadata=(a:StandaloneMetadata,b:StandaloneMetadata)=>a.title===b.title&&a.type===b.type&&a.originalTitle===b.originalTitle&&a.year===b.year&&a.overview===b.overview
const exactWork=(x:unknown,ref:StandaloneWork):x is StandaloneWork=>metadata(x)&&positive((x as StandaloneWork).revision)&&
  (x as StandaloneWork).itemId===ref.itemId&&(x as StandaloneWork).libraryId===ref.libraryId&&x.type===ref.type&&
  typeof (x as StandaloneWork).createdAt==="string"&&Number.isFinite(Date.parse((x as StandaloneWork).createdAt))&&Date.parse((x as StandaloneWork).createdAt)===Date.parse(ref.createdAt)
const fields=(x:unknown)=>!!x&&typeof x==="object"&&!Array.isArray(x)&&Object.entries(x).every(([k,v])=>["title","original_title","year","overview"].includes(k)&&v==="manual")
const safe=(x:{fileCount:number;sourceGrant:boolean}|undefined|null)=>x?.fileCount===0&&x?.sourceGrant===false

export default defineComponent({
  name:"StandaloneManualEditor",
  props:{work:{type:Object as PropType<StandaloneWork>,required:true},disabled:{type:Boolean,default:false}},
  emits:{locked:(_value:boolean)=>true,saved:(_value:StandaloneWork)=>true,close:()=>true},
  setup(props,{emit}){
    const tr=(k:string)=>t("standaloneWork."+k)
    const history=ref<StandaloneManualHistory|null>(null),current=ref<StandaloneWork|null>(null)
    const title=ref(""),original=ref(""),year=ref(""),overview=ref("")
    const busy=ref(false),error=ref(""),notice=ref(""),preview=ref<StandaloneManualPreview|null>(null)
    const pending=ref<{command:StandaloneCommand;preview:StandaloneManualPreview;token:ReturnType<typeof getToken>}|null>(null)
    const previous=ref<number[]>([]),cursor=ref(0)
    const lock=computed(()=>busy.value||!!pending.value)
    watch(lock,v=>emit("locked",v),{immediate:true,flush:"sync"})
    const draft=computed<StandaloneManualInput|null>(()=>{
      if(!current.value||!title.value.trim())return null
      const y=year.value.trim()?Number(year.value):null
      if(y!==null&&(!Number.isInteger(y)||y<1800||y>2100))return null
      return {expectedRevision:current.value.revision,title:title.value.trim(),originalTitle:original.value.trim()||null,year:y,overview:overview.value.trim()||null}
    })
    const proposed=computed<StandaloneMetadata|null>(()=>draft.value&&current.value?{...draft.value,type:current.value.type}:null)
    const changed=computed(()=>!!current.value&&!!proposed.value&&!sameMetadata(current.value,proposed.value))
    let seq=0
    const validSession=(s:number,token:ReturnType<typeof getToken>)=>s===seq&&token===getToken()
    function resetDraft(work:StandaloneWork){
      title.value=work.title;original.value=work.originalTitle||"";year.value=work.year===null?"":String(work.year);overview.value=work.overview||"";preview.value=null
    }
    function reset(){
      seq++;busy.value=false;pending.value=null;preview.value=null;history.value=null;current.value=null;error.value="";notice.value="";
      previous.value=[];cursor.value=0;title.value="";original.value="";year.value="";overview.value=""
    }
    function validHistory(x:StandaloneManualHistory|undefined,after:number){
      return !!x&&safe(x)&&exactWork(x.current,props.work)&&x.current.revision>=props.work.revision&&
        exactWork(x.creation,props.work)&&x.creation.revision===1&&fields(x.fields)&&Array.isArray(x.revisions)&&
        x.revisions.length<=20&&x.revisions.every((r,n,a)=>metadata(r)&&positive(r.revision)&&r.revision>after&&
          (!n||r.revision>a[n-1].revision)&&positive(r.itemRevision)&&positive(r.previousItemRevision)&&
          r.itemRevision===r.previousItemRevision+1&&r.itemRevision<=x.current.revision&&fields(r.fieldOwners)&&typeof r.recordedAt==="string")&&
        (x.nextAfterRevision===null||x.revisions.length===20&&x.nextAfterRevision===x.revisions[x.revisions.length-1].revision)
    }
    async function loadHistory(after=0,forceDraft=false){
      const token=getToken(),s=++seq;if(!token)return
      busy.value=true;error.value="";
      try{
        const r=await standaloneManualHistory(props.work.libraryId,props.work.itemId,after||undefined)
        if(!validSession(s,token))return
        if(r.code!==200||!validHistory(r.data,after)){history.value=null;current.value=null;preview.value=null;error.value=tr("manual_load_failed");return}
        const data=r.data!
        if(forceDraft||!current.value||data.current.revision!==current.value.revision||!sameMetadata(data.current,current.value)){
          resetDraft(data.current);if(!forceDraft&&current.value)notice.value=tr("manual_changed")
        }
        current.value=data.current;history.value=data;cursor.value=after
      }catch{if(validSession(s,token)){history.value=null;current.value=null;preview.value=null;error.value=tr("manual_load_failed")}}
      finally{if(validSession(s,token))busy.value=false}
    }
    watch(()=>[props.work.itemId,props.work.libraryId,getToken()],()=>{reset();if(getToken())void loadHistory(0,true)},{immediate:true})
    onBeforeUnmount(reset)
    function inputChanged(){if(!pending.value){preview.value=null;notice.value="";error.value=""}}
    function refresh(){if(lock.value)return;preview.value=null;notice.value="";previous.value=[];void loadHistory(0,true)}
    function page(next:boolean){
      if(lock.value||!history.value)return
      if(next&&history.value.nextAfterRevision!==null){previous.value.push(cursor.value);void loadHistory(history.value.nextAfterRevision)}
      else if(!next&&previous.value.length)void loadHistory(previous.value.pop()??0)
    }
    async function review(){
      const input=draft.value,expected=current.value,wanted=proposed.value;if(lock.value||props.disabled||!input||!expected||!wanted||!changed.value)return
      const token=getToken(),s=++seq;busy.value=true;error.value="";notice.value="";preview.value=null
      try{
        const r=await previewStandaloneManual(props.work.libraryId,props.work.itemId,input)
        if(!validSession(s,token))return
        const x=r.data
        if(r.code!==200||!x||!safe(x)||!exactWork(x.current,expected)||x.current.revision!==expected.revision||
          !sameMetadata(x.current,expected)||!metadata(x.proposed)||!sameMetadata(x.proposed,wanted)||
          typeof x.previewId!=="string"||!x.previewId||typeof x.expiresAt!=="string"){
          error.value=tr("manual_preview_failed");return
        }
        preview.value=x
      }catch{if(validSession(s,token))error.value=tr("manual_preview_failed")}
      finally{if(validSession(s,token))busy.value=false}
    }
    function submit(){
      if(lock.value||props.disabled||!preview.value)return
      pending.value={command:{previewId:preview.value.previewId,requestId:crypto.randomUUID()},preview:preview.value,token:getToken()};void send()
    }
    async function send(){
      const p=pending.value;if(!p||busy.value||p.token!==getToken())return
      const token=getToken(),s=++seq;busy.value=true;error.value=""
      try{
        const r=await confirmStandaloneManual(props.work.libraryId,props.work.itemId,p.command)
        if(!validSession(s,token)||p!==pending.value)return
        const x=r.data
        if(r.code===200&&x&&safe(x)&&exactWork(x.work,p.preview.current)&&x.work.revision===p.preview.current.revision+1&&
          sameMetadata(x.work,p.preview.proposed)&&positive(x.historyRevision)){
          pending.value=null;preview.value=null;current.value=x.work;resetDraft(x.work);busy.value=false;previous.value=[];emit("saved",x.work)
          await loadHistory(0,true);if(token===getToken())notice.value=tr("manual_saved")+" #"+x.historyRevision;return
        }
        if(r.code===undefined||r.code===-1||r.code>=500||r.code===200){error.value=tr("manual_unknown");return}
        pending.value=null;preview.value=null;error.value=tr("manual_conflict")
        if(r.code===401||r.code===403){reset();error.value=tr("closed")}
      }catch{if(validSession(s,token))error.value=tr("manual_unknown")}
      finally{if(validSession(s,token))busy.value=false}
    }
    const value=(x:unknown)=>x===null||x===""?tr("manual_empty"):String(x)
    function values(label:string,work:StandaloneMetadata){
      return <div><strong>{label}</strong><div>{tr("name")}：{value(work.title)}</div><div>{tr("original")}：{value(work.originalTitle)}</div>
        <div>{tr("year")}：{value(work.year)}</div><div>{tr("overview")}：{value(work.overview)}</div></div>
    }
    return()=><section class="ol-graph-facts" data-standalone-manual-editor>
      <div class="ol-graph-membership-row"><strong>{tr("manual_title")} #{props.work.itemId}</strong>
        <UiButton size="small" disabled={lock.value} onClick={()=>emit("close")}>{tr("manual_back")}</UiButton></div>
      <p class="ol-field-help">{tr("manual_scope")}</p>
      {error.value&&<UiAlert type="error" title={error.value} closable={false}/>}
      {notice.value&&<UiAlert type="success" title={notice.value} closable={false}/>}
      <UiButton size="small" disabled={lock.value} onClick={refresh}>{tr("manual_refresh")}</UiButton>
      {current.value&&history.value&&<>
        <div class="ol-graph-membership-row"><span>{tr("manual_revision")} {current.value.revision}</span><UiTag>{tr("no_files")}</UiTag></div>
        {(["title","original_title","year","overview"] as const).map((key,index)=><div key={key}>
          <label>{tr(["name","original","year","overview"][index])}{history.value!.fields[key]==="manual"&&<UiTag>{tr("manual_owner")}</UiTag>}</label>
          <UiInput aria-label={tr(["name","original","year","overview"][index])} modelValue={[title.value,original.value,year.value,overview.value][index]}
            type={index===3?"textarea":"text"} rows={index===3?3:undefined} maxlength={index===3?4000:index===2?4:200} disabled={lock.value||props.disabled}
            onUpdate:modelValue={v=>{[title,original,year,overview][index].value=String(v);inputChanged()}}/>
        </div>)}
        <UiButton size="small" disabled={lock.value||props.disabled||!changed.value} onClick={()=>void review()}>{tr("manual_preview")}</UiButton>
        {preview.value&&<section class="ol-graph-facts" data-manual-preview>{values(tr("manual_before"),preview.value.current)}{values(tr("manual_after"),preview.value.proposed)}
          <p class="ol-field-help">{tr("manual_scope")}</p>
          {pending.value?<UiButton type="primary" disabled={busy.value} onClick={()=>void send()}>{tr("retry")}</UiButton>:
            <UiButton type="primary" disabled={lock.value||props.disabled} onClick={submit}>{tr("manual_confirm")}</UiButton>}
        </section>}
        <section class="ol-graph-facts" data-manual-history><strong>{tr("manual_history")}</strong>
          {values(tr("manual_creation"),history.value.creation)}
          {history.value.revisions.map(r=><div key={r.revision} class="ol-graph-facts">
            <div>{tr("manual_history_revision")} {r.revision} · {tr("manual_revision")} {r.itemRevision}</div>
            <small>{r.recordedAt}</small>{values(tr("manual_snapshot"),r)}
          </div>)}
          {!history.value.revisions.length&&<p class="ol-field-help">{tr("manual_no_history")}</p>}
          <div class="ol-library-actions"><UiButton size="small" disabled={lock.value||!previous.value.length} onClick={()=>page(false)}>{tr("previous")}</UiButton>
            <UiButton size="small" disabled={lock.value||history.value.nextAfterRevision===null} onClick={()=>page(true)}>{tr("next")}</UiButton></div>
        </section>
      </>}
    </section>
  },
})

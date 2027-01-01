import { defineComponent, onBeforeUnmount, ref, watch } from "vue"
import { getToken } from "~/api/client"
import { admissionEventList, admissionEventPreview, admissionEventConfirm, admissionEventHistory, type AdmissionEventRow, type AdmissionEventReview, type AdmissionEventRequest } from "~/api/media/resourceIntake"
import { UiAlert, UiButton, UiTag } from "~/ui"
import { t } from "~/i18n"

const hash=(value:unknown):value is string=>typeof value==="string"&&/^[a-f0-9]{64}$/i.test(value)
const safeRevision=(value:unknown)=>typeof value==="number"&&Number.isSafeInteger(value)&&value>0
const validRow=(row:AdmissionEventRow)=>safeRevision(row.queueId)&&hash(row.eventId)&&typeof row.reviewable==="boolean"&&Number.isFinite(Date.parse(row.occurredAt))
const validReview=(data:AdmissionEventReview,row:AdmissionEventRow,state:AdmissionEventReview["state"])=>data&&data.eventId===row.eventId&&data.correlationId===row.eventId&&
  data.state===state&&data.dispatchAllowed===false&&data.executionAllowed===false&&data.proposalCount===0&&
  /^[a-f0-9-]{36}$/i.test(data.previewId)&&[data.library,data.work,data.unit,data.file].every(safeRevision)&&
  data.target?.kind==="event"&&typeof data.target.providerId==="string"&&typeof data.target.pluginId==="string"&&
  typeof data.target.version==="string"&&typeof data.target.instanceId==="string"&&Number.isSafeInteger(data.target.configurationRevision)

export default defineComponent({
  name:"ResourceAdmissionEventReviewPanel",
  props:{libraryId:{type:Number,required:true},locked:{type:Boolean,default:false}},
  setup(props){
    const tr=(key:string)=>t("media.admission_event_review."+key)
    const enabled=ref(false),rows=ref<AdmissionEventRow[]>([]),next=ref<string|null>(null)
    const busy=ref(false),error=ref(""),selected=ref<AdmissionEventRow>(),review=ref<AdmissionEventReview>(),request=ref<AdmissionEventRequest>()
    let sequence=0,pendingInitial=true
    const invalidate=()=>{sequence++;enabled.value=false;rows.value=[];next.value=null;busy.value=false;error.value="";selected.value=undefined;review.value=undefined;request.value=undefined}
    function start(){
      const token=getToken(),library=props.libraryId,id=++sequence
      busy.value=true;error.value=""
      return {library,active:()=>token===getToken()&&library===props.libraryId&&id===sequence}
    }
    async function load(more=false){
      if(busy.value||props.locked||request.value||!props.libraryId||!getToken())return
      const {library,active}=start()
      if(!more){rows.value=[];next.value=null;selected.value=undefined;review.value=undefined}
      try{
        const res=await admissionEventList(library,more?next.value||undefined:undefined)
        if(!active())return
        if(res.code!==200||res.data?.enabled!==true||res.data.dispatchAllowed!==false||!Array.isArray(res.data.rows)||!res.data.rows.every(validRow)){
          enabled.value=false;rows.value=[];next.value=null;return
        }
        enabled.value=true
        rows.value=more?[...rows.value,...res.data.rows.filter(x=>!rows.value.some(y=>y.eventId===x.eventId))]:res.data.rows
        next.value=typeof res.data.next==="string"&&/^[a-f0-9]{32}$/i.test(res.data.next)?res.data.next:null
      }catch{if(active()){enabled.value=false;rows.value=[];next.value=null}}
      finally{if(active())busy.value=false}
    }
    function loadInitial(){if(pendingInitial&&!props.locked&&props.libraryId&&getToken()){pendingInitial=false;void load()}}
    // The parent queue uses the same library lease. Do not compete with its first read.
    watch(()=>props.libraryId,()=>{invalidate();pendingInitial=true;loadInitial()},{immediate:true})
    watch(()=>props.locked,locked=>{if(!locked)loadInitial()})
    watch(getToken,()=>{pendingInitial=false;invalidate()})
    onBeforeUnmount(invalidate)
    async function preview(row:AdmissionEventRow){
      if(busy.value||props.locked||request.value||!enabled.value||!row.reviewable||!rows.value.some(x=>x.eventId===row.eventId&&x.reviewable))return
      selected.value=row;review.value=undefined
      const {library,active}=start()
      try{
        const result=await admissionEventPreview(library,row.queueId)
        if(!active())return
        if(result.code!==200||!result.data||!validReview(result.data,row,"preview-only")){error.value=tr("changed");return}
        review.value=result.data
      }catch{if(active())error.value=tr("changed")}
      finally{if(active())busy.value=false}
    }
    async function confirm(){
      const row=selected.value,plan=review.value
      if(busy.value||props.locked||request.value||!enabled.value||!row||!plan||plan.state!=="preview-only")return
      const exact={previewId:plan.previewId,requestId:crypto.randomUUID(),eventId:plan.eventId};request.value=exact
      const {library,active}=start()
      try{
        const result=await admissionEventConfirm(library,row.queueId,exact)
        if(!active())return
        if(result.code===200&&result.data&&validReview(result.data,row,"recorded-review-only")&&result.data.previewId===exact.previewId){
          review.value=result.data;rows.value=rows.value.map(x=>x.eventId===row.eventId?{...x,reviewable:false}:x)
        }else if([400,401,403,404,409].includes(result.code)){
          error.value=tr("changed");review.value=undefined;request.value=undefined
          rows.value=rows.value.filter(x=>x.eventId!==row.eventId)
        }else error.value=tr("uncertain")
      }catch{if(active())error.value=tr("uncertain")}
      finally{if(active())busy.value=false}
    }
    async function history(){
      const row=selected.value,exact=request.value
      if(busy.value||props.locked||!row||!exact)return
      const {library,active}=start()
      try{
        const result=await admissionEventHistory(library,row.queueId,exact)
        if(!active())return
        if(result.code===200&&result.data&&validReview(result.data,row,"historical-review-only")&&result.data.previewId===exact.previewId){
          review.value=result.data;rows.value=rows.value.map(x=>x.eventId===row.eventId?{...x,reviewable:false}:x)
        }else error.value=tr("no_history")
      }catch{if(active())error.value=tr("no_history")}
      finally{if(active())busy.value=false}
    }
    function close(){if(busy.value)return;selected.value=undefined;review.value=undefined;request.value=undefined;error.value="";void load()}
    return()=>enabled.value?<section class="ol-graph-facts ol-admission-event-review" data-testid="admission-event-review">
      <div class="ol-manage-toolbar"><strong>{tr("title")}</strong><UiButton size="small" disabled={busy.value||props.locked||!!request.value} onClick={()=>void load()}>{tr("refresh")}</UiButton></div>
      <UiAlert type="info" title={tr("notice")} closable={false}/>
      <div aria-live="polite">{error.value?<UiAlert key={error.value} type="warning" title={error.value} closable={false}/>:null}</div>
      {!rows.value.length&&!busy.value&&<p class="ol-field-help">{tr("empty")}</p>}
      {rows.value.map(row=><div class="ol-admission-event-row" data-testid="admission-event-row" key={row.eventId}>
        <div><strong>{row.eventId.slice(0,16)}</strong><div class="ol-field-help">{new Date(row.occurredAt).toLocaleString()}</div></div>
        <UiTag size="small" type={row.reviewable?"info":"success"}>{tr(row.reviewable?"pending":"recorded")}</UiTag>
        {row.reviewable&&<UiButton size="small" disabled={busy.value||props.locked||!!request.value} onClick={()=>void preview(row)}>{tr("preview")}</UiButton>}
      </div>)}
      {next.value&&<UiButton size="small" disabled={busy.value||props.locked||!!request.value} onClick={()=>void load(true)}>{tr("more")}</UiButton>}
      {review.value&&<div class="ol-graph-facts ol-admission-event-detail" data-testid="admission-event-detail">
        <strong>{tr(review.value.state==="preview-only"?"preview_title":"receipt")}</strong>
        <div>{review.value.target.pluginId} / {review.value.target.providerId} · v{review.value.target.version}</div>
        <div class="ol-field-help">{review.value.target.instanceId} · {tr("config_revision")} {review.value.target.configurationRevision}</div>
        <div class="ol-field-help">{tr("acl_revision")}: {review.value.library} / {review.value.work} / {review.value.unit} / {review.value.file}</div>
        <div class="ol-manage-toolbar">
          {!request.value&&review.value.state==="preview-only"&&<UiButton type="primary" size="small" disabled={busy.value||props.locked} onClick={()=>void confirm()}>{tr("confirm")}</UiButton>}
          {!!request.value&&<UiButton size="small" disabled={busy.value||props.locked} onClick={()=>void history()}>{tr("history")}</UiButton>}
          <UiButton size="small" disabled={busy.value} onClick={close}>{tr("close")}</UiButton>
        </div>
        {review.value.state!=="preview-only"&&<UiTag type="success">{tr(review.value.state==="recorded-review-only"?"recorded":"historical")}</UiTag>}
      </div>}
    </section>:null
  },
})

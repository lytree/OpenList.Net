import { computed, defineComponent, ref, watch, onBeforeUnmount } from "vue"
import { UiAlert, UiButton, UiCard, UiIcon, UiTag, confirm as confirmDiscard } from "~/ui"
import { Refresh } from "~/ui/icons"
import { mediaProjectionStatus, mediaPreviewProjection, mediaConfirmProjection, mediaProjectionRows,
  type ProjectionStatus, type ProjectionPreview, type ProjectionCounts, type ProjectionPage, type ProjectionRow } from "~/api/media/contentGrade"
import { requestKey } from "~/api/media/workflow"
import { t } from "~/i18n"
import { knownRejected, isProjectionCandidate } from "./gradeWorkbenchState"

type Receipt=Extract<ProjectionStatus,{projectionId:string}>
const validCounts=(c:ProjectionCounts)=>isProjectionCandidate(c)&&
  [c.draftRevision,c.itemCount,c.fileCount,c.publicItems,c.authenticatedItems,c.blockedItems].every(n=>Number.isSafeInteger(n)&&n>=0)&&
  c.publicItems+c.authenticatedItems+c.blockedItems===c.itemCount
const sameCounts=(a:ProjectionCounts,b:ProjectionCounts)=>a.draftRevision===b.draftRevision&&a.itemCount===b.itemCount&&a.fileCount===b.fileCount&&
  a.publicItems===b.publicItems&&a.authenticatedItems===b.authenticatedItems&&a.blockedItems===b.blockedItems

export default defineComponent({
  name:"MediaContentProjectionPanel",
  props:{libraryId:{type:Number,required:true},revision:{type:Number,required:true},unavailable:Boolean,externalBusy:Boolean},
  emits:["lockChange"],
  setup(props,{emit}){
    const status=ref<ProjectionStatus>(),preview=ref<ProjectionPreview>(),page=ref<ProjectionPage>()
    const busy=ref(false),error=ref(""),saved=ref<Receipt>(),uncertain=ref(false),choosing=ref(false)
    let controller:AbortController|undefined,requestId="",previewTime=0
    const tr=(key:string)=>t("media.manage.grade_projection_"+key), grade=(key:string)=>t("media.manage.grade_"+key)
    const current=computed(()=>!!status.value?.projectionId&&status.value.current&&status.value.draftRevision===props.revision&&!props.unavailable)
    const locked=computed(()=>busy.value||uncertain.value||choosing.value||props.externalBusy)
    watch(()=>busy.value||uncertain.value||choosing.value,v=>emit("lockChange",v),{flush:"sync"})
    function clear(){preview.value=undefined;page.value=undefined;requestId="";previewTime=0;uncertain.value=false}
    async function run(action:(signal:AbortSignal)=>Promise<void>){
      if(busy.value)return
      const ctl=new AbortController();controller=ctl;busy.value=true;error.value=""
      try{await action(ctl.signal)}
      catch{if(!ctl.signal.aborted)error.value=tr("error")}
      finally{if(controller===ctl){busy.value=false;controller=undefined}}
    }
    async function read(signal:AbortSignal){
      status.value=undefined;page.value=undefined
      const id=props.libraryId,r=await mediaProjectionStatus(id,signal)
      if(signal.aborted||props.libraryId!==id)return false
      const s=r.data
      if(r.code===200&&s&&isProjectionCandidate(s)&&(s.projectionId===null||typeof s.projectionId==="string"&&validCounts(s))){
        status.value=s;return true
      }
      error.value=r.message||tr("error");return false
    }
    watch(()=>[props.libraryId,props.revision,props.unavailable],()=>{
      controller?.abort();controller=undefined;busy.value=false;status.value=undefined;clear();saved.value=undefined
      void run(signal=>read(signal).then(()=>undefined))
    },{immediate:true})
    onBeforeUnmount(()=>{controller?.abort();emit("lockChange",false)})
    function refresh(){if(locked.value)return;clear();return run(signal=>read(signal).then(()=>undefined))}
    function prepare(){
      if(locked.value||!status.value||props.unavailable||props.revision<=0)return
      const id=props.libraryId,revision=props.revision,expected=status.value.projectionId
      return run(async signal=>{
        clear()
        const response=await mediaPreviewProjection(id,revision,expected,signal)
        if(signal.aborted||id!==props.libraryId||revision!==props.revision)return
        const p=response.data
        if(response.code===200&&p&&validCounts(p)&&p.draftRevision===revision&&p.previewId&&Array.isArray(p.samples)){
          preview.value=p;requestId=requestKey();previewTime=Date.now()
        }else error.value=response.message||tr("error")
      })
    }
    async function abandonUnknown(){
      if(!uncertain.value||busy.value||choosing.value)return
      choosing.value=true;let approved=false
      try{approved=await confirmDiscard({title:grade("leave_unknown"),description:grade("abandon_hint"),confirmText:grade("abandon"),cancelText:t("media.cancel")})}finally{choosing.value=false}
      if(!approved)return
      clear();await run(async signal=>{await read(signal);error.value=grade("abandoned")})
    }
    function confirm(){
      const p=preview.value
      if(!p||busy.value||choosing.value||props.unavailable||props.externalBusy||p.draftRevision!==props.revision)return
      if(!uncertain.value&&Date.now()-previewTime>=300000){clear();error.value=grade("expired");return}
      const id=props.libraryId
      return run(async signal=>{
        let response
        try{response=await mediaConfirmProjection(id,p.previewId,requestId,signal)}
        catch{if(!signal.aborted){uncertain.value=true;error.value=grade("unknown_result")}return}
        if(signal.aborted||id!==props.libraryId)return
        const receipt=response.data
        if(response.code===200&&receipt&&typeof receipt.projectionId==="string"&&validCounts(receipt)&&sameCounts(receipt,p)){
          clear();saved.value=receipt
          if(!(await read(signal)))error.value=tr("saved_read_failed")
        }else if(!uncertain.value&&knownRejected(response.code)){
          clear();const message=response.message||tr("error");await read(signal);error.value=message
        }else{uncertain.value=true;error.value=grade("unknown_result")}
      })
    }
    function rows(n=1){
      const s=status.value
      if(locked.value||!s?.projectionId||!current.value)return
      const id=props.libraryId,projectionId=s.projectionId
      return run(async signal=>{
        page.value=undefined
        const r=await mediaProjectionRows(id,projectionId,n,signal)
        if(signal.aborted||id!==props.libraryId||status.value?.projectionId!==projectionId)return
        if(r.code===200&&r.data&&isProjectionCandidate(r.data)&&r.data.projectionId===projectionId&&r.data.page===n&&Array.isArray(r.data.content))page.value=r.data
        else{const message=r.message||tr("error");await read(signal);error.value=message}
      })
    }
    const counts=(c:ProjectionCounts)=><div class="ol-grade-values">
      <UiTag type="info">{tr("items")} {c.itemCount}</UiTag><UiTag type="info">{tr("files")} {c.fileCount}</UiTag>
      <UiTag type="success">{tr("public")} {c.publicItems}</UiTag><UiTag type="warning">{tr("authenticated")} {c.authenticatedItems}</UiTag>
      <UiTag type="danger">{tr("blocked")} {c.blockedItems}</UiTag>
    </div>
    const row=(r:ProjectionRow)=><div key={r.itemId+":"+r.fileId} class="ol-grade-projection-row">
      <span class="ol-mono">{r.fileId?tr("file")+" #"+r.fileId:tr("item")+" #"+r.itemId}{r.path?" · "+r.path:""}</span>
      <UiTag type={r.candidate==="blocked"?"danger":r.candidate==="authenticated"?"warning":"success"}>{tr(r.candidate)}</UiTag>
      <span class="ol-field-help">{tr(r.reason)}</span>
    </div>
    return()=> <UiCard shadow="never" class="ol-grade-card ol-grade-projection">
      <div class="ol-library-section-heading"><div><h3>{tr("title")}</h3><p class="ol-field-help">{tr("description")}</p></div>
        <UiButton size="small" aria-label={tr("refresh")} disabled={locked.value} loading={busy.value} onClick={refresh}><UiIcon><Refresh/></UiIcon>{t("global.refresh")}</UiButton></div>
      <UiAlert type="warning" title={tr("warning")} closable={false}/>
      {error.value&&<UiAlert type={uncertain.value||saved.value&&!status.value?"warning":"error"} title={error.value} closable={false}/>}
      {saved.value&&<UiAlert type="success" title={tr("saved")+" "+tr("revision")+" "+saved.value.draftRevision} closable={false}/>}
      {status.value?.projectionId&&<>
        <div class="ol-grade-values"><UiTag type="info">{tr("revision")} {status.value.draftRevision}</UiTag><UiTag type={current.value?"info":"warning"}>{tr(current.value?"current":"stale")}</UiTag></div>
        {counts(status.value)}
      </>}
      {status.value?.projectionId===null&&<p class="ol-field-help">{tr("empty")}</p>}
      {!status.value&&<p class="ol-field-help" role="status">{busy.value?grade("loading"):tr("error")}</p>}
      <div class="ol-library-actions">
        <UiButton size="small" disabled={locked.value||!current.value} onClick={()=>rows()}>{tr("rows")}</UiButton>
        <UiButton size="small" type="primary" disabled={locked.value||props.unavailable||props.revision<=0||!status.value} onClick={prepare}>{tr("preview")}</UiButton>
      </div>
      {preview.value&&<section class="ol-library-section" aria-label={tr("preview")}>
        <h3>{tr("preview")}</h3>
        <p class="ol-field-help">{grade("preview_lifetime")}</p>
        {counts(preview.value)}
        {preview.value.samples.map(row)}
        <div class="ol-media-management-actions">
          {uncertain.value?<UiButton size="small" disabled={busy.value||choosing.value} onClick={()=>void abandonUnknown()}>{grade("abandon")}</UiButton>:<UiButton size="small" disabled={locked.value} onClick={clear}>{grade("cancel")}</UiButton>}
          <UiButton type="primary" size="small" loading={busy.value} disabled={props.externalBusy||busy.value||choosing.value||props.unavailable} onClick={confirm}>{uncertain.value?grade("retry_same"):tr("save")}</UiButton>
        </div>
      </section>}
      {page.value&&current.value&&<section class="ol-library-section" aria-label={tr("rows")}>
        {page.value.content.map(row)}
        <div class="ol-library-actions">
          <UiButton size="small" disabled={locked.value||page.value.page===1} onClick={()=>rows(page.value!.page-1)}>{grade("previous")}</UiButton>
          <span>{page.value.page} / {Math.max(1,Math.ceil(page.value.total/page.value.perPage))}</span>
          <UiButton size="small" disabled={locked.value||page.value.page*page.value.perPage>=page.value.total} onClick={()=>rows(page.value!.page+1)}>{grade("next")}</UiButton>
        </div>
      </section>}
    </UiCard>
  },
})

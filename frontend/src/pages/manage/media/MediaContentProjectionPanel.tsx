import { defineComponent, ref, watch, onBeforeUnmount } from "vue"
import { UiAlert, UiButton, UiCard, UiTag } from "~/ui"
import { mediaProjectionStatus, mediaPreviewProjection, mediaConfirmProjection, mediaProjectionRows,
  type ProjectionStatus, type ProjectionPreview, type ProjectionCounts, type ProjectionPage, type ProjectionRow } from "~/api/media/contentGrade"
import { requestKey } from "~/api/media/workflow"
import { t } from "~/i18n"

export default defineComponent({
  name:"MediaContentProjectionPanel",
  props:{libraryId:{type:Number,required:true},revision:{type:Number,required:true},unavailable:Boolean,externalBusy:Boolean},
  setup(props){
    const status=ref<ProjectionStatus>(),preview=ref<ProjectionPreview>(),page=ref<ProjectionPage>()
    const busy=ref(false),error=ref(""),saved=ref(false)
    let controller:AbortController|undefined,requestId=""
    const tr=(key:string)=>t("media.manage.grade_projection_"+key)
    const valid=(r:{isCandidate:boolean;enforced:boolean}|undefined)=>r?.isCandidate&&!r.enforced
    function clear(){preview.value=undefined;page.value=undefined;requestId="";saved.value=false}
    async function run(action:(signal:AbortSignal)=>Promise<void>){
      if(busy.value)return
      const current=new AbortController();controller=current;busy.value=true;error.value=""
      try{await action(current.signal)}
      catch{if(!current.signal.aborted)error.value=tr("error")}
      finally{if(controller===current){busy.value=false;controller=undefined}}
    }
    async function read(signal:AbortSignal){
      const r=await mediaProjectionStatus(props.libraryId,signal)
      if(signal.aborted)return
      if(r.code===200&&r.data&&valid(r.data))status.value=r.data
      else{status.value=undefined;error.value=r.message||tr("error")}
    }
    watch(()=>[props.libraryId,props.revision,props.unavailable,props.externalBusy],()=>{
      controller?.abort();controller=undefined;busy.value=false;status.value=undefined;clear()
      if(!props.externalBusy)void run(read)
    },{immediate:true})
    onBeforeUnmount(()=>controller?.abort())
    function refresh(){clear();return run(read)}
    function prepare(){
      if(!status.value||props.unavailable||props.externalBusy||props.revision<=0)return
      return run(async signal=>{
        clear()
        const r=await mediaPreviewProjection(props.libraryId,props.revision,status.value!.projectionId,signal)
        if(signal.aborted)return
        if(r.code===200&&r.data&&valid(r.data)){preview.value=r.data;requestId=requestKey()}
        else error.value=r.message||tr("error")
      })
    }
    function confirm(){
      const p=preview.value;if(!p||props.unavailable||props.externalBusy)return
      return run(async signal=>{
        const r=await mediaConfirmProjection(props.libraryId,p.previewId,requestId,signal)
        if(signal.aborted)return
        clear()
        if(r.code===200&&r.data&&valid(r.data)){saved.value=true;await read(signal)}
        else{error.value=r.message||tr("error");await read(signal)}
      })
    }
    function rows(n=1){
      const s=status.value;if(!s?.projectionId||!s.current||props.externalBusy)return
      return run(async signal=>{
        const r=await mediaProjectionRows(props.libraryId,s.projectionId,n,signal)
        if(signal.aborted)return
        if(r.code===200&&r.data&&valid(r.data)&&r.data.projectionId===s.projectionId)page.value=r.data
        else{page.value=undefined;error.value=r.message||tr("error");await read(signal)}
      })
    }
    const counts=(c:ProjectionCounts)=><div style={{display:"flex",gap:"8px",alignItems:"center",flexWrap:"wrap"}}>
      <UiTag type="info">{tr("items")} {c.itemCount}</UiTag><UiTag type="info">{tr("files")} {c.fileCount}</UiTag>
      <UiTag type="success">{tr("public")} {c.publicItems}</UiTag><UiTag type="warning">{tr("authenticated")} {c.authenticatedItems}</UiTag>
      <UiTag type="danger">{tr("blocked")} {c.blockedItems}</UiTag>
    </div>
    const row=(r:ProjectionRow)=><div key={r.itemId+":"+r.fileId} style={{display:"flex",gap:"8px",flexWrap:"wrap",alignItems:"center",borderTop:"1px solid var(--ol-border)",padding:"6px 0",minWidth:0}}>
      <span style={{flex:1,minWidth:0,overflowWrap:"anywhere"}}>{r.fileId?tr("file")+" #"+r.fileId:tr("item")+" #"+r.itemId}{r.path?" · "+r.path:""}</span>
      <UiTag type={r.candidate==="blocked"?"danger":r.candidate==="authenticated"?"warning":"success"}>{tr(r.candidate)}</UiTag>
      <span class="ol-field-help">{tr(r.reason)}</span>
    </div>
    return()=> <UiCard shadow="never" style={{minWidth:0,display:"grid",gap:"8px"}}>
      <div class="ol-media-management-heading"><div><h3>{tr("title")}</h3><p>{tr("description")}</p></div>
        <UiButton size="small" disabled={props.externalBusy||busy.value} onClick={refresh}>{t("global.refresh")}</UiButton></div>
      <UiAlert type="warning" title={tr("warning")} closable={false}/>
      {error.value&&<UiAlert type="error" title={error.value} closable={false}/>}
      {saved.value&&<UiAlert type="success" title={tr("saved")} closable={false}/>}
      {status.value?.projectionId&&<>
        <span>{tr("revision")} {status.value.draftRevision} · <UiTag type={status.value.current?"info":"warning"}>{tr(status.value.current?"current":"stale")}</UiTag></span>
        {counts(status.value)}
      </>}
      {status.value?.projectionId===null&&<p class="ol-field-help">{tr("empty")}</p>}
      <div class="ol-media-management-actions">
        <UiButton size="small" disabled={props.externalBusy||busy.value||!status.value?.projectionId||!status.value.current} onClick={()=>rows()}>{tr("rows")}</UiButton>
        <UiButton size="small" type="primary" disabled={props.externalBusy||busy.value||props.unavailable||props.revision<=0||!status.value} onClick={prepare}>{tr("preview")}</UiButton>
      </div>
      {preview.value&&<div style={{minWidth:0,display:"grid",gap:"6px",paddingTop:"6px"}} aria-label={tr("preview")}>
        {counts(preview.value)}
        {preview.value.samples.map(row)}
        <div class="ol-media-management-actions">
          <UiButton size="small" disabled={props.externalBusy||busy.value} onClick={clear}>{t("media.manage.grade_cancel")}</UiButton>
          <UiButton type="primary" size="small" disabled={props.externalBusy||busy.value||props.unavailable} onClick={confirm}>{tr("save")}</UiButton>
        </div>
      </div>}
      {page.value&&<div style={{minWidth:0,display:"grid",gap:"4px"}} aria-label={tr("rows")}>
        {page.value.content.map(row)}
        <div class="ol-media-management-actions">
          <UiButton size="small" disabled={props.externalBusy||busy.value||page.value.page===1} onClick={()=>rows(page.value!.page-1)}>{t("media.manage.grade_previous")}</UiButton>
          <span>{page.value.page} / {Math.max(1,Math.ceil(page.value.total/page.value.perPage))}</span>
          <UiButton size="small" disabled={props.externalBusy||busy.value||page.value.page*page.value.perPage>=page.value.total} onClick={()=>rows(page.value!.page+1)}>{t("media.manage.grade_next")}</UiButton>
        </div>
      </div>}
    </UiCard>
  },
})
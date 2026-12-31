import { computed, defineComponent, onBeforeUnmount, ref, watch } from "vue"
import { useRouter } from "vue-router"
import { stageMediaManagement, clearMediaManagement } from "~/composables/mediaManagementIntent"
import { requestKey } from "~/api/media/workflow"
import { mediaListGovernanceIssues, type Issue } from "~/api/media/governance"
import { mediaRetryEpisodeJob } from "~/api/media/episode"
import { mediaListMissing, mediaPreviewMissing, mediaConfirmMissing, type Missing, type MissingRequest, type MissingConfirmation } from "~/api/media/cleanup"
import { mediaScanLibrary, mediaScrapeItem, mediaRetryRssCandidate, mediaControlOperation, mediaMissingFiles, type MissingMediaFile } from "~/api/media"
import { confirm, toast, UiAlert, UiButton, UiCard, UiCheckbox, UiSelect, UiSelectOption, UiTag } from "~/ui"
import { t } from "~/i18n"
import "./mediaManagement.scss"

type ReceiptRequest = MissingRequest & {previewId:string;requestId:string}
const key=(r:Missing)=>r.targetType+":"+r.targetId+":"+r.revision
function exactReceipt(r:MissingConfirmation,request:ReceiptRequest){
  if(!r||!Array.isArray(r.rows)||r.rows.length!==request.targets.length)return false
  const expected=request.targets.map(t=>t.targetId).sort((a,b)=>a-b)
  const actual=r.rows.map(t=>t.targetId).sort((a,b)=>a-b)
  return expected.every((id,i)=>id===actual[i])&&
    r.rows.every(row=>["removed","kept","skipped"].includes(row.status))&&
    r.rows.filter(row=>row.status==="removed").length===r.removed&&r.rows.filter(row=>row.status==="kept").length===r.kept&&
    r.rows.filter(row=>row.status==="skipped").length===r.skipped&&
    (request.action==="remove"?r.kept===0:r.removed===0)
}
export default defineComponent({
  name:"MissingReview",
  props:{library:{type:Number,required:true}},
  emits:["changed"],
  setup(props,{emit}){
    const router=useRouter(),repairRow=ref<Missing>(),repairFiles=ref<MissingMediaFile[]>([]),repairError=ref(""),repairLoading=ref(false)
    const filter=ref("review"),page=ref(1),rows=ref<Missing[]>([]),selected=ref<string[]>([])
    const total=ref(0),busy=ref(false),loading=ref(false),error=ref(""),pending=ref<ReceiptRequest>(),receipt=ref<MissingConfirmation>()
    const issues=ref<Issue[]>([]),kind=ref(""),reason=ref(""),issuePage=ref(1),moreIssues=ref(false),issuesLoading=ref(false),issuesError=ref(""),showIssues=ref(false)
    const tr=(k:string)=>t("media.flow."+k)
    let generation=0,issueGeneration=0,repairSeq=0,disposed=false
    onBeforeUnmount(()=>{disposed=true;generation++;issueGeneration++;repairSeq++})
    const chosen=computed(()=>rows.value.filter(r=>selected.value.includes(key(r))))
    const can=(a:string)=>chosen.value.length>0&&chosen.value.every(r=>r.allowedActions.includes(a))&&!busy.value&&!loading.value&&!pending.value
    function toggle(row:Missing,v:boolean){
      if(!row.allowedActions.length||pending.value||busy.value||loading.value)return
      selected.value=v?[...new Set([...selected.value,key(row)])]:selected.value.filter(k=>k!==key(row))
    }
    async function load(){
      const ticket=++generation;selected.value=[];rows.value=[];total.value=0;error.value="";loading.value=true;repairSeq++;repairRow.value=undefined;repairFiles.value=[];repairError.value="";repairLoading.value=false
      try{
        const result=await mediaListMissing(props.library,filter.value,page.value,20)
        if(disposed||generation!==ticket)return
        if(result.code!==200||!result.data||!Array.isArray(result.data.content)){error.value=result.message||tr("load_failed");return}
        if(!result.data.content.length&&result.data.total>0&&page.value>1){page.value=Math.max(1,Math.min(page.value-1,Math.ceil(result.data.total/20)));return await load()}
        rows.value=result.data.content;total.value=result.data.total
      }catch{if(!disposed&&generation===ticket)error.value=tr("load_failed")}
      finally{if(!disposed&&generation===ticket)loading.value=false}
    }
    async function execute(request:ReceiptRequest){
      if(disposed||request.libraryId!==props.library)return
      try{
        const resp=await mediaConfirmMissing(request)
        if(disposed)return
        if(resp.code!==200){
          if(!Number.isFinite(resp.code)||resp.code>=500||resp.code===409){
            pending.value=request;error.value=tr("receipt_unknown")
          }else{pending.value=undefined;error.value=resp.message||tr("load_failed")}
          return
        }
        if(!resp.data||!exactReceipt(resp.data,request)){pending.value=request;error.value=tr("receipt_unknown");return}
        pending.value=undefined
        if(props.library!==request.libraryId)return
        receipt.value=resp.data;emit("changed");await load()
      }catch{if(!disposed){pending.value=request;error.value=tr("receipt_unknown")}}
    }
    async function submit(action:string){
      if(!can(action))return
      const ticket=generation
      const targets=chosen.value.map(({targetType,targetId,revision})=>({targetType,targetId,revision}))
      const body:MissingRequest={libraryId:props.library,action,targets}
      busy.value=true;receipt.value=undefined;error.value=""
      try{
        const plan=await mediaPreviewMissing(body)
        if(disposed||ticket!==generation)return
        if(plan.code!==200||!plan.data){error.value=plan.message||tr("load_failed");return}
        const pp=plan.data
        const want=new Set(targets.map(t=>t.targetType+":"+t.targetId+":"+t.revision))
        if(!pp.previewId||!Array.isArray(pp.rows)||pp.rows.length!==want.size||new Set(pp.rows.map(key)).size!==want.size||
          pp.rows.some(r=>!want.has(key(r))||!r.allowedActions.includes(action))||pp.executable!==want.size){error.value=tr("plan_stale");return}
        const description=t("media.flow.review_count",{count:pp.executable,files:pp.rows.reduce((n,r)=>n+r.fileCount,0)})+
          "\n"+pp.rows.map(r=>r.path+" · "+r.reasons.map(reason=>t("media.retention."+reason)).join(", ")).join("\n")
        if(!await confirm({title:tr(action),description,danger:action==="remove",confirmText:tr(action),cancelText:t("media.cancel")})||disposed||ticket!==generation)return
        const request={...body,previewId:pp.previewId,requestId:requestKey()}
        pending.value=request;await execute(request)
      }catch{if(!disposed&&ticket===generation)error.value=tr("load_failed")}
      finally{if(!disposed)busy.value=false}
    }
    async function retryReceipt(){
      const request=pending.value
      if(busy.value||!request||request.libraryId!==props.library)return
      if(!await confirm({title:tr("retry_receipt"),description:tr("retry_receipt_hint"),confirmText:tr("retry_receipt"),cancelText:t("media.cancel")}))return
      if(disposed||request!==pending.value||props.library!==request.libraryId||busy.value)return
      busy.value=true;error.value=""
      try{await execute(request)}finally{if(!disposed)busy.value=false}
    }
    async function abandon(){
      if(busy.value||!pending.value)return
      if(!await confirm({title:tr("discard_receipt"),description:tr("discard_receipt_hint"),confirmText:tr("discard_receipt"),cancelText:t("media.cancel")}))return
      if(disposed||busy.value)return
      pending.value=undefined;receipt.value=undefined;await load()
    }
    async function inspectRepair(row:Missing){
      if(busy.value||pending.value||loading.value)return
      const itemId=row.itemId??(row.targetType==="item"?row.targetId:undefined)
      if(!itemId)return
      const ticket=++repairSeq,library=props.library;repairRow.value=row;repairFiles.value=[];repairLoading.value=true;repairError.value=""
      try{const r=await mediaMissingFiles(itemId);if(disposed||ticket!==repairSeq||library!==props.library)return
        if(r.code!==200||!Array.isArray(r.data)){repairError.value=r.message||tr("load_failed");return}
        repairFiles.value=r.data.filter(f=>row.targetType!=="file"||f.fileId===row.targetId)
      }catch{if(!disposed&&ticket===repairSeq)repairError.value=tr("load_failed")}
      finally{if(!disposed&&ticket===repairSeq)repairLoading.value=false}
    }
    async function repair(file:MissingMediaFile){
      if(!repairRow.value||!file.fileId||busy.value||pending.value||repairLoading.value)return
      stageMediaManagement({kind:"relink",libraryId:props.library,fileId:file.fileId,returnTo:"/@manage/media-cleanup"})
      if(await router.push({name:"manage-media-import"}))clearMediaManagement()
    }
    async function problems(next=1){
      if(issuesLoading.value||busy.value)return
      const ticket=++issueGeneration,id=props.library;issuesLoading.value=true;issuesError.value=""
      if(next===1){issues.value=[];moreIssues.value=false}
      try{
        const resp=await mediaListGovernanceIssues(id,next)
        if(disposed||id!==props.library||ticket!==issueGeneration)return
        if(resp.code!==200||!Array.isArray(resp.data)){issuesError.value=resp.message||tr("load_failed");return}
        const data=resp.data;issuePage.value=next;moreIssues.value=data.some(i=>data.filter(r=>r.kind===i.kind).length>=100)
        issues.value=[...new Map((next===1?data:[...issues.value,...data]).map(i=>[i.kind+":"+i.id,i])).values()]
      }catch{if(!disposed&&ticket===issueGeneration)issuesError.value=tr("load_failed")}
      finally{if(!disposed&&ticket===issueGeneration)issuesLoading.value=false}
    }
    function retryable(i:Issue){return i.reason!=="review_task"&&(i.reason!=="root_conflict"||i.kind==="rss"||i.kind==="episode")&&["episode","scan","rss","scrape","operation"].includes(i.kind)}
    async function retry(issue:Issue){
      if(busy.value||pending.value||issuesLoading.value||!retryable(issue))return
      const id=props.library,ticket=issueGeneration
      busy.value=true;issuesError.value=""
      try{
        if(!await confirm({title:tr("retry"),description:tr("retry_issue_hint")+"\n"+issue.kind+" #"+issue.id+" · "+issue.reason,confirmText:tr("retry"),cancelText:t("media.cancel")})||disposed||id!==props.library||ticket!==issueGeneration)return
        const resp=await(issue.kind==="episode"?mediaRetryEpisodeJob(issue.id,{stage:issue.reason,requestId:requestKey()}):issue.kind==="scan"?mediaScanLibrary(id):issue.kind==="rss"?mediaRetryRssCandidate(issue.id):issue.kind==="scrape"?mediaScrapeItem(issue.id):mediaControlOperation(issue.id,"retry"))
        if(disposed||id!==props.library)return
        if(resp.code!==200)issuesError.value=resp.message||tr("unknown_issue")
        else toast.success(tr("retry_requested"))
      }catch{if(!disposed&&id===props.library)issuesError.value=tr("unknown_issue")}
      finally{if(!disposed){busy.value=false;if(id===props.library)void problems()}}
    }
    watch(()=>props.library,()=>{issueGeneration++;issuesLoading.value=false;issues.value=[];moreIssues.value=false;showIssues.value=false;issuesError.value="";kind.value=reason.value="";page.value=1;receipt.value=undefined;void load()},{immediate:true})
    return()=> <section class="ol-missing-review">
      <UiCard shadow="never" class="ol-review-card">
        <div class="ol-review-toolbar"><h3>{tr("review")} · {total.value}</h3><UiButton size="small" disabled={busy.value||loading.value} onClick={()=>void load()}>{t("global.refresh")}</UiButton></div>
        <p class="ol-field-help">{tr("missing_hint")}</p>
        {error.value&&<UiAlert type="error" title={error.value} closable={false}/>}
        {pending.value&&!busy.value&&<><UiAlert type="warning" title={tr("receipt_unknown")} closable={false}/><div class="ol-review-toolbar"><UiButton disabled={busy.value||pending.value.libraryId!==props.library} onClick={()=>void retryReceipt()}>{tr("retry_receipt")}</UiButton><UiButton disabled={busy.value} onClick={()=>void abandon()}>{tr("discard_receipt")}</UiButton></div></>}
        {receipt.value&&<div class="ol-missing-receipt"><UiAlert type={receipt.value.skipped?"warning":"success"} title={t("media.flow.result",{count:receipt.value.removed+receipt.value.kept,skipped:receipt.value.skipped})} closable={false}/>
          {receipt.value.rows.map((r,i)=><div key={i}><UiTag size="small" type={r.status==="skipped"?"warning":"success"}>{tr("receipt_"+r.status)}</UiTag> #{r.targetId} {r.reason?(r.reason==="root_conflict"?t("media.retention.root_conflict"):r.reason):""}</div>)}</div>}
        <div class="ol-review-toolbar"><UiSelect aria-label={tr("missing_filter")} modelValue={filter.value} disabled={busy.value||loading.value||!!pending.value} onUpdate:modelValue={(v:string)=>{filter.value=v;page.value=1;receipt.value=undefined;void load()}}>
          {["Review","Protected","Eligible"].map(k=><UiSelectOption key={k} value={k.toLowerCase()} label={t("media.retention."+k)}/>)}</UiSelect><span class="ol-field-help">{tr("selected_count")} {chosen.value.length}</span></div>
        <div class="ol-missing-rows" aria-busy={loading.value}>
          {rows.value.map(r=><div class="ol-missing-row" key={key(r)}><UiCheckbox modelValue={selected.value.includes(key(r))} disabled={busy.value||loading.value||!!pending.value||!r.allowedActions.length} aria-label={r.path} onUpdate:modelValue={(v:boolean)=>toggle(r,v)}/>
            <div><strong class="ol-mono">{r.path}</strong><p class="ol-field-help">{r.targetType} #{r.targetId} · {r.fileCount} · {r.reasons.map(reason=>t("media.retention."+reason)).join(" · ")}</p></div><UiTag size="small" type={r.allowedActions.length?"warning":"info"}>{r.allowedActions.length?tr("eligible"):tr("read_only")}</UiTag><UiButton size="small" disabled={busy.value||loading.value||!!pending.value||repairLoading.value||!r.itemId&&r.targetType!=="item"} onClick={()=>void inspectRepair(r)}>{tr("inspect_repair")}</UiButton></div>)}
          {!rows.value.length&&<div class="ol-library-empty">{loading.value?t("global.loading"):error.value?tr("load_failed"):tr("missing_empty")}</div>}
        </div>
        {repairRow.value&&<section class="ol-series-preview"><h3>{tr("inspect_repair")} · {repairRow.value.path}</h3><p class="ol-field-help">{tr("repair_record_hint")}</p>{repairError.value&&<UiAlert type="error" title={repairError.value} closable={false}/>}{repairFiles.value.map((f,i)=><div key={f.fileId??i} class="ol-missing-row"><div><strong>{f.name}</strong><p class="ol-field-help">#{f.fileId??"—"} · {f.disposition||""}</p></div><UiButton size="small" disabled={!f.fileId||busy.value||!!pending.value||repairLoading.value} onClick={()=>void repair(f)}>{tr("relink")}</UiButton></div>)}{!repairFiles.value.length&&<p class="ol-field-help">{repairLoading.value?t("global.loading"):repairError.value?tr("load_failed"):tr("missing_empty")}</p>}</section>}
        <div class="ol-review-toolbar"><div class="ol-library-actions"><UiButton disabled={page.value<=1||busy.value||loading.value||!!pending.value} onClick={()=>{page.value--;void load()}}>‹</UiButton><span>{page.value}</span><UiButton disabled={page.value*20>=total.value||busy.value||loading.value||!!pending.value} onClick={()=>{page.value++;void load()}}>›</UiButton></div>
          <div class="ol-library-actions">{["keep","remove"].map(a=><UiButton type={a==="remove"?"danger":undefined} disabled={!can(a)} onClick={()=>void submit(a)}>{tr(a)}</UiButton>)}</div></div>
      </UiCard>
      <UiCard shadow="never" class="ol-review-card">
        <div class="ol-review-toolbar"><h3>{tr("issues")}</h3><UiButton size="small" loading={issuesLoading.value} disabled={busy.value||issuesLoading.value} onClick={()=>{showIssues.value=true;void problems()}}>{showIssues.value?t("global.refresh"):tr("show_issues")}</UiButton></div>
        {showIssues.value&&<><div class="ol-review-toolbar"><UiSelect aria-label={tr("issue_kind")} modelValue={kind.value} onUpdate:modelValue={(v:string)=>kind.value=v}>{["","scan","scrape","rss","operation","episode"].map(k=><UiSelectOption key={k} value={k} label={k||tr("all_issues")}/>)}</UiSelect>
          <UiSelect aria-label={tr("issue_reason")} modelValue={reason.value} onUpdate:modelValue={(v:string)=>reason.value=v}>{["",...new Set(issues.value.map(i=>i.reason))].map(r=><UiSelectOption key={r} value={r} label={r||tr("all_issues")}/>)}</UiSelect></div>
          {issuesError.value&&<UiAlert type="error" title={issuesError.value} closable={false}/>}
          <div class="ol-missing-rows">{issues.value.filter(i=>(!reason.value||i.reason===reason.value)&&(!kind.value||i.kind===kind.value)).map(i=><div class="ol-missing-row" key={i.kind+":"+i.id}><UiTag size="small">{i.kind} #{i.id}</UiTag><div><strong class="ol-mono">{i.path||"—"}</strong><p class="ol-field-help">{i.reason==="root_conflict"?t("media.flow.root_conflict"):i.reason}</p>{i.itemId&&<a href={"/media/item/"+i.itemId}>#{i.itemId} {i.taskId}</a>}</div>{retryable(i)&&<UiButton size="small" disabled={busy.value||issuesLoading.value||!!pending.value} onClick={()=>void retry(i)}>{tr("retry")}</UiButton>}</div>)}</div>
          {!issues.value.length&&!issuesLoading.value&&!issuesError.value&&<p class="ol-field-help">{tr("missing_empty")}</p>}
          {moreIssues.value&&<UiButton disabled={busy.value||issuesLoading.value} onClick={()=>void problems(issuePage.value+1)}>+ 100</UiButton>}
        </>}
      </UiCard>
    </section>
  },
})

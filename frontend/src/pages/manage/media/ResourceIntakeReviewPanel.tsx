import { computed, defineComponent, onBeforeUnmount, ref, watch, type PropType } from "vue"
import { getToken } from "~/api/client"
import type { MediaLibrary } from "~/api/media"
import { resourceIntakeDownloads, resourceIntakePreview, resourceIntakeReview, resourceIntakeQueue, resourceIntakeEnqueue, type IntakeQueueCandidate, type IntakeCandidate, type IntakeDownload, type IntakeOrigin, type IntakePreview, type IntakeReview } from "~/api/media/resourceIntake"
import { UiAlert, UiButton, UiCard, UiCheckbox, UiInput, UiSelect, UiSelectOption, UiTag } from "~/ui"
import ResourceIntakeDecisionPanel from "./ResourceIntakeDecisionPanel"
import ResourceAdmissionEventReviewPanel from "./ResourceAdmissionEventReviewPanel"
import { humanSize } from "~/utils/format"
import { t } from "~/i18n"

export default defineComponent({
  name: "ResourceIntakeReviewPanel",
  props: { libraries:{type:Array as PropType<MediaLibrary[]>,required:true},
    initialPaths:{type:Array as PropType<string[]>,required:true},initialLibraryId:{type:Number,default:0},queueAllowed:{type:Boolean,default:false},decisionAllowed:{type:Boolean,default:false} },
  setup(props){
    const tr=(key:string)=>t("media.resource_intake."+key)
    const origin=ref<IntakeOrigin>("manual_selection"), target=ref(props.initialLibraryId), text=ref(props.initialPaths.join("\n"))
    const legacyAfter=ref(0)
    const download=ref(0), downloads=ref<IntakeDownload[]>([]), loadingDownloads=ref(false)
    const plan=ref<IntakePreview|null>(null), reviewed=ref<IntakeReview|null>(null), picked=ref(new Set<string>())
    const busy=ref(false), error=ref(""), closed=ref(false)
    let seq=0, downloadSeq=0
    const queue=ref<IntakeQueueCandidate[]>([]), queueAfter=ref<number|null>(null), queueBusy=ref(false)
    const pending=ref<{previewId:string;requestId:string;candidateIds:string[]}|null>(null), queued=ref<number|null>(null)
    const decision=ref<IntakeQueueCandidate|null>(null),decisionDone=ref("")
    const uncertain=computed(()=>pending.value!==null||decision.value!==null)
    let queueSeq=0
    const loadQueue=async(more=false)=>{
      const generation=++queueSeq,token=getToken(),libraryId=target.value
      if(!props.queueAllowed||!libraryId||closed.value){queue.value=[];queueAfter.value=null;return}
      queueBusy.value=true
      try{
        const r=await resourceIntakeQueue(libraryId,more?queueAfter.value||0:0)
        if(generation!==queueSeq||token!==getToken())return
        if(r.code===200&&r.data?.libraryId===libraryId&&r.data.persisted===true&&r.data.playbackGrant===false&&r.data.associationAllowed===false){
          queue.value=more?[...queue.value,...r.data.candidates]:r.data.candidates;queueAfter.value=r.data.next
        }else{if(!more)queue.value=[];queueAfter.value=null}
      }catch{if(generation===queueSeq&&!more)queue.value=[]}
      finally{if(generation===queueSeq)queueBusy.value=false}
    }
    watch(target,()=>{queue.value=[];queueAfter.value=null;void loadQueue()},{immediate:true})

    const paths=computed(()=>[...new Set(text.value.split(/\r?\n/).map(x=>x.trim()).filter(Boolean))])
    const valid=computed(()=>!closed.value && !!target.value&&(origin.value==="manual_selection"?paths.value.length>0&&paths.value.length<=16:
      origin.value==="legacy_backfill"||origin.value==="scan_preview"||downloads.value.some(x=>x.id===download.value)))
    const reset=()=>{plan.value=null;reviewed.value=null;picked.value=new Set();queued.value=null;error.value=""}
    function setOrigin(v:string|number|undefined){
      if(busy.value||uncertain.value||!["scan_preview","manual_selection","completed_download","legacy_backfill"].includes(String(v)))return
      origin.value=v as IntakeOrigin;legacyAfter.value=0;download.value=0;reset();void loadDownloads()
    }
    function setLibrary(v:string|number|undefined){if(busy.value||uncertain.value)return;target.value=Number(v)||0;legacyAfter.value=0;download.value=0;reset();void loadDownloads()}
    async function loadDownloads(){
      const generation=++downloadSeq, token=getToken();downloads.value=[];loadingDownloads.value=false
      if(origin.value!=="completed_download"||!target.value||closed.value)return
      loadingDownloads.value=true
      try{
        const r=await resourceIntakeDownloads(target.value)
        if(generation!==downloadSeq||token!==getToken())return
        if(r.code===200&&r.data?.readOnly===true&&r.data.libraryId===target.value)downloads.value=r.data.downloads
        else error.value=tr("failed")
      }catch{if(generation===downloadSeq)error.value=tr("failed")}
      finally{if(generation===downloadSeq)loadingDownloads.value=false}
    }
    watch(getToken,()=>{seq++;downloadSeq++;queueSeq++;pending.value=null;decision.value=null;queue.value=[];queueBusy.value=false;busy.value=false;loadingDownloads.value=false;closed.value=true;reset();error.value=tr("session_changed")})
    onBeforeUnmount(()=>{seq++;downloadSeq++;queueSeq++})
    function toggle(candidate:IntakeCandidate,on:boolean){
      if(busy.value||uncertain.value||reviewed.value||queued.value!==null||!candidate.selectable)return
      const s=new Set(picked.value)
      if(on&&s.size<16)s.add(candidate.candidateId);else if(!on)s.delete(candidate.candidateId)
      picked.value=s
    }
    async function makePreview(){
      if(busy.value||uncertain.value||queueBusy.value||loadingDownloads.value||!valid.value)return
      reset();const generation=++seq,token=getToken()
      busy.value=true
      try{
        const r=await resourceIntakePreview(target.value,origin.value,paths.value,download.value,legacyAfter.value)
        if(generation!==seq||token!==getToken())return
        if(r.code===200&&r.data?.readOnly===true&&r.data.candidateOnly===true&&r.data.associationAllowed===false&&
          r.data.libraryId===target.value&&r.data.origin===origin.value&&Array.isArray(r.data.candidates))plan.value=r.data
        else error.value=tr("failed")
      }catch{if(generation===seq)error.value=tr("failed")}
      finally{if(generation===seq)busy.value=false}
    }
    async function review(){
      if(busy.value||queueBusy.value||uncertain.value||queued.value!==null||!plan.value||!picked.value.size||reviewed.value)return
      const ids=[...picked.value].sort(),generation=++seq,token=getToken()
      busy.value=true;error.value=""
      try{
        const r=await resourceIntakeReview(target.value,plan.value.previewId,ids)
        if(generation!==seq||token!==getToken())return
        if(r.code===200&&r.data?.readOnly===true&&r.data.associationAllowed===false&&r.data.persisted===false&&r.data.playbackGrant===false&&
          r.data.libraryId===target.value&&r.data.origin===origin.value&&r.data.reviewed.map(x=>x.candidateId).sort().join(",")===ids.join(","))reviewed.value=r.data
        else{error.value=tr("changed");plan.value=null;picked.value=new Set()}
      }catch{if(generation===seq){error.value=tr("failed");plan.value=null;picked.value=new Set()}}
      finally{if(generation===seq)busy.value=false}
    }
    async function enqueue(){
      if(busy.value||queueBusy.value||decision.value||closed.value||(!pending.value&&(!plan.value||!picked.value.size||queued.value!==null)))return
      const request=pending.value??{previewId:plan.value!.previewId,requestId:crypto.randomUUID(),candidateIds:[...picked.value].sort()}
      pending.value=request
      const generation=++seq,token=getToken()
      busy.value=true;error.value=""
      try{
        const r=await resourceIntakeEnqueue(target.value,request.previewId,request.requestId,request.candidateIds)
        if(generation!==seq||token!==getToken())return
        if(r.code===200&&r.data?.persisted===true&&r.data.associationAllowed===false&&r.data.playbackGrant===false&&
          r.data.result.libraryId===target.value&&r.data.result.candidateIds.sort().join(",")===request.candidateIds.join(",")){
          pending.value=null;queued.value=r.data.result.rows.length
          void loadQueue()
        }else if(r.code===409||r.code===400||r.code===403){
          pending.value=null;plan.value=null;picked.value=new Set();reviewed.value=null;error.value=tr("changed")
        }else error.value=tr("queue_uncertain")
      }catch{if(generation===seq)error.value=tr("queue_uncertain")}
      finally{if(generation===seq)busy.value=false}
    }

    return ()=><UiCard shadow="never" class="ol-import-result ol-resource-intake">
      <h3>{tr("title")}</h3>
      <UiAlert type="warning" title={tr("notice")} closable={false}/>
      {error.value&&<UiAlert type="error" title={error.value} closable={false}/>}
      <div class={["ol-intake-grid",plan.value&&"has-preview"]}><section class="ol-graph-facts">
        <label>{tr("origin")}</label>
        <UiSelect modelValue={origin.value} disabled={busy.value||uncertain.value||closed.value} onUpdate:modelValue={setOrigin}>
          {(["manual_selection","scan_preview","completed_download","legacy_backfill"] as const).map(x=><UiSelectOption key={x} value={x} label={tr(x)}/>)}
        </UiSelect>
        <label>{tr("target")}</label>
        <UiSelect modelValue={target.value||undefined} placeholder={tr("target")} disabled={busy.value||uncertain.value||closed.value} onUpdate:modelValue={setLibrary}>
          {props.libraries.map(l=><UiSelectOption key={l.id} value={l.id} label={l.name+" · "+l.path}/>)}
        </UiSelect>
        {origin.value==="manual_selection"&&<><label>{tr("paths")}</label>
          <UiInput type="textarea" rows={Math.min(5,Math.max(2,paths.value.length+1))} modelValue={text.value} disabled={busy.value||uncertain.value||closed.value}
            onUpdate:modelValue={(v:string)=>{text.value=v;reset()}}/>
          <span class="ol-field-help">{paths.value.length}/16</span></>}
        {origin.value==="legacy_backfill"&&<p class="ol-field-help">{tr("legacy_hint")}</p>}
        {origin.value==="scan_preview"&&<p class="ol-field-help">{tr("scan_hint")}</p>}
        {origin.value==="completed_download"&&<>
          <label>{tr("download_record")}</label><UiSelect modelValue={download.value||undefined}
            disabled={busy.value||uncertain.value||closed.value||loadingDownloads.value||!target.value} placeholder={tr("download_record")}
            onUpdate:modelValue={(v:string|number|undefined)=>{download.value=Number(v)||0;reset()}}>
            {downloads.value.map(row=><UiSelectOption key={row.id} value={row.id} label={"#"+row.id+" · "+row.targetDirectory+(row.alreadyIngested?" · "+tr("already_ingested"):"")}/>)}
          </UiSelect>
          {!loadingDownloads.value&&target.value>0&&!downloads.value.length&&<p class="ol-field-help">{tr("no_downloads")}</p>}
        </>}
        <UiButton type="primary" disabled={!valid.value||busy.value||uncertain.value||queueBusy.value||loadingDownloads.value} loading={busy.value&&!plan.value} onClick={()=>void makePreview()}>{tr("preview")}</UiButton>
      </section>
      {plan.value&&<section class="ol-graph-facts" data-intake-preview>
        <strong>{tr("review_individual")} · {picked.value.size}/16</strong>
        <div class="ol-field-help">{tr("observed")} {plan.value.candidates.length} · {tr("unavailable")} {plan.value.unavailableCount}</div>
        {plan.value.candidates.map(candidate=><div key={candidate.candidateId} class="ol-graph-membership-row">
          <div class="ol-graph-path ol-intake-candidate"><UiCheckbox aria-label={candidate.path} modelValue={picked.value.has(candidate.candidateId)} disabled={busy.value||uncertain.value||queued.value!==null||!!reviewed.value||!candidate.selectable||!picked.value.has(candidate.candidateId)&&picked.value.size>=16}
            onUpdate:modelValue={(on:boolean)=>toggle(candidate,on)}/><span>{candidate.path}</span></div>
          <div class="ol-field-help"><UiTag size="small" type="info">{tr(candidate.state)}</UiTag> · {humanSize(candidate.size)}</div>
        </div>)}
        <UiButton type="primary" disabled={!picked.value.size||busy.value||queueBusy.value||uncertain.value||queued.value!==null||!!reviewed.value} loading={busy.value&&!!plan.value} onClick={()=>void review()}>{tr("review")}</UiButton>
        {props.queueAllowed&&<UiButton type="primary" plain disabled={busy.value||queueBusy.value||!!decision.value||queued.value!==null||!picked.value.size&&!pending.value}
          onClick={()=>void enqueue()} loading={busy.value&&!!pending.value}>{pending.value?tr("queue_retry"):tr("queue_add")}</UiButton>}
        {origin.value==="legacy_backfill"&&plan.value.nextLegacyFileId!=null&&<UiButton size="small" disabled={busy.value||queueBusy.value||uncertain.value} onClick={()=>{legacyAfter.value=plan.value!.nextLegacyFileId!;void makePreview()}}>{tr("legacy_next")}</UiButton>}
        {queued.value!==null&&<UiAlert type="success" title={tr("queue_saved")+" · "+queued.value} closable={false}/>}

      </section>}
      </div>{reviewed.value&&<UiAlert type="success" title={tr("reviewed") + " · " + reviewed.value.reviewed.length} closable={false}/>}
      {props.queueAllowed&&target.value>0&&!closed.value&&<ResourceAdmissionEventReviewPanel key={target.value+":"+decisionDone.value} libraryId={target.value} locked={busy.value||queueBusy.value||uncertain.value}/>}
      {props.queueAllowed&&target.value>0&&<section class="ol-graph-facts ol-intake-queue" data-intake-queue>
        <div class="ol-graph-membership-row"><strong>{tr("queue_title")}</strong><UiButton size="small"
          disabled={queueBusy.value||busy.value||uncertain.value} onClick={()=>void loadQueue()}>{tr("queue_refresh")}</UiButton></div>
        <p class="ol-field-help">{tr("queue_notice")}</p>
        {!queueBusy.value&&!queue.value.length&&<p class="ol-field-help">{tr("queue_empty")}</p>}
        {queue.value.map(row=><div key={row.id} class="ol-graph-membership-row">
          <span class="ol-graph-path">{row.verified?row.path:tr("requires_reobservation")+" #"+row.id}</span>
          <span class="ol-field-help"><UiTag size="small" type={row.verified?"info":"warning"}>{tr(row.state)}</UiTag>
            {" · "+tr(row.origin)+(row.size!==null?" · "+humanSize(row.size):"")}</span>
          {props.decisionAllowed&&row.verified&&<UiButton size="small" disabled={busy.value||queueBusy.value||uncertain.value} onClick={()=>{decision.value=row;decisionDone.value=""}}>{tr("decision_open")}</UiButton>}
        </div>)}
        {decisionDone.value&&<UiAlert type="success" title={tr("decision_done_"+decisionDone.value)} closable={false}/>}
        {decision.value&&<ResourceIntakeDecisionPanel libraryId={target.value} row={decision.value} onClose={()=>{decision.value=null}} onCompleted={(status:string)=>{decision.value=null;decisionDone.value=status;void loadQueue()}}/>}
        {queueAfter.value!==null&&<UiButton size="small" loading={queueBusy.value} disabled={busy.value||uncertain.value}
          onClick={()=>void loadQueue(true)}>{tr("queue_more")}</UiButton>}
      </section>}

    </UiCard>
  }
})

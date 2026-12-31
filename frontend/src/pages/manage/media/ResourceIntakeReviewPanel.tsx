import { computed, defineComponent, onBeforeUnmount, ref, watch, type PropType } from "vue"
import { getToken } from "~/api/client"
import type { MediaLibrary } from "~/api/media"
import { resourceIntakeDownloads, resourceIntakePreview, resourceIntakeReview, type IntakeCandidate, type IntakeDownload, type IntakeOrigin, type IntakePreview, type IntakeReview } from "~/api/media/resourceIntake"
import { UiAlert, UiButton, UiCard, UiCheckbox, UiInput, UiSelect, UiSelectOption, UiTag } from "~/ui"
import { humanSize } from "~/utils/format"
import { t } from "~/i18n"

export default defineComponent({
  name: "ResourceIntakeReviewPanel",
  props: { libraries:{type:Array as PropType<MediaLibrary[]>,required:true},
    initialPaths:{type:Array as PropType<string[]>,required:true},initialLibraryId:{type:Number,default:0} },
  setup(props){
    const tr=(key:string)=>t("media.resource_intake."+key)
    const origin=ref<IntakeOrigin>("manual_selection"), target=ref(props.initialLibraryId), text=ref(props.initialPaths.join("\n"))
    const download=ref(0), downloads=ref<IntakeDownload[]>([]), loadingDownloads=ref(false)
    const plan=ref<IntakePreview|null>(null), reviewed=ref<IntakeReview|null>(null), picked=ref(new Set<string>())
    const busy=ref(false), error=ref(""), closed=ref(false)
    let seq=0, downloadSeq=0
    const paths=computed(()=>[...new Set(text.value.split(/\r?\n/).map(x=>x.trim()).filter(Boolean))])
    const valid=computed(()=>!closed.value && !!target.value&&(origin.value==="manual_selection"?paths.value.length>0&&paths.value.length<=16:
      origin.value==="scan_preview"||downloads.value.some(x=>x.id===download.value)))
    const reset=()=>{plan.value=null;reviewed.value=null;picked.value=new Set();error.value=""}
    function setOrigin(v:string|number|undefined){
      if(busy.value||!["scan_preview","manual_selection","completed_download"].includes(String(v)))return
      origin.value=v as IntakeOrigin;download.value=0;reset();void loadDownloads()
    }
    function setLibrary(v:string|number|undefined){if(busy.value)return;target.value=Number(v)||0;download.value=0;reset();void loadDownloads()}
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
    watch(getToken,()=>{seq++;downloadSeq++;busy.value=false;loadingDownloads.value=false;closed.value=true;reset();error.value=tr("session_changed")})
    onBeforeUnmount(()=>{seq++;downloadSeq++})
    function toggle(candidate:IntakeCandidate,on:boolean){
      if(busy.value||reviewed.value||!candidate.selectable)return
      const s=new Set(picked.value)
      if(on&&s.size<16)s.add(candidate.candidateId);else if(!on)s.delete(candidate.candidateId)
      picked.value=s
    }
    async function makePreview(){
      if(busy.value||loadingDownloads.value||!valid.value)return
      reset();const generation=++seq,token=getToken()
      busy.value=true
      try{
        const r=await resourceIntakePreview(target.value,origin.value,paths.value,download.value)
        if(generation!==seq||token!==getToken())return
        if(r.code===200&&r.data?.readOnly===true&&r.data.candidateOnly===true&&r.data.associationAllowed===false&&
          r.data.libraryId===target.value&&r.data.origin===origin.value&&Array.isArray(r.data.candidates))plan.value=r.data
        else error.value=tr("failed")
      }catch{if(generation===seq)error.value=tr("failed")}
      finally{if(generation===seq)busy.value=false}
    }
    async function review(){
      if(busy.value||!plan.value||!picked.value.size||reviewed.value)return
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
    return ()=><UiCard shadow="never" class="ol-import-result ol-resource-intake">
      <h3>{tr("title")}</h3>
      <UiAlert type="warning" title={tr("notice")} closable={false}/>
      {error.value&&<UiAlert type="error" title={error.value} closable={false}/>}
      <div class={["ol-intake-grid",plan.value&&"has-preview"]}><section class="ol-graph-facts">
        <label>{tr("origin")}</label>
        <UiSelect modelValue={origin.value} disabled={busy.value||closed.value} onUpdate:modelValue={setOrigin}>
          {(["manual_selection","scan_preview","completed_download"] as const).map(x=><UiSelectOption key={x} value={x} label={tr(x)}/>)}
        </UiSelect>
        <label>{tr("target")}</label>
        <UiSelect modelValue={target.value||undefined} placeholder={tr("target")} disabled={busy.value||closed.value} onUpdate:modelValue={setLibrary}>
          {props.libraries.map(l=><UiSelectOption key={l.id} value={l.id} label={l.name+" · "+l.path}/>)}
        </UiSelect>
        {origin.value==="manual_selection"&&<><label>{tr("paths")}</label>
          <UiInput type="textarea" rows={Math.min(5,Math.max(2,paths.value.length+1))} modelValue={text.value} disabled={busy.value||closed.value}
            onUpdate:modelValue={(v:string)=>{text.value=v;reset()}}/>
          <span class="ol-field-help">{paths.value.length}/16</span></>}
        {origin.value==="scan_preview"&&<p class="ol-field-help">{tr("scan_hint")}</p>}
        {origin.value==="completed_download"&&<>
          <label>{tr("download_record")}</label><UiSelect modelValue={download.value||undefined}
            disabled={busy.value||closed.value||loadingDownloads.value||!target.value} placeholder={tr("download_record")}
            onUpdate:modelValue={(v:string|number|undefined)=>{download.value=Number(v)||0;reset()}}>
            {downloads.value.map(row=><UiSelectOption key={row.id} value={row.id} label={"#"+row.id+" · "+row.targetDirectory+(row.alreadyIngested?" · "+tr("already_ingested"):"")}/>)}
          </UiSelect>
          {!loadingDownloads.value&&target.value>0&&!downloads.value.length&&<p class="ol-field-help">{tr("no_downloads")}</p>}
        </>}
        <UiButton type="primary" disabled={!valid.value||busy.value||loadingDownloads.value} loading={busy.value&&!plan.value} onClick={()=>void makePreview()}>{tr("preview")}</UiButton>
      </section>
      {plan.value&&<section class="ol-graph-facts" data-intake-preview>
        <strong>{tr("review_individual")} · {picked.value.size}/16</strong>
        <div class="ol-field-help">{tr("observed")} {plan.value.candidates.length} · {tr("unavailable")} {plan.value.unavailableCount}</div>
        {plan.value.candidates.map(candidate=><div key={candidate.candidateId} class="ol-graph-membership-row">
          <div class="ol-graph-path ol-intake-candidate"><UiCheckbox aria-label={candidate.path} modelValue={picked.value.has(candidate.candidateId)} disabled={busy.value||!!reviewed.value||!candidate.selectable||!picked.value.has(candidate.candidateId)&&picked.value.size>=16}
            onUpdate:modelValue={(on:boolean)=>toggle(candidate,on)}/><span>{candidate.path}</span></div>
          <div class="ol-field-help"><UiTag size="small" type="info">{tr(candidate.state)}</UiTag> · {humanSize(candidate.size)}</div>
        </div>)}
        <UiButton type="primary" disabled={!picked.value.size||busy.value||!!reviewed.value} loading={busy.value&&!!plan.value} onClick={()=>void review()}>{tr("review")}</UiButton>
      </section>}
      </div>{reviewed.value&&<UiAlert type="success" title={tr("reviewed") + " · " + reviewed.value.reviewed.length} closable={false}/>}
    </UiCard>
  }
})

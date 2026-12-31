import { computed, defineComponent, onBeforeUnmount, onMounted, ref, watch, type PropType } from "vue"
import { getToken } from "~/api/client"
import { resourceIntakeDecisionTargets, resourceIntakeDecisionPreview, resourceIntakeDecisionConfirm, type IntakeQueueCandidate,
  type IntakeDecisionAction, type IntakeDecisionInput, type IntakeDecisionPreview, type IntakeDecisionTargets, type IntakeDecisionWork } from "~/api/media/resourceIntake"
import { UiAlert, UiButton, UiInput, UiSelect, UiSelectOption, UiTag } from "~/ui"
import { t } from "~/i18n"

export default defineComponent({name:"ResourceIntakeDecisionPanel",props:{libraryId:{type:Number,required:true},row:{type:Object as PropType<IntakeQueueCandidate>,required:true}},emits:["close","completed"],
 setup(props,{emit}){
  const tr=(key:string)=>t("media.resource_intake."+key)
  const targetData=ref<IntakeDecisionTargets|null>(null), works=ref<IntakeDecisionWork[]>([]), search=ref(""), action=ref<IntakeDecisionAction|undefined>(), workId=ref<number|undefined>(), unitId=ref<string|undefined>(), title=ref(""), type=ref<number|undefined>(), label=ref(""), season=ref(""), episode=ref(""), segment=ref(""), reason=ref<string|undefined>()
  const busy=ref(false),gone=ref(false),err=ref(""),preview=ref<IntakeDecisionPreview|null>(null), pending=ref<{previewId:string;requestId:string}|null>(null)
  let generation=0
  const locked=computed(()=>busy.value||pending.value!==null||gone.value)
  const selected=computed(()=>works.value.find(w=>w.itemId===workId.value))
  const workType=computed(()=>action.value==="create"?type.value:selected.value?.type)
  const reset=()=>{preview.value=null;err.value=""}
  const edit=()=>{if(!locked.value)reset()}
  const setAction=(value:string|number|undefined)=>{if(locked.value)return;action.value=value as IntakeDecisionAction;workId.value=undefined;unitId.value=undefined;reason.value=undefined;reset()}
  const selectWork=(value:string|number|undefined)=>{if(locked.value)return;workId.value=value===undefined?undefined:Number(value);unitId.value=undefined;reset()}
  async function targets(more=false){
   if(locked.value)return
   const g=++generation, token=getToken();busy.value=true;err.value="";preview.value=null
   try{
    const r=await resourceIntakeDecisionTargets(props.libraryId,props.row.id,search.value,more?targetData.value?.next??0:0)
    if(g!==generation||token!==getToken())return
    if(r.code===200&&r.data?.queueId===props.row.id&&r.data.libraryId===props.libraryId&&r.data.revision===props.row.revision&&r.data.playbackGrant===false){
     targetData.value=r.data;works.value=more?[...works.value,...r.data.targets]:r.data.targets
     if(!works.value.some(w=>w.itemId===workId.value)){workId.value=undefined;unitId.value=undefined}
    }else{targetData.value=null;works.value=[];err.value=tr("changed")}
   }catch{if(g===generation){targetData.value=null;works.value=[];err.value=tr("failed")}}
   finally{if(g===generation)busy.value=false}
  }
  const number=(v:string)=>/^[0-9]+$/.test(v)?Number(v):undefined
  const input=computed<IntakeDecisionInput|undefined>(()=>{
   if(!targetData.value||!action.value)return
   const x:IntakeDecisionInput={queueId:props.row.id,expectedRevision:props.row.revision,action:action.value}
   if(action.value==="reject")return reason.value?{...x,reason:reason.value}:undefined
   if(action.value==="create"){
    if(!targetData.value.createAllowed||!title.value.trim()||type.value===undefined)return
    x.title=title.value.trim();x.type=type.value
   }else{
    if(!selected.value)return
    x.itemId=selected.value.itemId
   }
   if(action.value==="acknowledge")return targetData.value.acknowledgeAllowed?x:undefined
   if(unitId.value){x.unitId=unitId.value;return x}
   if(workType.value===1){if(number(season.value)===undefined||number(episode.value)===undefined||Number(episode.value)<1)return;x.season=Number(season.value);x.episode=Number(episode.value)}
   if(segment.value){if(number(segment.value)===undefined||Number(segment.value)<1)return;x.segment=Number(segment.value)}
   if(label.value.trim())x.versionLabel=label.value.trim()
   return x
  })
  async function prepare(){
   if(locked.value||!input.value)return
   const g=++generation,token=getToken();busy.value=true;reset()
   try{const r=await resourceIntakeDecisionPreview(props.libraryId,input.value)
    if(g!==generation||token!==getToken())return
    if(r.code===200&&r.data?.queueId===props.row.id&&r.data.libraryId===props.libraryId&&r.data.action===input.value.action&&r.data.isolatedOnly===true&&r.data.playbackGrant===false)preview.value=r.data
    else err.value=tr("decision_failed")
   }catch{if(g===generation)err.value=tr("decision_failed")}
   finally{if(g===generation)busy.value=false}
  }
  async function confirm(){
   if(busy.value||gone.value||!preview.value&&!pending.value)return
   const req=pending.value??{previewId:preview.value!.previewId,requestId:crypto.randomUUID()};pending.value=req
   const g=++generation,token=getToken();busy.value=true;err.value=""
   try{const r=await resourceIntakeDecisionConfirm(props.libraryId,req.previewId,req.requestId)
    if(g!==generation||token!==getToken())return
    if(r.code===200&&r.data?.result.queueId===props.row.id&&r.data.result.libraryId===props.libraryId&&r.data.result.revision===props.row.revision+1&&r.data.playbackGrant===false&&r.data.isolatedOnly===true){pending.value=null;emit("completed",r.data.result.status)}
    else if([400,403,409].includes(r.code)){pending.value=null;preview.value=null;err.value=tr("changed")}
    else err.value=tr("queue_uncertain")
   }catch{if(g===generation)err.value=tr("queue_uncertain")}
   finally{if(g===generation)busy.value=false}
  }
  watch(getToken,()=>{generation++;busy.value=false;gone.value=true;preview.value=null;pending.value=null;err.value=tr("session_changed")})
  onMounted(()=>void targets());onBeforeUnmount(()=>generation++)
  const textInput=(caption:string,v:string,set:(x:string)=>void,maxlength=160)=><div data-decision-field={caption}><label>{tr(caption)}</label><UiInput modelValue={v} maxlength={maxlength} disabled={locked.value} onUpdate:modelValue={(x:string)=>{set(x);edit()}}/></div>
  return ()=><section class="ol-graph-facts ol-intake-decision" data-intake-decision>
   <div class="ol-graph-membership-row"><strong>{tr("decision_title")}</strong><UiButton size="small" disabled={locked.value&&!gone.value} onClick={()=>emit("close")}>{tr("decision_close")}</UiButton></div>
   <span class="ol-graph-path">{props.row.path}</span><UiTag type="warning">{tr("decision_isolated")}</UiTag>
   {err.value&&<UiAlert type="error" title={err.value} closable={false}/>}
   {targetData.value&&<><label>{tr("decision_action")}</label><UiSelect modelValue={action.value} disabled={locked.value} onUpdate:modelValue={setAction}>
    {targetData.value.createAllowed&&<UiSelectOption value="create" label={tr("decision_create")}/>}
    {!targetData.value.acknowledgeAllowed&&<UiSelectOption value="attach" label={tr("decision_attach")}/>}
    {targetData.value.acknowledgeAllowed&&<UiSelectOption value="acknowledge" label={tr("decision_acknowledge")}/>}
    <UiSelectOption value="reject" label={tr("decision_reject")}/>
   </UiSelect></>}
   {(action.value==="attach"||action.value==="acknowledge")&&<>
    <div class="ol-graph-membership-row">{textInput("decision_search",search.value,v=>search.value=v,120)}<UiButton disabled={locked.value} onClick={()=>void targets()}>{tr("decision_find")}</UiButton></div>
    <label>{tr("decision_work")}</label><UiSelect modelValue={workId.value} disabled={locked.value} onUpdate:modelValue={selectWork}>{works.value.map(w=><UiSelectOption key={w.itemId} value={w.itemId} label={w.title+" #"+w.itemId}/>)}</UiSelect>
    {targetData.value?.next!=null&&<UiButton size="small" disabled={locked.value} onClick={()=>void targets(true)}>{tr("queue_more")}</UiButton>}
    {action.value==="attach"&&selected.value&&<><label>{tr("decision_unit")}</label><UiSelect modelValue={unitId.value??""} disabled={locked.value} onUpdate:modelValue={(v:string|number|undefined)=>{unitId.value=v?String(v):undefined;edit()}}>
     <UiSelectOption value="" label={tr("decision_new_unit")}/>{selected.value.units.map(u=><UiSelectOption key={u.unitId} value={u.unitId} label={(u.versionLabel||tr("decision_unit"))+(u.season!==null?" S"+u.season+" E"+u.episode:"")+(u.segment!==null?" #"+u.segment:"")}/>)}</UiSelect></>}
   </>}
   {action.value==="create"&&<>{textInput("decision_work_title",title.value,v=>title.value=v)}<label>{tr("decision_type")}</label><UiSelect modelValue={type.value} disabled={locked.value} onUpdate:modelValue={(v:string|number|undefined)=>{type.value=v===undefined?undefined:Number(v);edit()}}>
    <UiSelectOption value={0} label={tr("decision_movie")}/><UiSelectOption value={1} label={tr("decision_tv")}/><UiSelectOption value={3} label={tr("decision_code")}/></UiSelect></>}
   {(action.value==="create"||action.value==="attach"&&selected.value&&!unitId.value)&&<>{textInput("decision_version",label.value,v=>label.value=v,256)}
    {workType.value===1&&<div class="ol-graph-membership-row">{textInput("decision_season",season.value,v=>season.value=v,3)}{textInput("decision_episode",episode.value,v=>episode.value=v,5)}</div>}
    {textInput("decision_segment",segment.value,v=>segment.value=v,5)}</>}
   {action.value==="reject"&&<><label>{tr("decision_reason")}</label><UiSelect modelValue={reason.value} disabled={locked.value} onUpdate:modelValue={(v:string|number|undefined)=>{reason.value=v?String(v):undefined;edit()}}>{["not_media","duplicate","wrong_work","manual"].map(r=><UiSelectOption key={r} value={r} label={tr("decision_reason_"+r)}/>)}</UiSelect></>}
   <UiButton type="primary" disabled={locked.value||!input.value||!!preview.value} onClick={()=>void prepare()}>{tr("decision_preview")}</UiButton>
   {preview.value&&<div class="ol-graph-facts" data-intake-decision-preview><strong>{tr("decision_review")}</strong><span>{tr("decision_"+preview.value.action)} · {preview.value.title||preview.value.reason||""}</span><span class="ol-graph-path">{preview.value.path}</span>
    {preview.value.unit&&<span>{preview.value.unit.label} {preview.value.unit.season!==null?"S"+preview.value.unit.season+" E"+preview.value.unit.episode:""}</span>}
    <UiAlert type="warning" title={tr("decision_confirm_notice")} closable={false}/><UiButton type="primary" disabled={busy.value||gone.value} onClick={()=>void confirm()}>{pending.value?tr("queue_retry"):tr("decision_confirm")}</UiButton></div>}
  </section>
 }
})
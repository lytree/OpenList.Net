import { defineComponent, onBeforeUnmount, ref, watch } from "vue"
import { getToken } from "~/api/client"
import { pluginBusinessDispatchAvailability, pluginBusinessDispatchConfirm, pluginBusinessDispatchPreview, type PluginBusinessDispatchReview, type PluginBusinessDispatchResult, type PluginDispatchKind } from "~/api/tasks"
import { t } from "~/i18n"
import { UiAlert, UiButton, UiTag } from "~/ui"

export default defineComponent({
  name:"PluginBusinessDispatchPanel",
  props:{taskId:{type:String,required:true}},
  setup(props){
    const tr=(key:string)=>t("tasks.plugin_dispatch_"+key)
    const review=ref<PluginBusinessDispatchReview>(),outcome=ref<PluginBusinessDispatchResult>()
    const busy=ref(false),error=ref(""),attempted=ref(false),available=ref({notification:false,event:false,recorded:false})
    let sequence=0
    const invalidate=()=>{sequence++;review.value=undefined;outcome.value=undefined;busy.value=false;error.value="";attempted.value=false;available.value={notification:false,event:false,recorded:false}}
    async function load(){
      invalidate()
      const request=sequence,task=props.taskId,token=getToken()
      if(!token||!task)return
      try{
        const res=await pluginBusinessDispatchAvailability(task)
        if(request!==sequence||task!==props.taskId||token!==getToken())return
        if(res.code===200)available.value={notification:res.data?.notification===true,event:res.data?.event===true,recorded:res.data?.reviewEventRecorded===true}
      }catch{/* not available, leave actions hidden */}
    }
    watch(()=>props.taskId,()=>void load(),{immediate:true})
    watch(getToken,invalidate)
    onBeforeUnmount(invalidate)
    const unresolved=()=>attempted.value&&(!outcome.value||outcome.value.state==="Unknown"||outcome.value.state==="RetryLater")
    async function preview(kind:PluginDispatchKind){
      if(busy.value||unresolved()||!available.value[kind])return
      const request=++sequence,task=props.taskId,token=getToken()
      const active=()=>request===sequence&&task===props.taskId&&token===getToken()
      busy.value=true;attempted.value=false;review.value=undefined;outcome.value=undefined;error.value=""
      try{
        const result=await pluginBusinessDispatchPreview(task,kind)
        if(!active())return
        const data=result.data
        if(result.code!==200||!data||data.taskId!==task||data.target.kind!==kind||
          !Number.isSafeInteger(data.count)||data.count<1||data.count>100||!data.target.providerId||
          !/^[a-f0-9]{64}$/i.test(data.completionId)||!/^[a-f0-9]{64}$/i.test(data.candidateDigest)){
          error.value=tr("unavailable");return
        }
        review.value=data
      }catch{if(active())error.value=tr("unavailable")}
      finally{if(active())busy.value=false}
    }
    async function confirm(){
      if(busy.value||!review.value)return
      const exact=review.value,request=++sequence,task=props.taskId,token=getToken()
      const active=()=>request===sequence&&task===props.taskId&&token===getToken()
      busy.value=true;attempted.value=true;error.value=""
      try{
        const result=await pluginBusinessDispatchConfirm(exact)
        if(!active())return
        if(result.code!==200||!result.data||!["Completed","Unknown","RetryLater","AttemptsExhausted"].includes(result.data.state)){
          error.value=tr("uncertain");return
        }
        outcome.value=result.data
      }catch{if(active())error.value=tr("uncertain")}
      finally{if(active())busy.value=false}
    }
    return()=> (available.value.notification||available.value.event||available.value.recorded)&&<section data-testid="plugin-business-dispatch" class="ol-dialog-stack">
      <strong>{tr("title")}</strong>
      <p class="ol-field-help">{tr("hint")}</p>
      {available.value.recorded&&<UiAlert type="info">{tr("recorded")}</UiAlert>}
      <div class="ol-manage-toolbar">
        {available.value.notification&&<UiButton size="small" disabled={busy.value||unresolved()} onClick={()=>void preview("notification")}>{tr("notification")}</UiButton>}
        {available.value.event&&<UiButton size="small" disabled={busy.value||unresolved()} onClick={()=>void preview("event")}>{tr("event")}</UiButton>}
      </div>
      {error.value&&<UiAlert type="warning">{error.value}</UiAlert>}
      {review.value&&<div class="ol-graph-facts">
        <strong>{tr(review.value.target.kind)}</strong>
        <div>{review.value.target.pluginId} / {review.value.target.providerId} · v{review.value.target.version}</div>
        <div class="ol-field-help">{review.value.target.instanceId} · {tr("revision")} {review.value.target.configurationRevision} · {tr("count")} {review.value.count}</div>
        {review.value.retryPolicyEpoch&&<UiAlert type="info">{tr("retry_policy")}</UiAlert>}
        <div class="ol-manage-toolbar">
          {!attempted.value&&<UiButton size="small" disabled={busy.value} onClick={()=>{review.value=undefined}}>{t("global.cancel")}</UiButton>}
          {(!outcome.value||outcome.value.state==="Unknown"||outcome.value.state==="RetryLater")&&
          <UiButton type="primary" size="small" loading={busy.value} onClick={()=>void confirm()}>{attempted.value?tr("recheck"):tr(review.value.target.kind==="notification"?"send":"submit")}</UiButton>}
        </div>
        {outcome.value&&<div><UiTag type={outcome.value.state==="Completed"?"success":"warning"}>{tr("state_"+outcome.value.state)}</UiTag>
          {" "}{tr("attempts")} {outcome.value.attempts} · {tr("proposals")} {outcome.value.proposalCount}
          {outcome.value.nextAttemptAt&&<div class="ol-field-help">{tr("next")} {outcome.value.nextAttemptAt}</div>}
        </div>}
      </div>}
    </section>
  },
})

import { defineComponent, onBeforeUnmount, ref, watch } from "vue"
import { getToken } from "~/api/client"
import { pluginLandingReviewStatus, pluginLandingAdmissionPreview, pluginLandingAdmissionConfirm,
  type PluginLandingReviewRow, type PluginLandingAdmissionPreview } from "~/api/media/resourceIntake"
import { UiAlert, UiButton, UiTag } from "~/ui"
import { t } from "~/i18n"
import { humanSize } from "~/utils/format"

const labels = {
  attempt_recorded_review_required: "tasks.plugin_landing_status_unknown",
  transfer_review_required: "tasks.plugin_landing_status_failure",
  landed_verified_review_required: "tasks.plugin_landing_status_verified",
  isolated_pending_review: "tasks.plugin_landing_status_pending",
  isolated_resource_candidate: "tasks.plugin_landing_candidate_recorded",
  evidence_changed_review_required: "tasks.plugin_landing_status_changed",
} as const
const uuid=(value:unknown):value is string=>typeof value==="string"&&/^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i.test(value)&&value!=="00000000-0000-0000-0000-000000000000"
export default defineComponent({
  name:"PluginLandingReviewStatusPanel",
  props:{taskId:{type:String,required:true}},
  setup(props){
    const rows=ref<PluginLandingReviewRow[]>([]),enabled=ref(false),loading=ref(false),unavailable=ref(false)
    const admissionEnabled=ref(false),busy=ref(false),error=ref(false),plan=ref<PluginLandingAdmissionPreview>()
    let generation=0
    function clearAdmission(){admissionEnabled.value=false;busy.value=false;error.value=false;plan.value=undefined}
    function active(seq:number,token:string,task:string){return seq===generation&&token===getToken()&&task===props.taskId}
    function eligible(row:PluginLandingReviewRow){return enabled.value&&admissionEnabled.value&&row.state==="isolated_pending_review"&&
      row.currentVerified===true&&row.isolatedPending===true&&uuid(row.attemptId)&&Number.isSafeInteger(row.libraryId)&&row.libraryId>0}
    async function load(){
      const seq=++generation, token=getToken(), task=props.taskId
      rows.value=[];enabled.value=false;unavailable.value=false;loading.value=false;clearAdmission()
      if(!token||!task)return
      loading.value=true
      try{
        const response=await pluginLandingReviewStatus(task)
        if(!active(seq,token,task))return
        const data=response.data
        if(response.code!==200||data?.readOnly!==true||data.transferEnabled!==false||data.reviewEnabled!==false||!Array.isArray(data.rows)||data.rows.length>8){unavailable.value=true;return}
        if(data.enabled!==true)return
        if(data.rows.some(r=>typeof r.attemptId!=="string"||!r.attemptId||!Number.isSafeInteger(r.libraryId)||typeof r.libraryName!=="string"||!Object.hasOwn(labels,r.state)||
          typeof r.currentVerified!=="boolean"||typeof r.isolatedPending!=="boolean"||typeof r.recordedAt!=="string"||Number.isNaN(Date.parse(r.recordedAt)))){unavailable.value=true;return}
        enabled.value=true;rows.value=data.rows;admissionEnabled.value=data.candidateAdmissionEnabled===true
      }catch{if(active(seq,token,task))unavailable.value=true}
      finally{if(active(seq,token,task))loading.value=false}
    }
    async function preview(row:PluginLandingReviewRow){
      const seq=generation,token=getToken(),task=props.taskId
      if(!token||busy.value||plan.value||!eligible(row))return
      const request=crypto.randomUUID();busy.value=true;error.value=false
      try{
        const response=await pluginLandingAdmissionPreview(row.libraryId,row.attemptId,request)
        if(!active(seq,token,task))return
        const p=response.data
        if(response.code!==200||p?.previewId!==request||p.attemptId!==row.attemptId||p.libraryId!==row.libraryId||p.state!=="isolated_candidate_admission_review"||
          !Number.isSafeInteger(p.size)||p.size<=0||typeof p.expiresAt!=="string"||Number.isNaN(Date.parse(p.expiresAt))||p.workAssociated!==false||p.playbackGrant!==false||p.transfer!==false){error.value=true;return}
        plan.value=p
      }catch{if(active(seq,token,task))error.value=true}
      finally{if(active(seq,token,task))busy.value=false}
    }
    async function confirm(row:PluginLandingReviewRow){
      const seq=generation,token=getToken(),task=props.taskId,p=plan.value
      if(!token||busy.value||!eligible(row)||!p||p.attemptId!==row.attemptId||p.libraryId!==row.libraryId)return
      const request=crypto.randomUUID();busy.value=true;error.value=false;plan.value=undefined
      // No automatic retry or request replay after an ambiguous response. Refresh the durable status.
      try{
        const response=await pluginLandingAdmissionConfirm(p.libraryId,p.previewId,request)
        if(!active(seq,token,task))return
        const r=response.data
        if(response.code!==200||r?.requestId!==request||r.previewId!==p.previewId||r.attemptId!==row.attemptId||r.libraryId!==row.libraryId||
          !uuid(r.resourceId)||r.state!=="isolated_resource_candidate"||r.replay!==false||r.createdNow!==true||r.currentVerified!==true||r.workAssociated!==false||r.playbackGrant!==false||r.transfer!==false){admissionEnabled.value=false;error.value=true;return}
        await load()
      }catch{if(active(seq,token,task)){admissionEnabled.value=false;error.value=true}}
      finally{if(active(seq,token,task))busy.value=false}
    }
    watch(()=>props.taskId,()=>void load(),{immediate:true})
    watch(getToken,()=>{++generation;rows.value=[];enabled.value=false;unavailable.value=false;loading.value=false;clearAdmission()},{flush:"sync"})
    onBeforeUnmount(()=>{++generation})
    return()=> <section data-testid="plugin-landing-review-status" class="ol-dialog-stack" style={{marginTop:"16px"}}>
      <strong>{t("tasks.plugin_landing_status_title")}</strong>
      {!enabled.value&&!loading.value&&<p class="ol-field-help">{t("tasks.plugin_landing_status_unavailable")}</p>}
      {loading.value&&<p class="ol-field-help">{t("global.loading")}</p>}
      {enabled.value&&<>
        <p class="ol-field-help">{t(admissionEnabled.value?"tasks.plugin_landing_admission_scope":"tasks.plugin_landing_status_readonly")}</p>
        <UiButton size="small" disabled={loading.value||busy.value} onClick={()=>void load()}>{t("global.refresh")}</UiButton>
        {!rows.value.length&&<p class="ol-field-help">{t("tasks.plugin_landing_status_empty")}</p>}
        {rows.value.map(row=><div key={row.attemptId} style={{overflowWrap:"anywhere"}}>
          <strong>{row.libraryName}</strong>{" "}<UiTag type={row.currentVerified?"success":"warning"} size="small">{t(labels[row.state])}</UiTag>
          <div class="ol-muted">{new Date(row.recordedAt).toLocaleString()}</div>
          {row.state==="isolated_resource_candidate"&&<p class="ol-field-help">{t("tasks.plugin_landing_admission_history")}</p>}
          {!row.currentVerified&&row.isolatedPending&&<p class="ol-field-help">{t("tasks.plugin_landing_status_pending_stale")}</p>}
          {eligible(row)&&<div class="ol-dialog-stack" data-testid="plugin-landing-candidate-admission" style={{marginTop:"8px"}}>
            {!plan.value&&<UiButton size="small" disabled={busy.value} onClick={()=>void preview(row)}>{t("tasks.plugin_landing_admission_preview")}</UiButton>}
            {plan.value?.attemptId===row.attemptId&&<>
              <UiAlert type="warning">{t("tasks.plugin_landing_admission_review")}: {humanSize(plan.value.size)}</UiAlert>
              <div class="ol-manage-toolbar"><UiButton size="small" type="primary" disabled={busy.value} onClick={()=>void confirm(row)}>{t("tasks.plugin_landing_admission_confirm")}</UiButton>
                <UiButton size="small" disabled={busy.value} onClick={()=>{plan.value=undefined}}>{t("global.cancel")}</UiButton></div>
            </>}
          </div>}
        </div>)}
      </>}
      {error.value&&<UiAlert type="warning">{t("tasks.plugin_landing_admission_error")}</UiAlert>}
      {unavailable.value&&<UiAlert type="warning">{t("tasks.plugin_landing_status_read_error")}</UiAlert>}
    </section>
  },
})
import { defineComponent, onBeforeUnmount, ref, watch } from "vue"
import { getToken } from "~/api/client"
import { pluginLandingReviewStatus, type PluginLandingReviewRow } from "~/api/media/resourceIntake"
import { UiAlert, UiButton, UiTag } from "~/ui"
import { t } from "~/i18n"

const labels = {
  attempt_recorded_review_required: "tasks.plugin_landing_status_unknown",
  transfer_review_required: "tasks.plugin_landing_status_failure",
  landed_verified_review_required: "tasks.plugin_landing_status_verified",
  isolated_pending_review: "tasks.plugin_landing_status_pending",
  evidence_changed_review_required: "tasks.plugin_landing_status_changed",
} as const
export default defineComponent({
  name:"PluginLandingReviewStatusPanel",
  props:{taskId:{type:String,required:true}},
  setup(props){
    const rows=ref<PluginLandingReviewRow[]>([]),enabled=ref(false),loading=ref(false),unavailable=ref(false)
    let generation=0
    async function load(){
      const seq=++generation, token=getToken(), task=props.taskId
      rows.value=[];enabled.value=false;unavailable.value=false;loading.value=false
      if(!token||!task)return
      loading.value=true
      const active=()=>seq===generation&&token===getToken()&&task===props.taskId
      try{
        const response=await pluginLandingReviewStatus(task)
        if(!active())return
        const data=response.data
        if(response.code!==200||data?.readOnly!==true||data.transferEnabled!==false||data.reviewEnabled!==false||!Array.isArray(data.rows)||data.rows.length>8){unavailable.value=true;return}
        if(data.enabled!==true)return
        if(data.rows.some(r=>typeof r.attemptId!=="string"||!r.attemptId||!Number.isSafeInteger(r.libraryId)||typeof r.libraryName!=="string"||!Object.hasOwn(labels,r.state)||
          typeof r.currentVerified!=="boolean"||typeof r.isolatedPending!=="boolean"||typeof r.recordedAt!=="string"||Number.isNaN(Date.parse(r.recordedAt)))){unavailable.value=true;return}
        enabled.value=true;rows.value=data.rows
      }catch{if(active())unavailable.value=true}
      finally{if(active())loading.value=false}
    }
    watch(()=>props.taskId,()=>void load(),{immediate:true})
    watch(getToken,()=>{++generation;rows.value=[];enabled.value=false;unavailable.value=false;loading.value=false},{flush:"sync"})
    onBeforeUnmount(()=>{++generation})
    return()=> <section data-testid="plugin-landing-review-status" class="ol-dialog-stack" style={{marginTop:"16px"}}>
      <strong>{t("tasks.plugin_landing_status_title")}</strong>
      {!enabled.value&&!loading.value&&<p class="ol-field-help">{t("tasks.plugin_landing_status_unavailable")}</p>}
      {loading.value&&<p class="ol-field-help">{t("global.loading")}</p>}
      {enabled.value&&<>
        <p class="ol-field-help">{t("tasks.plugin_landing_status_readonly")}</p>
        <UiButton size="small" disabled={loading.value} onClick={()=>void load()}>{t("global.refresh")}</UiButton>
        {!rows.value.length&&<p class="ol-field-help">{t("tasks.plugin_landing_status_empty")}</p>}
        {rows.value.map(row=><div key={row.attemptId} style={{overflowWrap:"anywhere"}}>
          <strong>{row.libraryName}</strong>{" "}<UiTag type={row.currentVerified?"success":"warning"} size="small">{t(labels[row.state])}</UiTag>
          <div class="ol-muted">{new Date(row.recordedAt).toLocaleString()}</div>
          {!row.currentVerified&&row.isolatedPending&&<p class="ol-field-help">{t("tasks.plugin_landing_status_pending_stale")}</p>}
        </div>)}
      </>}
      {unavailable.value&&<UiAlert type="warning">{t("tasks.plugin_landing_status_read_error")}</UiAlert>}
    </section>
  },
})
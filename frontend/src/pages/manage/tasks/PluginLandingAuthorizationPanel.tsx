import { computed, defineComponent, onBeforeUnmount, ref, watch, type PropType } from "vue"
import { getToken } from "~/api/client"
import type { PluginDownloadCandidateReceipt } from "~/api/tasks"
import { pluginLandingStatus, pluginLandingPreview, pluginLandingConfirm, type PluginLandingStatus,
  type PluginLandingPreview, type PluginLandingAuthorization } from "~/api/media/resourceIntake"
import { UiAlert, UiButton, UiInput, UiSelect, UiSelectOption } from "~/ui"
import { t } from "~/i18n"

export default defineComponent({
  name: "PluginLandingAuthorizationPanel",
  props: { receipt: { type: Object as PropType<PluginDownloadCandidateReceipt>, required: true } },
  setup(props) {
    const status=ref<PluginLandingStatus>(), library=ref(0), directory=ref(""), artifact=ref("")
    const plan=ref<PluginLandingPreview>(), authorization=ref<PluginLandingAuthorization>(), error=ref(""), busy=ref(false)
    const candidates=computed(()=>props.receipt.candidates.filter(c=>c.verified && !c.artifact.relativePath.includes("/") &&
      /\.(mp4|mkv|avi|mov|m4v|webm|wmv|ts|mpg|mpeg|flv)$/i.test(c.artifact.relativePath)))
    let generation=0
    let previewRequest="", confirmRequest=""
    function clear() { plan.value=undefined; authorization.value=undefined; error.value=""; previewRequest=""; confirmRequest="" }
    function active(seq:number, token:string) { return seq===generation&&token===getToken() }
    async function load() {
      const seq=++generation, token=getToken()
      clear();status.value=undefined;library.value=0;directory.value="";artifact.value="";busy.value=false
      if(!token||!candidates.value.length)return
      try{
        const result=await pluginLandingStatus()
        if(!active(seq,token)||result.code!==200||!result.data?.enabled)return
        status.value=result.data
        if(candidates.value.length===1)artifact.value=candidates.value[0]!.artifact.relativePath
      }catch{/* default-off or unavailable remains hidden */}
    }
    watch(()=>props.receipt.taskId,()=>void load(),{immediate:true})
    watch(getToken,()=>{++generation;status.value=undefined;busy.value=false;clear()},{flush:"sync"})
    onBeforeUnmount(()=>{++generation})
    function selectLibrary(value:string){
      if(busy.value||confirmRequest)return
      clear();library.value=Number(value);directory.value=status.value?.targets.find(x=>x.libraryId===library.value)?.root??""
    }
    function changeArtifact(value:string){if(!busy.value&&!confirmRequest){clear();artifact.value=value}}
    function changeDirectory(value:string){if(!busy.value&&!confirmRequest){clear();directory.value=value}}
    async function preview(){
      if(busy.value||!library.value||!directory.value||!artifact.value||confirmRequest)return
      const seq=generation,token=getToken(),taskId=props.receipt.taskId,id=library.value
      if(!previewRequest)previewRequest=crypto.randomUUID()
      busy.value=true;error.value="";plan.value=undefined
      try{
        const response=await pluginLandingPreview(id,{requestId:previewRequest,taskId,artifact:artifact.value,targetDirectory:directory.value})
        if(!active(seq,token))return
        if(response.code!==200||response.data?.previewId!==previewRequest||response.data.libraryId!==id||
          response.data.taskId!==taskId||response.data.artifact!==artifact.value||response.data.transfer!==false){
          error.value=t("tasks.plugin_landing_unavailable");previewRequest="";return
        }
        plan.value=response.data
      }catch{if(active(seq,token))error.value=t("tasks.plugin_landing_retry_preview")}
      finally{if(active(seq,token))busy.value=false}
    }
    async function confirm(){
      if(!plan.value||busy.value||authorization.value)return
      const seq=generation,token=getToken(),current=plan.value
      if(!confirmRequest)confirmRequest=crypto.randomUUID()
      busy.value=true;error.value=""
      try{
        const response=await pluginLandingConfirm(current.libraryId,current.previewId,confirmRequest)
        if(!active(seq,token))return
        const result=response.data
        if(response.code!==200||result?.requestId!==confirmRequest||result.previewId!==current.previewId||
          result.libraryId!==current.libraryId||result.taskId!==current.taskId||result.artifact!==current.artifact||
          result.transfer!==false||result.candidateCreated!==false){
          error.value=t("tasks.plugin_landing_unavailable");confirmRequest="";plan.value=undefined;previewRequest="";return
        }
        authorization.value=result
      }catch{if(active(seq,token))error.value=t("tasks.plugin_landing_retry_confirm")}
      finally{if(active(seq,token))busy.value=false}
    }

    return()=>status.value?.enabled&&candidates.value.length>0?(
      <section class="ol-dialog-stack" data-testid="plugin-landing-authorization" style={{marginTop:"16px"}}>
        <strong>{t("tasks.plugin_landing_title")}</strong>
        <p class="ol-field-help">{t("tasks.plugin_landing_hint")}</p>
        {status.value.targets.length===0&&<UiAlert type="warning">{t("tasks.plugin_landing_no_target")}</UiAlert>}
        {!authorization.value&&status.value.targets.length>0&&<>
          <label>{t("tasks.plugin_landing_library")}</label>
          <UiSelect modelValue={String(library.value)} disabled={busy.value||!!confirmRequest} onUpdate:modelValue={selectLibrary}>
            <UiSelectOption value="0" label={t("tasks.plugin_landing_choose")}/>
            {status.value.targets.map(l=><UiSelectOption key={l.libraryId} value={String(l.libraryId)} label={l.name}/>)}
          </UiSelect>
          <label>{t("tasks.plugin_landing_artifact")}</label>
          <UiSelect modelValue={artifact.value} disabled={busy.value||!!confirmRequest} onUpdate:modelValue={changeArtifact}>
            {candidates.value.map(c=><UiSelectOption key={c.artifact.relativePath} value={c.artifact.relativePath} label={c.artifact.relativePath}/>)}
          </UiSelect>
          <label>{t("tasks.plugin_landing_directory")}</label>
          <UiInput modelValue={directory.value} disabled={busy.value||!!confirmRequest} onUpdate:modelValue={changeDirectory}/>
          <UiButton size="small" type="primary" disabled={!library.value||!directory.value||!artifact.value||busy.value||!!confirmRequest}
            onClick={()=>void preview()}>{t("tasks.plugin_landing_preview")}</UiButton>
        </>}
        {plan.value&&!authorization.value&&<div style={{overflowWrap:"anywhere"}}>
          <p>{plan.value.targetPath}</p><p class="ol-mono">SHA-256 {plan.value.sha256}</p>
          <UiButton size="small" type="primary" disabled={busy.value} onClick={()=>void confirm()}>{t("tasks.plugin_landing_confirm")}</UiButton>
        </div>}
        {authorization.value&&<UiAlert type="success">{t("tasks.plugin_landing_authorized")}: {authorization.value.targetPath}</UiAlert>}
        {error.value&&<UiAlert type="warning">{error.value}</UiAlert>}
      </section>
    ):null
  },
})
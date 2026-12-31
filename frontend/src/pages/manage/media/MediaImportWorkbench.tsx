import { computed, defineComponent, onBeforeUnmount, onMounted, ref, watch } from "vue"
import { useRouter } from "vue-router"
import { getToken } from "~/api/client"
import { UiAlert, UiButton, UiCard, UiForm, UiFormField, UiIcon, UiInput, UiSelect, UiSelectOption, UiTag, toast } from "~/ui"
import { Refresh, Folder, List } from "~/ui/icons"
import { mediaListLibraries, type MediaLibrary } from "~/api/media"
import { mediaSetFileDisplay } from "~/api/media/association"
import { resourceIntakeStatus } from "~/api/media/resourceIntake"
import ResourceIntakeReviewPanel from "./ResourceIntakeReviewPanel"
import { requestKey } from "~/api/media/workflow"
import { consumeMediaManagement, eligibleMediaLibraries } from "~/composables/mediaManagementIntent"
import { useMediaSelection } from "~/components/MediaSelection"
import { t } from "~/i18n"
import "./mediaManagement.scss"

export default defineComponent({
  name: "MediaImportWorkbench",
  setup() {
    const router=useRouter(), intent=consumeMediaManagement(), tr=(key:string)=>t("media.workbench."+key)
    const libraries=ref<MediaLibrary[]>([]), pathsText=ref(intent?.kind==="import"?intent.paths.join("\n"):"")
    const paths=computed(()=>[...new Set(pathsText.value.split(/\r?\n/).map(p=>p.trim()).filter(Boolean))])
    const validPaths=computed(()=>paths.value.length>0&&paths.value.length<=100&&paths.value.every(p=>p.startsWith("/")&&!p.includes("\\")&&!p.includes("//")&&!p.split("/").some(s=>s==="."||s==="..")))
    const choices=computed(()=>validPaths.value?eligibleMediaLibraries(libraries.value,paths.value):[])
    const libraryId=ref<number>(), selected=computed(()=>choices.value.find(l=>l.id===libraryId.value))
    const loading=ref(false), loaded=ref(false), error=ref(""), displayDone=ref(false), displayBusy=ref(false), displayUncertain=ref(false)
    const displayRequest=requestKey()
    const intakeAvailable=ref(false),intakeMode=ref(false),queueAllowed=ref(false),decisionAllowed=ref(false)
    let seq=0, disposed=false
    const selection=useMediaSelection(async receipt=>{
      if(receipt.applied.length&&intent?.kind==="import")localStorage.setItem("files.showMedia","1")
    })
    const receipt=selection.result
    const locked=computed(()=>selection.busy.value||selection.open.value||displayBusy.value)
    const matched=computed(()=>selected.value?paths.value.filter(p=>eligibleMediaLibraries([selected.value!],[p]).length).length:0)
    onBeforeUnmount(()=>{disposed=true;seq++})
    async function load() {
      if(locked.value||loading.value)return
      const current=++seq;loading.value=true;loaded.value=false;error.value=""
      try {
        const response=await mediaListLibraries()
        if(disposed||current!==seq)return
        if(response.code!==200||!Array.isArray(response.data)){error.value=response.message||tr("load_failed");libraries.value=[];libraryId.value=undefined;return}
        libraries.value=response.data;loaded.value=true
        if(!selected.value)libraryId.value=undefined
      } catch {if(!disposed&&current===seq){error.value=tr("load_failed");libraries.value=[];libraryId.value=undefined}}
      finally {if(!disposed&&current===seq)loading.value=false}
    }
    onMounted(()=>{if(!intent||intent.kind==="import"){void load();const token=getToken();void resourceIntakeStatus().then(r=>{if(!disposed&&token===getToken()&&r.code===200&&r.data?.enabled&&r.data.readOnly&&!r.data.associationAllowed){intakeAvailable.value=true;queueAllowed.value=r.data.queueAllowed===true;decisionAllowed.value=r.data.decisionAllowed===true}}).catch(()=>{})}})
    watch(getToken,()=>{intakeAvailable.value=false;intakeMode.value=false;queueAllowed.value=false;decisionAllowed.value=false})
    function returnToSource() {
      if(locked.value)return
      const from=intent?.returnTo
      void router.push(from&&((/^\/(files|media)(?:\/|\?|#|$)/).test(from)||from==="/@manage/media-items"||from==="/@manage/media-cleanup")?from:{name:"files"})
    }
    async function preview() {
      if(locked.value||loading.value||!loaded.value)return
      if(!validPaths.value){error.value=paths.value.length<1||paths.value.length>100?t("media.flow.limit"):tr("invalid_path");return}
      if(!selected.value){error.value=tr("choose_library");return}
      error.value="";selection.reset()
      await selection.preview(selected.value.id,paths.value)
    }
    async function display() {
      if(intent?.kind!=="display"||displayBusy.value||displayDone.value)return
      displayBusy.value=true;error.value=""
      try {
        const link=intent.link
        const response=await mediaSetFileDisplay(link.fileId,{libraryId:link.libraryId,itemId:link.itemId,path:link.path,
          revision:link.revision,hidden:!link.hidden,requestId:displayRequest})
        if(disposed)return
        if(response.code!==200){displayUncertain.value=![400,401,403,404,409,410,422].includes(response.code??0);error.value=displayUncertain.value?tr("unknown_result"):response.message||tr("load_failed");return}
        if(!response.data||response.data.fileId!==link.fileId||response.data.hidden!==!link.hidden){displayUncertain.value=true;error.value=tr("unknown_result");return}
        displayDone.value=true;displayUncertain.value=false
        localStorage.setItem("files.showMedia","1");toast.success(tr("confirmed"))
      } catch {if(!disposed){displayUncertain.value=true;error.value=tr("unknown_result")}}
      finally {if(!disposed)displayBusy.value=false}
    }
    function numbered(title:string,number:number){return <h3 class="ol-import-section-title"><span class="ol-import-step" aria-hidden="true">{number}</span>{tr(title)}</h3>}
    function results(){return receipt.value&&<UiCard shadow="never" class="ol-import-result">
      {numbered("step_result",4)}
      <div class="ol-import-preview-summary">
        <UiTag type={receipt.value.applied.length?"success":"info"}>{tr("applied")} {receipt.value.applied.length}</UiTag>
        <UiTag type={receipt.value.skipped.length?"warning":"info"}>{tr("skipped")} {receipt.value.skipped.length}</UiTag>
      </div>
      <UiAlert type={receipt.value.applied.length===0?"info":receipt.value.skipped.length?"warning":"success"}
        title={receipt.value.applied.length===0?tr("no_applied"):tr("result_hint")} closable={false}/>
      <div class="ol-import-receipt-rows" role="list">
        {receipt.value.applied.map(path=><div role="listitem" key={"applied:"+path}><UiTag type="success">{tr("applied")}</UiTag><span class="ol-mono">{path}</span></div>)}
        {receipt.value.skipped.map(path=><div role="listitem" key={"skipped:"+path}><UiTag type="warning">{tr("skipped")}</UiTag><span class="ol-mono">{path}</span></div>)}
      </div>
    </UiCard>}
    return()=><div class="ol-media-management ol-library-workbench ol-import-workbench">
      <header class="ol-library-toolbar">
        <div><h2 class="ol-manage-h2">{t(intent?.kind==="relink"?"media.flow.relink":"media.workbench.title")}</h2>
          <p class="ol-field-help">{tr("description")}</p></div>
        <div class="ol-library-actions">{intakeAvailable.value&&<UiButton size="small" disabled={locked.value} onClick={()=>{intakeMode.value=!intakeMode.value}}>{t(intakeMode.value?"media.resource_intake.standard":"media.resource_intake.title")}</UiButton>}<UiButton size="small" disabled={locked.value} onClick={returnToSource}>{tr("return_source")}</UiButton></div>
      </header>
      {!intakeMode.value&&<UiAlert type="info" showIcon={true} title={tr("no_move")} closable={false}/>}
      {(error.value||selection.error.value&&!selection.open.value)&&<UiAlert type={displayUncertain.value||selection.uncertain.value?"warning":"error"} title={error.value||selection.error.value} closable={false}/>}
      {displayDone.value&&<UiAlert type="success" title={tr("confirmed")} closable={false}/>}
      {intakeMode.value?<ResourceIntakeReviewPanel libraries={libraries.value} initialPaths={paths.value} initialLibraryId={libraryId.value||0} queueAllowed={queueAllowed.value} decisionAllowed={decisionAllowed.value}/>:intent?.kind==="display"?<UiCard shadow="never" class="ol-import-result">
        <h3>{t(intent.link.hidden?"ops.restore_display":"ops.hide_display")}</h3>
        <p class="ol-media-management-path">{intent.link.path}</p><p class="ol-field-help">{t("ops.display_hint")}</p>
        <UiButton type="primary" disabled={displayBusy.value||displayDone.value} loading={displayBusy.value} onClick={()=>void display()}>
          {displayUncertain.value?tr("retry_display"):t(intent.link.hidden?"ops.restore_display":"ops.hide_display")}</UiButton>
      </UiCard>:intent?.kind==="relink"?<UiCard shadow="never" class="ol-import-result">
        <h3>{t("media.flow.relink")}</h3><p class="ol-field-help">{t("media.flow.check_identity")}</p>
        <UiButton type="primary" loading={selection.busy.value} disabled={locked.value} onClick={()=>void selection.relink(intent.libraryId,intent.fileId)}>{t("media.flow.inspect")}</UiButton>
      </UiCard>:<>
        <div class="ol-library-master-detail ol-import-grid">
          <UiCard shadow="never" class="ol-import-result">
            {numbered("step_source",1)}
            <p class="ol-field-help">{tr("file_hint")}</p>
            <UiInput type="textarea" disabled={locked.value} aria-label={tr("files")} rows={Math.min(12,Math.max(5,paths.value.length))}
              modelValue={pathsText.value} onUpdate:modelValue={(v:string)=>{pathsText.value=v;libraryId.value=undefined;error.value="";selection.reset()}}/>
            <div class="ol-library-actions"><UiTag type={paths.value.length>100?"danger":"info"}>{tr("entered")} · {paths.value.length} / 100</UiTag></div>
            {paths.value.length>0&&!validPaths.value&&<UiAlert type="warning" title={paths.value.length>100?t("media.flow.limit"):tr("invalid_path")} closable={false}/>}
          </UiCard>
          <UiCard shadow="never" class="ol-import-result">
            {numbered("step_target",2)}
            <UiForm labelPosition="top"><UiFormField label={tr("target")}><UiSelect modelValue={libraryId.value} aria-label={tr("target")} disabled={!loaded.value||locked.value||loading.value} placeholder={tr("choose_library")}
              onUpdate:modelValue={(v:number)=>{libraryId.value=v;error.value="";selection.reset()}}>
              {choices.value.map(lib=><UiSelectOption key={lib.id} value={lib.id} label={lib.name+" · "+lib.path}/>)}
            </UiSelect></UiFormField></UiForm>
            {loading.value&&<p role="status">{tr("loading_libraries")}</p>}
            {loaded.value&&validPaths.value&&!choices.value.length&&<UiAlert type="info" title={t("media.flow.no_library")} closable={false}/>}
            {selected.value&&<div class="ol-import-target"><UiIcon><Folder/></UiIcon><div><strong>{selected.value.name}</strong><p class="ol-mono">{selected.value.path}</p></div>
              <UiTag size="small" type="info">{tr("matched_paths")} {matched.value}/{paths.value.length}</UiTag></div>}
            <p class="ol-field-help">{tr("unverified")}</p>
            <section class="ol-library-section">
              {numbered("step_review",3)}
              <p class="ol-field-help">{tr("explicit_target")}</p>
              <div class="ol-library-actions">
                <UiButton size="small" disabled={loading.value||locked.value} aria-label={t("global.refresh")} onClick={()=>void load()}><UiIcon><Refresh/></UiIcon>{t("global.refresh")}</UiButton>
                <UiButton size="small" type="primary" disabled={!loaded.value||loading.value||locked.value||!selected.value||!validPaths.value} loading={selection.busy.value} onClick={()=>void preview()}><UiIcon><List/></UiIcon>{tr("preview")}</UiButton>
              </div>
            </section>
          </UiCard>
        </div>
      </>}
      {!intakeMode.value&&results()}{!intakeMode.value&&selection.dialog()}
    </div>
  },
})

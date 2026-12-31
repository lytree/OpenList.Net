import { computed, defineComponent, onBeforeUnmount, onMounted, ref } from "vue"
import { onBeforeRouteLeave, useRoute } from "vue-router"
import { UiAlert, UiButton, UiCard, UiForm, UiFormField, UiIcon, UiSelect, UiSelectOption, confirm } from "~/ui"
import { Refresh } from "~/ui/icons"
import { mediaListLibraries, type MediaLibrary } from "~/api/media"
import { t } from "~/i18n"
import LibraryProfileEditor from "./LibraryProfileEditor"
import "./mediaManagement.scss"

export default defineComponent({
  name:"MediaPolicyWorkbench",
  setup(){
    const route=useRoute(), libraries=ref<MediaLibrary[]>([]),selectedId=ref<number>()
    const selected=computed(()=>libraries.value.find(l=>l.id===selectedId.value))
    const loading=ref(false),error=ref(""),choosing=ref(false)
    const child=ref({dirty:false,busy:false,unverified:false})
    const tr=(key:string)=>t("media.workbench.policy_"+key)
    const initial=Number(route.query.library)
    let disposed=false,seq=0
    onBeforeUnmount(()=>{disposed=true;seq++})
    async function allowChange(){
      if(loading.value||choosing.value||child.value.busy)return false
      if(!child.value.dirty&&!child.value.unverified)return true
      choosing.value=true
      try{return await confirm({title:tr(child.value.unverified?"leave_unknown":"discard_title"),description:tr(child.value.unverified?"leave_unknown_hint":"discard_hint"),confirmText:tr("discard"),cancelText:t("media.cancel")})}
      finally{choosing.value=false}
    }
    onBeforeRouteLeave(allowChange)
    async function load(){
      if(loading.value||child.value.busy||choosing.value)return
      // Refreshing the selector itself never reloads or replaces a local editor.
      const current=++seq;loading.value=true;error.value=""
      try{
        const r=await mediaListLibraries()
        if(disposed||current!==seq)return
        if(r.code!==200||!Array.isArray(r.data)){error.value=r.message||tr("load_failed");return}
        const retained=selected.value
        libraries.value=r.data
        if(!selectedId.value&&r.data.some(l=>l.id===initial))selectedId.value=initial
        else if(selectedId.value&&!r.data.some(l=>l.id===selectedId.value)){
          if(retained&&(child.value.dirty||child.value.unverified)){
            libraries.value=[...r.data,retained];error.value=tr("library_missing")
          }else selectedId.value=undefined
        }
      }catch{if(!disposed&&current===seq)error.value=tr("load_failed")}
      finally{if(!disposed&&current===seq)loading.value=false}
    }
    async function select(id:number|undefined){
      if(id===selectedId.value||!(await allowChange()))return
      child.value={dirty:false,busy:false,unverified:false};selectedId.value=id
    }
    onMounted(load)
    return()=><div class="ol-media-management ol-library-workbench ol-policy-workbench">
      <header class="ol-library-toolbar"><div><h2 class="ol-manage-h2">{t("media.workbench.policy")}</h2><p class="ol-field-help">{t("media.workbench.policy_description")}</p></div>
        <UiButton size="small" aria-label={t("global.refresh")} disabled={loading.value||choosing.value||child.value.busy} loading={loading.value} onClick={()=>void load()}><UiIcon><Refresh/></UiIcon>{t("global.refresh")}</UiButton></header>
      <UiAlert type="info" closable={false} title={tr("scope_notice")}/>
      <UiCard shadow="never" class="ol-policy-card">
        <div class="ol-grade-toolbar">
          <UiForm labelPosition="top"><UiFormField label={t("media.workbench.target")}>
            <UiSelect aria-label={t("media.workbench.target")} modelValue={selectedId.value} disabled={loading.value||choosing.value||child.value.busy} placeholder={t("media.workbench.choose_library")} onUpdate:modelValue={(v:number)=>void select(v)}>
              {libraries.value.map(l=><UiSelectOption key={l.id} label={l.name} value={l.id}/>)}
            </UiSelect>
          </UiFormField></UiForm>
          {selected.value&&<span class="ol-grade-source ol-mono">{selected.value.path}</span>}
        </div>
        {error.value&&<UiAlert type="error" title={error.value} closable={false}/>}
      </UiCard>
      {selected.value?<LibraryProfileEditor key={selected.value.id} id={selected.value.id} name={selected.value.name} embedded={true}
        onStateChange={(v:{dirty:boolean;busy:boolean;unverified:boolean})=>child.value=v} onClose={()=>void select(undefined)}/>:
        <UiAlert type="info" title={t("media.workbench.choose_library")} closable={false}/>}
    </div>
  },
})

import { computed, defineComponent, onBeforeUnmount, ref, watch, type PropType } from "vue"
import { getToken } from "~/api/client"
import { previewGraphIdentity, confirmGraphIdentity, type GraphFile, type GraphIdentityAction, type GraphIdentityPreview } from "~/api/media/resourceGraph"
import { UiAlert, UiButton, UiInput, UiSelect, UiSelectOption } from "~/ui"
import { t } from "~/i18n"
export default defineComponent({name:"ResourceGraphIdentityPanel",props:{itemId:{type:Number,required:true},file:{type:Object as PropType<GraphFile>,required:true}},emits:["close","completed"],
 setup(props,{emit}){
  const tr=(key:string)=>t("media.resource_graph."+key)
  const action=ref<GraphIdentityAction|undefined>(),path=ref(""),preview=ref<GraphIdentityPreview|null>(null),pending=ref<{action:GraphIdentityAction;previewId:string;requestId:string}|null>(null),busy=ref(false),changed=ref(false),error=ref("")
  let sequence=0
  const locked=computed(()=>busy.value||pending.value!==null||changed.value)
  function reset(){preview.value=null;error.value=""}
  async function prepare(){
   if(locked.value||!action.value||action.value!=="seal"&&!path.value.trim())return
   const g=++sequence,token=getToken(),chosen=action.value;busy.value=true;reset()
   try{const r=await previewGraphIdentity(props.itemId,props.file.fileId,chosen,path.value.trim())
    if(g!==sequence||token!==getToken())return
    if(r.code===200&&r.data?.itemId===props.itemId&&(chosen==="directory-rebind"?r.data.rows?.some(x=>x.fileId===props.file.fileId&&x.resourceId===props.file.resourceId):r.data.fileId===props.file.fileId&&r.data.resourceId===props.file.resourceId)&&r.data.action===chosen&&r.data.isolatedOnly===true&&r.data.physicalWrite===false&&r.data.playbackGrant===false)preview.value=r.data
    else error.value=tr("identity_unverified")
   }catch{if(g===sequence)error.value=tr("identity_unverified")}
   finally{if(g===sequence)busy.value=false}
  }
  async function confirm(){
   if(busy.value||changed.value||!preview.value)return
   const request=pending.value??{action:preview.value.action,previewId:preview.value.previewId,requestId:crypto.randomUUID()};pending.value=request
   const g=++sequence,token=getToken();busy.value=true;error.value=""
   try{const r=await confirmGraphIdentity(props.itemId,request.action,request.previewId,request.requestId)
    if(g!==sequence||token!==getToken())return
    if(r.code===200&&r.data?.result.itemId===props.itemId&&(request.action==="directory-rebind"?r.data.result.rows?.some(x=>x.fileId===props.file.fileId&&x.resourceId===props.file.resourceId):r.data.result.fileId===props.file.fileId&&r.data.result.resourceId===props.file.resourceId)&&r.data.isolatedOnly===true&&r.data.physicalWrite===false&&r.data.playbackGrant===false){pending.value=null;emit("completed",r.data.result.status)}
    else if(r.code!==undefined&&r.code<500){pending.value=null;preview.value=null;error.value=tr("identity_unverified")}
    else error.value=tr("unknown_receipt")
   }catch{if(g===sequence)error.value=tr("unknown_receipt")}
   finally{if(g===sequence)busy.value=false}
  }
  watch(getToken,()=>{sequence++;changed.value=true;busy.value=false;pending.value=null;preview.value=null;error.value=tr("resource_graph_session_changed")})
  onBeforeUnmount(()=>sequence++)
  return ()=><section class="ol-graph-facts" data-graph-identity>
   <div class="ol-graph-membership-row"><strong>{tr("identity_title")}</strong><UiButton size="small" disabled={locked.value&&!changed.value} onClick={()=>emit("close")}>{t("global.close")}</UiButton></div>
   <div class="ol-graph-path">{props.file.path}</div><UiAlert type="warning" title={tr("identity_notice")} closable={false}/>
   {error.value&&<UiAlert type="error" title={error.value} closable={false}/>}
   <label>{tr("identity_action")}</label><UiSelect modelValue={action.value} disabled={locked.value} onUpdate:modelValue={(v:string|number|undefined)=>{action.value=v as GraphIdentityAction;reset()}}>
    <UiSelectOption value="seal" label={tr("identity_seal")}/><UiSelectOption value="rebind" label={tr("identity_rebind")}/><UiSelectOption value="directory-rebind" label={tr("identity_directory_rebind")}/>
   </UiSelect>
   {action.value&&action.value!=="seal"&&<><label>{tr(action.value==="directory-rebind"?"identity_new_directory":"identity_new_path")}</label><UiInput modelValue={path.value} maxlength={4096} disabled={locked.value} onUpdate:modelValue={(v:string)=>{path.value=v;reset()}}/></>}
   <UiButton disabled={locked.value||!action.value||action.value!=="seal"&&!path.value.trim()||!!preview.value} onClick={()=>void prepare()}>{tr("identity_preview")}</UiButton>
   {preview.value&&<section class="ol-graph-facts" data-graph-identity-preview><strong>{tr("review")}</strong><div class="ol-graph-path">{preview.value.oldPath}</div><div class="ol-graph-path">{preview.value.newPath}</div>{preview.value.rows?.map(row=><div class="ol-graph-facts" key={row.fileId}><span class="ol-graph-path">{row.oldPath}</span><span class="ol-graph-path">{row.newPath}</span></div>)}<div class="ol-field-help">{tr("identity_no_move")}</div>
    <UiButton type="primary" disabled={busy.value||changed.value} loading={busy.value} onClick={()=>void confirm()}>{pending.value?tr("retry_exact"):tr("identity_confirm")}</UiButton></section>}
  </section>
 }
})
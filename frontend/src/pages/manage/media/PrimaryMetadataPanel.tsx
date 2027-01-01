import { defineComponent, ref, watch, type PropType } from "vue"
import { getToken } from "~/api/client"
import { t } from "~/i18n"
import { UiAlert, UiButton, UiInput, UiSelect, UiSelectOption, UiTag, confirm } from "~/ui"
import { readPrimaryPolicy, savePrimaryPolicy, previewPrimary, applyPrimary, refreshPrimary, readPrimarySync, addPrimaryTarget, resolvePrimary,
  type PrimaryPolicy, type PrimaryPreview, type PrimarySync, type PrimaryReceipt } from "~/api/media/primaryMetadata"
import type { GraphFile } from "~/api/media/resourceGraph"
import PrimaryMetadataHistoryPanel from "./PrimaryMetadataHistoryPanel"

export default defineComponent({
  name:"PrimaryMetadataPanel",
  props:{libraryId:{type:Number,required:true},itemId:{type:Number,default:0},files:{type:Array as PropType<GraphFile[]>,default:()=>[]}},
  setup(props){
    const tr=(key:string)=>t("primaryMetadata."+key)
    const policy=ref<PrimaryPolicy>(); const sources=ref(""); const sync=ref<PrimarySync>();const preview=ref<PrimaryPreview>()
    const historyRefresh=ref(0);const error=ref("");const busy=ref(false);const resource=ref("");const kind=ref("nfo");const selectedSource=ref("")
    let sequence=0
    async function load(){
      const seq=++sequence;const token=getToken();busy.value=true
      const result=await readPrimaryPolicy(props.libraryId)
      if(seq!==sequence||token!==getToken())return
      if(result.code===200&&result.data){policy.value=result.data;sources.value=result.data.sources.join(", ");if(!result.data.sources.includes(selectedSource.value))selectedSource.value="";error.value=""}
      else{policy.value=undefined;if(result.code!==403)error.value=result.message}
      if(policy.value&&props.itemId>0&&policy.value.revision>0){
        const response=await readPrimarySync(props.itemId)
        if(seq!==sequence||token!==getToken())return
        sync.value=response.code===200?response.data:undefined
      }
      busy.value=false
    }
    watch(()=>[props.libraryId,props.itemId,getToken()],()=>{sequence++;policy.value=undefined;sync.value=undefined;preview.value=undefined;selectedSource.value="";void load()},{immediate:true})
    async function run(action:()=>Promise<{code?:number;message:string;data?:unknown}>,reload=true){
      if(busy.value)return
      const seq=++sequence;const token=getToken();busy.value=true;error.value=""
      try{
        const r=await action()
        if(seq!==sequence||token!==getToken())return
        if(r.code!==200){error.value=r.message;return}
        if(reload||(r.data as {state?:string}|undefined)?.state==="applied"){preview.value=undefined;await load();historyRefresh.value++}else{preview.value=r.data as PrimaryPreview;historyRefresh.value++}
      }finally{if(seq===sequence)busy.value=false}
    }
    async function save(){
      if(!policy.value)return
      await run(()=>savePrimaryPolicy(props.libraryId,{...policy.value!,sources:sources.value.split(",").map(x=>x.trim()).filter(Boolean)}))
    }
    async function resolve(receipt:PrimaryReceipt,action:string){
      if(action==="overwrite"&&!(await confirm({title:tr("overwrite"),description:tr("overwrite_warning"),danger:true})))return
      await run(()=>resolvePrimary(receipt,action))
    }
    return()=>policy.value&&<section class="ol-graph-facts" data-primary-metadata>
      <strong>{tr("title")} · #{props.libraryId}</strong>
      <div class="ol-field-help">{tr("notice")}</div>
      {error.value&&<UiAlert type="error" title={error.value} closable={false}/>}
      <label>{tr("mode")}</label>
      <UiSelect modelValue={policy.value.mode} disabled={busy.value} onUpdate:modelValue={(v)=>{if(policy.value)policy.value.mode=String(v)}}>
        {["manual","confirm_first","automatic"].map(mode=><UiSelectOption value={mode} label={tr(mode)}/>)}
      </UiSelect>
      <label>{tr("sources")}</label>
      <UiInput modelValue={sources.value} disabled={busy.value} onUpdate:modelValue={(v)=>sources.value=String(v)}/>
      <label>{tr("language")}</label>
      <UiInput modelValue={policy.value.language} disabled={busy.value} onUpdate:modelValue={(v)=>{if(policy.value)policy.value.language=String(v)}}/>
      <UiButton disabled={busy.value||!sources.value.trim()} onClick={()=>void save()}>{tr("save")}</UiButton>
      {props.itemId>0&&policy.value.revision>0&&<>
        <div class="ol-graph-membership-actions">
          <UiSelect modelValue={selectedSource.value||undefined} placeholder={tr("use_priority")} disabled={busy.value} onUpdate:modelValue={(v)=>{selectedSource.value=v==="__priority__"?"":String(v??"");preview.value=undefined}}>
            <UiSelectOption value="__priority__" label={tr("use_priority")}/>
            {policy.value.sources.map(source=><UiSelectOption value={source} label={source}/>)}
          </UiSelect>
          <UiButton disabled={busy.value} onClick={()=>void run(()=>previewPrimary(props.itemId,selectedSource.value||undefined),false)}>{tr("preview")}</UiButton>
          <UiButton disabled={busy.value} onClick={()=>void run(()=>refreshPrimary(props.itemId),false)}>{tr("refresh")}</UiButton>
        </div>
        {preview.value?.candidates?.map(c=><div key={c.id} class="ol-graph-membership-row"><span>{c.title} · {c.year??"—"}</span>
          <UiButton size="small" disabled={busy.value} onClick={()=>void run(()=>previewPrimary(props.itemId,preview.value?.source,c.id),false)}>{tr("select")}</UiButton></div>)}
        {preview.value?.candidate&&<div>
          <div class="ol-primary-compare" data-primary-comparison>
            <div class="ol-primary-compare-head"><span>{tr("compare_field")}</span><span>{tr("compare_current")}</span><span>{tr("compare_candidate")}</span></div>
            {([ ["title","field_title","title"], ["originalTitle","field_original_title","original_title"], ["year","field_year","year"], ["overview","field_overview","overview"], ["rating","field_rating","rating"] ] as const).map(([key,label,protectedKey])=>{
              const current=preview.value?.current?.[key], candidate=preview.value?.candidate?.[key]
              return <div class="ol-primary-compare-row" key={key} data-primary-field={key}>
                <span>{tr(label)}{preview.value?.protectedFields?.includes(protectedKey)&&<UiTag size="small">{tr("compare_protected")}</UiTag>}</span>
                <span>{current==null||current===""?"—":String(current)}</span>
                <span>{candidate==null||candidate===""?tr("compare_not_provided"):String(candidate)}</span>
              </div>
            })}
          </div>
          <div>{tr("protected")} {preview.value.protectedFields?.join(", ")||"—"}</div>
          <UiButton type="primary" disabled={busy.value||!preview.value.operationId} onClick={()=>void run(()=>applyPrimary(props.itemId,preview.value!.operationId!))}>{tr("apply")}</UiButton>
        </div>}
        <PrimaryMetadataHistoryPanel itemId={props.itemId} refreshKey={historyRefresh.value}/>
        <strong>{tr("sync")}</strong>
        {props.files.some(f=>f.resourceId)&&<>
          <UiSelect modelValue={resource.value||undefined} placeholder={tr("resource")} disabled={busy.value} onUpdate:modelValue={(v)=>resource.value=String(v??"")}>
            {props.files.filter(f=>f.resourceId).map(f=><UiSelectOption value={f.resourceId!} label={f.path}/>)}
          </UiSelect>
          <UiSelect modelValue={kind.value} disabled={busy.value} onUpdate:modelValue={(v)=>kind.value=String(v)}>
            {["nfo","poster","backdrop"].map(k=><UiSelectOption value={k} label={tr(k)}/>)}
          </UiSelect>
          <UiButton disabled={busy.value||!resource.value} onClick={()=>void run(()=>addPrimaryTarget(props.itemId,resource.value,kind.value))}>{tr("add_target")}</UiButton>
        </>}
        {sync.value?.receipts.map(r=><div class="ol-graph-facts" key={r.id}>
          <div class="ol-graph-path">{sync.value?.targets.find(x=>x.id===r.targetId)?.path}</div>
          <UiTag size="small">{r.state} · v{r.metadataRevision}</UiTag><div class="ol-field-help">{r.error}</div>
          {!["success","verified_content","retained","superseded"].includes(r.state)&&<div class="ol-graph-membership-actions">
            <UiButton size="small" disabled={busy.value} onClick={()=>void resolve(r,"retry")}>{tr("retry")}</UiButton>
            {r.state!=="unknown"&&<UiButton size="small" disabled={busy.value} onClick={()=>void resolve(r,"keep")}>{tr("keep")}</UiButton>}
            {r.state==="conflict"&&r.actualVersion&&r.actualDigest&&<UiButton size="small" disabled={busy.value} onClick={()=>void resolve(r,"overwrite")}>{tr("overwrite")}</UiButton>}
          </div>}
        </div>)}
      </>}
    </section>
  }
})

import { computed, defineComponent, onMounted, onBeforeUnmount, ref, watch } from "vue"
import { mediaGetLibraryProfile, mediaSaveLibraryProfile, mediaListProfileRevisions, mediaPreviewProfile, mediaListExtractionRuns, mediaStartExtraction, mediaControlExtraction, mediaListExtractionChanges, mediaListExtractionIssues, mediaReviewExtractionIssue, mediaImportProfileFields, type ProfileSample as Sample, type ProfileIssue as Issue, type ProfileRevision as Revision, type ProfileChanges as Changes, type ProfileRun as Run } from "~/api/media/profiles"
import { t } from "~/i18n"
import { confirm, UiAlert, UiButton, UiCard, UiCheckbox, UiForm, UiFormField, UiIcon, UiInput, UiSelect, UiSelectOption, UiTag } from "~/ui"
import { Delete, Plus, Refresh } from "~/ui/icons"
import {
  FIELD_CLEAN_MODES, FIELD_FLAGS, FIELD_PLACEMENTS, FIELD_SOURCES, FIELD_TYPES, FIT_MODES, LIBRARY_TEMPLATE_IDS,
  buildTemplate, defaultPreferences, makeField, normalizeProfile, templateName,
  type FieldSource, type FieldType, type FieldPlacement, type FieldCleanMode, type FitMode,
  type LibraryFieldConfig, type LibraryProfile, type LibraryProfileInput, type LibraryTemplateId,
} from "./libraryProfile"
import { knownRejected } from "./gradeWorkbenchState"

const signature=(p:LibraryProfile)=>JSON.stringify({offline:p.offline,fields:p.fields,preferences:p.preferences})
const clone=(p:LibraryProfile):LibraryProfile=>JSON.parse(JSON.stringify(p))
const validInput=(p:LibraryProfileInput|undefined|null):p is LibraryProfileInput=>!!p&&Number.isSafeInteger(p.revision)&&Number(p.revision)>=0&&
  typeof p.offline==="boolean"&&Array.isArray(p.fields)&&p.fields.length<=64

export default defineComponent({
  props:{id:{type:Number,required:true},name:String,embedded:Boolean},
  emits:["close","stateChange"],
  setup(props,{emit}){
    const profile=ref<LibraryProfile>(),baseline=ref(""),verified=ref(false),conflict=ref(false)
    const busy=ref(false),error=ref(""),notice=ref(""),choosing=ref(false)
    const pending=ref<{expected:number;signature:string;known:boolean}>()
    const fieldIndex=ref(0),search=ref(""),versions=ref<Revision[]>([])
    const sample=ref(""),preview=ref<Sample[]>([]),previewKnown=ref(false)
    const review=ref<{id:number;offset:number;data:Changes}>(),issues=ref<{runId:number;rows:Issue[]}>()
    const runs=ref<Run[]>([]),runsKnown=ref(false),runsLoading=ref(false),runsError=ref(""),taskBusy=ref(false)
    const dialog=ref<HTMLDialogElement>()
    const tr=(key:string)=>t("media.workbench.policy_"+key)
    let disposed=false,timer=0,runsSeq=0
    const dirty=computed(()=>!!profile.value&&signature(profile.value)!==baseline.value)
    const unverified=computed(()=>!!pending.value||!!profile.value&&(!verified.value||conflict.value))
    const editLocked=computed(()=>busy.value||choosing.value||!!pending.value)
    const actionsLocked=computed(()=>busy.value||taskBusy.value||choosing.value||unverified.value)
    const issueRunFinished=computed(()=>runsKnown.value&&["completed","cancelled"].includes(runs.value.find(r=>r.id===issues.value?.runId)?.state??""))
    const activeRun=computed(()=>runs.value.some(r=>["running","paused"].includes(r.state)))
    const field=computed(()=>profile.value?.fields[fieldIndex.value])
    const filteredFields=computed(()=>{
      const q=search.value.trim().toLocaleLowerCase()
      return (profile.value?.fields??[]).map((field,index)=>({field,index})).filter(({field})=>!q||(field.key+" "+field.label+" "+field.source).toLocaleLowerCase().includes(q))
    })
    const validFields=computed(()=>{
      const fields=profile.value?.fields
      if(!fields||fields.length>64)return false
      const keys=new Set<string>()
      return fields.every(f=>{
        const key=f.key.toLocaleLowerCase()
        if(!/^[a-z][a-z0-9_]{0,47}$/.test(f.key)||!f.label.trim()||f.label.length>80||keys.has(key))return false
        keys.add(key);return true
      })
    })
    watch(()=>[dirty.value,busy.value||taskBusy.value||choosing.value,unverified.value] as const,
      ([dirty,busy,unverified])=>emit("stateChange",{dirty,busy,unverified}),{immediate:true,flush:"sync"})
    watch(()=>profile.value?signature(profile.value):"",()=>{preview.value=[];previewKnown.value=false})
    onBeforeUnmount(()=>{disposed=true;runsSeq++;window.clearInterval(timer)})

    function install(p:LibraryProfile){
      profile.value=p;baseline.value=signature(p);verified.value=true;conflict.value=false;pending.value=undefined
      fieldIndex.value=Math.max(0,Math.min(fieldIndex.value,p.fields.length-1));versions.value=[]
    }
    async function readProfile(){
      const r=await mediaGetLibraryProfile(props.id)
      if(disposed)return undefined
      if(r.code!==200||!validInput(r.data)){error.value=r.message||tr("load_failed");verified.value=false;return undefined}
      return normalizeProfile(r.data)
    }
    async function verifyPending(){
      const target=pending.value;if(!target)return
      try{
        const latest=await readProfile();if(!latest||disposed){error.value=tr(target.known?"saved_read_failed":"unknown_result");return}
        if(latest.revision===target.expected+1&&signature(latest)===target.signature){
          install(latest);preview.value=[];previewKnown.value=false;notice.value=tr("saved_verified")+" · v"+latest.revision;error.value=""
        }else{
          pending.value=undefined;verified.value=true;conflict.value=true
          error.value=tr(target.known?"saved_changed":"unknown_changed");notice.value=""
        }
      }catch{if(!disposed){verified.value=false;error.value=tr(target.known?"saved_read_failed":"unknown_result")}}
    }
    async function load(initial=false){
      if(busy.value||choosing.value||taskBusy.value)return
      if(!pending.value&&!initial&&(dirty.value||conflict.value)){
        choosing.value=true;let ok=false
        try{ok=await confirm({title:tr("discard_title"),description:tr("discard_hint"),confirmText:tr("discard"),cancelText:t("media.cancel")})}
        finally{choosing.value=false}
        if(!ok)return
      }
      busy.value=true;error.value="";notice.value=""
      try{
        if(pending.value){await verifyPending();return}
        const latest=await readProfile()
        if(latest&&!disposed){install(latest);preview.value=[];previewKnown.value=false;search.value=""}
      }catch{if(!disposed){verified.value=false;error.value=tr("load_failed")}}
      finally{if(!disposed)busy.value=false}
    }
    async function refreshRuns(force=false){
      if(runsLoading.value&&!force||disposed)return
      const token=++runsSeq;runsLoading.value=true;runsKnown.value=false;runsError.value=""
      try{
        const r=await mediaListExtractionRuns(props.id)
        if(disposed||token!==runsSeq)return
        if(r.code===200&&Array.isArray(r.data)){runs.value=r.data;runsKnown.value=true}
        else{runs.value=[];runsError.value=r.message||tr("load_failed")}
      }catch{if(!disposed&&token===runsSeq){runs.value=[];runsError.value=tr("load_failed")}}
      finally{if(token===runsSeq&&!disposed)runsLoading.value=false}
    }
    onMounted(()=>{
      void load(true);void refreshRuns()
      timer=window.setInterval(()=>{if(runs.value.some(r=>r.state==="running"))void refreshRuns()},2500)
      if(!props.embedded)dialog.value?.showModal()
    })
    async function history(){
      if(actionsLocked.value)return
      busy.value=true;error.value=""
      try{const r=await mediaListProfileRevisions(props.id);if(disposed)return
        if(r.code===200&&Array.isArray(r.data))versions.value=r.data
        else{versions.value=[];error.value=r.message||tr("load_failed")}
      }catch{if(!disposed){versions.value=[];error.value=tr("load_failed")}}
      finally{if(!disposed)busy.value=false}
    }
    async function submit(test:boolean,batch=false){
      const p=profile.value
      if(!p||actionsLocked.value||!validFields.value||!test&&(!dirty.value||activeRun.value))return
      if(test&&!batch&&sample.value.trim()&&(!Number.isSafeInteger(Number(sample.value))||Number(sample.value)<=0)){error.value=tr("invalid_sample");return}
      const draft=clone(p)
      busy.value=true;error.value="";notice.value=""
      try{
        if(test){
          preview.value=[];previewKnown.value=false
          const r=await mediaPreviewProfile(props.id,{...draft,itemId:batch?null:Number(sample.value)||null,sampleCount:batch?10:1})
          if(disposed)return
          if(r.code===200&&Array.isArray(r.data)){preview.value=r.data;previewKnown.value=true}
          else error.value=r.message||tr("load_failed")
          return
        }
        const current=await readProfile()
        if(!current||disposed)return
        if(current.revision!==draft.revision||signature(current)!==baseline.value){
          verified.value=true;conflict.value=true;error.value=tr("version_conflict");return
        }
        // The server checks revision but has no same-request replay ID.
        // A transport or malformed response is not proof of failure.
        let response
        try{response=await mediaSaveLibraryProfile(props.id,draft)}catch{}
        if(disposed)return
        if(response?.code===200&&response.data===draft.revision+1){
          pending.value={expected:draft.revision,signature:signature(draft),known:true}
          await verifyPending()
        }else if(response&&knownRejected(response.code)){
          error.value=response.message||tr("save_failed")
          if(response.code===409){conflict.value=true;verified.value=false}
        }else{
          pending.value={expected:draft.revision,signature:signature(draft),known:false}
          await verifyPending()
        }
      }catch{if(!disposed)error.value=tr(test?"load_failed":"save_failed")}
      finally{if(!disposed)busy.value=false}
    }
    async function control(action:string,id?:number){
      if(taskBusy.value||choosing.value||busy.value||!runsKnown.value||(!id&&(actionsLocked.value||dirty.value||activeRun.value||!profile.value?.revision)))return
      if(action==="rollback"||action==="run"){
        choosing.value=true;let ok=false
        try{ok=await confirm({title:action==="run"?tr("run_title"):t("media.run_confirm"),description:action==="run"?tr("run_hint")+" v"+profile.value?.revision:tr("rollback_hint"),
          confirmText:action==="run"?t("media.run_fields"):t("media.run_rollback"),cancelText:t("media.cancel")})}finally{choosing.value=false}
        if(!ok)return
      }
      taskBusy.value=true;runsError.value="";notice.value=""
      try{
        const r=await (id?mediaControlExtraction(id,action):mediaStartExtraction(props.id))
        if(disposed)return
        const failure=r.code!==200?(knownRejected(r.code)?r.message||tr("load_failed"):tr("task_unknown")):""
        await refreshRuns(true);if(failure)runsError.value=failure
      }catch{if(!disposed){await refreshRuns(true);runsError.value=tr("task_unknown")}}
      finally{if(!disposed)taskBusy.value=false}
    }
    async function changes(id:number,offset:number){
      if(taskBusy.value)return;taskBusy.value=true;review.value=undefined;runsError.value=""
      try{const r=await mediaListExtractionChanges(id,offset);if(disposed)return
        if(r.code===200&&r.data&&Array.isArray(r.data.rows))review.value={id,offset,data:r.data}
        else runsError.value=r.message||tr("load_failed")
      }catch{if(!disposed)runsError.value=tr("load_failed")}
      finally{if(!disposed)taskBusy.value=false}
    }
    async function loadIssues(runId:number,offset=0){
      if(taskBusy.value)return;taskBusy.value=true;issues.value=undefined;runsError.value=""
      try{const r=await mediaListExtractionIssues(runId,offset);if(disposed)return
        if(r.code===200&&Array.isArray(r.data))issues.value={runId,rows:r.data}
        else runsError.value=r.message||tr("load_failed")
      }catch{if(!disposed)runsError.value=tr("load_failed")}
      finally{if(!disposed)taskBusy.value=false}
    }
    async function reviewIssue(issue:Issue,decision:"accept"|"keep"){
      if(taskBusy.value||!issueRunFinished.value)return
      taskBusy.value=true;runsError.value=""
      try{const r=await mediaReviewExtractionIssue(issue.id,decision);if(disposed)return
        if(r.code!==200){runsError.value=r.message||tr("load_failed");return}
      }catch{if(!disposed)runsError.value=tr("task_unknown")}
      finally{if(!disposed)taskBusy.value=false}
      if(!disposed){await loadIssues(issue.runId);await refreshRuns(true)}
    }

    function exportProfile(){
      if(!profile.value)return
      const a=document.createElement("a");a.href=URL.createObjectURL(new Blob([JSON.stringify(profile.value,null,2)],{type:"application/json"}))
      a.download="library-"+props.id+".json";a.click();window.setTimeout(()=>URL.revokeObjectURL(a.href),1000)
    }
    async function applyTemplate(id:string){
      if(!profile.value||editLocked.value||!id)return
      if(profile.value.fields.length){
        choosing.value=true;let yes=false
        try{yes=await confirm({title:t("media.template_replace_confirm"),confirmText:tr("apply_template"),cancelText:t("media.cancel")})}finally{choosing.value=false}
        if(!yes)return
      }
      const template=buildTemplate(id as LibraryTemplateId)
      profile.value.fields=template.fields;profile.value.preferences=template.preferences;fieldIndex.value=0;search.value=""
    }
    async function loadRevision(v:Revision){
      if(!profile.value||editLocked.value)return
      choosing.value=true;let yes=false
      try{yes=await confirm({title:t("media.load_revision"),description:tr("history_hint"),confirmText:tr("apply_template"),cancelText:t("media.cancel")})}
      finally{choosing.value=false}
      if(!yes)return
      profile.value.fields=v.fields.map(f=>makeField(f));profile.value.offline=v.offline;fieldIndex.value=0;search.value=""
    }
    async function readImportedProfile(file:File){
      if(file.size>1048576)throw Error()
      const raw=JSON.parse(await file.text()) as LibraryProfileInput
      if(!raw||!Array.isArray(raw.fields)||raw.fields.length>64||raw.fields.some(f=>!f||typeof f.key!=="string"||
        !FIELD_TYPES.includes(f.type as FieldType)||!FIELD_SOURCES.includes(f.source as FieldSource)||
        f.placement!==undefined&&!FIELD_PLACEMENTS.includes(f.placement)||f.clean!==undefined&&!FIELD_CLEAN_MODES.includes(f.clean)))throw Error()
      const pref=raw.preferences
      if(pref&&((pref.audio!==undefined&&(typeof pref.audio!=="string"||pref.audio.length>32))||
        (pref.subtitle!==undefined&&(typeof pref.subtitle!=="string"||pref.subtitle.length>32))||
        (pref.card!==undefined&&(typeof pref.card!=="string"||pref.card.length>256))||
        (pref.fit!==undefined&&!FIT_MODES.includes(pref.fit))||(pref.autoNext!==undefined&&typeof pref.autoNext!=="boolean")))throw Error()
      return {fields:raw.fields.map(f=>makeField(f)),preferences:pref?{...defaultPreferences(),...pref,autoNext:false}:undefined,offline:typeof raw.offline==="boolean"?raw.offline:undefined}
    }
    async function importProfile(file?:File){
      if(!profile.value||!file||editLocked.value)return
      busy.value=true;error.value=""
      try{
        const data=await readImportedProfile(file)
        if(disposed)return
        if(profile.value.fields.length+data.fields.length>64)throw Error()
        profile.value.fields.push(...data.fields)
        if(data.preferences)profile.value.preferences=data.preferences
        if(data.offline!==undefined)profile.value.offline=data.offline
        fieldIndex.value=Math.max(0,profile.value.fields.length-data.fields.length);search.value=""
      }catch{if(!disposed)error.value=t("media.field_error")}
      finally{if(!disposed)busy.value=false}
    }
    async function importValues(file?:File){
      if(!file||actionsLocked.value||dirty.value||!profile.value?.revision)return
      busy.value=true;error.value=""
      try{
        if(file.size>2097152)throw Error()
        const content=(await file.text()).trim();let rows:unknown
        if(file.name.toLowerCase().endsWith(".csv")){
          const lines=content.split(/\r?\n/),parse=(line:string)=>line.split(/,(?=(?:[^"]*"[^"]*")*[^"]*$)/).map(cell=>cell.trim().replace(/^"|"$/g,"").replace(/""/g,'"'))
          const headers=parse(lines.shift()??"")
          if(!headers.includes("item_id")||headers.length>65||new Set(headers).size!==headers.length)throw Error()
          rows=lines.map(line=>{const values=parse(line);if(values.length!==headers.length)throw Error();return Object.fromEntries(headers.map((key,i)=>[key,values[i]]))})
        }else rows=JSON.parse(content)
        if(!Array.isArray(rows)||rows.some(r=>!r||typeof r!=="object"||Array.isArray(r)))throw Error()
        if(!await confirm({title:t("media.import_values")+" · "+rows.length,description:tr("import_values_hint"),confirmText:t("media.import_values"),cancelText:t("media.cancel")})||disposed)return
        const r=await mediaImportProfileFields(props.id,rows.map(row=>Object.fromEntries(Object.entries(row).map(([k,v])=>[k,String(v??"")]))))
        if(disposed)return
        if(r.code===200)notice.value=t("media.field_saved")
        else error.value=knownRejected(r.code)?r.message||tr("save_failed"):tr("task_unknown")
      }catch{if(!disposed)error.value=t("media.field_error")}
      finally{if(!disposed)busy.value=false}
    }
    function addField(){
      if(!profile.value||editLocked.value||profile.value.fields.length>=64)return
      profile.value.fields.push(makeField());fieldIndex.value=profile.value.fields.length-1;search.value=""
    }
    function removeField(index:number){
      if(!profile.value||editLocked.value)return
      profile.value.fields.splice(index,1);fieldIndex.value=Math.max(0,Math.min(index,profile.value.fields.length-1))
    }
    const input=(label:string,value:string,change:(v:string)=>void,options:{max?:number;placeholder?:string;type?:"textarea"}={})=><UiFormField label={label}>
      <UiInput aria-label={label} modelValue={value} disabled={editLocked.value} maxlength={options.max} placeholder={options.placeholder}
        type={options.type??"text"} rows={options.type==="textarea"?4:undefined} onUpdate:modelValue={(v:string)=>{if(!editLocked.value)change(v)}}/>
    </UiFormField>
    const select=(label:string,value:string,options:readonly string[],change:(v:string)=>void,labelOf=(s:string)=>s)=><UiFormField label={label}>
      <UiSelect aria-label={label} modelValue={value} disabled={editLocked.value} onUpdate:modelValue={(v:string)=>{if(!editLocked.value)change(v)}}>
        {options.map(v=><UiSelectOption key={v} value={v} label={labelOf(v)}/>)}
      </UiSelect>
    </UiFormField>
    function checkBox(label:string,value:boolean,change:(v:boolean)=>void){
      return <div class="ol-policy-check"><UiCheckbox aria-label={label} modelValue={value} disabled={editLocked.value}
        onUpdate:modelValue={v=>{if(!editLocked.value)change(Boolean(v))}}>{label}</UiCheckbox></div>
    }
    function fieldEditor(f:LibraryFieldConfig){
      const m=(key:string)=>t("media."+key), row=f as unknown as Record<string,boolean>
      return <UiForm labelPosition="top">
        {input(m("key"),f.key,v=>f.key=v,{max:48})}
        {input(m("label"),f.label,v=>f.label=v,{max:80})}
        {select(m("choose_type"),f.type,FIELD_TYPES,v=>f.type=v as FieldType)}
        {select(m("choose_source"),f.source,FIELD_SOURCES,v=>{f.source=v as FieldSource;if(v==="manual")f.fallbacks=""})}
        {input(m("selector"),f.selector,v=>f.selector=v,{max:128,placeholder:f.source==="probe"?"codec / duration / fps / width / height":f.source==="html"?"CSS Selector":f.source==="plugin"?"Plugin ID":undefined})}
        {input(m("pattern"),f.pattern,v=>f.pattern=v,{max:512})}
        {f.type==="person"&&<p class="ol-field-help">{m("person_field_hint")}</p>}
        {["select","multi"].includes(f.type)&&input(m("field_options"),f.options,v=>f.options=v,{max:4096})}
        {f.source!=="manual"&&input(m("field_fallbacks"),f.fallbacks,v=>f.fallbacks=v,{max:128,placeholder:"nfo,json,folder"})}
        {f.source==="plugin"&&input(m("plugin_options"),f.pluginOptions,v=>f.pluginOptions=v,{max:4096,placeholder:m("plugin_options_hint"),type:"textarea"})}
        {f.source==="html"&&input(m("search_selector"),f.searchSelector,v=>f.searchSelector=v,{max:128})}
        {f.source==="html"&&input(tr("source_url"),f.url,v=>f.url=v,{max:2048})}
        {f.source==="javascript"&&input(tr("script"),f.script,v=>f.script=v,{max:16384,type:"textarea"})}
        {select(m("field_placement"),f.placement,FIELD_PLACEMENTS,v=>f.placement=v as FieldPlacement,v=>m("placement_"+v))}
        {select(m("field_clean"),f.clean,FIELD_CLEAN_MODES,v=>f.clean=v as FieldCleanMode,v=>m("clean_"+(v||"none")))}
        <div class="ol-policy-flags">
          {[...FIELD_FLAGS.map(k=>({k,label:m(k)})),{k:"sortable",label:m("sortable")},{k:"review",label:m("field_review")},{k:"enabled",label:m("enabled")}].map(({k,label})=>checkBox(label,!!row[k],v=>row[k]=v))}
        </div>
      </UiForm>
    }
    function preferences(p:LibraryProfile){
      return <UiCard shadow="never" class="ol-policy-card">
        <div class="ol-library-section-heading"><h3>{t("media.preferences")}</h3><UiTag type="info">{tr("manual_playback")}</UiTag></div>
        <UiForm labelPosition="top" class="ol-policy-preferences">
          {input(t("media.pref_audio"),p.preferences.audio,v=>p.preferences.audio=v,{max:32,placeholder:t("media.pref_audio_hint")})}
          {input(t("media.pref_subtitle"),p.preferences.subtitle,v=>p.preferences.subtitle=v,{max:32,placeholder:t("media.pref_subtitle_hint")})}
          {select(t("media.pref_fit"),p.preferences.fit,FIT_MODES,v=>p.preferences.fit=v as FitMode,v=>t("media.fit_"+v))}
          {input(t("media.pref_card"),p.preferences.card,v=>p.preferences.card=v,{max:256,placeholder:"{title}"})}
        </UiForm><p class="ol-field-help">{t("media.pref_card_hint")}</p>
      </UiCard>
    }

    function historyAndPreview(p:LibraryProfile){
      return <>
        <UiCard shadow="never" class="ol-policy-card">
          <h3>{tr("test_save")}</h3><p class="ol-field-help">{tr("preview_hint")}</p>
          <UiForm labelPosition="top">{input(t("media.sample"),sample.value,v=>sample.value=v,{placeholder:t("media.sample")})}</UiForm>
          {!validFields.value&&<UiAlert type="warning" title={tr("field_validation")} closable={false}/>}
          <div class="ol-library-actions">
            <UiButton size="small" disabled={actionsLocked.value||!validFields.value} onClick={()=>void submit(true)}>{t("media.preview_fields")}</UiButton>
            <UiButton size="small" disabled={actionsLocked.value||!validFields.value} onClick={()=>void submit(true,true)}>{t("media.batch_preview")}</UiButton>
            <UiButton size="small" type="primary" loading={busy.value} disabled={actionsLocked.value||!dirty.value||!validFields.value||activeRun.value} onClick={()=>void submit(false)}>{t("media.save_field")}</UiButton>
            <UiButton size="small" disabled={actionsLocked.value||p.revision<=0} onClick={history}>{t("media.rule_history")}</UiButton>
          </div>
          {versions.value.length>0&&<section class="ol-library-section"><h3>{t("media.rule_history")}</h3><p class="ol-field-help">{tr("history_hint")}</p>
            <div class="ol-library-actions">{versions.value.map(v=><UiButton size="small" key={v.version} disabled={editLocked.value} onClick={()=>void loadRevision(v)}>v{v.version}</UiButton>)}</div></section>}
          {previewKnown.value&&<section class="ol-library-section"><h3>{t("media.preview_fields")}</h3>
            {!preview.value.length&&<p class="ol-field-help">{tr("no_samples")}</p>}
            {preview.value.map((s,i)=><div key={s.path+i} class="ol-grade-rule"><strong class="ol-mono">{s.path}</strong><div class="ol-policy-value-row ol-policy-value-head"><strong>{t("media.key")}</strong><strong>{t("media.manage.grade_before")}</strong><strong>{t("media.manage.grade_after")}</strong><strong>{tr("source")}</strong></div>{s.fields.map(row=><div key={row.key} class="ol-policy-value-row"><strong>{row.key}</strong><span>{row.before||"—"}</span><span>{row.after||"—"}</span><UiTag type={row.error?"warning":"info"}>{row.error||row.source||"—"}</UiTag></div>)}</div>)}
          </section>}
        </UiCard>
        <UiCard shadow="never" class="ol-policy-card">
          <div class="ol-library-section-heading"><h3>{tr("task_review")}</h3><UiButton size="small" aria-label={tr("refresh_runs")} loading={runsLoading.value} disabled={runsLoading.value||taskBusy.value} onClick={()=>void refreshRuns()}><UiIcon><Refresh/></UiIcon>{t("global.refresh")}</UiButton></div>
          <p class="ol-field-help">{tr("run_hint")}</p>
          {runsError.value&&<UiAlert type="error" title={runsError.value} closable={false}/>}
          {!runsKnown.value&&<p class="ol-field-help">{runsLoading.value?t("global.loading"):tr("runs_unverified")}</p>}
          <div class="ol-library-actions">
            <UiButton size="small" type="primary" loading={taskBusy.value} disabled={actionsLocked.value||dirty.value||!runsKnown.value||activeRun.value||!p.revision} onClick={()=>void control("run")}>{t("media.run_fields")}</UiButton>
            {p.revision>0&&<label class="ol-policy-file">{t("media.import_values")} <input type="file" accept=".csv,.json" disabled={actionsLocked.value||dirty.value} onChange={e=>void importValues((e.target as HTMLInputElement).files?.[0])}/></label>}
          </div>
          {runsKnown.value&&runs.value.map(run=><div key={run.id} class="ol-grade-rule"><div class="ol-library-actions">
            <strong>#{run.id}</strong><UiTag type={run.state==="completed"?"success":run.state==="failed"?"danger":"info"}>{run.state}</UiTag><span>{tr("processed")} {run.processed}</span><span>{tr("errors")} {run.errors}</span>
          </div>{run.error&&<UiAlert type="error" title={run.error} closable={false}/>}
            <div class="ol-library-actions"><UiButton size="small" disabled={taskBusy.value} onClick={()=>void changes(run.id,0)}>{t("media.review_changes")}</UiButton>
              <UiButton size="small" disabled={taskBusy.value} onClick={()=>void loadIssues(run.id)}>{t("media.review_issues")}</UiButton>
              {(run.state==="running"?["pause","cancel"]:run.state==="paused"?["resume","cancel"]:["completed","cancelled"].includes(run.state)?["rollback"]:[]).map(action=><UiButton size="small" key={action} disabled={taskBusy.value||busy.value} onClick={()=>void control(action,run.id)}>{t("media.run_"+action)}</UiButton>)}
            </div>
          </div>)}
          {runsKnown.value&&!runs.value.length&&<p class="ol-field-help">{tr("no_runs")}</p>}
          {issues.value&&<section class="ol-library-section"><h3>#{issues.value.runId} · {t("media.review_issues")}</h3>
            {!issues.value.rows.length&&<p class="ol-field-help">{t("media.no_issues")}</p>}
            {issues.value.rows.map(issue=><div key={issue.id} class="ol-grade-rule"><strong>#{issue.itemId} · {issue.key}</strong><div class="ol-policy-value-row"><span>{issue.original||"—"}</span><span>{issue.candidate||"—"}</span><UiTag type="warning">{issue.source} · {issue.message}</UiTag></div>
              {!issue.reviewed&&issue.message==="review"&&issueRunFinished.value&&<div class="ol-library-actions"><UiButton size="small" disabled={taskBusy.value} onClick={()=>void reviewIssue(issue,"accept")}>{t("media.issue_accept")}</UiButton><UiButton size="small" disabled={taskBusy.value} onClick={()=>void reviewIssue(issue,"keep")}>{t("media.issue_keep")}</UiButton></div>}
            </div>)}
          </section>}
          {review.value&&<section class="ol-library-section"><h3>#{review.value.id} · {t("media.review_changes")}</h3>
            {review.value.data.rows.map((row,i)=><div key={i} class="ol-policy-value-row"><strong>#{row.itemId} · {row.key}</strong><span>{row.before||"—"}</span><span>{row.after||"—"}</span></div>)}
            {!review.value.data.rows.length&&<p class="ol-field-help">{t("media.no_items")}</p>}
            <div class="ol-library-actions"><UiButton size="small" disabled={taskBusy.value||!review.value.offset} onClick={()=>review.value&&void changes(review.value.id,Math.max(0,review.value.offset-50))}>{tr("previous")}</UiButton><UiButton size="small" disabled={taskBusy.value||!review.value.data.more} onClick={()=>review.value&&void changes(review.value.id,review.value.offset+50)}>{tr("next")}</UiButton><UiButton size="small" onClick={()=>review.value=undefined}>{t("media.settings_close")}</UiButton></div>
          </section>}
        </UiCard>
      </>
    }
    return()=>{
      const p=profile.value,f=field.value
      const content=<div class="ol-policy-editor">
        <UiCard shadow="never" class="ol-policy-card">
          <div class="ol-library-toolbar"><div><h3>{props.name} · {t("media.profile")}</h3><p class="ol-field-help">{t("media.profile_help")} {t("media.source_info")}</p></div>
            <div class="ol-library-actions"><UiButton size="small" disabled={busy.value||taskBusy.value||choosing.value} onClick={()=>void load()}>{tr(pending.value?"verify_saved":"reload")}</UiButton><UiButton size="small" disabled={busy.value||taskBusy.value} onClick={()=>props.embedded?emit("close"):dialog.value?.close()}>{t("media.settings_close")}</UiButton></div></div>
          {error.value&&<UiAlert type={conflict.value||pending.value?"warning":"error"} title={error.value} closable={false}/>}
          {notice.value&&<UiAlert type="success" title={notice.value} closable={false}/>}
          {p&&<div class="ol-grade-values"><UiTag type="info">v{p.revision}</UiTag><UiTag type="info">{tr("fields")} {p.fields.length}/64</UiTag>
            <UiTag type={p.offline?"success":"warning"}>{tr(p.offline?"offline_on":"offline_off")}</UiTag>
            {dirty.value&&<UiTag type="warning">{tr("unsaved")}</UiTag>}{unverified.value&&<UiTag type="warning">{tr("unverified")}</UiTag>}</div>}
          {!p&&<p class="ol-field-help" role="status">{busy.value?t("global.loading"):tr("load_failed")}</p>}
          <div class="ol-policy-capabilities"><div><strong>{tr("stage_sources")}</strong><p>{tr("stage_sources_hint")}</p></div><div><strong>{tr("stage_extraction")}</strong><p>{tr("stage_extraction_hint")}</p></div><div><strong>{tr("stage_review")}</strong><p>{tr("stage_review_hint")}</p></div></div>
        </UiCard>
        {p&&<>
          <div class="ol-library-master-detail">
            <UiCard shadow="never" class="ol-policy-card">
              <div class="ol-library-list-heading"><h3>{tr("fields")}</h3><UiButton size="small" type="primary" disabled={editLocked.value||p.fields.length>=64} onClick={addField}><UiIcon><Plus/></UiIcon>{t("media.add_field")}</UiButton></div>
              <UiInput aria-label={tr("field_search")} placeholder={tr("field_search")} modelValue={search.value} onUpdate:modelValue={v=>search.value=v}/>
              <div class="ol-policy-field-list">
                {filteredFields.value.map(({field:row,index})=><button type="button" key={index} class={["ol-library-select","ol-policy-field-row",fieldIndex.value===index?"is-selected":""]} aria-pressed={fieldIndex.value===index} disabled={editLocked.value} onClick={()=>fieldIndex.value=index}>
                  <strong>{row.label||row.key||tr("new_field")} <span class="ol-field-help">{row.key}</span></strong><span class="ol-grade-values"><UiTag size="small">{row.type}</UiTag><UiTag size="small">{row.source}</UiTag>{!row.enabled&&<UiTag size="small" type="warning">{t("media.field_disabled")}</UiTag>}</span>
                </button>)}
                {!filteredFields.value.length&&<p class="ol-field-help">{tr("no_fields")}</p>}
              </div>
              <section class="ol-library-section">
                <UiForm labelPosition="top"><UiFormField label={t("media.template_choose")}><UiSelect aria-label={t("media.template_choose")} modelValue="" disabled={editLocked.value} placeholder={t("media.template_choose")} onUpdate:modelValue={(v:string)=>void applyTemplate(v)}>
                  {LIBRARY_TEMPLATE_IDS.map(id=><UiSelectOption key={id} value={id} label={templateName(id)}/>)}
                </UiSelect></UiFormField></UiForm>
                <div class="ol-library-actions"><UiButton size="small" disabled={editLocked.value} onClick={exportProfile}>{t("media.export_rules")}</UiButton><label class="ol-policy-file">{t("media.import_rules")} <input type="file" accept=".json" disabled={editLocked.value} onChange={e=>void importProfile((e.target as HTMLInputElement).files?.[0])}/></label></div>
              </section>
              {checkBox(t("media.offline"),p.offline,v=>p.offline=v)}
              <p class="ol-field-help">{tr("offline_hint")}</p>
            </UiCard>
            <UiCard shadow="never" class="ol-policy-card">
              <div class="ol-library-section-heading"><h3>{tr("configure_field")}</h3>
                {f&&<UiButton size="small" variant="destructive" plain aria-label={t("media.field_remove")} disabled={editLocked.value} onClick={()=>removeField(fieldIndex.value)}><UiIcon><Delete/></UiIcon></UiButton>}
              </div>
              {f?fieldEditor(f):<p class="ol-field-help">{tr("no_fields")}</p>}
            </UiCard>
          </div>
          {preferences(p)}
          {historyAndPreview(p)}
        </>}
      </div>
      return props.embedded?content:<dialog ref={dialog} class="ol-policy-native-dialog" onClose={()=>emit("close")}>{content}</dialog>
    }
  },
})

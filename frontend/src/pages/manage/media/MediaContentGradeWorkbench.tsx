import { computed, defineComponent, onBeforeUnmount, onMounted, ref } from "vue"
import { onBeforeRouteLeave, useRoute } from "vue-router"
import { UiAlert, UiButton, UiCard, UiForm, UiFormField, UiIcon, UiInput, UiSelect, UiSelectOption, UiTag, confirm as confirmDiscard } from "~/ui"
import { Edit, Refresh } from "~/ui/icons"
import { mediaListLibraries, type MediaLibrary } from "~/api/media"
import { mediaContentGradeStatus, mediaContentGradeFiles, mediaPreviewContentGrade, mediaConfirmContentGrade,
  type GradeStatus, type GradeFilePage, type GradePreview, type GradeScope, type GradeDraftRule,
  type GradeCommand, type GradeValues, type GradeConfirmation, type ContentGrade, type ContentVisibility, type ContentReview } from "~/api/media/contentGrade"
import { requestKey } from "~/api/media/workflow"
import { t } from "~/i18n"
import MediaContentProjectionPanel from "./MediaContentProjectionPanel"
import { knownRejected, isGradeDraft, validRelativeGrade } from "./gradeWorkbenchState"
import "./mediaManagement.scss"

export default defineComponent({
  name:"MediaContentGradeWorkbench",
  setup() {
    const route=useRoute(), libraries=ref<MediaLibrary[]>([]), libraryId=ref<number>()
    const status=ref<GradeStatus>(), scope=ref<GradeScope>("library"), rootId=ref(0)
    const relative=ref(""), selectedFile=ref<{fileId:number;path:string}>(), search=ref(""), files=ref<GradeFilePage>()
    const category=ref(""), grade=ref("inherit"), visibility=ref("inherit"), review=ref("inherit")
    const preview=ref<GradePreview>(), removing=ref(false), busy=ref(false), error=ref(""), saved=ref<GradeConfirmation>()
    const uncertain=ref(false), choosing=ref(false), projectionLocked=ref(false), formRevision=ref<number>(), loadedRuleKey=ref<string>()
    const formKey=()=>JSON.stringify([scope.value,rootId.value,relative.value,selectedFile.value?.fileId??null,category.value,grade.value,visibility.value,review.value])
    const baseline=ref(formKey())
    const dirty=computed(()=>formKey()!==baseline.value)
    const conflict=computed(()=>status.value!=null&&formRevision.value!==undefined&&formRevision.value!==status.value.revision)
    const locked=computed(()=>busy.value||choosing.value||uncertain.value||projectionLocked.value)
    const selectedLibrary=computed(()=>libraries.value.find(l=>l.id===libraryId.value))
    const selectedRoot=computed(()=>status.value?.roots.find(root=>root.draftId===(scope.value==="library"?0:rootId.value)))
    let controller:AbortController|undefined, requestId="", previewTime=0
    const tr=(key:string)=>t("media.manage.grade_"+key)
    onBeforeUnmount(()=>controller?.abort())

    function clearPreview(){preview.value=undefined;requestId="";removing.value=false;uncertain.value=false;previewTime=0}
    function clearScope(){loadedRuleKey.value=undefined;rootId.value=0;relative.value="";selectedFile.value=undefined;files.value=undefined;search.value="";clearPreview()}
    function clearForm(){
      scope.value="library";clearScope();category.value="";grade.value="inherit";visibility.value="inherit";review.value="inherit"
      formRevision.value=status.value?.revision;baseline.value=formKey()
    }
    async function allowDiscard(){
      if(busy.value||choosing.value||projectionLocked.value||uncertain.value)return false
      if(!dirty.value&&!preview.value)return true
      choosing.value=true
      try{return await confirmDiscard({title:tr("discard_title"),description:tr("discard_hint"),confirmText:tr("discard"),cancelText:t("media.cancel")})}
      finally{choosing.value=false}
    }
    onBeforeRouteLeave(async()=>{
      if(busy.value||choosing.value)return false
      if(uncertain.value||projectionLocked.value)return await confirmDiscard({title:tr("leave_unknown"),description:tr("leave_unknown_hint"),confirmText:tr("discard"),cancelText:t("media.cancel")})
      return allowDiscard()
    })
    async function run(action:(signal:AbortSignal)=>Promise<void>){
      if(busy.value)return
      const ctl=new AbortController();controller=ctl;busy.value=true;error.value=""
      try{await action(ctl.signal)}
      catch{if(!ctl.signal.aborted)error.value=tr("failed")}
      finally{if(controller===ctl){controller=undefined;busy.value=false}}
    }
    async function readStatus(id:number,signal:AbortSignal){
      status.value=undefined;files.value=undefined
      const r=await mediaContentGradeStatus(id,signal)
      if(signal.aborted||libraryId.value!==id)return false
      const data=r.data
      if(r.code!==200||!data||!isGradeDraft(data)||data.libraryId!==id||!Number.isSafeInteger(data.revision)||
        data.revision<0||!Array.isArray(data.roots)||!Array.isArray(data.rules)){
        error.value=r.message||tr("read_failed");return false
      }
      status.value=data
      if(formRevision.value===undefined){formRevision.value=data.revision;baseline.value=formKey()}
      return true
    }
    function reload(){
      if(locked.value)return
      return run(async signal=>{
        clearPreview();status.value=undefined;files.value=undefined
        const r=await mediaListLibraries()
        if(signal.aborted)return
        if(r.code!==200||!Array.isArray(r.data)){error.value=r.message||tr("read_failed");return}
        libraries.value=r.data
        if(!libraryId.value&&r.data.some(l=>l.id===Number(route.query.library)))libraryId.value=Number(route.query.library)
        if(libraryId.value&&!r.data.some(l=>l.id===libraryId.value)){libraryId.value=undefined;saved.value=undefined;clearForm()}
        if(libraryId.value)await readStatus(libraryId.value,signal)
      })
    }
    onMounted(reload)
    async function selectLibrary(id:number){
      if(id===libraryId.value||!(await allowDiscard()))return
      libraryId.value=id;status.value=undefined;saved.value=undefined;clearForm()
      return run(signal=>readStatus(id,signal).then(()=>undefined))
    }
    function resetForm(){if(!locked.value){clearForm();error.value=""}}
    function setScope(value:GradeScope){if(locked.value)return;scope.value=value;clearScope()}
    function setRoot(value:number){if(locked.value)return;loadedRuleKey.value=undefined;rootId.value=value;relative.value="";selectedFile.value=undefined;files.value=undefined;search.value="";clearPreview()}
    async function editRule(rule:GradeDraftRule){
      if(!status.value||!(await allowDiscard()))return
      clearPreview();loadedRuleKey.value=rule.ruleKey;scope.value=rule.scope;rootId.value=rule.rootDraftId;relative.value=rule.scope==="directory"?rule.relativePath??"":""
      selectedFile.value=rule.scope==="file"&&rule.fileId&&!rule.needsReview?{fileId:rule.fileId,path:rule.relativePath??""}:undefined
      category.value=rule.category??"";grade.value=rule.grade??"inherit";visibility.value=rule.visibility??"inherit";review.value=rule.review??"inherit"
      files.value=undefined;search.value="";formRevision.value=status.value.revision;baseline.value=formKey()
    }
    function findFiles(page=1){
      if(locked.value||!libraryId.value||scope.value!=="file"||!selectedRoot.value)return
      const id=libraryId.value,root=rootId.value,q=search.value
      return run(async signal=>{
        files.value=undefined
        const res=await mediaContentGradeFiles(id,root,page,q,signal)
        if(signal.aborted||libraryId.value!==id||rootId.value!==root||search.value!==q)return
        if(res.code===200&&res.data&&isGradeDraft(res.data)&&res.data.page===page&&Array.isArray(res.data.content))files.value=res.data
        else{selectedFile.value=undefined;clearPreview();error.value=res.message||tr("read_failed")}
      })
    }
    const targetReady=computed(()=>!!status.value&&!status.value.stale&&!conflict.value&&!!selectedRoot.value&&
      (scope.value!=="library"||!status.value.incomplete)&&(scope.value!=="file"||!!selectedFile.value)&&
      (scope.value!=="directory"||validRelativeGrade(relative.value))&&(!matching.value||matching.value.ruleKey===loadedRuleKey.value))
    const validCategory=computed(()=>category.value.trim().length<=64&&!/[\x00-\x1f\x7f-\x9f]/.test(category.value))
    const hasValues=computed(()=>validCategory.value&&(!!category.value.trim()||grade.value!=="inherit"||visibility.value!=="inherit"||review.value!=="inherit"))
    const matching=computed(()=>status.value?.rules.find(r=>r.scope===scope.value&&r.rootDraftId===(scope.value==="library"?0:rootId.value)&&
      (scope.value==="library"||scope.value==="directory"&&(r.relativePath??"")===relative.value||scope.value==="file"&&r.fileId===selectedFile.value?.fileId)))
    const command=(remove:boolean):GradeCommand=>({
      expectedRevision:status.value!.revision,scope:scope.value,rootDraftId:scope.value==="library"?0:rootId.value,
      ...(scope.value==="directory"?{relativePath:relative.value}:scope.value==="file"?{fileId:selectedFile.value!.fileId}:{}),
      ...(remove?{remove:true}:{category:category.value.trim()||null,grade:grade.value==="inherit"?null:grade.value as ContentGrade,
        visibility:visibility.value==="inherit"?null:visibility.value as ContentVisibility,review:review.value==="inherit"?null:review.value as ContentReview})
    })
    function prepare(remove=false){
      if(locked.value||!libraryId.value||!targetReady.value||remove&&!matching.value||!remove&&!hasValues.value)return
      const id=libraryId.value,cmd=command(remove)
      return run(async signal=>{
        clearPreview()
        const res=await mediaPreviewContentGrade(id,cmd,signal)
        if(signal.aborted||libraryId.value!==id)return
        const p=res.data
        if(res.code===200&&p&&isGradeDraft(p)&&p.libraryId===id&&p.revision===cmd.expectedRevision&&p.previewId&&Array.isArray(p.samples)){
          preview.value=p;removing.value=remove;requestId=requestKey();previewTime=Date.now()
        }else{error.value=res.message||tr("failed")}
      })
    }
    async function abandonUnknown(){
      if(!uncertain.value||busy.value||choosing.value||!libraryId.value)return
      choosing.value=true
      let approved=false
      try{approved=await confirmDiscard({title:tr("leave_unknown"),description:tr("abandon_hint"),confirmText:tr("abandon"),cancelText:t("media.cancel")})}finally{choosing.value=false}
      if(!approved)return
      clearPreview();await run(async signal=>{await readStatus(libraryId.value!,signal);error.value=tr("abandoned")})
    }
    function confirm(){
      const p=preview.value,id=libraryId.value
      if(!p||!id||busy.value||projectionLocked.value||choosing.value||(!uncertain.value&&!targetReady.value))return
      if(!uncertain.value&&Date.now()-previewTime>=300000){clearPreview();error.value=tr("expired");return}
      return run(async signal=>{
        let response
        try{response=await mediaConfirmContentGrade(id,p.previewId,requestId,signal)}
        catch{if(!signal.aborted){uncertain.value=true;error.value=tr("unknown_result")}return}
        if(signal.aborted||libraryId.value!==id)return
        const receipt=response.data
        if(response.code===200&&receipt&&isGradeDraft(receipt)&&receipt.libraryId===id&&receipt.revision===p.revision+1&&receipt.changedFiles===p.changedFiles){
          const wasRemove=removing.value;clearPreview();saved.value=receipt
          formRevision.value=receipt.revision;baseline.value=formKey()
          const read=await readStatus(id,signal)
          if(read&&wasRemove)clearForm()
          else if(read&&status.value?.revision===receipt.revision)loadedRuleKey.value=matching.value?.ruleKey
          else if(!read)error.value=tr("saved_read_failed")
        }else if(!uncertain.value&&knownRejected(response.code)){
          clearPreview();const message=response.message||tr("failed");await readStatus(id,signal);error.value=message
        }else{uncertain.value=true;error.value=tr("unknown_result")}
      })
    }
    const field=(name:string,value:string,options:string[],change:(v:string)=>void)=><UiFormField label={tr(name)}>
      <UiSelect aria-label={tr(name)} modelValue={value} disabled={locked.value} onUpdate:modelValue={(v:string)=>{if(!locked.value){change(v);clearPreview()}}}>
        {options.map(option=><UiSelectOption key={option} value={option} label={tr(option)}/>)}
      </UiSelect>
    </UiFormField>
    function values(v:GradeValues){
      return <div class="ol-grade-values">
        {v.category&&<UiTag size="small">{v.category}</UiTag>}
        <UiTag size="small" type={v.grade==="restricted"?"warning":"info"}>{tr(v.grade)}</UiTag>
        <UiTag size="small" type="info">{tr(v.visibility)}</UiTag>
        <UiTag size="small" type={v.review==="rejected"?"danger":v.review==="pending"?"warning":"info"}>{tr(v.review)}</UiTag>
        {v.needsReview&&<UiTag size="small" type="warning">{tr("needs_review")}</UiTag>}
      </div>
    }
    return()=> <div class="ol-media-management ol-library-workbench ol-grade-workbench">
      <header class="ol-library-toolbar"><div><h2 class="ol-manage-h2">{tr("title")}</h2><p class="ol-field-help">{tr("description")}</p></div>
        <UiButton aria-label={t("global.refresh")} size="small" loading={busy.value} disabled={locked.value} onClick={reload}><UiIcon><Refresh/></UiIcon>{t("global.refresh")}</UiButton></header>
      <UiAlert type="warning" title={tr("draft_warning")} closable={false}/>
      <UiCard shadow="never" class="ol-grade-card">
        <div class="ol-grade-toolbar">
          <UiForm labelPosition="top"><UiFormField label={t("media.workbench.target")}>
            <UiSelect aria-label={t("media.workbench.target")} modelValue={libraryId.value} disabled={locked.value} placeholder={t("media.workbench.choose_library")} onUpdate:modelValue={(v:number)=>void selectLibrary(v)}>
              {libraries.value.map(l=><UiSelectOption key={l.id} value={l.id} label={l.name}/>)}
            </UiSelect>
          </UiFormField></UiForm>
          {selectedLibrary.value&&<span class="ol-grade-source ol-mono">{selectedLibrary.value.path}</span>}
          {status.value&&<div class="ol-grade-values">
            <UiTag type="warning">{tr("draft")}</UiTag><UiTag type="info">{tr("revision")} {status.value.revision}</UiTag>
            <UiTag type="info">{tr("verified_roots")} {status.value.roots.length}</UiTag><UiTag type="info">{tr("rules")} {status.value.rules.length}</UiTag>
            {status.value.incomplete&&<UiTag type="warning">{tr("incomplete")}</UiTag>}
            {status.value.stale&&<UiTag type="danger">{tr("stale")}</UiTag>}
            {status.value.hasUnverifiedRules&&<UiTag type="warning">{tr("hidden")}</UiTag>}
          </div>}
        </div>
        {error.value&&<UiAlert type={uncertain.value||saved.value&&!status.value?"warning":"error"} title={error.value} closable={false}/>}
        {saved.value&&<UiAlert type="success" title={tr("saved")+" "+tr("revision")+" "+saved.value.revision+" · "+tr("changed")+" "+saved.value.changedFiles} closable={false}/>}
        {!status.value&&selectedLibrary.value&&<p role="status" class="ol-field-help">{busy.value?tr("loading"):tr("read_failed")}</p>}
        {!selectedLibrary.value&&!busy.value&&<p class="ol-field-help">{t("media.workbench.choose_library")}</p>}
      </UiCard>
      {status.value&&<>
        <div class="ol-library-master-detail">
          <UiCard shadow="never" class="ol-grade-card">
            <div class="ol-library-list-heading"><h3>{tr("rules")}</h3><UiTag size="small" type="info">{status.value.rules.length}</UiTag></div>
            {!status.value.rules.length&&<p class="ol-field-help">{tr("empty")}</p>}
            {status.value.rules.map(rule=><div key={rule.ruleKey} class={["ol-grade-rule",loadedRuleKey.value===rule.ruleKey?"is-selected":""]}>
              <div class="ol-grade-rule-head"><UiTag type="info">{tr(rule.scope)}</UiTag>
                <span class="ol-mono">{rule.relativePath||status.value?.roots.find(r=>r.draftId===rule.rootDraftId)?.path||"/"}</span>
                <UiButton size="small" aria-label={tr("edit")+" "+(rule.relativePath??tr(rule.scope))} disabled={locked.value} onClick={()=>void editRule(rule)}><UiIcon><Edit/></UiIcon>{tr("edit")}</UiButton></div>
              <div class="ol-grade-values">
                {rule.category&&<UiTag size="small">{rule.category}</UiTag>}
                {rule.grade&&<UiTag size="small" type="info">{tr(rule.grade)}</UiTag>}
                {rule.visibility&&<UiTag size="small" type="info">{tr(rule.visibility)}</UiTag>}
                {rule.review&&<UiTag size="small" type="info">{tr(rule.review)}</UiTag>}
                {rule.needsReview&&<UiTag type="warning">{tr("needs_review")}</UiTag>}
              </div>
            </div>)}
          </UiCard>
          <UiCard shadow="never" class="ol-grade-card ol-grade-inspector">
            <div class="ol-library-detail-heading"><h3>{tr("configure")}</h3>{dirty.value&&<UiTag type="warning">{tr("unsaved")}</UiTag>}</div>
            {conflict.value&&<UiAlert type="warning" title={tr("revision_conflict")} closable={false}/>}
            {matching.value&&matching.value.ruleKey!==loadedRuleKey.value&&<section class="ol-library-section"><UiAlert type="info" title={tr("existing_rule")} closable={false}/><UiButton size="small" disabled={locked.value} onClick={()=>void editRule(matching.value!)}>{tr("load_existing")}</UiButton></section>}
            {scope.value==="library"&&status.value.incomplete&&<UiAlert type="warning" title={tr("incomplete")} closable={false}/>}
            <UiForm labelPosition="top">
              {field("scope",scope.value,["library","directory","file"],v=>setScope(v as GradeScope))}
              {scope.value!=="library"&&<UiFormField label={tr("root")}><UiSelect aria-label={tr("root")} modelValue={rootId.value} disabled={locked.value} onUpdate:modelValue={(v:number)=>setRoot(v)}>
                {status.value.roots.map(r=><UiSelectOption key={r.draftId} value={r.draftId} label={r.path}/>)}
              </UiSelect></UiFormField>}
              {scope.value==="directory"&&<UiFormField label={tr("relative")}><UiInput aria-label={tr("relative")} modelValue={relative.value} disabled={locked.value} placeholder="series/season" onUpdate:modelValue={v=>{if(!locked.value){if(relative.value!==v)loadedRuleKey.value=undefined;relative.value=v;clearPreview()}}}/></UiFormField>}
              {scope.value==="directory"&&!validRelativeGrade(relative.value)&&<span class="ol-field-help">{tr("invalid_relative")}</span>}
              {scope.value==="file"&&<>
                <UiFormField label={tr("file_search")}><UiInput aria-label={tr("file_search")} modelValue={search.value} maxlength={256} disabled={locked.value} onUpdate:modelValue={v=>{if(!locked.value){search.value=v;files.value=undefined;selectedFile.value=undefined;loadedRuleKey.value=undefined;clearPreview()}}}/></UiFormField>
                <div class="ol-library-actions"><UiButton size="small" disabled={locked.value||!selectedRoot.value} onClick={()=>findFiles()}>{tr("find")}</UiButton></div>
                {selectedFile.value&&<div class="ol-grade-file-selection"><UiTag type="success">{tr("file")}</UiTag><span class="ol-mono">{selectedFile.value.path}</span></div>}
                {files.value&&<div class="ol-grade-file-list">
                  {files.value.content.map(f=><button type="button" class={["ol-library-select","ol-grade-file",selectedFile.value?.fileId===f.fileId?"is-selected":""]}
                    key={f.fileId} aria-pressed={selectedFile.value?.fileId===f.fileId} disabled={locked.value}
                    onClick={()=>{if(selectedFile.value?.fileId!==f.fileId)loadedRuleKey.value=undefined;selectedFile.value={fileId:f.fileId,path:f.path};clearPreview()}}>{f.relativePath}</button>)}
                  {!files.value.content.length&&<p class="ol-field-help">{tr("no_files")}</p>}
                  <div class="ol-library-actions">
                    <UiButton size="small" disabled={locked.value||files.value.page===1} onClick={()=>findFiles(files.value!.page-1)}>{tr("previous")}</UiButton>
                    <span>{files.value.page} / {Math.max(1,Math.ceil(files.value.total/files.value.perPage))}</span>
                    <UiButton size="small" disabled={locked.value||files.value.page*files.value.perPage>=files.value.total} onClick={()=>findFiles(files.value!.page+1)}>{tr("next")}</UiButton>
                  </div>
                </div>}
              </>}
              <UiFormField label={tr("category")}><UiInput aria-label={tr("category")} modelValue={category.value} disabled={locked.value} maxlength={64} placeholder={tr("inherit")} onUpdate:modelValue={v=>{if(!locked.value){category.value=v;clearPreview()}}}/></UiFormField>
              {field("grade",grade.value,["inherit","ungraded","ordinary","restricted"],v=>grade.value=v)}
              {field("visibility",visibility.value,["inherit","private","public"],v=>visibility.value=v)}
              {field("review",review.value,["inherit","pending","approved","rejected"],v=>review.value=v)}
            </UiForm>
            <div class="ol-library-actions">
              <UiButton size="small" disabled={locked.value||(!dirty.value&&!conflict.value&&!preview.value&&!loadedRuleKey.value)} onClick={resetForm}>{tr("reset")}</UiButton>
              <UiButton size="small" disabled={locked.value||!targetReady.value||!matching.value} onClick={()=>prepare(true)}>{tr("remove")}</UiButton>
              <UiButton type="primary" size="small" loading={busy.value} disabled={locked.value||!targetReady.value||!hasValues.value} onClick={()=>prepare()}>{tr("preview")}</UiButton>
            </div>
          </UiCard>
        </div>
        {preview.value&&<UiCard shadow="never" class="ol-grade-card ol-grade-preview" aria-label={tr("preview")}>
          <h3>{tr(removing.value?"remove_preview":"preview")}</h3>
          <div class="ol-grade-values">
            <UiTag type="info">{tr("revision")} {preview.value.revision}</UiTag><UiTag type="info">{tr("indexed")} {preview.value.indexedFiles}</UiTag>
            <UiTag type="warning">{tr("changed")} {preview.value.changedFiles}</UiTag><UiTag type="info">{tr("historical")} {preview.value.historicalFiles}</UiTag>
          </div>
          <p class="ol-field-help">{tr("public_candidates")} {preview.value.proposedPublicCandidates}</p>
          <p class="ol-field-help">{tr("sample_hint")} {tr("preview_lifetime")}</p>
          {preview.value.samples.map(s=><div key={s.fileId} class="ol-grade-diff">
            <span class="ol-mono ol-grade-diff-path">{s.path}</span>
            <div><strong>{tr("before")}</strong>{values(s.before)}</div>
            <div><strong>{tr("after")}</strong>{values(s.after)}</div>
          </div>)}
          {uncertain.value&&<UiAlert type="warning" title={tr("unknown_result")} closable={false}/>}
          <div class="ol-media-management-actions">
            {uncertain.value?<UiButton size="small" disabled={busy.value||choosing.value} onClick={()=>void abandonUnknown()}>{tr("abandon")}</UiButton>:<UiButton size="small" disabled={locked.value} onClick={clearPreview}>{tr("cancel")}</UiButton>}
            <UiButton type="primary" size="small" loading={busy.value} disabled={busy.value||choosing.value||projectionLocked.value||!uncertain.value&&!targetReady.value} onClick={confirm}>{tr(uncertain.value?"retry_same":"confirm")}</UiButton>
          </div>
        </UiCard>}
        <MediaContentProjectionPanel key={libraryId.value} libraryId={libraryId.value!} revision={status.value.revision}
          unavailable={status.value.stale||status.value.incomplete||conflict.value} externalBusy={busy.value||choosing.value||uncertain.value||!!preview.value}
          onLockChange={(v:boolean)=>projectionLocked.value=v}/>
      </>}
    </div>
  },
})

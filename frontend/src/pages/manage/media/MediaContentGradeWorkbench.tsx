import { computed, defineComponent, onBeforeUnmount, onMounted, ref } from "vue"
import { useRoute } from "vue-router"
import { UiAlert, UiButton, UiCard, UiFormField, UiInput, UiSelect, UiSelectOption, UiTag } from "~/ui"
import { mediaListLibraries, type MediaLibrary } from "~/api/media"
import { mediaContentGradeStatus, mediaContentGradeFiles, mediaPreviewContentGrade, mediaConfirmContentGrade,
  type GradeStatus, type GradeFilePage, type GradePreview, type GradeScope, type GradeDraftRule,
  type GradeCommand, type GradeValues, type ContentGrade, type ContentVisibility, type ContentReview } from "~/api/media/contentGrade"
import { requestKey } from "~/api/media/workflow"
import { t } from "~/i18n"
import MediaContentProjectionPanel from "./MediaContentProjectionPanel"
import "./mediaManagement.scss"

export default defineComponent({
  name:"MediaContentGradeWorkbench",
  setup() {
    const route=useRoute(), libraries=ref<MediaLibrary[]>([]), libraryId=ref<number>()
    const status=ref<GradeStatus>(), scope=ref<GradeScope>("library"), rootId=ref(0)
    const relative=ref(""), selectedFile=ref<{fileId:number;path:string}>(), search=ref(""), files=ref<GradeFilePage>()
    const category=ref(""), grade=ref("inherit"), visibility=ref("inherit"), review=ref("inherit")
    const preview=ref<GradePreview>(), removing=ref(false), busy=ref(false), error=ref(""), saved=ref(false)
    const selectedLibrary=computed(()=>libraries.value.find(l=>l.id===libraryId.value))
    let controller: AbortController|undefined, requestId=""
    const tr=(key:string)=>t("media.manage.grade_"+key)
    onBeforeUnmount(()=>controller?.abort())
    function clearPreview(){preview.value=undefined;requestId="";removing.value=false;saved.value=false}
    function clearScope(){rootId.value=0;relative.value="";selectedFile.value=undefined;files.value=undefined;search.value="";clearPreview()}
    function clearForm(){scope.value="library";clearScope();category.value="";grade.value="inherit";visibility.value="inherit";review.value="inherit"}
    async function run(action:(signal:AbortSignal)=>Promise<void>){
      if(busy.value)return
      const ctl=new AbortController();controller=ctl;busy.value=true;error.value=""
      try{await action(ctl.signal)}
      catch{if(!ctl.signal.aborted)error.value=tr("failed")}
      finally{if(controller===ctl){controller=undefined;busy.value=false}}
    }
    async function readStatus(id:number,signal:AbortSignal){
      const r=await mediaContentGradeStatus(id,signal)
      if(signal.aborted||libraryId.value!==id)return
      if(r.code===200&&r.data){status.value=r.data;if(!r.data.roots.some(root=>root.draftId===rootId.value))rootId.value=r.data.roots[0]?.draftId??0}
      else error.value=r.message||tr("failed")
    }
    function reload(){return run(async signal=>{
      clearPreview();files.value=undefined
      const r=await mediaListLibraries()
      if(signal.aborted)return
      if(r.code!==200||!r.data){error.value=r.message||tr("failed");return}
      libraries.value=r.data
      if(!libraryId.value&&r.data.some(l=>l.id===Number(route.query.library)))libraryId.value=Number(route.query.library)
      if(libraryId.value&&!r.data.some(l=>l.id===libraryId.value)){libraryId.value=undefined;status.value=undefined}
      if(libraryId.value)await readStatus(libraryId.value,signal)
    })}
    onMounted(reload)
    function selectLibrary(id:number){
      if(busy.value)return
      libraryId.value=id;status.value=undefined;clearForm()
      return run(signal=>readStatus(id,signal))
    }
    function setScope(value:GradeScope){scope.value=value;clearScope()}
    function setRoot(value:number){rootId.value=value;relative.value="";selectedFile.value=undefined;files.value=undefined;search.value="";clearPreview()}
    function editRule(rule:GradeDraftRule){
      if(busy.value)return
      clearPreview();scope.value=rule.scope;rootId.value=rule.rootDraftId;relative.value=rule.scope==="directory"?rule.relativePath??"":""
      selectedFile.value=rule.fileId?{fileId:rule.fileId,path:rule.relativePath??""}:undefined
      category.value=rule.category??"";grade.value=rule.grade??"inherit";visibility.value=rule.visibility??"inherit";review.value=rule.review??"inherit"
      files.value=undefined;search.value=""
    }
    function findFiles(page=1){
      if(!libraryId.value||scope.value!=="file")return
      const id=libraryId.value,root=rootId.value
      return run(async signal=>{
        const res=await mediaContentGradeFiles(id,root,page,search.value,signal)
        if(signal.aborted||libraryId.value!==id||rootId.value!==root)return
        if(res.code===200&&res.data)files.value=res.data
        else {files.value=undefined;error.value=res.message||tr("failed")}
      })
    }
    const targetReady=computed(()=>!!status.value&&!status.value.stale&&status.value.roots.some(r=>r.draftId===rootId.value)&&
      (scope.value!=="library"||!status.value.incomplete)&&(scope.value!=="file"||!!selectedFile.value))
    const hasValues=computed(()=>!!category.value.trim()||grade.value!=="inherit"||visibility.value!=="inherit"||review.value!=="inherit")
    const matching=computed(()=>status.value?.rules.find(r=>r.scope===scope.value&&r.rootDraftId===rootId.value&&
      (scope.value==="library"||scope.value==="directory"&&r.relativePath===relative.value||scope.value==="file"&&r.fileId===selectedFile.value?.fileId)))
    const command=(remove:boolean):GradeCommand=>({
      expectedRevision:status.value!.revision,scope:scope.value,rootDraftId:scope.value==="library"?0:rootId.value,
      ...(scope.value==="directory"?{relativePath:relative.value}:scope.value==="file"?{fileId:selectedFile.value!.fileId}:{}),
      ...(remove?{remove:true}:{category:category.value.trim()||null,grade:grade.value==="inherit"?null:grade.value as ContentGrade,
        visibility:visibility.value==="inherit"?null:visibility.value as ContentVisibility,
        review:review.value==="inherit"?null:review.value as ContentReview})
    })
    function prepare(remove=false){
      if(!libraryId.value||!targetReady.value||remove&&!matching.value||!remove&&!hasValues.value)return
      const id=libraryId.value
      return run(async signal=>{
        const res=await mediaPreviewContentGrade(id,command(remove),signal)
        if(signal.aborted||libraryId.value!==id)return
        if(res.code===200&&res.data&&res.data.isDraft&&!res.data.enforced){preview.value=res.data;removing.value=remove;requestId=requestKey()}
        else error.value=res.message||tr("failed")
      })
    }
    function confirm(){
      const current=preview.value,id=libraryId.value
      if(!current||!id)return
      return run(async signal=>{
        const res=await mediaConfirmContentGrade(id,current.previewId,requestId,signal)
        if(signal.aborted||libraryId.value!==id)return
        clearPreview()
        if(res.code===200&&res.data&&res.data.isDraft&&!res.data.enforced){saved.value=true;await readStatus(id,signal)}
        else {error.value=res.message||tr("failed");await readStatus(id,signal)}
      })
    }
    const field=(name:string,value:string,options:string[],change:(v:string)=>void)=><UiFormField label={tr(name)}>
      <UiSelect modelValue={value} disabled={busy.value} onUpdate:modelValue={(v:string)=>{change(v);clearPreview()}}>
        {options.map(option=><UiSelectOption key={option} value={option} label={tr(option)}/>)}
      </UiSelect>
    </UiFormField>
    function values(v:GradeValues){return <span class="ol-field-help" style={{overflowWrap:"anywhere"}}>
      {v.category? v.category+" · ":""}{tr(v.grade)} · {tr(v.visibility)} · {tr(v.review)}
      {v.needsReview?" · "+tr("needs_review"):""}
    </span>}
    return ()=> <div class="ol-media-management">
      <header class="ol-media-management-heading"><div><h2>{tr("title")}</h2><p>{tr("description")}</p></div>
        <UiButton size="small" disabled={busy.value} onClick={reload}>{t("global.refresh")}</UiButton></header>
      <UiAlert type="warning" title={tr("draft_warning")} closable={false}/>
      <UiCard shadow="never">
        <UiFormField label={t("media.workbench.target")}>
          <UiSelect modelValue={libraryId.value} disabled={busy.value} placeholder={t("media.workbench.choose_library")} onUpdate:modelValue={(v:number)=>selectLibrary(v)}>
            {libraries.value.map(l=><UiSelectOption key={l.id} value={l.id} label={l.name}/>)}
          </UiSelect>
        </UiFormField>
        {selectedLibrary.value&&<span class="ol-field-help">{selectedLibrary.value.name} · {selectedLibrary.value.path}</span>}
        {error.value&&<UiAlert type="error" title={error.value} closable={false}/>}
        {saved.value&&<UiAlert type="success" title={tr("saved")} closable={false}/>}
      </UiCard>
      {status.value&&<>
        <div style={{display:"flex",gap:"8px",alignItems:"center",flexWrap:"wrap"}}>
          <UiTag type="warning">{tr("draft")}</UiTag><span>{tr("revision")} {status.value.revision}</span>
          {status.value.incomplete&&<UiTag type="warning">{tr("incomplete")}</UiTag>}
          {status.value.stale&&<UiTag type="danger">{tr("stale")}</UiTag>}
          {status.value.hasUnverifiedRules&&<UiTag type="warning">{tr("hidden")}</UiTag>}
        </div>
        <MediaContentProjectionPanel key={libraryId.value} libraryId={libraryId.value!} revision={status.value.revision}
          unavailable={status.value.stale||status.value.incomplete} externalBusy={busy.value}/>
        <div class="ol-media-management-grid">
          <UiCard shadow="never" style={{minWidth:0}}>
            <h3>{tr("rules")}</h3>
            {!status.value.rules.length&&<p class="ol-field-help">{tr("empty")}</p>}
            {status.value.rules.map(rule=><div key={rule.ruleKey} style={{display:"grid",gap:"5px",padding:"8px 0",borderBottom:"1px solid var(--ol-border)",overflowWrap:"anywhere"}}>
              <div style={{display:"flex",gap:"6px",alignItems:"center",flexWrap:"wrap"}}>
                <UiTag type="info">{tr(rule.scope)}</UiTag>
                <span class="ol-mono" style={{flex:1,minWidth:0,overflowWrap:"anywhere"}}>{rule.relativePath||status.value?.roots.find(r=>r.draftId===rule.rootDraftId)?.path||"/"}</span>
                <UiButton size="small" disabled={busy.value} onClick={()=>editRule(rule)}>{tr("edit")}</UiButton>
              </div>
              <span class="ol-field-help">{[rule.category,rule.grade?tr(rule.grade):null,rule.visibility?tr(rule.visibility):null,rule.review?tr(rule.review):null].filter(Boolean).join(" · ")}</span>
              {rule.needsReview&&<UiTag type="warning">{tr("needs_review")}</UiTag>}
            </div>)}
            {preview.value&&<div aria-label={tr("preview")} style={{display:"grid",gap:"6px",paddingTop:"12px"}}>
              <h3>{tr(removing.value?"remove_preview":"preview")}</h3>
              <p>{tr("indexed")} {preview.value.indexedFiles} · {tr("changed")} {preview.value.changedFiles} · {tr("historical")} {preview.value.historicalFiles}</p>
              <p class="ol-field-help">{tr("public_candidates")} {preview.value.proposedPublicCandidates}</p>
              <p class="ol-field-help">{tr("sample_hint")}</p>
              {preview.value.samples.map(s=><div key={s.fileId} style={{display:"grid",gap:"4px",borderTop:"1px solid var(--ol-border)",paddingTop:"6px",overflowWrap:"anywhere"}}>
                <span class="ol-mono">{s.path}</span><span>{tr("before")}: {values(s.before)}</span><span>{tr("after")}: {values(s.after)}</span>
              </div>)}
              <div class="ol-media-management-actions">
                <UiButton size="small" disabled={busy.value} onClick={clearPreview}>{tr("cancel")}</UiButton>
                <UiButton type="primary" size="small" disabled={busy.value} onClick={confirm}>{tr("confirm")}</UiButton>
              </div>
            </div>}
          </UiCard>
          <UiCard shadow="never" style={{minWidth:0,display:"grid",gap:"8px"}}>
            <h3>{tr("configure")}</h3>
            <UiFormField label={tr("scope")}><UiSelect modelValue={scope.value} disabled={busy.value} onUpdate:modelValue={(v:GradeScope)=>setScope(v)}>
              {(["library","directory","file"] as const).map(v=><UiSelectOption key={v} value={v} label={tr(v)}/>)}
            </UiSelect></UiFormField>
            {scope.value!=="library"&&<UiFormField label={tr("root")}><UiSelect modelValue={rootId.value} disabled={busy.value} onUpdate:modelValue={(v:number)=>setRoot(v)}>
              {status.value.roots.map(r=><UiSelectOption key={r.draftId} value={r.draftId} label={r.path}/>)}
            </UiSelect></UiFormField>}
            {scope.value==="directory"&&<UiFormField label={tr("relative")}><UiInput modelValue={relative.value} disabled={busy.value} placeholder="series/season" onUpdate:modelValue={v=>{relative.value=v;clearPreview()}}/></UiFormField>}
            {scope.value==="file"&&<>
              <UiFormField label={tr("file_search")}><UiInput modelValue={search.value} disabled={busy.value} onUpdate:modelValue={v=>search.value=v}/></UiFormField>
              <UiButton size="small" disabled={busy.value} onClick={()=>findFiles()}>{tr("find")}</UiButton>
              {selectedFile.value&&<UiTag type="success"><span style={{overflowWrap:"anywhere"}}>{selectedFile.value.path}</span></UiTag>}
              {files.value&&<div style={{display:"grid",gap:"4px",maxHeight:"220px",overflowY:"auto"}}>
                {files.value.content.map(f=><UiButton key={f.fileId} size="small" type={selectedFile.value?.fileId===f.fileId?"primary":"default"} disabled={busy.value} style={{justifyContent:"flex-start",minWidth:0,height:"auto",whiteSpace:"normal",overflowWrap:"anywhere"}} onClick={()=>{selectedFile.value={fileId:f.fileId,path:f.path};clearPreview()}}>{f.relativePath}</UiButton>)}
                <div style={{display:"flex",gap:"6px",alignItems:"center"}}>
                  <UiButton size="small" disabled={busy.value||files.value.page===1} onClick={()=>findFiles(files.value!.page-1)}>{tr("previous")}</UiButton>
                  <span>{files.value.page} / {Math.max(1,Math.ceil(files.value.total/files.value.perPage))}</span>
                  <UiButton size="small" disabled={busy.value||files.value.page*files.value.perPage>=files.value.total} onClick={()=>findFiles(files.value!.page+1)}>{tr("next")}</UiButton>
                </div>
              </div>}
            </>}
            <UiFormField label={tr("category")}><UiInput modelValue={category.value} disabled={busy.value} placeholder={tr("inherit")} onUpdate:modelValue={v=>{category.value=v;clearPreview()}}/></UiFormField>
            {field("grade",grade.value,["inherit","ungraded","ordinary","restricted"],v=>grade.value=v)}
            {field("visibility",visibility.value,["inherit","private","public"],v=>visibility.value=v)}
            {field("review",review.value,["inherit","pending","approved","rejected"],v=>review.value=v)}
            <div class="ol-media-management-actions">
              <UiButton size="small" disabled={busy.value||!targetReady.value||!matching.value} onClick={()=>prepare(true)}>{tr("remove")}</UiButton>
              <UiButton type="primary" size="small" disabled={busy.value||!targetReady.value||!hasValues.value} onClick={()=>prepare()}>{tr("preview")}</UiButton>
            </div>
          </UiCard>
        </div>
      </>}
    </div>
  },
})

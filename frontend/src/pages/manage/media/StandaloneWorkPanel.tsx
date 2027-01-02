import { computed, defineComponent,onBeforeUnmount,ref,watch } from "vue"
import { getToken } from "~/api/client"
import { confirmStandalone,previewStandalone,standaloneCapability,standaloneLibraries,standaloneWorks,type StandaloneCommand,type StandaloneLibrary,type StandaloneMetadata,type StandalonePreview,type StandaloneType,type StandaloneWork } from "~/api/media/standaloneWorks"
import { t } from "~/i18n"
import StandaloneManualEditor from "./StandaloneManualEditor"
import StandalonePosterReader from "./StandalonePosterReader"
import { posterReadCapability } from "~/api/media/standalonePosterRead"
import { UiAlert,UiButton,UiDialog,UiDialogBackdrop,UiDialogBody,UiDialogFooter,UiDialogHeader,UiDialogPopup,UiDialogPortal,UiDialogTitle,UiInput,UiSelect,UiSelectOption,UiTag } from "~/ui"

const positive=(x:unknown):x is number=>Number.isSafeInteger(x)&&Number(x)>0
const types=[0,1,3] as const
const sameMetadata=(a:StandaloneMetadata,b:StandaloneMetadata)=>a.title===b.title&&a.type===b.type&&a.originalTitle===b.originalTitle&&a.year===b.year&&a.overview===b.overview
export default defineComponent({
  name:"StandaloneWorkPanel",props:{disabled:{type:Boolean,default:false}},
  setup(props){
    const tr=(k:string)=>t("standaloneWork."+k)
    const enabled=ref(false),open=ref(false),busy=ref(false),error=ref(""),notice=ref("")
    const libraries=ref<StandaloneLibrary[]>([]),library=ref(0),works=ref<StandaloneWork[]>([])
    const libraryNext=ref<number|null>(null),libraryCursor=ref(0),libraryPrevious=ref<number[]>([])
    const workNext=ref<number|null>(null),workCursor=ref(0),workPrevious=ref<number[]>([])
    const title=ref(""),original=ref(""),year=ref(""),overview=ref(""),type=ref<StandaloneType|null>(null)
    const preview=ref<StandalonePreview|null>(null),pending=ref<{libraryId:number;command:StandaloneCommand;preview:StandalonePreview;token:string|null|undefined}|null>(null)
    const manualEnabled=ref(false),manualWork=ref<StandaloneWork|null>(null),manualLocked=ref(false)
    const posterEnabled=ref(false),posterWork=ref<StandaloneWork|null>(null)
    let posterCapabilityAbort:AbortController|null=null
    const selected=computed(()=>libraries.value.find(x=>x.id===library.value))
    const lock=computed(()=>busy.value||!!pending.value||manualLocked.value)
    const metadata=computed<StandaloneMetadata|null>(()=>{
      if(!selected.value||type.value===null||!title.value.trim())return null
      const y=year.value.trim()?Number(year.value):null
      if(y!==null&&(!Number.isInteger(y)||y<1800||y>2100))return null
      return {title:title.value.trim(),type:type.value,originalTitle:original.value.trim()||null,year:y,overview:overview.value.trim()||null}
    })
    let seq=0
    function current(s:number,token:ReturnType<typeof getToken>){return s===seq&&token===getToken()}
    function resetForm(){title.value="";original.value="";year.value="";overview.value="";type.value=null;preview.value=null}
    function reset(){seq++;posterCapabilityAbort?.abort();posterCapabilityAbort=null;posterEnabled.value=false;posterWork.value=null;enabled.value=false;manualEnabled.value=false;manualWork.value=null;manualLocked.value=false;open.value=false;busy.value=false;error.value="";notice.value="";library.value=0;libraries.value=[];works.value=[];libraryNext.value=null;workNext.value=null;libraryCursor.value=0;workCursor.value=0;libraryPrevious.value=[];workPrevious.value=[];pending.value=null;resetForm()}
    async function capability(){const s=++seq,token=getToken();if(!token)return;try{const r=await standaloneCapability();if(current(s,token)&&r.code===200&&r.data?.enabled===true&&r.data?.isolatedOnly===true){enabled.value=true;manualEnabled.value=r.data.manualMetadataEnabled===true;void loadPosterCapability(token)}}catch{/* Closed by default. */}}
    async function loadPosterCapability(token:string){
      posterCapabilityAbort?.abort();const abort=new AbortController();posterCapabilityAbort=abort
      try{const allowed=await posterReadCapability(token,abort.signal);if(abort===posterCapabilityAbort&&!abort.signal.aborted&&token===getToken()&&enabled.value){posterEnabled.value=allowed===true;if(!posterEnabled.value)posterWork.value=null}}
      catch{/* Closed by default. */}finally{if(abort===posterCapabilityAbort)posterCapabilityAbort=null}
    }
    watch(getToken,()=>{reset();void capability()},{immediate:true});onBeforeUnmount(reset)
    async function loadLibraries(after=0){
      const s=++seq,token=getToken();busy.value=true;posterWork.value=null;manualWork.value=null;manualLocked.value=false;error.value="";libraries.value=[];library.value=0;works.value=[];workNext.value=null;resetForm()
      try{const r=await standaloneLibraries(after||undefined);if(!current(s,token))return
        if(r.code!==200||!r.data||!Array.isArray(r.data.libraries)||r.data.libraries.some(x=>!positive(x.id)||x.id<=after||typeof x.name!=="string"||![0,1,2,3].includes(x.type))){error.value=tr("load_failed");return}
        libraries.value=r.data.libraries;libraryCursor.value=after;libraryNext.value=r.data.nextAfterId
      }catch{if(current(s,token))error.value=tr("load_failed")}finally{if(current(s,token))busy.value=false}
    }
    async function loadWorks(after=0){
      const id=library.value,s=++seq,token=getToken();if(!id)return;busy.value=true;posterWork.value=null;manualWork.value=null;manualLocked.value=false;error.value="";works.value=[];workNext.value=null
      try{const r=await standaloneWorks(id,after||undefined);if(!current(s,token)||library.value!==id)return
        if(r.code!==200||!r.data||!Array.isArray(r.data.works)||r.data.works.some(x=>!positive(x.itemId)||x.itemId<=after||x.libraryId!==id||typeof x.title!=="string")){error.value=tr("load_failed");return}
        works.value=r.data.works;workCursor.value=after;workNext.value=r.data.nextAfterId
      }catch{if(current(s,token))error.value=tr("load_failed")}finally{if(current(s,token))busy.value=false}
    }
    function show(){if(!enabled.value||props.disabled||lock.value)return;posterWork.value=null;posterEnabled.value=false;void loadPosterCapability(getToken());open.value=true;notice.value="";libraryPrevious.value=[];void loadLibraries()}
    function choose(id:number){if(lock.value||!libraries.value.some(x=>x.id===id))return;library.value=id;workPrevious.value=[];notice.value="";resetForm();void loadWorks()}
    function openManual(work:StandaloneWork){if(lock.value||!manualEnabled.value||props.disabled||work.libraryId!==library.value)return;posterWork.value=null;resetForm();notice.value="";error.value="";manualWork.value=work}
    function closeManual(){if(manualLocked.value)return;manualWork.value=null}
    function openPoster(work:StandaloneWork){if(lock.value||!posterEnabled.value||props.disabled||work.libraryId!==library.value||!positive(work.revision)||work.revision<2||work.revision>130)return;manualWork.value=null;resetForm();error.value="";notice.value="";posterWork.value=work}
    function closePoster(){posterWork.value=null}
    function closePanel(){if(!lock.value){posterCapabilityAbort?.abort();posterCapabilityAbort=null;posterWork.value=null;open.value=false}}
    watch(()=>props.disabled,v=>{if(v){posterCapabilityAbort?.abort();posterCapabilityAbort=null;posterEnabled.value=false;posterWork.value=null}},{flush:"sync"})
    function savedManual(work:StandaloneWork){if(work.libraryId===library.value&&work.itemId===manualWork.value?.itemId)works.value=works.value.map(x=>x.itemId===work.itemId?work:x)}
    function change(){if(!pending.value){preview.value=null;notice.value="";error.value=""}}
    async function review(){
      const input=metadata.value,id=library.value;if(lock.value||!input)return
      const s=++seq,token=getToken();busy.value=true;error.value="";notice.value="";preview.value=null
      try{const r=await previewStandalone(id,input);if(!current(s,token)||library.value!==id)return
        if(r.code!==200||!r.data||r.data.libraryId!==id||r.data.origin!=="standalone"||r.data.directoryPath!==null||r.data.fileCount!==0||r.data.playbackGrant!==false||typeof r.data.previewId!=="string"||!sameMetadata(r.data.metadata,input)){error.value=tr("review_failed");return}
        preview.value=r.data
      }catch{if(current(s,token))error.value=tr("review_failed")}finally{if(current(s,token))busy.value=false}
    }
    function submit(){if(lock.value||!preview.value||preview.value.libraryId!==library.value)return
      pending.value={libraryId:library.value,preview:preview.value,token:getToken(),command:{previewId:preview.value.previewId,requestId:crypto.randomUUID()}};void send()
    }
    async function send(){
      const p=pending.value;if(!p||busy.value||p.token!==getToken()||p.libraryId!==library.value)return
      const s=++seq,token=getToken();busy.value=true;error.value="";notice.value=""
      try{const r=await confirmStandalone(p.libraryId,p.command);if(!current(s,token)||p!==pending.value)return
        const x=r.data
        if(r.code===200&&x&&positive(x.result?.itemId)&&x.result.libraryId===p.libraryId&&x.result.revision===1&&sameMetadata(x.result,p.preview.metadata)&&x.origin==="standalone"&&x.directoryPath===null&&x.fileCount===0&&x.playbackGrant===false){
          pending.value=null;busy.value=false;resetForm();workPrevious.value=[];await loadWorks();if(token===getToken()&&library.value===p.libraryId)notice.value=tr("created")+" #"+x.result.itemId;return
        }
        if(r.code===undefined||r.code===-1||r.code>=500||r.code===200){error.value=tr("unknown");return}
        pending.value=null;preview.value=null;error.value=tr("conflict")
        if(r.code===403||r.code===401){reset();error.value=tr("closed")}
      }catch{if(current(s,token))error.value=tr("unknown")}finally{if(current(s,token))busy.value=false}
    }
    function previousLibrary(){if(lock.value||!libraryPrevious.value.length)return;void loadLibraries(libraryPrevious.value.pop()??0)}
    function nextLibrary(){if(lock.value||!libraryNext.value)return;libraryPrevious.value.push(libraryCursor.value);void loadLibraries(libraryNext.value)}
    function previousWork(){if(lock.value||!workPrevious.value.length)return;void loadWorks(workPrevious.value.pop()??0)}
    function nextWork(){if(lock.value||!workNext.value)return;workPrevious.value.push(workCursor.value);void loadWorks(workNext.value)}
    return()=><>
      {enabled.value&&<UiButton size="small" disabled={props.disabled||busy.value} onClick={show}>{tr("title")}</UiButton>}
      <UiDialog open={open.value} onOpenChange={(v:boolean)=>{if(!v)closePanel()}}>
        <UiDialogPortal><UiDialogBackdrop/><UiDialogPopup class="ol-resource-graph-dialog" data-standalone-work-dialog>
          <UiDialogHeader><UiDialogTitle>{tr("title")}</UiDialogTitle></UiDialogHeader>
          <UiDialogBody><div class="ol-dialog-stack">
            <p class="ol-field-help">{tr("scope")}</p>
            {error.value&&<UiAlert type="error" title={error.value} closable={false}/>}{notice.value&&<UiAlert type="success" title={notice.value} closable={false}/>}
            <label>{tr("library")}</label><UiSelect modelValue={library.value||undefined} placeholder={tr("select_library")} disabled={lock.value} onUpdate:modelValue={v=>choose(Number(v))}>{libraries.value.map(x=><UiSelectOption key={x.id} value={x.id} label={x.name}/>)}</UiSelect>
            <div class="ol-library-actions"><UiButton size="small" disabled={lock.value||!libraryPrevious.value.length} onClick={previousLibrary}>{tr("previous")}</UiButton><UiButton size="small" disabled={lock.value||!libraryNext.value} onClick={nextLibrary}>{tr("next")}</UiButton></div>
            {!busy.value&&!libraries.value.length&&<p class="ol-field-help">{tr("no_libraries")}</p>}
            {selected.value&&<>
              <section class="ol-graph-facts"><strong>{tr("existing")}</strong>{works.value.map(x=><div key={x.itemId} class="ol-graph-membership-row ol-standalone-work-row"><span class="ol-standalone-work-title">{x.title} #{x.itemId}</span><UiTag>{tr("no_files")}</UiTag><div class="ol-standalone-work-actions">{manualEnabled.value&&<UiButton size="small" disabled={lock.value||props.disabled} onClick={()=>openManual(x)}>{tr("manual_title")}</UiButton>}{posterEnabled.value&&positive(x.revision)&&x.revision>=2&&x.revision<=130&&<UiButton size="small" disabled={lock.value||props.disabled} onClick={()=>openPoster(x)}>{tr("poster_title")}</UiButton>}</div></div>)}
                {!busy.value&&!works.value.length&&<p class="ol-field-help">{tr("no_works")}</p>}
                <div class="ol-library-actions"><UiButton size="small" disabled={lock.value||!workPrevious.value.length} onClick={previousWork}>{tr("previous")}</UiButton><UiButton size="small" disabled={lock.value||!workNext.value} onClick={nextWork}>{tr("next")}</UiButton></div>
              </section>
              {posterWork.value?<StandalonePosterReader key={`${posterWork.value.libraryId}:${posterWork.value.itemId}:${posterWork.value.revision}`} work={posterWork.value} enabled={posterEnabled.value} disabled={props.disabled} onClose={closePoster} onUnavailable={()=>{posterEnabled.value=false;posterWork.value=null;error.value=tr("poster_failed")}}/>:manualWork.value?<StandaloneManualEditor key={manualWork.value.itemId} work={manualWork.value} disabled={props.disabled} onLocked={v=>manualLocked.value=v} onSaved={savedManual} onClose={closeManual}/>:<>
              <section class="ol-graph-facts"><strong>{tr("new")}</strong>
                <label>{tr("work_type")}</label><UiSelect modelValue={type.value??undefined} placeholder={tr("select_type")} disabled={lock.value} onUpdate:modelValue={v=>{type.value=Number(v) as StandaloneType;change()}}>{types.filter(x=>selected.value?.type===2||selected.value?.type===x).map(x=><UiSelectOption key={x} value={x} label={tr("type_"+x)}/>)}</UiSelect>
                <label>{tr("name")}</label><UiInput aria-label={tr("name")} modelValue={title.value} maxlength={200} disabled={lock.value} onUpdate:modelValue={v=>{title.value=String(v);change()}}/>
                <label>{tr("original")}</label><UiInput aria-label={tr("original")} modelValue={original.value} maxlength={200} disabled={lock.value} onUpdate:modelValue={v=>{original.value=String(v);change()}}/>
                <label>{tr("year")}</label><UiInput aria-label={tr("year")} modelValue={year.value} disabled={lock.value} onUpdate:modelValue={v=>{year.value=String(v);change()}}/>
                <label>{tr("overview")}</label><UiInput aria-label={tr("overview")} type="textarea" rows={3} modelValue={overview.value} maxlength={4000} disabled={lock.value} onUpdate:modelValue={v=>{overview.value=String(v);change()}}/>
                <UiButton size="small" disabled={lock.value||!metadata.value} onClick={()=>void review()}>{tr("preview")}</UiButton>
              </section>
              {preview.value&&<section class="ol-graph-facts" data-standalone-preview><strong>{tr("confirm_title")}</strong><span>{preview.value.libraryName} · {preview.value.metadata.title}</span><span>{tr("scope")}</span><span>{tr("no_files")}</span></section>} </>}
            </>}
          </div></UiDialogBody>
          <UiDialogFooter><UiButton disabled={lock.value} onClick={closePanel}>{t("global.close")}</UiButton>
            {!manualWork.value&&!posterWork.value&&(pending.value?<UiButton type="primary" disabled={busy.value} onClick={()=>void send()}>{tr("retry")}</UiButton>:<UiButton type="primary" disabled={lock.value||!preview.value} onClick={submit}>{tr("confirm")}</UiButton>)}
          </UiDialogFooter>
        </UiDialogPopup></UiDialogPortal>
      </UiDialog>
    </>
  },
})

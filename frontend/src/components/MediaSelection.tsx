import { ref, computed, onScopeDispose } from "vue"
import { UiAlert, UiButton, UiCheckbox, UiDialog, UiDialogBackdrop, UiDialogBody, UiDialogFooter, UiDialogHeader, UiDialogPopup, UiDialogPortal, UiDialogTitle, UiInput, UiTag } from "~/ui"
import { requestKey } from "~/api/media/workflow"
import { mediaPreviewSelection, mediaConfirmSelection, mediaListRelinkCandidates, type MediaAssociationPreview, type MediaAssociationResult, type MediaRelinkCandidates } from "~/api/media/association"
import { t } from "~/i18n"
import { humanSize } from "~/utils/format"

export function useMediaSelection(refresh: (receipt: MediaAssociationResult) => Promise<void>) {
  const plan = ref<MediaAssociationPreview>(), candidates = ref<MediaRelinkCandidates>(), result = ref<MediaAssociationResult>()
  const page = ref(1), selected = ref(new Set<string>()), busy = ref(false), open = ref(false)
  const custom = ref(""), error = ref(""), uncertain = ref(false)
  let library = 0, fileId: number | undefined, request = "", ticket = 0
  let controller: AbortController | undefined
  const visible = computed(() => plan.value?.rows.slice((page.value-1)*20,page.value*20) ?? [])
  const eligible = computed(() => plan.value?.rows.filter(r=>!r.reason).length ?? 0)
  function close() { ticket++; controller?.abort(); controller=undefined; open.value=busy.value=false }
  function reset() {
    if(busy.value||open.value)return
    result.value=undefined;error.value="";uncertain.value=false;plan.value=undefined;candidates.value=undefined
    selected.value=new Set();request=""
  }
  onScopeDispose(close)
  async function preview(id: number, paths: string[], file?: number) {
    if(busy.value)return
    const generation=++ticket, ctl=new AbortController();controller?.abort();controller=ctl
    busy.value=true;error.value="";uncertain.value=false;result.value=undefined
    plan.value=undefined;selected.value=new Set();request="";page.value=1
    try {
      const response=await mediaPreviewSelection(id,paths,file,true,ctl.signal)
      if(generation!==ticket||ctl.signal.aborted)return
      if(response.code!==200||!response.data||!Array.isArray(response.data.rows)){error.value=response.message||t("media.workbench.load_failed");return}
      plan.value=response.data;library=id;fileId=file;open.value=true
      candidates.value=undefined
    } catch { if(generation===ticket&&!ctl.signal.aborted)error.value=t("media.workbench.load_failed") }
    finally { if(generation===ticket){controller=undefined;busy.value=false} }
  }
  async function relink(id: number, file: number) {
    if(busy.value)return
    const generation=++ticket,ctl=new AbortController();controller?.abort();controller=ctl
    library=id;fileId=file;plan.value=candidates.value=result.value=undefined
    selected.value=new Set();request="";uncertain.value=false;error.value="";custom.value=""
    open.value=busy.value=true
    try {
      const response=await mediaListRelinkCandidates(file,ctl.signal)
      if(generation!==ticket||ctl.signal.aborted)return
      if(response.code!==200||!response.data||!Array.isArray(response.data.choices)){error.value=response.message||t("media.workbench.load_failed");return}
      candidates.value=response.data
    } catch {if(generation===ticket&&!ctl.signal.aborted)error.value=t("media.workbench.load_failed")}
    finally {if(generation===ticket){controller=undefined;busy.value=false}}
  }
  function choose(path:string,value:boolean) {
    if(busy.value||uncertain.value||!plan.value?.rows.some(row=>row.path===path&&!row.reason))return
    const next=new Set(fileId?[]:selected.value)
    if(value)next.add(path);else next.delete(path)
    selected.value=next;request=""
  }
  function selectPage() {
    if(busy.value||uncertain.value||fileId)return
    const next=new Set(selected.value)
    for(const row of visible.value)if(!row.reason)next.add(row.path)
    selected.value=next;request=""
  }
  function clearSelection(){if(!busy.value&&!uncertain.value){selected.value=new Set();request=""}}
  async function submit() {
    if(busy.value||!plan.value||!selected.value.size)return
    const generation=++ticket;busy.value=true;error.value=""
    request ||= requestKey()
    let receipt:MediaAssociationResult|undefined
    try {
      const response=await mediaConfirmSelection(library,{previewId:plan.value.previewId,requestId:request,paths:[...selected.value]})
      if(generation!==ticket)return
      if(response.code!==200){
        // The shared Axios client resolves transport failures as an envelope
        // with an undefined code, rather than throwing. A 5xx/transport error
        // is not proof that this request failed before the write.
        if(![400,401,403,404,409,410,422].includes(response.code??0)){
          uncertain.value=true;error.value=t("media.workbench.unknown_result")
        }else{error.value=response.message||t("media.workbench.load_failed");uncertain.value=false;request=""}
        return
      }
      const data=response.data
      const returned=data&&Array.isArray(data.applied)&&Array.isArray(data.skipped)?[...data.applied,...data.skipped]:[]
      if(!data||!Array.isArray(data.applied)||!Array.isArray(data.skipped)||returned.length!==selected.value.size||
        new Set(returned).size!==returned.length||returned.some(path=>typeof path!=="string"||!selected.value.has(path))){
        uncertain.value=true;error.value=t("media.workbench.unknown_result");return
      }
      receipt=data;result.value=data;uncertain.value=false;close()
    } catch {if(generation===ticket){uncertain.value=true;error.value=t("media.workbench.unknown_result")}}
    finally {if(generation===ticket)busy.value=false}
    if(receipt)await refresh(receipt)
  }
  function dialog() {
    if(!open.value)return null
    const label=t(fileId?"media.flow.relink":"media.flow.add"), tr=(key:string)=>t("media.workbench."+key)
    return <UiDialog open={true} onOpenChange={(value:boolean)=>{if(!value&&(!busy.value||!plan.value))close()}}>
      <UiDialogPortal><UiDialogBackdrop/><UiDialogPopup class="ol-import-preview-popup" style={{"--ui-dialog-width":"min(720px, 94vw)"}}>
        <UiDialogHeader><UiDialogTitle>{label}</UiDialogTitle></UiDialogHeader>
        <UiDialogBody class="ol-import-preview-body">
          {fileId&&<p class="ol-media-management-path">{plan.value?.original??candidates.value?.original} · {t("media.flow.check_identity")}</p>}
          {busy.value&&<p role="status">{t("global.loading")}</p>}
          {error.value&&<UiAlert type={uncertain.value?"warning":"error"} title={error.value} closable={false}/>}
          {!plan.value&&fileId&&<>
            {candidates.value?.incomplete&&<UiAlert type="warning" title={t("media.flow.partial")} closable={false}/>}
            {candidates.value?.choices.map(row=><UiButton class="ol-import-candidate-link" key={row.path} disabled={busy.value} onClick={()=>void preview(library,[row.path],fileId)}>
              <span>{row.path}</span><span>{humanSize(row.size)}</span>
            </UiButton>)}
            <UiInput aria-label={t("media.flow.target")} placeholder={t("media.flow.target")} modelValue={custom.value} disabled={busy.value} onUpdate:modelValue={v=>custom.value=v}/>
            <UiButton disabled={busy.value||!custom.value.trim()} onClick={()=>void preview(library,[custom.value.trim()],fileId)}>{t("media.flow.inspect")}</UiButton>
          </>}
          {plan.value&&<>
            <div class="ol-import-preview-summary">
              <UiTag type="info">{t("media.flow.select_count",{total:plan.value.rows.length,available:eligible.value})}</UiTag>
              <UiTag type="warning">{tr("blocked_count")} {plan.value.rows.length-eligible.value}</UiTag>
              <UiTag type="success">{tr("selected_count")} {selected.value.size}</UiTag>
              <span class="ol-field-help">{tr("expires")} {new Date(plan.value.expiresAt).toLocaleTimeString()}</span>
            </div>
            <div class="ol-library-actions">
              {!fileId&&<UiButton size="small" disabled={busy.value||uncertain.value} onClick={selectPage}>{t("media.flow.select_page")}</UiButton>}
              <UiButton size="small" disabled={busy.value||uncertain.value||!selected.value.size} onClick={clearSelection}>{tr("clear_selection")}</UiButton>
            </div>
            <div class="ol-import-candidates">
              {visible.value.map(row=><div class="ol-import-candidate" key={row.path}>
                <UiCheckbox modelValue={selected.value.has(row.path)} disabled={!!row.reason||busy.value||uncertain.value}
                  aria-label={row.path} onUpdate:modelValue={v=>choose(row.path,Boolean(v))}/>
                <span class="ol-mono">{row.path}</span>
                <UiTag size="small" type={row.reason?"warning":"info"}>{row.reason?t("media.flow."+row.reason):humanSize(row.size)}</UiTag>
              </div>)}
              {!visible.value.length&&<p class="ol-field-help">{tr("no_candidates")}</p>}
            </div>
            {plan.value.rows.length>20&&<div class="ol-library-actions">
              <UiButton size="small" disabled={page.value===1||busy.value} onClick={()=>page.value--}>{tr("previous")}</UiButton>
              <span>{page.value} / {Math.ceil(plan.value.rows.length/20)}</span>
              <UiButton size="small" disabled={page.value*20>=plan.value.rows.length||busy.value} onClick={()=>page.value++}>{tr("next")}</UiButton>
            </div>}
          </>}
        </UiDialogBody>
        <UiDialogFooter>
          <UiButton disabled={busy.value&&!!plan.value} onClick={close}>{t("global.cancel")}</UiButton>
          {plan.value&&<UiButton type="primary" disabled={!selected.value.size||busy.value} loading={busy.value} onClick={submit}>{uncertain.value?tr("retry_same"):label+" · "+selected.value.size}</UiButton>}
        </UiDialogFooter>
      </UiDialogPopup></UiDialogPortal>
    </UiDialog>
  }
  return {preview,relink,dialog,close,reset,busy,open,error,result,uncertain}
}

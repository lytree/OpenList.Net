import { defineComponent, onBeforeUnmount, onMounted, ref, watch, type PropType } from "vue"
import { getToken } from "~/api/client"
import { confirmPosterRead, preparePosterRead, validPosterScope, posterScopeEqual, type PosterReadScope, type PosterReadPreview } from "~/api/media/standalonePosterRead"
import type { StandaloneWork } from "~/api/media/standaloneWorks"
import { t } from "~/i18n"
import { UiAlert, UiButton, UiTag } from "~/ui"

export default defineComponent({
  name:"StandalonePosterReader",
  props:{work:{type:Object as PropType<StandaloneWork>,required:true},disabled:{type:Boolean,default:false},enabled:{type:Boolean,default:false}},
  emits:{close:()=>true,unavailable:()=>true},
  setup(props,{emit}){
    const tr=(k:string)=>t("standaloneWork."+k)
    const proposal=ref<PosterReadPreview|null>(null),blobUrl=ref(""),busy=ref(false),error=ref("")
    let seq=0,controller:AbortController|null=null,timer:number|undefined,deadline=0
    const scope=():PosterReadScope=>({libraryId:props.work.libraryId,itemId:props.work.itemId,textRevision:props.work.revision,assetRevision:1,kind:"poster"})
    function clear(){
      seq++;controller?.abort();controller=null
      if(timer!==undefined){window.clearTimeout(timer);timer=undefined}
      if(blobUrl.value){URL.revokeObjectURL(blobUrl.value);blobUrl.value=""}
      deadline=0;proposal.value=null;busy.value=false;error.value=""
    }
    const active=(s:number,token:string,expected:PosterReadScope)=>s===seq&&token===getToken()&&!!token&&props.enabled&&!props.disabled&&posterScopeEqual(expected,scope())
    function expired(){clear();error.value=tr("poster_expired")}
    function schedule(ms:number,cb:()=>void){if(timer!==undefined)window.clearTimeout(timer);timer=window.setTimeout(cb,Math.max(0,ms))}
    async function prepare(){
      if(busy.value||proposal.value||blobUrl.value||!props.enabled||props.disabled||!validPosterScope(scope()))return
      const token=getToken(),expected=scope();if(!token)return
      clear();const s=seq,abort=new AbortController();controller=abort;busy.value=true
      const start=performance.now();schedule(15_000,()=>{if(active(s,token,expected)){clear();error.value=tr("poster_failed")}})
      try{
        const result=await preparePosterRead(expected,token,abort.signal)
        if(!active(s,token,expected)||abort.signal.aborted)return
        const remaining=Math.min(Date.parse(result.expiresAt)-Date.now(),60_000-(performance.now()-start))
        if(!posterScopeEqual(result,expected)||!Number.isFinite(remaining)||remaining<=0){expired();return}
        deadline=performance.now()+remaining;proposal.value=result;controller=null;busy.value=false;schedule(remaining,expired)
      }catch{if(active(s,token,expected)){clear();error.value=tr("poster_failed")}}
    }
    async function confirm(){
      const pending=proposal.value,token=getToken(),expected=scope();if(!pending||busy.value||!token||!props.enabled||props.disabled)return
      const remaining=Math.min(deadline-performance.now(),Date.parse(pending.expiresAt)-Date.now())
      if(!posterScopeEqual(pending,expected)||remaining<=0){expired();return}
      // Locally burn the one-use proposal before dispatch. No retry or hidden
      // automatic preparation, even if the response is uncertain.
      proposal.value=null;busy.value=true;error.value="";const s=seq,abort=new AbortController();controller=abort
      schedule(Math.min(remaining,15_000),()=>{if(active(s,token,expected)){clear();error.value=tr("poster_failed")}})
      try{
        const image=await confirmPosterRead(pending,token,abort.signal)
        if(!active(s,token,expected)||abort.signal.aborted)return
        const left=Math.min(deadline-performance.now(),Date.parse(pending.expiresAt)-Date.now())
        if(left<=0){expired();return}
        blobUrl.value=URL.createObjectURL(image);controller=null;busy.value=false;schedule(left,expired)
      }catch{if(active(s,token,expected)){clear();error.value=tr("poster_failed");emit("unavailable")}}
    }
    const onPageHide=()=>clear()
    watch([getToken,()=>props.enabled,()=>props.disabled,()=>props.work.libraryId,()=>props.work.itemId,()=>props.work.revision],clear,{flush:"sync"})
    onMounted(()=>window.addEventListener("pagehide",onPageHide))
    onBeforeUnmount(()=>{window.removeEventListener("pagehide",onPageHide);clear()})
    function close(){clear();emit("close")}
    return()=><section class="ol-graph-facts" data-standalone-poster-reader>
      <div class="ol-library-actions"><strong>{tr("poster_title")}</strong><UiTag>{tr("poster_temporary")}</UiTag></div>
      <span>{props.work.title} · #{props.work.itemId}</span><span class="ol-field-help">{tr("poster_scope")}</span>
      <div key="error" hidden={!error.value}>{error.value ? <UiAlert key="error-message" type="error" title={error.value} closable={false}/> : null}</div>
      <div key="proposal" hidden={!proposal.value}>{proposal.value ? <p key="preview-ready" class="ol-field-help" role="status">{tr("poster_ready")}</p> : null}</div>
      <div key="image" hidden={!blobUrl.value}>{blobUrl.value ? <div key="image-frame" style={{display:"flex",justifyContent:"center",padding:"8px"}}><img key="poster" alt={tr("poster_title")} referrerpolicy="no-referrer" src={blobUrl.value} style={{display:"block",maxWidth:"100%",maxHeight:"min(52vh, 420px)",objectFit:"contain",borderRadius:"8px"}} onError={()=>{clear();error.value=tr("poster_failed")}}/></div> : null}</div>
      <div key="busy" hidden={!busy.value}>{busy.value ? <p key="busy-message" class="ol-field-help" role="status">{tr("poster_loading")}</p> : null}</div>
      <div class="ol-library-actions">
        <UiButton key="close" size="small" onClick={close}>{tr("poster_close")}</UiButton>
        <span key="prepare-slot" hidden={!!proposal.value||!!blobUrl.value}>{!proposal.value&&!blobUrl.value ? <UiButton key="prepare" size="small" disabled={busy.value||props.disabled||!props.enabled} onClick={()=>void prepare()}>{tr("poster_prepare")}</UiButton> : null}</span>
        <span key="confirm-slot" hidden={!proposal.value}>{proposal.value ? <UiButton key="confirm" size="small" type="primary" disabled={busy.value||props.disabled||!props.enabled} onClick={()=>void confirm()}>{tr("poster_confirm")}</UiButton> : null}</span>
        <span key="refresh-slot" hidden={!blobUrl.value}>{blobUrl.value ? <UiButton key="refresh" size="small" onClick={clear}>{tr("poster_refresh")}</UiButton> : null}</span>
      </div>
    </section>
  },
})

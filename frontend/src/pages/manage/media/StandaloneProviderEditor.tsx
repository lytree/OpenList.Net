import { computed,defineComponent,onBeforeUnmount,onMounted,ref,shallowRef,watch,type PropType } from "vue"
import { getToken } from "~/api/client"
import { t } from "~/i18n"
import type { StandaloneWork } from "~/api/media/standaloneWorks"
import {
  PROVIDER_TEXT_FIELDS,providerRemaining,providerScopeEqual,providerSelection,providerValues,validProviderApplied,validProviderCapability,
  validProviderHistory,validProviderPreview,validProviderReadback,validProviderScope,validProviderSearch,
  type IsolatedProviderTextGateway,type ProviderApplied,type ProviderCapability,type ProviderConfirmation,type ProviderHistory,
  type ProviderPreview,type ProviderScope,type ProviderSearch,type ProviderSource,type ProviderWritableField,
} from "~/api/media/standaloneProviderText"
import { UiAlert,UiButton,UiTag } from "~/ui"
import "./standaloneProviderEditor.scss"

type Pending = {command:ProviderConfirmation;preview:ProviderPreview}
type Session={seq:number;scope:ProviderScope;token:string;gateway:IsolatedProviderTextGateway;controller:AbortController}

export default defineComponent({
  name:"StandaloneProviderEditor",
  props:{work:{type:Object as PropType<StandaloneWork>,required:true},policyRevision:{type:Number,required:true},
    enabled:{type:Boolean,default:false},disabled:{type:Boolean,default:false},gateway:{type:Object as PropType<IsolatedProviderTextGateway>,default:undefined}},
  emits:{close:()=>true,locked:(_v:boolean)=>true,saved:(_v:ProviderApplied)=>true},
  setup(props,{emit}){
    const tr=(key:string)=>t("standaloneProviderText."+key)
    const scope=():ProviderScope=>({libraryId:props.work.libraryId,itemId:props.work.itemId,itemRevision:props.work.revision,policyRevision:props.policyRevision})
    // No default gateway. Even mounting an enabled production panel cannot call HTTP.
    const allowed=()=>props.enabled&&!props.disabled&&props.gateway?.mode==="isolatedSynthetic"&&!!getToken()&&validProviderScope(scope())
    const capability=shallowRef<ProviderCapability|null>(null),source=ref<ProviderSource|null>(null)
    const search=shallowRef<ProviderSearch|null>(null),preview=shallowRef<ProviderPreview|null>(null)
    const selected=ref<ProviderWritableField[]>([]),pending=shallowRef<Pending|null>(null),history=shallowRef<ProviderHistory|null>(null)
    const sourceReady=computed(()=>capability.value?.sources.some(x=>x.source===source.value&&x.state==="configured")===true)
    const visible=computed(()=>allowed()&&capability.value!==null)
    const busy=ref(false),notice=ref(""),error=ref("")
    const complete=ref(false),historyAfter=ref(0),previous=ref<number[]>([])
    let seq=0,controller:AbortController|null=null,requestTimer:number|undefined,planTimer:number|undefined,planStarted=0
    const locked=computed(()=>busy.value||pending.value!==null)
    watch(locked,v=>emit("locked",v),{flush:"sync"})
    const clearRequestTimer=()=>{if(requestTimer!==undefined){window.clearTimeout(requestTimer);requestTimer=undefined}}
    const clearPlanTimer=()=>{if(planTimer!==undefined){window.clearTimeout(planTimer);planTimer=undefined}}
    const abort=()=>{seq++;controller?.abort();controller=null;clearRequestTimer();busy.value=false}
    const clearPlan=()=>{clearPlanTimer();search.value=null;preview.value=null;selected.value=[];planStarted=0}
    function clear(){
      abort();clearPlan();capability.value=null;source.value=null;pending.value=null;history.value=null;previous.value=[];historyAfter.value=0;complete.value=false;notice.value="";error.value=""
    }
    function active(s:Session){
      return s.seq===seq&&controller===s.controller&&!s.controller.signal.aborted&&allowed()&&s.gateway===props.gateway&&s.token===getToken()&&providerScopeEqual(s.scope,scope())
    }
    function begin(onTimeout:()=>void):Session|null{
      if(busy.value||!allowed()||!props.gateway)return null
      const c=new AbortController();controller=c;busy.value=true
      const s={seq:++seq,scope:scope(),token:getToken(),gateway:props.gateway,controller:c}
      requestTimer=window.setTimeout(()=>{if(active(s)){abort();onTimeout()}},15_000);return s
    }
    function finish(s:Session){if(active(s)){clearRequestTimer();controller=null;busy.value=false}}
    function hide(){clear()}
    const failure=(code?:number)=>code===401||code===403||code===404?"unavailable":code===409?"conflict":code===429?"rate_limited":code===400?"invalid":"failed"
    function fail(code?:number){if(code===401||code===403||code===404){hide();return}error.value=tr(failure(code))}
    async function loadCapability(){
      if(!allowed())return
      const s=begin(hide);if(!s)return
      try{
        const r=await s.gateway.capability(s.scope,s.controller.signal)
        if(!active(s))return
        if(r.code===200&&validProviderCapability(r.data,s.scope,props.work.type)){capability.value=r.data;source.value=r.data.sources.find(x=>x.state==="configured")?.source??null}
        else hide()
      }catch{if(active(s))hide()}finally{finish(s)}
    }
    watch([getToken,()=>props.enabled,()=>props.disabled,()=>props.gateway,()=>props.work.libraryId,()=>props.work.itemId,()=>props.work.revision,
      ()=>props.work.title,()=>props.work.originalTitle,()=>props.work.year,()=>props.work.overview,()=>props.work.type,()=>props.policyRevision],
      ()=>{
        // Vue may update several props sequentially in one render. Abort the
        // old scope synchronously, but only request capability for the final
        // generation after those changes settle, never an intermediate pair.
        clear();const generation=seq
        queueMicrotask(()=>{if(generation===seq&&allowed())void loadCapability()})
      },{immediate:true,flush:"sync"})
    const pageHide=()=>clear()
    onMounted(()=>window.addEventListener("pagehide",pageHide))
    onBeforeUnmount(()=>{window.removeEventListener("pagehide",pageHide);clear();emit("locked",false)})
    function expired(){if(pending.value)return;abort();clearPlan();error.value=tr("expired");notice.value=""}
    function alive(expires:string){return providerRemaining(expires,planStarted)>0}
    function schedulePlan(expires:string){
      clearPlanTimer();const remaining=providerRemaining(expires,planStarted)
      if(remaining<=0){expired();return false}
      planTimer=window.setTimeout(expired,remaining);return true
    }
    function resetPlans(){abort();clearPlan();error.value="";notice.value=""}
    function changeSource(next:ProviderSource){if(locked.value||complete.value||!capability.value?.sources.some(x=>x.source===next))return;resetPlans();source.value=next}
    async function doSearch(){
      if(locked.value||complete.value||!sourceReady.value||!source.value)return
      resetPlans();const selectedSource=source.value;planStarted=performance.now()
      const s=begin(()=>{clearPlan();error.value=tr("failed")});if(!s)return
      try{
        const r=await s.gateway.search(s.scope,selectedSource,s.controller.signal)
        if(!active(s))return
        if(r.code!==200){clearPlan();fail(r.code);return}
        if(!validProviderSearch(r.data,s.scope,selectedSource)){clearPlan();error.value=tr("invalid");return}
        if(!schedulePlan(r.data.expiresAt))return
        search.value=r.data
      }catch{if(active(s)){clearPlan();error.value=tr("failed")}}finally{finish(s)}
    }
    async function doPreview(candidateId:string){
      const plan=search.value;if(locked.value||complete.value||!plan||preview.value||!plan.candidates.some(x=>x.candidateId===candidateId))return
      if(!alive(plan.expiresAt)){expired();return}
      error.value="";notice.value=""
      const s=begin(()=>{clearPlan();error.value=tr("failed")});if(!s)return
      try{
        const r=await s.gateway.preview(s.scope,plan.source,plan.searchId,candidateId,s.controller.signal)
        if(!active(s))return
        if(r.code!==200){clearPlan();fail(r.code);return}
        if(!validProviderPreview(r.data,plan,candidateId,providerValues(props.work))){clearPlan();error.value=tr("invalid");return}
        if(!schedulePlan(r.data.expiresAt))return
        preview.value=r.data;selected.value=[]
      }catch{if(active(s)){clearPlan();error.value=tr("failed")}}finally{finish(s)}
    }
    function setField(field:ProviderWritableField,checked:boolean){
      if(locked.value||!preview.value?.availableFields.includes(field))return
      selected.value=checked?[...new Set([...selected.value,field])]:selected.value.filter(x=>x!==field)
    }
    function unknown(){error.value=tr("unknown");notice.value=""}
    function accept(result:ProviderApplied){
      pending.value=null;complete.value=true;error.value="";notice.value=tr("applied");emit("saved",result)
    }
    async function submit(){
      const p=preview.value;if(locked.value||complete.value||!p||!selected.value.length)return
      if(!alive(p.expiresAt)){expired();return}
      const fields=providerSelection(p,selected.value);if(!fields.length)return
      let requestId:string
      try{requestId=crypto.randomUUID()}catch{error.value=tr("failed");return}
      const command:ProviderConfirmation={scope:scope(),source:p.source,operationId:p.operationId,requestId,selectedFields:fields}
      // Remove the preview before any send, retain only the exact command and expected response for readback.
      pending.value={command,preview:p};clearPlan();error.value="";notice.value=""
      const s=begin(unknown);if(!s){unknown();return}
      try{
        const r=await s.gateway.confirm(command,s.controller.signal)
        if(!active(s))return
        if(r.code===200&&validProviderApplied(r.data,command,p))accept(r.data)
        else if(r.code===401||r.code===403)hide()
        else unknown()
      }catch{if(active(s))unknown()}finally{finish(s)}
    }
    async function readback(){
      const p=pending.value;if(!p||busy.value)return
      const s=begin(unknown);if(!s)return
      error.value="";notice.value=""
      try{
        // No confirm dispatch is possible here. Even a notFound receipt is not proof of no commit.
        const r=await s.gateway.readback(p.command,s.controller.signal)
        if(!active(s))return
        if(r.code===200&&validProviderReadback(r.data,p.command,p.preview)){
          if(r.data.outcome==="applied")accept(r.data)
          else{unknown();notice.value=tr("readback_"+r.data.outcome)}
        }else if(r.code===401||r.code===403)hide()
        else unknown()
      }catch{if(active(s))unknown()}finally{finish(s)}
    }
    async function loadHistory(after=0){
      if(locked.value||!visible.value)return
      const s=begin(()=>{error.value=tr("failed")});if(!s)return
      error.value=""
      try{
        const r=await s.gateway.history(s.scope,after,s.controller.signal)
        if(!active(s))return
        if(r.code===200&&validProviderHistory(r.data,s.scope,after)){history.value=r.data;historyAfter.value=after}
        else{history.value=null;fail(r.code===200?400:r.code)}
      }catch{if(active(s)){history.value=null;error.value=tr("failed")}}finally{finish(s)}
    }
    function nextHistory(){if(locked.value||history.value?.nextAfterRevision==null)return;previous.value.push(historyAfter.value);void loadHistory(history.value.nextAfterRevision)}
    function prevHistory(){if(locked.value||!previous.value.length)return;void loadHistory(previous.value.pop()??0)}
    function cancel(){if(pending.value)return;resetPlans()}
    function close(){clear();emit("close")}
    const value=(v:string|number|null)=>v===null||v===""?tr("empty"):String(v)
    const action=(label:string,cb:()=>void,disabled=false,primary=false)=><UiButton key={label} size="small" type={primary?"primary":"default"} disabled={disabled} onClick={cb}>{tr(label)}</UiButton>
    return()=>visible.value?<section class="ol-provider-text-editor" data-standalone-provider-editor aria-label={tr("title")}>
      <header class="ol-provider-text-editor__header"><strong>{tr("title")}</strong><UiTag>{tr("isolated")}</UiTag></header>
      <p class="ol-provider-text-editor__hint">{tr("scope")}</p>
      <div key="error" hidden={!error.value}>{error.value?<UiAlert key="msg" type="error" title={error.value} closable={false}/>:null}</div>
      <div key="notice" hidden={!notice.value}>{notice.value?<p role="status">{notice.value}</p>:null}</div>
      <div key="busy" hidden={!busy.value}>{busy.value?<p role="status">{tr("loading")}</p>:null}</div>
      <section class="ol-provider-text-editor__card" key="sources">
        <strong>{tr("configuration")}</strong>
        {capability.value?.sources.map(x=><label key={x.source} class="ol-provider-text-editor__choice">
          <input type="radio" name="provider-text-source" value={x.source} checked={source.value===x.source} disabled={locked.value||complete.value||x.state!=="configured"} onChange={()=>changeSource(x.source)}/>
          <span>{x.source==="tmdb"?"TMDB":tr("source_code")}</span><UiTag>{tr("state_"+x.state)}</UiTag>
        </label>)}
        {!capability.value?.sources.length?<p>{tr("no_sources")}</p>:null}
        <div class="ol-provider-text-editor__actions">{action("search",()=>void doSearch(),locked.value||complete.value||!sourceReady.value,true)}{action("cancel",cancel,pending.value!==null||complete.value||!search.value&&!busy.value)}</div>
      </section>
      <div key="results" hidden={!search.value}>{search.value?<section class="ol-provider-text-editor__card" key="results-card"><strong>{tr("candidates")}</strong>
        {!search.value.candidates.length?<p>{tr("no_candidates")}</p>:null}
        {search.value.candidates.map(c=><article key={c.candidateId} class="ol-provider-text-editor__candidate"><div><strong>{c.title}</strong><p>{value(c.original_title)} · {value(c.year)}</p><p>{value(c.overview)}</p></div>
          <UiButton size="small" disabled={locked.value||!!preview.value||complete.value} onClick={()=>void doPreview(c.candidateId)}>{tr("compare")}</UiButton></article>)}
      </section>:null}</div>
      <div key="comparison" hidden={!preview.value}>{preview.value?<section class="ol-provider-text-editor__card" key="compare-card"><strong>{tr("comparison")}</strong>
        <div class="ol-provider-text-editor__comparison-head"><span>{tr("field")}</span><span>{tr("current")}</span><span>{tr("proposed")}</span></div>
        {PROVIDER_TEXT_FIELDS.map(k=>{
          const p=preview.value!,editable=k!=="title"&&p.availableFields.includes(k),selectedField=k!=="title"&&selected.value.includes(k)
          return <div key={k} class="ol-provider-text-editor__comparison-row"><label>
            <input type="checkbox" checked={selectedField} disabled={locked.value||!editable} onChange={(e:Event)=>{if(k!=="title")setField(k,(e.target as HTMLInputElement).checked)}}/>
            <span>{tr("field_"+k)}</span>{!editable?<UiTag>{tr(p.protectedFields.includes(k)?"protected":"not_available")}</UiTag>:null}</label>
            <span>{value(p.current[k])}</span><span>{value(p.proposed[k])}</span></div>
        })}
        <p class="ol-provider-text-editor__hint">{tr("confirm_hint")}</p>
        {action("confirm",()=>void submit(),locked.value||!selected.value.length,true)}
      </section>:null}</div>
      <div key="pending" hidden={!pending.value}>{pending.value?<section class="ol-provider-text-editor__card" key="pending-card"><strong>{tr("confirmation")}</strong><p>{tr("unknown_hint")}</p>
        {action("readback",()=>void readback(),busy.value,true)}</section>:null}</div>
      <section key="history" class="ol-provider-text-editor__card"><header class="ol-provider-text-editor__header"><strong>{tr("history")}</strong>
        {action("load_history",()=>{previous.value=[];void loadHistory()},locked.value)}</header>
        {history.value?<>
          {!history.value.rows.length?<p>{tr("no_history")}</p>:null}
          {history.value.rows.map(r=><div key={r.historyRevision} class="ol-provider-text-editor__history"><UiTag>{tr("kind_"+r.kind)}</UiTag><span>{tr("revision")} {r.historyRevision} · {r.source??tr("kind_manual")}</span>
            <span>{r.changedFields.map(f=>tr("field_"+f)).join(" / ")}</span><time datetime={r.recordedAt}>{r.recordedAt}</time></div>)}
          <div class="ol-provider-text-editor__actions">{action("previous",prevHistory,locked.value||!previous.value.length)}{action("next",nextHistory,locked.value||history.value.nextAfterRevision==null)}</div>
        </>:null}
      </section>
      <div key="close" class="ol-provider-text-editor__actions">{action("close",close,busy.value)}</div>
    </section>:null
  },
})

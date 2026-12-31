import { computed, defineComponent, onBeforeUnmount, onMounted, ref } from "vue"
import { onBeforeRouteLeave, useRouter } from "vue-router"
import { UiAlert, UiButton, UiCard, UiCheckbox, UiInput, UiSelect, UiSelectOption, UiTag, confirm, toast } from "~/ui"
import { mediaApproveCandidate, mediaCorrectItem, mediaListReview, mediaRejectCandidate, type MediaCorrectReq, type MediaItem } from "~/api/media"
import { t } from "~/i18n"
import "./mediaManagement.scss"

const PAGE_SIZE = 30
const THRESHOLDS = [0.5, 0.7, 0.75, 0.85, 0.95]
const FIELDS = ["title", "year", "rating", "overview"] as const
type Field = typeof FIELDS[number]
type Draft = Record<Field, string>
const text = (v: unknown) => v == null ? "" : String(v)
const snapshot = (row: MediaItem) => JSON.stringify([row.id, row.library_id, row.updatedAt, row.status, row.title, row.year, row.rating, row.overview, row.field_owners, row.match_confidence, row.candidate])
const initial = (row: MediaItem): Draft => ({ title: row.title, year:text(row.year), rating:text(row.rating), overview:text(row.overview) })

export default defineComponent({
  name:"MediaReview",
  setup(){
    const router=useRouter()
    const threshold=ref(.75),page=ref(1),total=ref(0),items=ref<MediaItem[]>([]),loading=ref(false)
    const active=ref<MediaItem>(),form=ref<Draft>({title:"",year:"",rating:"",overview:""})
    const fields=ref<Field[]>([]),busy=ref(false),choosing=ref(false),error=ref(""),notice=ref(""),unknown=ref(false),stale=ref(false)
    const tr=(k:string)=>t("media.review."+k)
    const fieldName=(f:Field)=>tr("field_"+f)
    let disposed=false,seq=0
    onBeforeUnmount(()=>{disposed=true;seq++})
    const dirty=computed(()=>fields.value.length>0)
    const locked=computed(()=>busy.value||loading.value||choosing.value||unknown.value||stale.value||!!active.value?.additional_read_only||!!active.value?.content_protected)
    const pages=computed(()=>Math.max(1,Math.ceil(total.value/PAGE_SIZE)))
    const percent=(v:number|null|undefined)=>v==null||!Number.isFinite(v)?"—":Math.round(v*100)+"%"
    function owners(row:MediaItem){try{const v=JSON.parse(row.field_owners||"{}");return v&&typeof v==="object"?v:{} }catch{return {}}}
    function install(row?:MediaItem){
      active.value=row; fields.value=[];unknown.value=false;stale.value=false
      if(row)form.value=initial(row)
    }
    async function mayLeave(){
      if(busy.value||choosing.value)return false
      if(!dirty.value&&!unknown.value)return true
      choosing.value=true
      try{return await confirm({title:tr(unknown.value?"unknown_title":"discard_title"),description:tr(unknown.value?"unknown_leave":"discard_hint"),confirmText:tr("discard"),cancelText:t("media.cancel")})}
      finally{choosing.value=false}
    }
    onBeforeRouteLeave(mayLeave)
    async function load(keepId?:number){
      const current=++seq;loading.value=true; error.value="";items.value=[];total.value=0;install()
      try{
        const r=await mediaListReview(threshold.value,page.value,PAGE_SIZE)
        if(disposed||current!==seq)return
        if(r.code!==200||!r.data||!Array.isArray(r.data.content)){error.value=r.message||tr("load_failed");return}
        if(!r.data.content.length&&r.data.total>0&&page.value>1){
          page.value=Math.max(1,Math.min(page.value-1,Math.ceil(r.data.total/PAGE_SIZE)));return await load(keepId)
        }
        items.value=r.data.content;total.value=r.data.total
        install(items.value.find(row=>row.id===keepId)??items.value[0])
      }catch{if(!disposed&&current===seq)error.value=tr("load_failed")}
      finally{if(!disposed&&current===seq)loading.value=false}
    }
    async function refresh(){if(await mayLeave()){notice.value="";await load(active.value?.id)}}
    async function filter(v:number){if(v===threshold.value||!(await mayLeave()))return;threshold.value=v;page.value=1;notice.value="";await load()}
    async function go(next:number){if(next===page.value||!(await mayLeave()))return;page.value=next;notice.value="";await load()}
    async function select(row:MediaItem){if(active.value?.id===row.id||!(await mayLeave()))return;notice.value="";error.value="";install(row)}
    function toggle(f:Field,on:boolean){fields.value=on?[...new Set([...fields.value,f])]:fields.value.filter(v=>v!==f)}
    function copyCandidate(f:Field){
      const v=active.value?.candidate?.metadata[f]
      if(v==null||locked.value)return
      form.value[f]=text(v);toggle(f,true)
    }
    function patch():MediaCorrectReq|undefined{
      const v=form.value,out:MediaCorrectReq={}
      if(fields.value.includes("title")){if(!v.title.trim()){toast.error(tr("title_required"));return}out.title=v.title.trim()}
      if(fields.value.includes("year")){const n=Number(v.year);if(!v.year.trim()||!Number.isInteger(n)||n<1800||n>2200){toast.error(tr("year_invalid"));return}out.year=n}
      if(fields.value.includes("rating")){const n=Number(v.rating);if(!v.rating.trim()||!Number.isFinite(n)||n<0||n>10){toast.error(tr("rating_invalid"));return}out.rating=n}
      if(fields.value.includes("overview"))out.overview=v.overview.trim()
      return Object.keys(out).length?out:undefined
    }
    async function mutate(action:"correct"|"approve"|"reject"){
      const row=active.value
      if(!row||locked.value||action!=="correct"&&(!row.candidate||dirty.value))return
      const req=action==="correct"?patch():undefined
      if(action==="correct"&&!req)return
      busy.value=true;error.value="";notice.value=""
      try{
        const yes=await confirm({title:tr(action),description:[row.title+" · #"+row.id,action==="correct"?Object.keys(req!).map(f=>fieldName(f as Field)).join(" · "):tr(action+"_hint"),tr("preflight_hint")].join("\n"),danger:action==="reject",confirmText:tr(action),cancelText:t("media.cancel")})
        if(!yes||disposed)return
        // The existing service has no atomic revision token; re-read the exact queue snapshot
        // before the write. A changed, missing, or inaccessible row is not permission to adopt a new candidate.
        const check=await mediaListReview(threshold.value,page.value,PAGE_SIZE)
        if(disposed)return
        const fresh=check.code===200&&Array.isArray(check.data?.content)?check.data.content.find(r=>r.id===row.id):undefined
        if(!fresh||snapshot(fresh)!==snapshot(row)){stale.value=true;error.value=tr("changed_elsewhere");return}
        let r
        try{r=await(action==="correct"?mediaCorrectItem(row.id,req!):action==="approve"?mediaApproveCandidate(row.id):mediaRejectCandidate(row.id))}
        catch{unknown.value=true;error.value=tr("unknown_hint");return}
        if(disposed)return
        if(r.code!==200){
          // No idempotent request ID for these endpoints. Never auto-replay an uncertain POST.
          if(!Number.isFinite(r.code)||r.code>=500){unknown.value=true;error.value=tr("unknown_hint")}
          else {error.value=r.message||tr("load_failed");stale.value=true}
          return
        }
        if(!r.data||r.data.id!==row.id){unknown.value=true;error.value=tr("unknown_hint");return}
        notice.value=tr(action==="correct"?"saved":action==="approve"?"approved":"rejected")
        toast.success(notice.value)
        await load()
      }catch{if(!disposed){stale.value=true;error.value=tr("changed_elsewhere")}}
      finally{if(!disposed)busy.value=false}
    }
    onMounted(()=>void load())
    return()=><div class="ol-media-management ol-review-workbench">
      <header class="ol-library-toolbar"><div><h2 class="ol-manage-h2">{tr("title")}</h2><p class="ol-field-help">{tr("description")}</p></div><div class="ol-library-actions">
        <UiButton size="small" disabled={busy.value||choosing.value} onClick={()=>router.push("/@manage/media")}>{tr("back")}</UiButton>
        <UiButton size="small" loading={loading.value} disabled={busy.value||choosing.value} onClick={()=>void refresh()}>{tr("refresh")}</UiButton>
      </div></header>
      {notice.value&&<UiAlert type="success" title={notice.value} closable={false}/>}
      {error.value&&<UiAlert type="error" title={error.value} closable={false}/>}
      <div class="ol-review-grid">
        <UiCard shadow="never" class="ol-review-card">
          <div class="ol-review-toolbar"><h3>{tr("queue")} · {total.value}</h3>
            <UiSelect aria-label={tr("threshold")} modelValue={threshold.value} disabled={busy.value||loading.value||choosing.value} onUpdate:modelValue={(v:number)=>void filter(v)}>
              {THRESHOLDS.map(n=><UiSelectOption key={n} value={n} label={"< "+Math.round(n*100)+"%"}/>)}
            </UiSelect>
          </div>
          <p class="ol-field-help">{tr("threshold_hint")}</p>
          <div class="ol-review-list" aria-busy={loading.value}>
            {items.value.map(row=><button type="button" key={row.id} class={["ol-library-select","ol-review-option",active.value?.id===row.id&&"is-selected"]} disabled={busy.value||choosing.value||loading.value} aria-pressed={active.value?.id===row.id} onClick={()=>void select(row)}>
              <span><strong>{row.title}</strong><small>{row.directory_path}</small></span>
              <UiTag size="small" type={row.candidate?"warning":"info"}>{row.candidate?tr("candidate"):percent(row.match_confidence)}</UiTag>
            </button>)}
            {!items.value.length&&<div class="ol-library-empty">{loading.value?t("global.loading"):error.value?tr("load_failed"):tr("empty")}</div>}
          </div>
          <div class="ol-review-toolbar"><UiButton size="small" disabled={page.value<=1||busy.value||loading.value||choosing.value} onClick={()=>void go(page.value-1)}>{tr("prev")}</UiButton><span>{page.value} / {pages.value}</span><UiButton size="small" disabled={page.value>=pages.value||busy.value||loading.value||choosing.value} onClick={()=>void go(page.value+1)}>{tr("next")}</UiButton></div>
        </UiCard>
        <UiCard shadow="never" class="ol-review-card">
          {active.value?<>
            <div class="ol-review-toolbar"><h3>{active.value.title}</h3><UiTag size="small" type="info">#{active.value.id} · {percent(active.value.match_confidence)}</UiTag></div>
            <p class="ol-field-help ol-mono">{active.value.directory_path}</p>
            {(active.value.additional_read_only||active.value.content_protected)&&<UiAlert type="info" title={tr("protected")} closable={false}/>}
            {active.value.candidate&&<UiAlert type="warning" title={tr("candidate_hint")+" · "+active.value.candidate.provider} closable={false}/>}
            <div class="ol-review-fields">
              {FIELDS.map(f=><section key={f} class="ol-review-field">
                <h4>{fieldName(f)} {owners(active.value!)[f]&&<UiTag size="small" type="info">{String(owners(active.value!)[f])}</UiTag>}</h4>
                <div class="ol-review-comparison">
                  <div><small>{tr("current_value")}</small><p>{text(active.value![f])||"—"}</p></div>
                  {active.value!.candidate&&<div><small>{tr("candidate_value")}</small><p>{text(active.value!.candidate.metadata[f])||"—"}</p>
                    <UiButton size="small" disabled={locked.value||active.value!.candidate.metadata[f]==null} onClick={()=>copyCandidate(f)}>{tr("use_candidate")}</UiButton></div>}
                </div>
                <UiCheckbox modelValue={fields.value.includes(f)} disabled={locked.value} onUpdate:modelValue={(v:boolean)=>toggle(f,v)}>{tr("select_field")} · {fieldName(f)}</UiCheckbox>
                {fields.value.includes(f)&&<UiInput aria-label={fieldName(f)} modelValue={form.value[f]} type={f==="overview"?"textarea":"text"} rows={f==="overview"?3:undefined} disabled={locked.value} onUpdate:modelValue={(v:string)=>form.value[f]=v}/>}
              </section>)}
            </div>
            <UiAlert type="info" title={tr("manual_hint")} closable={false}/>
            {dirty.value&&<UiTag size="small" type="warning">{tr("draft")}</UiTag>}
            <div class="ol-review-toolbar">
              <UiButton variant="default" disabled={locked.value||!dirty.value} loading={busy.value} onClick={()=>void mutate("correct")}>{tr("correct")}</UiButton>
              {active.value.candidate&&<><UiButton disabled={locked.value||dirty.value} onClick={()=>void mutate("approve")}>{tr("approve")}</UiButton><UiButton type="danger" disabled={locked.value||dirty.value} onClick={()=>void mutate("reject")}>{tr("reject")}</UiButton></>}
            </div>
          </>:<div class="ol-library-empty">{tr("choose_item")}</div>}
        </UiCard>
      </div>
    </div>
  },
})

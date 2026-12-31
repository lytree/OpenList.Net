import { computed, defineComponent, onBeforeUnmount, onMounted, ref } from "vue"
import { useRoute, useRouter } from "vue-router"
import { UiAlert, UiButton, UiCard, UiCheckbox, UiDialog, UiDialogBackdrop, UiDialogBody, UiDialogFooter, UiDialogHeader, UiDialogPopup, UiDialogPortal, UiDialogTitle, UiInput, UiSelect, UiSelectOption, UiTag, confirm, toast } from "~/ui"
import { mediaCreateTag, mediaDeleteTag, mediaListTagItems, mediaListTags, mediaMergeTags, type MediaItem, type MediaTagSummary } from "~/api/media"
import FilePager from "~/pages/home/Pager"
import { t } from "~/i18n"
import "../manage/media/mediaManagement.scss"

const PAGE_SIZE=30
export default defineComponent({
  name:"MediaTagsPage",
  setup(){
    const router=useRouter(),route=useRoute(),tr=(k:string)=>t("media.tag_workbench."+k)
    const tags=ref<MediaTagSummary[]>([]),loading=ref(false),error=ref(""),notice=ref(""),keyword=ref(""),selected=ref<number[]>([])
    const newTag=ref(""),busy=ref(false),unknown=ref(false),mergeDialog=ref(false),mergeTargetId=ref(0),mergeName=ref(""),mergeSources=ref<MediaTagSummary[]>([])
    const active=ref<MediaTagSummary>(),items=ref<MediaItem[]>([]),itemsLoading=ref(false),itemError=ref(""),total=ref(0),page=ref(1)
    let disposed=false,tagSeq=0,itemSeq=0
    onBeforeUnmount(()=>{disposed=true;tagSeq++;itemSeq++})
    const filtered=computed(()=>{const q=keyword.value.trim().toLowerCase();return tags.value.filter(tag=>!q||tag.name.toLowerCase().includes(q))})
    const locked=computed(()=>loading.value||busy.value||unknown.value)
    const pages=computed(()=>Math.max(1,Math.ceil(total.value/PAGE_SIZE)))
    function closeTag(){itemSeq++;active.value=undefined;items.value=[];total.value=0;itemsLoading.value=false;itemError.value=""}
    async function loadTagItems(){
      const tag=active.value
      if(!tag)return
      const ticket=++itemSeq;items.value=[];total.value=0;itemsLoading.value=true;itemError.value=""
      try{const r=await mediaListTagItems(tag.id,page.value,PAGE_SIZE)
        if(disposed||ticket!==itemSeq||active.value?.id!==tag.id)return
        if(r.code!==200||!Array.isArray(r.data?.content)){itemError.value=r.message||tr("load_failed");return}
        items.value=r.data.content;total.value=r.data.total
      }catch{if(!disposed&&ticket===itemSeq)itemError.value=tr("load_failed")}
      finally{if(!disposed&&ticket===itemSeq)itemsLoading.value=false}
    }
    async function openTag(tag:MediaTagSummary){
      if(busy.value||loading.value)return
      active.value=tag;page.value=1;await loadTagItems()
    }
    async function load(){
      const ticket=++tagSeq,retained=active.value?.id
      loading.value=true;error.value="";tags.value=[];selected.value=[];closeTag()
      try{const r=await mediaListTags()
        if(disposed||ticket!==tagSeq)return false
        if(r.code!==200||!Array.isArray(r.data)){error.value=r.message||tr("load_failed");return false}
        tags.value=r.data
        const tag=tags.value.find(t=>t.id===retained)
        if(tag){active.value=tag;page.value=1;void loadTagItems()}
        return true
      }catch{if(!disposed&&ticket===tagSeq)error.value=tr("load_failed");return false}
      finally{if(!disposed&&ticket===tagSeq)loading.value=false}
    }
    onMounted(async()=>{if(await load()){const id=Number(route.query.tag??0),tag=tags.value.find(t=>t.id===id);if(tag)void openTag(tag)}})
    async function refresh(){
      if(busy.value||loading.value)return
      if(await load()&&unknown.value){unknown.value=false;notice.value=tr("current_only")}
    }
    function toggle(tag:MediaTagSummary){if(locked.value||mergeDialog.value)return;selected.value=selected.value.includes(tag.id)?selected.value.filter(id=>id!==tag.id):[...selected.value,tag.id]}
    function sameTag(a:MediaTagSummary,b:MediaTagSummary){return a.id===b.id&&a.name===b.name&&a.item_count===b.item_count}
    async function preflight(sources:MediaTagSummary[]){
      const r=await mediaListTags()
      return r.code===200&&Array.isArray(r.data)&&sources.every(s=>r.data.some(t=>sameTag(t,s)))
    }
    function unknownResult(){unknown.value=true;notice.value=tr("unknown")}
    async function createTag(){
      const name=newTag.value.trim()
      if(locked.value||mergeDialog.value||!name)return
      busy.value=true;notice.value=""
      try{const r=await mediaCreateTag(name)
        if(disposed)return
        if(r.code!==200||!r.data||!Number.isInteger(r.data.id)||r.data.name!==name){if(!Number.isFinite(r.code)||r.code>=500||r.code===200)unknownResult();else error.value=r.message||tr("load_failed");return}
        const id=r.data.id
        if(await load()&&tags.value.some(t=>t.id===id&&t.name===name)){newTag.value="";toast.success(t("media.tag_created"));notice.value=t("media.tag_created")}
        else unknownResult()
      }catch{if(!disposed)unknownResult()}finally{if(!disposed)busy.value=false}
    }
    async function deleteTag(tag:MediaTagSummary){
      if(locked.value||mergeDialog.value)return
      busy.value=true;notice.value=""
      try{
        if(!await confirm({title:t("media.delete"),description:t("media.confirm_delete_tag",{name:tag.name,count:tag.item_count}),danger:true,confirmText:t("media.delete"),cancelText:t("media.cancel")})||disposed)return
        if(!await preflight([tag])){await load();notice.value=tr("changed");return}
        const r=await mediaDeleteTag(tag.id)
        if(disposed)return
        if(r.code!==200){if(!Number.isFinite(r.code)||r.code>=500)unknownResult();else {await load();error.value=r.message||tr("load_failed")}return}
        if(await load()&&!tags.value.some(t=>t.id===tag.id)){toast.success(t("media.tag_deleted"));notice.value=t("media.tag_deleted")}else unknownResult()
      }catch{if(!disposed)unknownResult()}finally{if(!disposed)busy.value=false}
    }
    function openMerge(){
      if(locked.value||selected.value.length<2)return
      mergeSources.value=tags.value.filter(t=>selected.value.includes(t.id));mergeTargetId.value=mergeSources.value[0]?.id??0;mergeName.value="";mergeDialog.value=true
    }
    async function merge(){
      if(locked.value||mergeSources.value.length<2)return
      const sources=mergeSources.value.slice(),target=mergeTargetId.value,name=mergeName.value.trim()
      if(target&&!sources.some(t=>t.id===target)||!target&&!name)return
      busy.value=true;notice.value=""
      try{
        if(!await preflight(sources)){mergeDialog.value=false;await load();notice.value=tr("changed");return}
        const r=await mediaMergeTags({source_ids:sources.map(t=>t.id),target_id:target||undefined,name:target?undefined:name})
        if(disposed)return
        if(r.code!==200||!r.data||!Number.isInteger(r.data.id)||(target&&r.data.id!==target)){
          if(!Number.isFinite(r.code)||r.code>=500||r.code===200)unknownResult();else error.value=r.message||tr("load_failed")
          mergeDialog.value=false;return
        }
        const result=r.data;mergeDialog.value=false
        if(await load()&&tags.value.some(t=>t.id===result.id&&t.name===result.name)&&sources.filter(s=>s.id!==result.id).every(s=>!tags.value.some(t=>t.id===s.id))){
          notice.value=t("media.tags_merged",{name:result.name});toast.success(notice.value)
          const chosen=tags.value.find(t=>t.id===result.id);if(chosen){active.value=chosen;page.value=1;void loadTagItems()}
        }else unknownResult()
      }catch{if(!disposed){unknownResult();mergeDialog.value=false}}finally{if(!disposed)busy.value=false}
    }
    return()=><div class="ol-media-management ol-review-workbench ol-tag-workbench">
      <header class="ol-library-toolbar"><div><h2 class="ol-manage-h2">{t("media.tab_tags")}</h2><p class="ol-field-help">{tr("description")}</p></div><UiButton size="small" loading={loading.value} disabled={busy.value} onClick={()=>void refresh()}>{t("global.refresh")}</UiButton></header>
      {notice.value&&<UiAlert type={unknown.value?"warning":"info"} title={notice.value} closable={false}/>}
      {error.value&&<UiAlert type="error" title={error.value} closable={false}/>}
      <div class="ol-review-grid">
        <UiCard shadow="never" class="ol-review-card">
          <div class="ol-review-toolbar"><h3>{t("media.tag_count",{count:tags.value.length})}</h3><UiTag type="info" size="small">{tr("selected")} {selected.value.length}</UiTag></div>
          <UiInput aria-label={t("media.tag_search_placeholder")} modelValue={keyword.value} placeholder={t("media.tag_search_placeholder")} disabled={busy.value||mergeDialog.value} onUpdate:modelValue={(v:string)=>{keyword.value=v;selected.value=[]}}/>
          <div class="ol-tag-new"><UiInput aria-label={t("media.tag_name_placeholder")} modelValue={newTag.value} placeholder={t("media.tag_name_placeholder")} disabled={locked.value||mergeDialog.value} onUpdate:modelValue={(v:string)=>newTag.value=v} onKeydown={(e:KeyboardEvent)=>{if(e.key==="Enter"&&!e.isComposing)void createTag()}}/><UiButton size="small" disabled={locked.value||mergeDialog.value||!newTag.value.trim()} onClick={()=>void createTag()}>{t("media.add_tag")}</UiButton></div>
          <div class="ol-review-list ol-tag-list" aria-busy={loading.value}>
            {filtered.value.map(tag=><div key={tag.id} class={["ol-tag-row",active.value?.id===tag.id&&"is-selected"]}>
              <UiCheckbox aria-label={tr("select")+" "+tag.name} modelValue={selected.value.includes(tag.id)} disabled={locked.value||mergeDialog.value} onUpdate:modelValue={()=>toggle(tag)}/>
              <button type="button" class="ol-library-select ol-tag-select" aria-pressed={active.value?.id===tag.id} disabled={busy.value||loading.value} onClick={()=>void openTag(tag)}>{tag.name}</button>
              <UiTag size="small" type="info">{tag.item_count}</UiTag><UiButton size="small" aria-label={t("media.delete")+" "+tag.name} type="danger" disabled={locked.value||mergeDialog.value} onClick={()=>void deleteTag(tag)}>{t("media.delete")}</UiButton>
            </div>)}
            {!filtered.value.length&&<div class="ol-library-empty">{loading.value?t("global.loading"):error.value?tr("load_failed"):tr("empty")}</div>}
          </div>
          <div class="ol-review-toolbar"><UiButton disabled={!selected.value.length||locked.value} onClick={()=>selected.value=[]}>{tr("clear")}</UiButton><UiButton variant="default" disabled={locked.value||selected.value.length<2} onClick={openMerge}>{t("media.merge_tags")} ({selected.value.length})</UiButton></div>
        </UiCard>
        <UiCard shadow="never" class="ol-review-card">
          {active.value?<><div class="ol-review-toolbar"><h3>{active.value.name}</h3><UiTag size="small" type="info">{t("media.item_count",{count:total.value})}</UiTag></div>
            {itemError.value&&<UiAlert type="error" title={itemError.value} closable={false}/>}
            <div class="ol-tag-records" aria-busy={itemsLoading.value}>{items.value.map(item=><div class="ol-missing-row" key={item.id}><div><strong>{item.title}</strong><p class="ol-field-help">#{item.id} · {item.year||"—"}</p></div><UiButton size="small" onClick={()=>void router.push({name:"media-item",params:{id:item.id}})}>{tr("open_item")}</UiButton></div>)}</div>
            {!items.value.length&&<div class="ol-library-empty">{itemsLoading.value?t("global.loading"):itemError.value?tr("load_failed"):tr("no_items")}</div>}
            {total.value>PAGE_SIZE&&<FilePager page={page.value} pageSize={PAGE_SIZE} total={total.value} pages={pages.value} onUpdate:page={(p:number)=>{page.value=p;void loadTagItems()}}/>}
          </>:<div class="ol-library-empty">{tr("choose_tag")}</div>}
        </UiCard>
      </div>
      <UiDialog open={mergeDialog.value} onOpenChange={(o:boolean)=>{if(!o&&!busy.value)mergeDialog.value=false}}>
        <UiDialogPortal><UiDialogBackdrop/><UiDialogPopup class="ol-tag-merge-popup" style={{"--ui-dialog-width":"480px"}}><UiDialogHeader><UiDialogTitle>{t("media.merge_tags")}</UiDialogTitle></UiDialogHeader>
          <UiDialogBody><div class="ol-dialog-stack"><p>{t("media.merge_tags_hint")}</p><strong>{tr("sources")}</strong>{mergeSources.value.map(s=><div class="ol-missing-row" key={s.id}><div>{s.name}</div><UiTag size="small">{s.item_count}</UiTag></div>)}
            <UiSelect aria-label={tr("target")} modelValue={mergeTargetId.value} disabled={busy.value} onUpdate:modelValue={(v:number)=>mergeTargetId.value=v}>
              {mergeSources.value.map(s=><UiSelectOption key={s.id} label={s.name+" ("+s.item_count+")"} value={s.id}/>)}<UiSelectOption value={0} label={t("media.new_tag")}/>
            </UiSelect>{!mergeTargetId.value&&<UiInput aria-label={t("media.tag_name_placeholder")} modelValue={mergeName.value} disabled={busy.value} onUpdate:modelValue={(v:string)=>mergeName.value=v}/>}
            <p class="ol-field-help">{tr("merge_scope")}</p>
          </div></UiDialogBody><UiDialogFooter><UiButton disabled={busy.value} onClick={()=>mergeDialog.value=false}>{t("media.cancel")}</UiButton><UiButton variant="default" loading={busy.value} disabled={locked.value||!mergeTargetId.value&&!mergeName.value.trim()} onClick={()=>void merge()}>{t("media.merge_tags")}</UiButton></UiDialogFooter>
        </UiDialogPopup></UiDialogPortal>
      </UiDialog>
    </div>
  },
})

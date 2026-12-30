import { defineComponent, onBeforeUnmount, onMounted, ref } from "vue"
import { mediaAdditionalSources, mediaAdditionalSourceFiles, type AdditionalMediaSource } from "~/api/media/additionalSources"
import type { RootPilotPage } from "~/api/media/roots"
import { t } from "~/i18n"
import { humanSize } from "~/utils/format"
import { UiButton, UiTag } from "~/ui"

export default defineComponent({
  props:{libraryId:{type:Number,required:true}},
  setup(props){
    const sources=ref<AdditionalMediaSource[]>([])
    const selected=ref<AdditionalMediaSource>()
    const page=ref<RootPilotPage>()
    const expanded=ref(false),busy=ref(false),error=ref(false)
    let controller:AbortController|undefined
    const tr=(key:string)=>t("media.additional_source_"+key)
    onBeforeUnmount(()=>controller?.abort())
    function begin(){
      controller?.abort()
      const ctl=new AbortController();controller=ctl;busy.value=true;error.value=false
      return ctl
    }
    function end(ctl:AbortController){ if(controller===ctl&&!ctl.signal.aborted)busy.value=false }
    async function load(){
      const ctl=begin()
      page.value=undefined;selected.value=undefined;sources.value=[]
      try{
        const res=await mediaAdditionalSources(props.libraryId,ctl.signal)
        if(!ctl.signal.aborted&&res.code===200&&Array.isArray(res.data))sources.value=res.data
      }catch{ /* no additional sources cannot replace the normal library */ }
      finally{end(ctl)}
    }
    async function select(source:AdditionalMediaSource,n=1){
      const ctl=begin();selected.value=source;page.value=undefined
      try{
        const res=await mediaAdditionalSourceFiles(props.libraryId,source.draftId,source.generation,n,30,ctl.signal)
        if(ctl.signal.aborted)return
        if(res.code===200&&res.data?.generation===source.generation)page.value=res.data
        else {selected.value=undefined;sources.value=sources.value.filter(s=>s.draftId!==source.draftId);error.value=true}
      }catch{if(!ctl.signal.aborted){selected.value=undefined;error.value=true}}
      finally{end(ctl)}
    }
    onMounted(load)
    function toggle(){
      expanded.value=!expanded.value
      if(expanded.value&&sources.value.length&&!page.value)void select(sources.value[0])
      if(!expanded.value){controller?.abort();busy.value=false;page.value=undefined}
    }
    return ()=> (sources.value.length||error.value)?<section aria-label={tr("title")} style={{border:"1px solid var(--ol-border)",borderRadius:"8px",padding:"8px",display:"grid",gap:"8px",marginBottom:"8px"}}>
      <div style={{display:"flex",gap:"8px",alignItems:"center",flexWrap:"wrap"}}>
        <UiButton size="small" onClick={toggle} aria-expanded={expanded.value}>{tr("title")} ({sources.value.length})</UiButton>
        <UiTag type="info">{tr("readonly")}</UiTag>
        <span class="ol-field-help">{tr("hint")}</span>
      </div>
      {expanded.value&&<>
        <div style={{display:"flex",gap:"6px",flexWrap:"wrap"}}>
          {sources.value.map(source=><UiButton key={source.draftId} size="small" disabled={busy.value} type={selected.value?.draftId===source.draftId?"primary":"default"} onClick={()=>void select(source)}>{source.path} ({source.fileCount})</UiButton>)}
          <UiButton size="small" disabled={busy.value} onClick={()=>void load()}>{tr("reload")}</UiButton>
        </div>
        {error.value&&<p role="status" class="ol-field-help">{tr("unavailable")}</p>}
        {selected.value&&page.value&&<>
          <div class="ol-field-help">{t("media.additional_source_count",{files:page.value.total,size:humanSize(selected.value.bytes)})}</div>
          <div style={{display:"grid",gap:"4px",maxHeight:"360px",overflowY:"auto"}}>
            {page.value.content.map(file=><div key={file.ordinal} style={{borderTop:"1px solid var(--ol-border)",paddingTop:"4px",display:"flex",alignItems:"baseline",gap:"8px",flexWrap:"wrap"}}>
              <span style={{flex:1,minWidth:"0",overflowWrap:"anywhere"}}>{file.relativePath}</span>
              <span class="ol-field-help">{humanSize(file.size)}</span>
              <a href={"/files?path="+encodeURIComponent(file.path)+"&preview=video"} target="_blank" rel="noopener noreferrer">{tr("open")}</a>
            </div>)}
            {page.value.total===0&&<p class="ol-field-help">{tr("empty")}</p>}
          </div>
          <div style={{display:"flex",gap:"8px",alignItems:"center"}}>
            <UiButton size="small" disabled={busy.value||page.value.page<=1} onClick={()=>void select(selected.value!,page.value!.page-1)}>{tr("prev")}</UiButton>
            <span>{page.value.page} / {Math.max(1,Math.ceil(page.value.total/page.value.perPage))}</span>
            <UiButton size="small" disabled={busy.value||page.value.page*page.value.perPage>=page.value.total} onClick={()=>void select(selected.value!,page.value!.page+1)}>{tr("next")}</UiButton>
          </div>
        </>}
      </>}
    </section>:null
  }
})

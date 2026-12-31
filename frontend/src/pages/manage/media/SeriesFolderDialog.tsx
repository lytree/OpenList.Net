import { computed, defineComponent, onBeforeUnmount, onMounted, ref } from "vue"
import { http } from "~/api/client"
import FolderPickerDialog from "~/components/FolderPickerDialog"
import { t } from "~/i18n"
import { confirm, toast, UiAlert, UiButton, UiDialog, UiDialogBackdrop, UiDialogBody, UiDialogFooter,
  UiDialogHeader, UiDialogPopup, UiDialogPortal, UiDialogTitle, UiInput, UiTag } from "~/ui"
import "./mediaManagement.scss"

interface Preview {
  version: string
  total: number
  unnumbered: number
  rows: { path: string; destination: string; season?: number; episode?: number }[]
}
type BoundPreview = {data:Preview;path:string;enabled:boolean}
export default defineComponent({
  props: {id:{type:Number,required:true},root:{type:String,required:true},name:{type:String,required:true}},
  emits:["close","changed"],
  setup(props,{emit}){
    const url="/media/manage/library/libraries/"+props.id+"/series-folders"
    const paths=ref<string[]>([]),path=ref(""),picker=ref(false),busy=ref(true),ready=ref(false),error=ref(""),notice=ref("")
    const preview=ref<BoundPreview>(),unknown=ref<{path:string;enabled:boolean}>()
    const selected=computed(()=>path.value.trim().replace(/\/{2,}/g,"/").replace(/(.+)\/$/,"$1"))
    const enabled=computed(()=>!paths.value.includes(selected.value))
    const action=computed(()=>t(enabled.value?"media.manage.series_apply":"media.manage.series_remove"))
    const tr=(k:string)=>t("media.manage.series_"+k)
    let disposed=false
    onBeforeUnmount(()=>{disposed=true})
    function choose(dir:string){if(busy.value||unknown.value)return;path.value=dir;preview.value=undefined;notice.value=""}
    async function load(){
      try{
        const res=await http.get<string[]>(url)
        if(disposed)return false
        if(res.code===200&&Array.isArray(res.data)){paths.value=res.data;ready.value=true;return true}
        error.value=res.message||tr("load_failed")
      }catch{if(!disposed)error.value=tr("load_failed")}
      if(!disposed){ready.value=false;paths.value=[]}
      return false
    }
    onMounted(async()=>{try{await load()}finally{if(!disposed)busy.value=false}})
    async function refresh(){
      if(busy.value)return
      busy.value=true;error.value="";preview.value=undefined
      try{
        if(await load()&&unknown.value){
          const expected=unknown.value
          notice.value=paths.value.includes(expected.path)===expected.enabled?tr("observed_expected"):tr("observed_other")
          unknown.value=undefined
          path.value="";emit("changed")
        }
      }finally{if(!disposed)busy.value=false}
    }
    async function submit(){
      if(busy.value||!ready.value||unknown.value||!selected.value)return
      const target=selected.value,desired=enabled.value,bound=preview.value
      if(bound&&(bound.path!==target||bound.enabled!==desired)){preview.value=undefined;error.value=tr("stale");return}
      busy.value=true;error.value="";notice.value=""
      try{
        const res=await http.post<Preview>(url,{path:target,enabled:desired,version:bound?.data.version})
        if(disposed)return
        if(res.code!==200){
          preview.value=undefined
          if(bound&&(!Number.isFinite(res.code)||res.code>=500)){unknown.value={path:target,enabled:desired};error.value=tr("receipt_unknown")}
          else {error.value=res.message==="root_conflict"?t("media.retention.root_conflict"):res.message||tr("load_failed");if(res.code===409)await load()}
        }else if(!bound){
          const data=res.data
          if(!data||typeof data.version!=="string"||!data.version||!Number.isFinite(data.total)||!Array.isArray(data.rows)){error.value=tr("stale");return}
          preview.value={data,path:target,enabled:desired}
        }else{
          preview.value=undefined
          // The endpoint returns a preview-shaped receipt, not a durable request id.
          // Read the current directory configuration instead of reusing the old preview.
          if(await load()&&paths.value.includes(target)===desired){
            toast.success(tr("saved"));notice.value=tr("saved");path.value="";emit("changed")
          }else{unknown.value={path:target,enabled:desired};error.value=tr("receipt_unknown")}
        }
      }catch{if(!disposed){preview.value=undefined;if(bound){unknown.value={path:target,enabled:desired};error.value=tr("receipt_unknown")}else error.value=tr("load_failed")}}
      finally{if(!disposed)busy.value=false}
    }
    async function close(){
      if(busy.value)return
      if(unknown.value&&!await confirm({title:tr("close_unknown"),description:tr("receipt_unknown"),confirmText:t("media.cancel"),cancelText:tr("refresh")}))return
      emit("close")
    }
    return()=> <>
      <UiDialog open={true} onOpenChange={(open:boolean)=>{if(!open)void close()}}>
        <UiDialogPortal><UiDialogBackdrop/>
          <UiDialogPopup class="ol-series-popup" style={{"--ui-dialog-width":"720px"}}>
            <UiDialogHeader><UiDialogTitle>{tr("folders")} · {props.name}</UiDialogTitle></UiDialogHeader>
            <UiDialogBody><div class="ol-series-grid">
              <UiAlert type="info" title={tr("hint")} closable={false}/>
              <div class="ol-review-toolbar"><h3>{tr("configured")} · {paths.value.length}</h3><UiButton size="small" loading={busy.value} onClick={()=>void refresh()}>{tr("refresh")}</UiButton></div>
              {error.value&&<UiAlert type="error" title={error.value} closable={false}/>}
              {notice.value&&<UiAlert type="info" title={notice.value} closable={false}/>}
              <div class="ol-missing-rows">
                {paths.value.map(dir=><div key={dir} class="ol-missing-row"><div><strong class="ol-mono">{dir}</strong></div><UiButton size="small" disabled={busy.value||!ready.value||!!unknown.value} onClick={()=>{choose(dir);void submit()}}>{tr("undo_preview")}</UiButton></div>)}
                {ready.value&&!paths.value.length&&<div class="ol-field-help">{tr("none")}</div>}
              </div>
              <div class="ol-series-target">
                <UiInput modelValue={path.value} disabled={busy.value||!ready.value||!!unknown.value} placeholder={props.root} aria-label={t("media.field_path")} onUpdate:modelValue={choose}/>
                <UiButton disabled={busy.value||!ready.value||!!unknown.value} onClick={()=>picker.value=true}>{tr("pick")}</UiButton>
              </div>
              {preview.value&&<section class="ol-series-preview">
                <div class="ol-review-toolbar"><strong>{action.value} · {t("media.manage.series_count",{count:preview.value.data.total})}</strong><UiTag type="info" size="small">{tr("preview_version")}</UiTag></div>
                <p class="ol-mono">{preview.value.path}</p>
                {preview.value.data.total===0&&<div>{tr("empty")}</div>}
                {preview.value.data.unnumbered>0&&<UiAlert type="warning" title={t("media.manage.series_unknown",{count:preview.value.data.unnumbered})} closable={false}/>}
                <div class="ol-series-rows">{preview.value.data.rows.map(row=><div key={row.path}><span class="ol-mono">{row.path}</span><span>{row.season!=null?"S"+row.season+"E"+(row.episode??"?"):row.destination}</span></div>)}</div>
                <div class="ol-field-help">{tr("notes")}</div>
              </section>}
            </div></UiDialogBody>
            <UiDialogFooter><UiButton disabled={busy.value} onClick={()=>void close()}>{t("media.cancel")}</UiButton><UiButton variant="default" loading={busy.value} disabled={!selected.value||busy.value||!ready.value||!!unknown.value} onClick={()=>void submit()}>{preview.value?action.value:tr("preview")}</UiButton></UiDialogFooter>
          </UiDialogPopup>
        </UiDialogPortal>
      </UiDialog>
      <FolderPickerDialog visible={picker.value} initialDir={props.root} title={tr("pick")} onUpdate:visible={(value:boolean)=>picker.value=value} onChosen={choose}/>
    </>
  },
})

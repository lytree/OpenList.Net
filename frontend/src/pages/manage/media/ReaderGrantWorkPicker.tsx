import { defineComponent, onBeforeUnmount, ref, watch } from "vue"
import { getToken } from "~/api/client"
import { readReaderGrantWorks } from "~/api/media/readerGrants"
import { t } from "~/i18n"
import { UiAlert, UiButton, UiDialog, UiDialogBackdrop, UiDialogBody, UiDialogFooter, UiDialogHeader, UiDialogPopup, UiDialogPortal, UiDialogTitle, UiSelect, UiSelectOption } from "~/ui"

export default defineComponent({
  name:"ReaderGrantWorkPicker",
  props:{disabled:{type:Boolean,default:false},onOpenWork:{type:Function,required:true}},
  setup(props){
    const tr=(key:string)=>t("media.reader_grants."+key)
    const ready=ref(false),open=ref(false),busy=ref(false),error=ref(""),selected=ref(0)
    const works=ref<Array<{itemId:number;title:string}>>([]),next=ref<number|null>(null),previous=ref<number[]>([]),cursor=ref(0)
    let sequence=0
    async function load(after=0){
      const seq=++sequence,token=getToken()
      busy.value=true;selected.value=0;error.value="";works.value=[];next.value=null
      try{
        const r=await readReaderGrantWorks(after||undefined)
        if(seq!==sequence||token!==getToken())return
        if(r.code!==200||!Array.isArray(r.data?.works)||r.data.works.some(w=>!Number.isSafeInteger(w.itemId)||w.itemId<=after||typeof w.title!=="string")){
          ready.value=false;open.value=false;return
        }
        ready.value=true;works.value=r.data.works;cursor.value=after;next.value=r.data.nextAfterId
      }catch{if(seq===sequence&&token===getToken()){ready.value=false;open.value=false}}
      finally{if(seq===sequence&&token===getToken())busy.value=false}
    }
    watch(getToken,()=>{sequence++;ready.value=false;open.value=false;works.value=[];selected.value=0;previous.value=[];cursor.value=0;next.value=null;busy.value=false;if(getToken())void load()},{immediate:true})
    onBeforeUnmount(()=>{sequence++})
    function show(){if(!ready.value||props.disabled||busy.value)return;open.value=true;previous.value=[];void load()}
    function forward(){if(busy.value||!next.value)return;previous.value.push(cursor.value);void load(next.value)}
    function backward(){if(busy.value||!previous.value.length)return;void load(previous.value.pop()??0)}
    function choose(){if(busy.value||!works.value.some(w=>w.itemId===selected.value))return;open.value=false;props.onOpenWork(selected.value)}
    return()=><>
      {ready.value&&<UiButton size="small" disabled={props.disabled||busy.value} onClick={show}>{tr("title")}</UiButton>}
      <UiDialog open={open.value} onOpenChange={(value:boolean)=>{if(!value&&!busy.value)open.value=false}}>
        <UiDialogPortal><UiDialogBackdrop/><UiDialogPopup>
          <UiDialogHeader><UiDialogTitle>{tr("work_picker")}</UiDialogTitle></UiDialogHeader>
          <UiDialogBody><div class="ol-dialog-stack">
            <div class="ol-field-help">{tr("work_picker_notice")}</div>
            {error.value&&<UiAlert type="error" title={error.value} closable={false}/>}
            <UiSelect modelValue={selected.value||undefined} placeholder={tr("select_work")} disabled={busy.value} onUpdate:modelValue={v=>selected.value=Number(v)||0}>
              {works.value.map(w=><UiSelectOption key={w.itemId} value={w.itemId} label={w.title+" (#"+w.itemId+")"}/>)}
            </UiSelect>
            {!busy.value&&works.value.length===0&&<div class="ol-field-help">{tr("no_works")}</div>}
          </div></UiDialogBody>
          <UiDialogFooter>
            <UiButton disabled={busy.value} onClick={()=>{open.value=false}}>{t("global.close")}</UiButton>
            <UiButton disabled={busy.value||!previous.value.length} onClick={backward}>{tr("previous")}</UiButton>
            <UiButton disabled={busy.value||!next.value} onClick={forward}>{tr("next")}</UiButton>
            <UiButton type="primary" disabled={busy.value||!selected.value} onClick={choose}>{tr("open_work")}</UiButton>
          </UiDialogFooter>
        </UiDialogPopup></UiDialogPortal>
      </UiDialog>
    </>
  },
})

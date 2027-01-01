import { computed, defineComponent, onBeforeUnmount, ref, watch, type PropType } from "vue"
import { getToken } from "~/api/client"
import { listUsers } from "~/api/admin"
import { GRAPH_EMPTY_UNIT, isReaderGrant, readReaderGrants, sameGrant, writeReaderGrant, type ReaderGrant, type ReaderGrantKey, type ReaderGrantRequest, type ReaderGrantScope } from "~/api/media/readerGrants"
import type { GraphStatus } from "~/api/media/resourceGraph"
import { t } from "~/i18n"
import { UiAlert, UiButton, UiSelect, UiSelectOption, UiTag, confirm } from "~/ui"

const scopes:ReaderGrantScope[]=["library","work","unit","source"]
function normalizedGrant(value:unknown):ReaderGrant|undefined {
  if(isReaderGrant(value))return value
  if(!value||typeof value!=="object")return undefined
  const row=Object.fromEntries(Object.entries(value).map(([k,v])=>[k.charAt(0).toLowerCase()+k.slice(1),v]))
  return isReaderGrant(row)?row:undefined
}
function scopeOf(row:ReaderGrantKey):ReaderGrantScope {
  return !row.itemId?"library":row.unitId===GRAPH_EMPTY_UNIT?"work":row.fileId?"source":"unit"
}

export default defineComponent({
  name:"ReaderGrantPanel",
  props:{status:{type:Object as PropType<GraphStatus>,required:true},onLockChanged:{type:Function,default:()=>{}}},
  setup(props){
    const tr=(key:string)=>t("media.reader_grants."+key)
    const library=ref(0), user=ref(0), scope=ref<ReaderGrantScope|"">(""), unit=ref(""), file=ref(0)
    const accounts=ref<Array<{id:number;name:string}>>([]), rows=ref<ReaderGrant[]>([])
    const available=ref(false), busy=ref(false), confirming=ref(false), message=ref(""), error=ref("")
    const pending=ref<{request:ReaderGrantRequest;token:string;item:number}|null>(null)
    let sequence=0
    const enabled=computed(()=>props.status.readerGrantsEnabled===true&&!!getToken())
    const locked=computed(()=>busy.value||confirming.value||pending.value!==null)
    watch(locked,value=>props.onLockChanged(value),{immediate:true})
    const memberships=computed(()=>props.status.memberships??[])
    const selectedMembership=computed(()=>memberships.value.find(x=>x.libraryId===library.value))
    const canGrant=computed(()=>available.value&&selectedMembership.value?.status==="included"&&!selectedMembership.value?.reason&&!props.status.ownershipArchived)
    const approvedFiles=computed(()=>props.status.files?.filter(f=>selectedMembership.value?.plannedFileIds.includes(f.fileId)&&
      f.availability==="Available"&&!!f.resourceId&&!!f.unitId)??[])
    const approvedUnits=computed(()=>props.status.units?.filter(u=>approvedFiles.value.some(f=>f.unitId===u.unitId))??[])
    const visibleRows=computed(()=>rows.value.filter(r=>r.itemId===0||r.itemId===props.status.itemId))
    const selectedKey=computed<ReaderGrantKey|null>(()=>{
      if(!canGrant.value||!accounts.value.some(a=>a.id===user.value)||!scope.value)return null
      const base={libraryId:library.value,userId:user.value,itemId:scope.value==="library"?0:props.status.itemId,unitId:GRAPH_EMPTY_UNIT,fileId:0}
      if(scope.value==="library"||scope.value==="work")return base
      if(!approvedUnits.value.some(x=>x.unitId===unit.value))return null
      if(scope.value==="unit")return {...base,unitId:unit.value}
      if(!approvedFiles.value.some(x=>x.fileId===file.value&&x.unitId===unit.value))return null
      return {...base,unitId:unit.value,fileId:file.value}
    })
    const current=computed(()=>selectedKey.value?rows.value.find(r=>sameGrant(r,selectedKey.value!)):undefined)

    function resetFields(){user.value=0;scope.value="";unit.value="";file.value=0}
    function clear(){
      sequence++; library.value=0; resetFields(); rows.value=[]; accounts.value=[]; available.value=false
      pending.value=null;busy.value=false;confirming.value=false;message.value="";error.value=""
    }
    watch(()=>[getToken(),props.status.itemId,props.status.readerGrantsEnabled],clear)
    onBeforeUnmount(()=>{clear();props.onLockChanged(false)})
    const still=(seq:number,token:string,item:number)=>seq===sequence&&token===getToken()&&item===props.status.itemId&&enabled.value
    async function load(target:number,keepMessage=false){
      if(!enabled.value||pending.value||!memberships.value.some(x=>x.libraryId===target))return
      const seq=++sequence,token=getToken(),item=props.status.itemId
      busy.value=true; available.value=false; rows.value=[];accounts.value=[];error.value=""
      if(!keepMessage)message.value=""
      resetFields()
      try{
        const r=await readReaderGrants(target)
        if(!still(seq,token,item)||target!==library.value)return
        if(r.code!==200||!Array.isArray(r.data)||r.data.some(x=>!isReaderGrant(x)||x.libraryId!==target)){
          error.value=tr("unavailable");return
        }
        rows.value=r.data
        // Account information is deliberately not queried before the protected ACL GET succeeds.
        const a=await listUsers()
        if(!still(seq,token,item)||target!==library.value)return
        if(a.code!==200||!Array.isArray(a.data?.content)){error.value=tr("accounts_failed");return}
        accounts.value=a.data.content.filter(x=>Number.isSafeInteger(x.id)&&x.id>0&&!x.disabled).map(x=>({id:x.id,name:x.username}))
        available.value=true
      }catch{if(still(seq,token,item))error.value=tr("unavailable")}
      finally{if(still(seq,token,item))busy.value=false}
    }
    function changeLibrary(value:unknown){if(locked.value)return;library.value=Number(value)||0;resetFields();rows.value=[];accounts.value=[];available.value=false;message.value="";error.value="";if(library.value)void load(library.value)}
    function accountName(id:number){return id===0?tr("anonymous"):accounts.value.find(a=>a.id===id)?.name??"#"+id}
    function describe(key:ReaderGrantKey){
      const type=scopeOf(key)
      const member=memberships.value.find(x=>x.libraryId===key.libraryId)
      return [accountName(key.userId)+" (#"+key.userId+")",member?.libraryName??"#"+key.libraryId,tr(type),
        key.itemId?props.status.title??"#"+key.itemId:"",
        type==="unit"||type==="source"?props.status.units?.find(x=>x.unitId===key.unitId)?.versionLabel??key.unitId:"",
        key.fileId?props.status.files?.find(f=>f.fileId===key.fileId)?.path??"#"+key.fileId:""].filter(Boolean).join(" · ")
    }
    async function ask(key:ReaderGrantKey,allow:boolean,revision:number|null){
      if(!enabled.value||locked.value||!available.value||key.libraryId!==library.value)return
      if(allow&&(!canGrant.value||key.userId<=0||!selectedKey.value||!sameGrant(key,selectedKey.value)))return
      if(!allow&&!rows.value.some(r=>sameGrant(r,key)&&r.allowed&&r.revision===revision))return
      const seq=sequence,token=getToken(),item=props.status.itemId
      confirming.value=true
      try{
        const accepted=await confirm({title:tr(allow?"confirm_allow":"confirm_revoke"),description:describe(key)+"\n"+tr("scope_notice"),danger:!allow,confirmText:t("global.confirm"),cancelText:t("global.cancel")})
        if(!accepted||!still(seq,token,item)||key.libraryId!==library.value)return
        pending.value={request:{...key,allowed:allow,expectedRevision:revision,requestId:crypto.randomUUID()},token,item}
      }finally{if(still(seq,token,item))confirming.value=false}
      if(pending.value)void send()
    }
    async function send(){
      const command=pending.value
      if(!enabled.value||busy.value||confirming.value||!command||command.token!==getToken()||command.item!==props.status.itemId)return
      const seq=++sequence,token=getToken(),item=props.status.itemId
      busy.value=true;error.value="";message.value=""
      try{
        const r=await writeReaderGrant(command.request)
        if(!still(seq,token,item)||pending.value!==command)return
        const grant=normalizedGrant(r.data)
        if(r.code===200&&grant&&sameGrant(grant,command.request)&&grant.allowed===command.request.allowed&&
          grant.revision===(command.request.expectedRevision??0)+1){
          pending.value=null; busy.value=false;message.value=tr("saved")
          await load(command.request.libraryId,true);return
        }
        if(r.code===undefined||r.code===-1||r.code>=500||r.code===200){error.value=tr("unknown");return}
        pending.value=null;busy.value=false
        if(r.code===403||r.code===401){clear();error.value=tr("unavailable");return}
        await load(command.request.libraryId);if(token===getToken()&&item===props.status.itemId)error.value=tr("conflict")
      }catch{if(still(seq,token,item))error.value=tr("unknown")}
      finally{if(still(seq,token,item))busy.value=false}
    }
    return()=>enabled.value&&<section class="ol-graph-facts" data-reader-grants>
      <strong>{tr("title")}</strong>
      <div class="ol-field-help">{tr("scope_notice")}</div>
      {error.value&&<UiAlert type="error" title={error.value} closable={false}/>}
      {message.value&&<UiAlert type="success" title={message.value} closable={false}/>}
      <label>{tr("library")}</label>
      <div data-reader-library><UiSelect modelValue={library.value||undefined} placeholder={tr("select_library")} disabled={locked.value} onUpdate:modelValue={changeLibrary}>
        {memberships.value.map(m=><UiSelectOption key={m.libraryId} value={m.libraryId} label={(m.libraryName??"#"+m.libraryId)+(m.status!=="included"?" · "+tr("historical"):"")}/>)}
      </UiSelect></div>
      {available.value&&<>
        {visibleRows.value.length===0&&<div class="ol-field-help">{tr("empty")}</div>}
        {visibleRows.value.map(row=><div class="ol-graph-membership-row" key={[row.userId,row.itemId,row.unitId,row.fileId].join("/")}>
          <div class="ol-graph-path"><div>{describe(row)}</div><div class="ol-field-help">{tr("revision")} {row.revision} · {new Date(row.changedAt).toLocaleString()}</div></div>
          <div class="ol-graph-membership-actions"><UiTag size="small" type={row.allowed?"success":"info"}>{tr(row.allowed?"allowed":"revoked")}</UiTag>
            {row.allowed&&<UiButton size="small" disabled={locked.value} aria-label={tr("revoke")+" "+describe(row)} onClick={()=>void ask(row,false,row.revision)}>{tr("revoke")}</UiButton>}</div>
        </div>)}
        {canGrant.value&&<>
          <label>{tr("account")}</label>
          <div data-reader-account><UiSelect modelValue={user.value||undefined} placeholder={tr("select_account")} disabled={locked.value} onUpdate:modelValue={v=>{if(!locked.value){resetFields();user.value=Number(v)||0}}}>
            {accounts.value.map(a=><UiSelectOption key={a.id} value={a.id} label={a.name+" (#"+a.id+")"}/>)}
          </UiSelect></div>
          <label>{tr("scope")}</label>
          <div data-reader-scope><UiSelect modelValue={scope.value||undefined} placeholder={tr("select_scope")} disabled={locked.value||!user.value} onUpdate:modelValue={v=>{if(!locked.value&&scopes.includes(v as ReaderGrantScope)){scope.value=v as ReaderGrantScope;unit.value="";file.value=0}}}>
            {scopes.map(s=><UiSelectOption key={s} value={s} label={tr(s)}/>)}
          </UiSelect></div>
          {(scope.value==="unit"||scope.value==="source")&&<div data-reader-unit><UiSelect modelValue={unit.value||undefined} placeholder={tr("select_unit")} disabled={locked.value} onUpdate:modelValue={v=>{if(!locked.value){unit.value=String(v??"");file.value=0}}}>
            {approvedUnits.value.map(u=><UiSelectOption key={u.unitId} value={u.unitId} label={u.versionLabel||u.unitId}/>)}
          </UiSelect></div>}
          {scope.value==="source"&&<div data-reader-file><UiSelect modelValue={file.value||undefined} placeholder={tr("select_source")} disabled={locked.value||!unit.value} onUpdate:modelValue={v=>{if(!locked.value)file.value=Number(v)||0}}>
            {approvedFiles.value.filter(f=>f.unitId===unit.value).map(f=><UiSelectOption key={f.fileId} value={f.fileId} label={f.path}/>)}
          </UiSelect></div>}
          <UiButton type="primary" disabled={locked.value||!selectedKey.value||current.value?.allowed===true} onClick={()=>{if(selectedKey.value)void ask(selectedKey.value,true,current.value?.revision??null)}}>{tr("allow")}</UiButton>
        </>}
      </>}
      {pending.value&&<UiButton type="primary" loading={busy.value} disabled={busy.value} onClick={()=>void send()}>{tr("retry")}</UiButton>}
      {library.value>0&&!pending.value&&<UiButton disabled={locked.value} onClick={()=>void load(library.value)}>{tr("refresh")}</UiButton>}
    </section>
  },
})

import assert from "node:assert/strict"
import { mkdirSync, mkdtempSync, writeFileSync, readFileSync, existsSync, unlinkSync } from "node:fs"
import { join } from "node:path"
import { tmpdir } from "node:os"
import { randomUUID } from "node:crypto"
const {BASE,ADMIN_PASS,QA_ISOLATED}=process.env
assert.equal(QA_ISOLATED,"1")
const u=new URL(BASE);assert.equal(u.hostname,"127.0.0.1");assert.notEqual(u.port,"5244");assert(ADMIN_PASS)
let token
async function req(path,body,expected=200){
  const r=await fetch(BASE+"/api/"+path,{method:body===undefined?"GET":"POST",
    headers:{"Content-Type":"application/json",Authorization:token??""},body:body===undefined?undefined:JSON.stringify(body)})
  assert.equal(r.status,200,path)
  const j=await r.json();assert.equal(j.code,expected,path+" "+JSON.stringify(j));return j.data
}
token=(await req("auth/login",{username:"admin",password:ADMIN_PASS})).token
const root=mkdtempSync(join(tmpdir(),"ol-cleanup-root-proof-"))
for(const dir of ["library/live","library/missing","other","trash"])mkdirSync(join(root,dir),{recursive:true})
const live=join(root,"library/live/a.mp4"),missing=join(root,"library/missing/b.mp4")
const liveBytes=Buffer.from([3,5,7,9]);writeFileSync(live,liveBytes);writeFileSync(missing,Buffer.from([2,4,6]))
const mount="/qa-cleanup-proof-"+Date.now()
await req("admin/storage/create",{mount_path:mount,driver:"Local",addition:JSON.stringify({root_folder_path:root})})
const libs="media/manage/library/libraries"
const lib=await req(libs,{name:"QA Cleanup Proof",path:mount+"/library",type:2,auto_scan:false,private:true})
const base=libs+"/"+lib.id
await req("media/manage/organize/libraries/"+lib.id+"/trash",{directory:mount+"/trash"})
async function scan(){
  await req(base+"/scan",{})
  let state
  for(let i=0;i<150;i++){state=await req(base+"/scan");if(state.state!=="running")break;await new Promise(r=>setTimeout(r,200))}
  assert.equal(state.state,"completed");assert.equal(state.coverage,"complete")
}
await scan()
const original=(await req("media/items?library_id="+lib.id)).content
assert.equal(original.length,2)
const liveItem=original.find(i=>i.directory_path.endsWith("/live")),missingItem=original.find(i=>i.directory_path.endsWith("/missing"))
assert(liveItem&&missingItem)
unlinkSync(missing) // only synthetic QA input created above
await scan()
const cleanup="media/manage/cleanup"
async function rows(){return (await req(cleanup+"/missing?libraryId="+lib.id)).content}
const row=(await rows()).find(r=>r.itemId===missingItem.id)
assert(row&&row.allowedActions.includes("remove"))
const selection={libraryId:lib.id,action:"remove",targets:[{targetType:row.targetType,targetId:row.targetId,revision:row.revision}]}
const old=await req(cleanup+"/missing/preview",selection);assert.equal(old.executable,1)
await req(base+"/update",{include_regexes:".*"})
const skipped=await req(cleanup+"/missing/confirm",{...selection,previewId:old.previewId,requestId:randomUUID()})
assert.equal(skipped.removed,0);assert.equal(skipped.skipped,1);assert.equal(skipped.rows[0].reason,"root_conflict")
await req(cleanup+"/orphans/delete",{item_ids:[missingItem.id]},409)
assert.deepEqual(readFileSync(live),liveBytes)
await scan()
const freshRow=(await rows()).find(r=>r.itemId===missingItem.id)
assert(freshRow&&freshRow.allowedActions.includes("remove"))
const freshSelection={...selection,targets:[{targetType:freshRow.targetType,targetId:freshRow.targetId,revision:freshRow.revision}]}
const fresh=await req(cleanup+"/missing/preview",freshSelection);assert.equal(fresh.executable,1)
const done=await req(cleanup+"/missing/confirm",{...freshSelection,previewId:fresh.previewId,requestId:randomUUID()})
assert.equal(done.removed,1)
const other=await req(libs,{name:"QA Shared Trash Owner",path:mount+"/other",type:2,auto_scan:false,private:true})
await req("media/manage/organize/libraries/"+other.id+"/trash",{directory:mount+"/trash"})
const sentinel=join(root,"trash/keep-this.bin");writeFileSync(sentinel,Buffer.from([90,91]))
await req(cleanup+"/trash/empty",{library_id:lib.id},409)
await req(cleanup+"/trash/empty/preview",{library_id:lib.id},409)
assert.deepEqual(readFileSync(sentinel),Buffer.from([90,91]))
const itemDelete=cleanup+"/items/"+liveItem.id+"/delete"
await req(itemDelete,{delete_files:true},409)
const itemPreview=await req(itemDelete+"/preview",{})
assert.equal(itemPreview.files.length,1)
assert.equal(itemPreview.permanent,false)
assert(existsSync(live))
await req(itemDelete,{delete_files:true,token:itemPreview.token,confirm_permanent:false})
await req(itemDelete,{delete_files:true,token:itemPreview.token,confirm_permanent:false},409)
assert.equal(existsSync(live),false)
assert.deepEqual(readFileSync(join(root,"trash",mount.slice(1),"library/live/a.mp4")),liveBytes)
assert.deepEqual(readFileSync(sentinel),Buffer.from([90,91]))
console.log("PASS old missing preview and orphan cleanup rejected after root version change; fresh scan allows missing row removal; shared trash empty rejected and verified direct delete moves only synthetic file")

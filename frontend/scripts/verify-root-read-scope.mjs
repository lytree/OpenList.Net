import assert from "node:assert/strict"
import {mkdirSync,mkdtempSync,writeFileSync,readFileSync} from "node:fs"
import {join} from "node:path"
import {tmpdir} from "node:os"
import {randomUUID} from "node:crypto"
const {BASE,ADMIN_PASS,QA_ISOLATED}=process.env
assert.equal(QA_ISOLATED,"1");const u=new URL(BASE);assert.equal(u.hostname,"127.0.0.1");assert.notEqual(u.port,"5244");assert(ADMIN_PASS)
let token
async function raw(path,body,method=body===undefined?"GET":"POST"){
  return fetch(BASE+"/api/"+path,{method,headers:{"Content-Type":"application/json",Authorization:token??""},body:body===undefined?undefined:JSON.stringify(body)})
}
async function api(path,body,code=200){
  const r=await raw(path,body);assert.equal(r.status,200,path+" "+r.status)
  const j=await r.json();assert.equal(j.code,code,path+" "+JSON.stringify(j));return j.data
}
token=(await api("auth/login",{username:"admin",password:ADMIN_PASS})).token
const path=mkdtempSync(join(tmpdir(),"ol-root-read-"))
for(const d of ["host/primary/safe","host/primary/blocked","mounted"])mkdirSync(join(path,d),{recursive:true})
const good=Buffer.from([1,2,3]),fallback=Buffer.from([4,4]),mounted=Buffer.from([9,8,7])
writeFileSync(join(path,"host/primary/safe/item.mp4"),good)
writeFileSync(join(path,"host/primary/blocked/old.mp4"),fallback)
writeFileSync(join(path,"mounted/old.mp4"),mounted)
const base="/qa-read-"+Date.now(), safePath=base+"/primary/safe/item.mp4", blockedPath=base+"/primary/blocked/old.mp4"
async function mount(vfs,local){
  await api("admin/storage/create",{mount_path:vfs,driver:"Local",addition:JSON.stringify({root_folder_path:join(path,local)})})
  return (await api("admin/storage/list")).content.find(s=>s.mount_path===vfs).id
}
await mount(base,"host")
const child=await mount(base+"/primary/blocked","mounted")
const lib=await api("media/manage/library/libraries",{name:"QA Read Boundary",path:base+"/primary",type:2,auto_scan:false})
const assoc="media/manage/association/libraries/"+lib.id+"/selection"
const preview=await api(assoc+"/preview",{paths:[safePath,blockedPath]})
await api(assoc+"/confirm",{previewId:preview.previewId,requestId:randomUUID(),paths:[safePath,blockedPath]})
const links=await api("media/manage/association/files/links",{paths:[safePath,blockedPath]})
const safe=links.find(r=>r.path===safePath), blocked=links.find(r=>r.path===blockedPath)
assert(safe&&blocked)
const selection={itemId:safe.itemId,fileId:safe.fileId}
const code=await api("media/playback/mpv/request",selection)
const guid=s=>s.replace(/^(........)(....)(....)(....)(............)$/,"$1-$2-$3-$4-$5")
const display="media/manage/association/files/"+safe.fileId+"/display"
await api(display,{libraryId:lib.id,itemId:safe.itemId,path:safePath,revision:safe.revision,hidden:true,requestId:randomUUID()})
assert.equal((await raw("media/playback/mpv/consume",{code:guid(code)})).status,404)
assert.equal((await raw("media/playback/mpv/consume",{code:guid(code)})).status,404)
const stream=(item,p)=>"media/items/"+item+"/stream?file="+encodeURIComponent(p)
for(const method of ["GET","HEAD"])assert.equal((await raw(stream(safe.itemId,safePath),undefined,method)).status,404)
const hidden=(await api("media/manage/association/files/links",{paths:[safePath]}))[0]
await api(display,{libraryId:lib.id,itemId:safe.itemId,path:safePath,revision:hidden.revision,hidden:false,requestId:randomUUID()})
const valid=await api("media/playback/mpv/request",selection)
assert.deepEqual(await api("media/playback/mpv/consume",{code:guid(valid)}),[safe.itemId,safe.fileId])
assert.equal((await raw("media/playback/mpv/consume",{code:guid(valid)})).status,404)
let r=await raw(stream(blocked.itemId,blockedPath));assert.equal(r.status,200);assert.deepEqual(Buffer.from(await r.arrayBuffer()),mounted)
const old=await api("media/playback/mpv/request",{itemId:blocked.itemId,fileId:blocked.fileId})
await api("admin/storage/disable?id="+child,{})
assert.equal((await raw("media/playback/mpv/consume",{code:guid(old)})).status,404)
assert.equal((await api("media/items/"+blocked.itemId+"/files")).length,0)
assert(!(await api("media/playback/locate",{path:blockedPath})).itemId)
for(const method of ["GET","HEAD"])assert.equal((await raw(stream(blocked.itemId,blockedPath),undefined,method)).status,404)
r=await raw(stream(safe.itemId,safePath));assert.equal(r.status,200);assert.deepEqual(Buffer.from(await r.arrayBuffer()),good)
assert.deepEqual(readFileSync(join(path,"host/primary/blocked/old.mp4")),fallback)
assert.deepEqual(readFileSync(join(path,"mounted/old.mp4")),mounted)
console.log("PASS real Kestrel root read boundary: GET/HEAD suppression, one-time mpv ticket revalidation, disabled child never falls through, valid file unchanged")

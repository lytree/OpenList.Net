import assert from "node:assert/strict"
import { readFileSync } from "node:fs"
import { randomUUID } from "node:crypto"
const {BASE, ADMIN_PASS, QA_ISOLATED, QA_RESTART_FILE}=process.env
assert.equal(QA_ISOLATED,"1");assert(ADMIN_PASS&&QA_RESTART_FILE)
const url=new URL(BASE);assert.equal(url.hostname,"127.0.0.1");assert.notEqual(url.port,"5244")
const e=JSON.parse(readFileSync(QA_RESTART_FILE,"utf8"))
let token
async function api(path,data,expected=200){
  const r=await fetch(BASE+"/api/"+path,{method:data===undefined?"GET":"POST",headers:{"Content-Type":"application/json",Authorization:token??""},body:data===undefined?undefined:JSON.stringify(data)})
  assert.equal(r.status,200,path);const j=await r.json();assert.equal(j.code,expected,path+" "+JSON.stringify(j));return j.data
}
token=(await api("auth/login",{username:"admin",password:ADMIN_PASS})).token
const held=(await api(e.route)).drafts.find(d=>d.path===e.secondary)
assert.equal(held.reserved,true);assert.equal(held.active,false);assert.equal(held.reservationVersion,1)
const libs="media/manage/library/libraries"
await api(libs,{name:"Restart conflict",path:e.secondary,type:2,auto_scan:false},409)
await api("admin/storage/disable?id="+e.secondaryStore,{})
await api(e.reserve+"/preview",{action:"reserve"},409)
const p=await api(e.reserve+"/preview",{action:"release"})
const released=(await api(e.reserve+"/confirm",{previewId:p.previewId,requestId:randomUUID()})).drafts.find(d=>d.path===e.secondary)
assert.equal(released.reserved,false);assert.equal(released.active,false);assert.equal(released.reservationVersion,2)
await api("admin/storage/enable?id="+e.secondaryStore,{})
await api(libs,{name:"After release",path:e.secondary,type:2,auto_scan:false})
assert.deepEqual(readFileSync(e.secondaryFile),Buffer.from(e.secondaryBytes))
console.log("PASS root reservation persisted through server restart; disabled mount release explicit, new root only after release; source bytes unchanged")

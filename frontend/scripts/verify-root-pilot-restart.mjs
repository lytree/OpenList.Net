import assert from "node:assert/strict"
import {readFileSync} from "node:fs"
import {randomUUID} from "node:crypto"
const {BASE,ADMIN_PASS,QA_ISOLATED,QA_RESTART_FILE}=process.env
assert.equal(QA_ISOLATED,"1");assert.equal(new URL(BASE).hostname,"127.0.0.1");assert.notEqual(new URL(BASE).port,"5244");assert(QA_RESTART_FILE)
let token
async function raw(path,body){return fetch(BASE+"/api/"+path,{method:body===undefined?"GET":"POST",headers:{"Content-Type":"application/json",Authorization:token??""},body:body===undefined?undefined:JSON.stringify(body)})}
async function api(path,body,code=200){const r=await raw(path,body);assert.equal(r.status,200,path);const j=await r.json();assert.equal(j.code,code,path+JSON.stringify(j));return j.data}
token=(await api("auth/login",{username:"admin",password:ADMIN_PASS})).token
const data=JSON.parse(readFileSync(QA_RESTART_FILE,"utf8"))
const stale=data.generation, pilot=data.pilot, stream=g=>pilot+"/"+g+"/files/1/stream"
assert.equal((await api(pilot)).status,"requires_reindex")
const browse="media/libraries/"+data.libId+"/additional-sources"
assert.deepEqual(await api(browse),[])
await api(pilot+"/files?generation="+stale,undefined,409)
assert.equal((await raw(stream(stale))).status,404)
const p=await api(pilot+"/preview",{})
const refreshed=await api(pilot+"/confirm",{previewId:p.previewId,requestId:randomUUID()})
assert.equal(refreshed.status,"ready");assert.equal(refreshed.fileCount,505);assert.notEqual(refreshed.generation,stale)
assert.equal((await api(browse))[0].generation,refreshed.generation)
const r=await raw(stream(refreshed.generation));assert.equal(r.status,200);assert.deepEqual(Buffer.from(await r.arrayBuffer()),Buffer.from(data.bytes))
await api(pilot+"/disable",{})
assert.deepEqual(await api(browse),[])
assert.equal((await raw(stream(refreshed.generation))).status,404)
const release=await api(data.reservation+"/preview",{action:"release"})
await api(data.reservation+"/confirm",{previewId:release.previewId,requestId:randomUUID()})
assert.equal((await api("media/items?library_id="+data.libId)).total,0)
assert.deepEqual(readFileSync(data.sourceFile),Buffer.from(data.bytes))
console.log("PASS actual service restart: persisted pilot blocked until fresh explicit reindex; new generation reads, disable and release close access; no canonical changes")

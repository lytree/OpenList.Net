import assert from "node:assert/strict"
import {readFileSync} from "node:fs"
import {randomUUID} from "node:crypto"
const {BASE,ADMIN_PASS,QA_ISOLATED,QA_RESTART_FILE}=process.env
assert.equal(QA_ISOLATED,"1");assert.equal(new URL(BASE).hostname,"127.0.0.1");assert.notEqual(new URL(BASE).port,"5244");assert(QA_RESTART_FILE)
let token
async function raw(path,body){return fetch(BASE+"/api/"+path,{method:body===undefined?"GET":"POST",headers:{"Content-Type":"application/json",Authorization:token??""},body:body===undefined?undefined:JSON.stringify(body)})}
async function api(path,body,code=200){const r=await raw(path,body);assert.equal(r.status,200,path);const j=await r.json();assert.equal(j.code,code,path+JSON.stringify(j));return j.data}
token=(await api("auth/login",{username:"admin",password:ADMIN_PASS})).token
const d=JSON.parse(readFileSync(QA_RESTART_FILE,"utf8"))
const list="media/items?library_id="+d.libId
assert.equal((await api(d.pilot)).status,"requires_reindex")
assert.equal((await api(list)).total,1)
assert.equal((await raw(d.stream)).status,404)
const p=await api(d.pilot+"/preview",{})
const grant=await api(d.pilot+"/confirm",{previewId:p.previewId,requestId:randomUUID()})
assert.notEqual(grant.generation,d.generation);assert.equal(grant.fileCount,505)
assert.equal((await api(list)).total,1)
await api(d.pilot+"/canonical",{generation:grant.generation})
assert.equal((await api(list)).total,3)
const files=await api("media/items/"+d.bulkId+"/files");assert.equal(files.length,504);assert.equal(files[0].id,d.fileId)
const stream=await raw(d.stream);assert.equal(stream.status,200);assert.deepEqual(Buffer.from(await stream.arrayBuffer()),Buffer.from(d.bytes))
await api(d.pilot+"/disable",{})
assert.equal((await api(list)).total,1);assert.equal((await raw(d.stream)).status,404)
await api(d.reservation+"/preview",{action:"release"},409)
await api(d.pilot+"/canonical/clear",{})
const release=await api(d.reservation+"/preview",{action:"release"})
await api(d.reservation+"/confirm",{previewId:release.previewId,requestId:randomUUID()})
assert.equal((await api(list)).total,1)
assert.deepEqual(readFileSync(d.sourceFile),Buffer.from(d.bytes))
console.log("PASS real canonical restart: bound identities require renewed proof, keep IDs; clear only derived catalog, primary and original file unchanged")

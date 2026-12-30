import assert from "node:assert/strict"
import {readFileSync} from "node:fs"
import {join} from "node:path"
const {BASE,ADMIN_PASS,QA_ISOLATED,QA_RESTART_FILE}=process.env
assert.equal(QA_ISOLATED,"1");const u=new URL(BASE);assert.equal(u.hostname,"127.0.0.1");assert.notEqual(u.port,"5244");assert(ADMIN_PASS&&QA_RESTART_FILE)
const evidence=JSON.parse(readFileSync(QA_RESTART_FILE,"utf8"))
let token
async function api(path,body,code=200){
 const r=await fetch(BASE+"/api/"+path,{method:body===undefined?"GET":"POST",headers:{"Content-Type":"application/json",Authorization:token??""},body:body===undefined?undefined:JSON.stringify(body)})
 const j=await r.json();assert.equal(r.status,200);assert.equal(j.code,code,path+" "+JSON.stringify(j));return j.data
}
token=(await api("auth/login",{username:"admin",password:ADMIN_PASS})).token
assert.deepEqual(await api(evidence.batch+"/latest"),evidence.final)
assert.deepEqual(await api(evidence.batch+"/receipts/"+evidence.final.requestId),evidence.final)
assert.deepEqual(await api(evidence.batch+"/confirm",evidence.finalRequest),evidence.final)
const root="media/manage/library/libraries/"+evidence.libId+"/roots/"
assert.equal((await api(root+evidence.first+"/pilot")).generation,evidence.firstGeneration)
assert.equal((await api(root+evidence.second+"/pilot")).generation,evidence.secondGeneration)
assert.equal((await api(root+evidence.first+"/pilot")).status,"requires_reindex")
assert.equal((await api(root+evidence.second+"/pilot")).status,"requires_reindex")
assert.deepEqual(readFileSync(join(evidence.source,"first/first.mp4")),Buffer.from(evidence.bytes))
assert.deepEqual(readFileSync(join(evidence.source,"second/second.mp4")),Buffer.from(evidence.bytes))
console.log("PASS real batch restart: historical receipt and same-request response retained; authorization not renewed, no replay; source unchanged")

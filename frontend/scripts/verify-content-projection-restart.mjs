import assert from "node:assert/strict"
import {readFileSync} from "node:fs"
const {BASE,ADMIN_PASS,QA_ISOLATED,QA_RESTART_FILE}=process.env
assert.equal(QA_ISOLATED,"1");assert.equal(new URL(BASE).hostname,"127.0.0.1");assert.notEqual(new URL(BASE).port,"5244")
const previous=JSON.parse(readFileSync(QA_RESTART_FILE,"utf8"))
let token
async function api(path,body,code=200,auth=token){
 const r=await fetch(BASE+"/api/"+path,{method:body===undefined?"GET":"POST",headers:{"Content-Type":"application/json",Authorization:auth??""},body:body===undefined?undefined:JSON.stringify(body)})
 assert.equal(r.status,200);const j=await r.json();assert.equal(j.code,code,JSON.stringify(j));return j.data
}
token=(await api("auth/login",{username:"admin",password:ADMIN_PASS})).token
const status=await api(previous.projection);assert.equal(status.projectionId,previous.projectionId);assert.equal(status.current,false);assert.equal(status.enforced,false)
await api(previous.projection+"/rows?projectionId="+previous.projectionId,undefined,409)
assert.equal((await api(previous.publicList,undefined,200,"")).total,previous.total)
const stream=await fetch(BASE+"/api/"+previous.stream,{headers:{Range:"bytes=1-3"}})
assert.equal(stream.status,206);assert.deepEqual([...new Uint8Array(await stream.arrayBuffer())],previous.bytes.slice(1,4))
console.log("PASS restart retains stale candidate evidence without changing original authorization")
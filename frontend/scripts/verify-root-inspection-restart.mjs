import assert from "node:assert/strict"
import {readFileSync} from "node:fs"
const {BASE,ADMIN_PASS,QA_ISOLATED,QA_RESTART_FILE}=process.env
assert.equal(QA_ISOLATED,"1");assert(ADMIN_PASS&&QA_RESTART_FILE)
const u=new URL(BASE);assert.equal(u.hostname,"127.0.0.1");assert.notEqual(u.port,"5244")
const e=JSON.parse(readFileSync(QA_RESTART_FILE,"utf8"))
let token
async function api(path,data){
  const r=await fetch(BASE+"/api/"+path,{method:data===undefined?"GET":"POST",headers:{"Content-Type":"application/json",Authorization:token??""},body:data===undefined?undefined:JSON.stringify(data)})
  assert.equal(r.status,200,path);const j=await r.json();assert.equal(j.code,200,path+" "+JSON.stringify(j));return j.data
}
token=(await api("auth/login",{username:"admin",password:ADMIN_PASS})).token
const latest=await api(e.inspect+"/latest")
assert.deepEqual(latest,e.report)
assert.equal((await api(e.route)).drafts.every(d=>d.reserved&&!d.active),true)
const fresh=await api(e.inspect,{})
assert.equal(fresh.status,"complete_read_only");assert.equal(fresh.canActivate,false)
assert.notEqual(fresh.id,latest.id)
assert.deepEqual(fresh.roots,latest.roots)
assert.equal((await api("media/items?library_id="+e.libId)).total,0)
assert.equal((await api("media/manage/library/libraries/"+e.libId+"/scan/logs")).length,0)
assert.deepEqual(readFileSync(e.additionalFile),Buffer.from(e.additionalBytes))
console.log("PASS inspection history survives actual service restart; fresh runtime proof, same counts, zero catalog writes")

import assert from "node:assert/strict"
import {readFileSync} from "node:fs"
import {join} from "node:path"
const {BASE,ADMIN_PASS,QA_ISOLATED,QA_RESTART_FILE}=process.env
assert.equal(QA_ISOLATED,"1");const u=new URL(BASE);assert.equal(u.hostname,"127.0.0.1");assert.notEqual(u.port,"5244");assert(ADMIN_PASS&&QA_RESTART_FILE)
const evidence=JSON.parse(readFileSync(QA_RESTART_FILE,"utf8"))
const login=await fetch(BASE+"/api/auth/login",{method:"POST",headers:{"Content-Type":"application/json"},body:JSON.stringify({username:"admin",password:ADMIN_PASS})})
const token=(await login.json()).data.token
const response=await fetch(BASE+"/api/"+evidence.endpoint,{headers:{Authorization:token}})
const j=await response.json();assert.equal(j.code,200);assert.equal(j.data.revision,3);assert.equal(j.data.enforced,false);assert.deepEqual(j.data.rules,evidence.status.rules)
const range=await fetch(BASE+"/api/"+evidence.stream,{headers:{Range:"bytes=1-3"}});assert.equal(range.status,206)
assert.deepEqual(Buffer.from(await range.arrayBuffer()),Buffer.from(evidence.bytes).subarray(1,4));assert.deepEqual(readFileSync(join(evidence.source,"Movies/a.mp4")),Buffer.from(evidence.bytes))
console.log("PASS actual content draft restart: persistent revision and rules remain unapplied, existing public Range unchanged")

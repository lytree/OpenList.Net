import assert from "node:assert/strict"
import { mkdirSync, mkdtempSync, writeFileSync, readFileSync, existsSync } from "node:fs"
import { join } from "node:path"
import { tmpdir } from "node:os"

assert.equal(process.platform, "win32", "Windows-only file identity/hash review")
const {BASE, ADMIN_PASS, QA_ISOLATED}=process.env
assert.equal(QA_ISOLATED,"1")
const u=new URL(BASE)
assert.equal(u.hostname,"127.0.0.1")
assert.notEqual(u.port,"5244")
assert(ADMIN_PASS)
let token
async function req(path,body,expected=200){
  const r=await fetch(BASE+"/api/"+path,{method:body===undefined?"GET":"POST",
    headers:{"Content-Type":"application/json",Authorization:token??""},
    body:body===undefined?undefined:JSON.stringify(body)})
  assert.equal(r.status,200,path)
  const j=await r.json()
  assert.equal(j.code,expected,path+" "+JSON.stringify(j))
  return j.data
}
token=(await req("auth/login",{username:"admin",password:ADMIN_PASS})).token
const root=mkdtempSync(join(tmpdir(),"ol-duplicate-root-proof-"))
for (const dir of ["library/keep","library/remove","trash"]) mkdirSync(join(root,dir),{recursive:true})
const keepPath=join(root,"library/keep/a.mp4"),removePath=join(root,"library/remove/b.mp4")
const bytes=Buffer.from([7,18,29,40,51,62,73])
writeFileSync(keepPath,bytes);writeFileSync(removePath,bytes)
const mount="/qa-duplicate-binding-"+Date.now()
await req("admin/storage/create",{mount_path:mount,driver:"Local",addition:JSON.stringify({root_folder_path:root})})
const libs="media/manage/library/libraries"
const lib=await req(libs,{name:"QA Duplicate Binding",path:mount+"/library",type:2,auto_scan:false,private:true})
await req("media/manage/organize/libraries/"+lib.id+"/trash",{directory:mount+"/trash"})
await req(libs+"/"+lib.id+"/scan",{})
let progress
for(let i=0;i<150;i++){progress=await req(libs+"/"+lib.id+"/scan");if(progress.state!=="running")break;await new Promise(r=>setTimeout(r,200))}
assert.equal(progress.state,"completed")
const items=(await req("media/items?library_id="+lib.id)).content
assert.equal(items.length,2)
const files=(await Promise.all(items.map(i=>req("media/items/"+i.id+"/files")))).flat()
const keep=files.find(f=>f.path.endsWith("/keep/a.mp4")),remove=files.find(f=>f.path.endsWith("/remove/b.mp4"))
assert(keep&&remove)
const review="media/manage/cleanup/duplicates/review"
const stale=await req(review,{keep:keep.id,remove:remove.id})
assert(stale.token)
await req(libs+"/"+lib.id+"/update",{include_regexes:".*"})
await req(review,{keep:keep.id,remove:remove.id,token:stale.token},409)
assert.deepEqual(readFileSync(keepPath),bytes)
assert.deepEqual(readFileSync(removePath),bytes)
const fresh=await req(review,{keep:keep.id,remove:remove.id})
const completed=await req(review,{keep:keep.id,remove:remove.id,token:fresh.token})
assert.equal(completed.status,"trashed")
assert.equal(existsSync(removePath),false)
assert.deepEqual(readFileSync(keepPath),bytes)
assert.deepEqual(readFileSync(join(root,"trash",fresh.token+"-b.mp4")),bytes)
console.log("PASS Windows actual duplicate hash preview rejects old root version; fresh confirmation trashes only verified synthetic copy")

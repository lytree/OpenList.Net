import assert from "node:assert/strict"
import {mkdirSync,mkdtempSync,writeFileSync,readFileSync} from "node:fs"
import {join} from "node:path"
import {tmpdir} from "node:os"
import {randomUUID} from "node:crypto"
const {BASE,ADMIN_PASS,QA_ISOLATED,QA_API_ONLY,BROWSER_PATH,QA_RESTART_FILE}=process.env
assert.equal(QA_ISOLATED,"1");const u=new URL(BASE);assert.equal(u.hostname,"127.0.0.1");assert.notEqual(u.port,"5244");assert(ADMIN_PASS)
let token
async function api(path,body,code=200){
 const r=await fetch(BASE+"/api/"+path,{method:body===undefined?"GET":"POST",headers:{"Content-Type":"application/json",Authorization:token??""},body:body===undefined?undefined:JSON.stringify(body)})
 assert.equal(r.status,200,path+" "+r.status)
 const j=await r.json();assert.equal(j.code,code,path+" "+JSON.stringify(j));return j.data
}
token=(await api("auth/login",{username:"admin",password:ADMIN_PASS})).token
const source=mkdtempSync(join(tmpdir(),"ol-root-batch-"))
for(const d of ["primary","first","second","third"])mkdirSync(join(source,d),{recursive:true})
const bytes=Buffer.from([1,2,3,4,5])
for(const [dir,name] of [["primary","main"],["first","first"],["second","second"],["third","third"]])writeFileSync(join(source,dir,name+".mp4"),bytes)
const base="/qa-batch-"+Date.now(),paths=["first","second","third"].map(x=>base+"-"+x)
async function mount(vfs,local){
 await api("admin/storage/create",{mount_path:vfs,driver:"Local",addition:JSON.stringify({root_folder_path:join(source,local)})})
 return (await api("admin/storage/list")).content.find(s=>s.mount_path===vfs).id
}
await mount(base,"primary");await mount(paths[0],"first");const secondStorage=await mount(paths[1],"second");await mount(paths[2],"third")
const libs="media/manage/library/libraries"
const lib=await api(libs,{name:"QA Root Batch",path:base,type:2,auto_scan:false,private:true})
const roots=libs+"/"+lib.id+"/roots",batch=roots+"/batch"
const p=await api(roots+"/preview",{paths})
const drafts=(await api(roots+"/confirm",{previewId:p.previewId,requestId:randomUUID()})).drafts
const ids=paths.map(path=>drafts.find(d=>d.path===path).id)
for(const id of ids){
 const reserve=roots+"/"+id+"/reservation",pv=await api(reserve+"/preview",{action:"reserve"})
 await api(reserve+"/confirm",{previewId:pv.previewId,requestId:randomUUID()})
}
const pilot=id=>roots+"/"+id+"/pilot"
const generations=[]
for(const id of ids.slice(0,2)){
 const p=await api(pilot(id)+"/preview",{})
 const indexed=await api(pilot(id)+"/confirm",{previewId:p.previewId,requestId:randomUUID()})
 const grant=await api(pilot(id)+"/canonical",{generation:indexed.generation})
 generations.push(grant.generation)
}
await api(libs+"/"+lib.id+"/scan",{})
for(let i=0;i<100;i++){
 const progress=await api(libs+"/"+lib.id+"/scan")
 if(progress.state==="completed")break
 assert.notEqual(progress.state,"failed");assert(i<99)
 await new Promise(r=>setTimeout(r,100))
}
const list="media/items?library_id="+lib.id
const initial=(await api(list)).content
const first=initial.find(i=>i.directory_path===paths[0]+"/first.mp4")
const second=initial.find(i=>i.directory_path===paths[1]+"/second.mp4")
const primary=initial.find(i=>i.directory_path===base+"/main.mp4")
assert(first&&second&&primary)
const firstFile=(await api("media/items/"+first.id+"/files"))[0]
const secondFile=(await api("media/items/"+second.id+"/files"))[0]
await api("media/items/"+first.id+"/state",{favorite:true,progress_seconds:12})
const candidates=await api(batch+"/candidates")
assert.deepEqual(candidates.roots.map(r=>r.draftId),ids.slice(0,2));assert.equal(candidates.maxRoots,4)
await api(batch+"/preview",{draftIds:[ids[0],ids[2]]},409)
assert.equal(await api(batch+"/latest"),null)
let partial, confirmationInput
if(QA_API_ONLY!=="1"){
 const {chromium}=await import("playwright")
 const browser=await chromium.launch({headless:true,...(BROWSER_PATH?{executablePath:BROWSER_PATH}:{channel:"msedge"})})
 try{
  const page=await browser.newPage({locale:"en-US",viewport:{width:390,height:844}})
  const errors=[];page.on("pageerror",e=>errors.push(String(e)))
  await page.addInitScript(t=>{localStorage.setItem("token",t);localStorage.setItem("lang","en")},token)
  await page.goto(BASE+"/@manage/media")
  const row=page.getByRole("row").filter({hasText:"QA Root Batch"})
  await row.getByRole("button",{name:"Storage roots",exact:true}).click()
  const dialog=page.getByRole("dialog")
  await dialog.getByRole("button",{name:"Batch refresh additional roots",exact:true}).click()
  const section=dialog.locator('[aria-label="Batch refresh additional roots"]')
  await section.getByRole("checkbox").first().waitFor()
  assert.equal(await section.getByRole("checkbox").count(),2)
  for(const root of paths.slice(0,2))await section.getByRole("checkbox",{name:root,exact:true}).click()
  await section.getByRole("button",{name:"Preview batch refresh",exact:true}).click()
  await section.getByRole("button",{name:"Confirm batch refresh",exact:true}).waitFor()
  await section.getByRole("button",{name:"Cancel batch preview",exact:true}).click()
  assert.equal(await api(batch+"/latest"),null)
  assert.equal((await api(pilot(ids[0]))).generation,generations[0])
  await section.getByRole("button",{name:"Preview batch refresh",exact:true}).click()
  await section.getByRole("button",{name:"Confirm batch refresh",exact:true}).waitFor()
  writeFileSync(join(source,"first/new.mp4"),bytes)
  writeFileSync(join(source,"second/new.mp4"),bytes)
  await api("admin/storage/disable?id="+secondStorage,{})
  const response=page.waitForResponse(r=>r.url()===BASE+"/api/"+batch+"/confirm"&&r.request().method()==="POST",{timeout:120000})
  await section.getByRole("button",{name:"Confirm batch refresh",exact:true}).click()
  const confirmed=await response;confirmationInput=confirmed.request().postDataJSON()
  const body=await confirmed.json();assert.equal(body.code,200,JSON.stringify(body));partial=body.data
  await section.getByText("Partial batch or review required",{exact:true}).waitFor()
  await section.getByText("Completed",{exact:true}).waitFor()
  await section.getByText("Failed",{exact:true}).waitFor()
  assert.equal(await section.evaluate(el=>el.scrollWidth>el.clientWidth+2),false)
  await section.getByRole("button",{name:"View latest batch receipt",exact:true}).click()
  await section.getByText("Partial batch or review required",{exact:true}).waitFor()
  assert.deepEqual(errors,[])
 } finally {await browser.close()}
}else{
 const preview=await api(batch+"/preview",{draftIds:ids.slice(0,2)})
 writeFileSync(join(source,"first/new.mp4"),bytes);writeFileSync(join(source,"second/new.mp4"),bytes)
 await api("admin/storage/disable?id="+secondStorage,{})
 confirmationInput={previewId:preview.previewId,requestId:randomUUID()}
 partial=await api(batch+"/confirm",confirmationInput)
}
assert.equal(partial.status,"partial_or_review")
assert.deepEqual(partial.roots.map(r=>r.status),["completed","failed"])
assert.equal(partial.roots[0].draftId,ids[0]);assert.notEqual(partial.roots[0].generation,generations[0])
const firstNew=partial.roots[0].generation
assert.equal((await api(pilot(ids[0]))).generation,firstNew)
assert.equal((await api(pilot(ids[1]))).generation,generations[1])
assert.equal((await api(pilot(ids[2]))).status,"not_indexed")
assert.equal((await api("media/items/"+first.id+"/files"))[0].id,firstFile.id)
assert.equal((await api("media/items/"+first.id+"/state")).favorite,true)
assert((await api(list)).content.some(i=>i.id===primary.id))
assert((await api(list)).content.some(i=>i.directory_path===paths[0]+"/new.mp4"))
assert(!(await api(list)).content.some(i=>i.directory_path===paths[1]+"/new.mp4"))
await api("admin/storage/enable?id="+secondStorage,{})
assert.deepEqual(await api(batch+"/confirm",confirmationInput),partial)
const secondPlan=await api(batch+"/preview",{draftIds:[ids[1]]})
const finalRequest={previewId:secondPlan.previewId,requestId:randomUUID()}
const final=await api(batch+"/confirm",finalRequest)
assert.equal(final.status,"completed");assert.notEqual(final.roots[0].generation,generations[1])
assert.equal((await api("media/items/"+second.id+"/files"))[0].id,secondFile.id)
assert((await api(list)).content.some(i=>i.directory_path===paths[1]+"/new.mp4"))
assert.deepEqual(await api(batch+"/latest"),final)
assert.deepEqual(await api(batch+"/receipts/"+partial.requestId),partial)
assert.deepEqual(readFileSync(join(source,"first/first.mp4")),bytes)
assert.deepEqual(readFileSync(join(source,"second/second.mp4")),bytes)
if(QA_RESTART_FILE)writeFileSync(QA_RESTART_FILE,JSON.stringify({libId:lib.id,batch,finalRequest,final,first:ids[0],firstGeneration:firstNew,second:ids[1],secondGeneration:final.roots[0].generation,source,bytes:[...bytes]}))
console.log("PASS actual root batch: explicit preview/cancel, independent success/failure, original IDs and personal state, durable receipt, no automatic replay, fresh repair; source unchanged"+(QA_API_ONLY==="1"?"":"; real 390px Edge management"))

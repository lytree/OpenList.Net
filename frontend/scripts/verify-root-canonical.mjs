import assert from "node:assert/strict"
import {mkdirSync,mkdtempSync,writeFileSync,readFileSync,unlinkSync} from "node:fs"
import {join} from "node:path"
import {tmpdir} from "node:os"
import {randomUUID} from "node:crypto"
const {BASE,ADMIN_PASS,QA_ISOLATED,QA_API_ONLY,BROWSER_PATH,QA_RESTART_FILE}=process.env
assert.equal(QA_ISOLATED,"1");const u=new URL(BASE);assert.equal(u.hostname,"127.0.0.1");assert.notEqual(u.port,"5244");assert(ADMIN_PASS)
let token
async function raw(path,body,method=body===undefined?"GET":"POST",headers={}){
  return fetch(BASE+"/api/"+path,{method,headers:{"Content-Type":"application/json",Authorization:token??"",...headers},body:body===undefined?undefined:JSON.stringify(body)})
}
async function api(path,body,code=200){
  const r=await raw(path,body);assert.equal(r.status,200,path+" "+r.status)
  const j=await r.json();assert.equal(j.code,code,path+" "+JSON.stringify(j));return j.data
}
token=(await api("auth/login",{username:"admin",password:ADMIN_PASS})).token
const source=mkdtempSync(join(tmpdir(),"ol-root-canonical-"))
for(const d of ["primary","extra/bulk"])mkdirSync(join(source,d),{recursive:true})
const bytes=Buffer.from([1,2,3,4,5])
writeFileSync(join(source,"primary/primary.mp4"),Buffer.from([9,9]))
for(let i=0;i<504;i++)writeFileSync(join(source,"extra/bulk/"+String(i).padStart(3,"0")+".mp4"),bytes)
writeFileSync(join(source,"extra/solo.mp4"),bytes)
const base="/qa-canonical-"+Date.now(),extra=base+"-extra"
async function mount(vfs,local){
  await api("admin/storage/create",{mount_path:vfs,driver:"Local",addition:JSON.stringify({root_folder_path:join(source,local)})})
  return (await api("admin/storage/list")).content.find(s=>s.mount_path===vfs).id
}
await mount(base,"primary");const store=await mount(extra,"extra")
const libs="media/manage/library/libraries"
const lib=await api(libs,{name:"QA Canonical Root",path:base,type:2,auto_scan:false,private:true})
const roots=libs+"/"+lib.id+"/roots"
const preview=await api(roots+"/preview",{paths:[extra]})
const draft=(await api(roots+"/confirm",{previewId:preview.previewId,requestId:randomUUID()})).drafts[0]
const reservation=roots+"/"+draft.id+"/reservation"
const reserve=await api(reservation+"/preview",{action:"reserve"})
await api(reservation+"/confirm",{previewId:reserve.previewId,requestId:randomUUID()})
const pilot=roots+"/"+draft.id+"/pilot"
const list="media/items?library_id="+lib.id+"&sort=title"
const browse="media/libraries/"+lib.id+"/additional-sources"
await api(libs+"/"+lib.id+"/scan",{})
for(let i=0;i<100;i++){
 const p=await api(libs+"/"+lib.id+"/scan")
 if(p.state==="completed")break
 assert.notEqual(p.state,"failed");assert(i<99)
 await new Promise(r=>setTimeout(r,100))
}
assert.equal((await api(list)).total,1)
const p=await api(pilot+"/preview",{})
let grant=await api(pilot+"/confirm",{previewId:p.previewId,requestId:randomUUID()})
assert.equal(grant.fileCount,505);assert.equal(grant.canonical,false)
async function checkCatalog(expectedBulk=504){
 const result=await api(list);assert.equal(result.total,3)
 const bulk=result.content.find(i=>i.directory_path===extra+"/bulk")
 const solo=result.content.find(i=>i.directory_path===extra+"/solo.mp4")
 assert(bulk?.additional_read_only&&solo?.additional_read_only)
 const files=await api("media/items/"+bulk.id+"/files");assert.equal(files.length,expectedBulk)
 assert.equal(files[0].path,extra+"/bulk/000.mp4")
 const stream="media/items/"+bulk.id+"/stream?file="+encodeURIComponent(files[0].path)
 const range=await raw(stream,undefined,"GET",{Range:"bytes=1-3"})
 assert.equal(range.status,206);assert.deepEqual(Buffer.from(await range.arrayBuffer()),Buffer.from([2,3,4]))
 const head=await raw(stream,undefined,"HEAD");assert.equal(head.status,200);assert.equal(head.headers.get("content-length"),"5")
 const denied=await raw(stream,undefined,"GET",{Authorization:""});assert.equal(denied.status,404)
 await api("media/items/"+bulk.id+"/state")
 assert.deepEqual(await api(browse),[])
 return {bulk,solo,first:files[0],stream}
}
let catalog
const extraFixture=join(source,"extra/bulk/504.mp4")
if(QA_API_ONLY!=="1"){
 const {chromium}=await import("playwright")
 const browser=await chromium.launch({headless:true,...(BROWSER_PATH?{executablePath:BROWSER_PATH}:{channel:"msedge"})})
 try{
  const page=await browser.newPage({locale:"en-US",viewport:{width:1440,height:900}})
  const errors=[];page.on("pageerror",e=>errors.push(String(e)))
  await page.addInitScript(t=>{localStorage.setItem("token",t);localStorage.setItem("lang","en")},token)
  await page.goto(BASE+"/@manage/media")
  const row=page.getByRole("row").filter({hasText:"QA Canonical Root"})
  await row.getByRole("button",{name:"Storage roots",exact:true}).click()
  const dialog=page.getByRole("dialog")
  await dialog.getByRole("button",{name:"Read-only root index",exact:true}).click()
  const section=dialog.locator('[aria-label="Read-only root index"]')
  await page.setViewportSize({width:390,height:844})
  await section.getByRole("button",{name:"Add to media catalog",exact:true}).click()
  await section.getByRole("button",{name:"Confirm index action",exact:true}).waitFor()
  assert.equal((await api(list)).total,1)
  await section.getByRole("button",{name:"Confirm index action",exact:true}).click()
  await section.getByText("In media catalog · Read only",{exact:true}).waitFor({timeout:90000})
  assert.equal(await section.evaluate(el=>el.scrollWidth>el.clientWidth+2),false)
  catalog=await checkCatalog()
  const before=await api(pilot)
  await section.getByRole("button",{name:"Refresh index and media catalog",exact:true}).click()
  await section.getByText("Refresh up to 10000 videos and the existing media catalog in one transaction.",{exact:false}).waitFor()
  await section.getByRole("button",{name:"Cancel index preview",exact:true}).click()
  assert.equal((await api(pilot)).generation,before.generation)
  await section.getByRole("button",{name:"Refresh index and media catalog",exact:true}).click()
  await section.getByText("Refresh up to 10000 videos and the existing media catalog in one transaction.",{exact:false}).waitFor()
  writeFileSync(extraFixture,bytes)
  const confirmation=page.waitForResponse(r=>r.url()===BASE+"/api/"+pilot+"/confirm"&&r.request().method()==="POST",{timeout:90000})
  await section.getByRole("button",{name:"Confirm combined refresh",exact:true}).click()
  const response=await confirmation
  const confirmed=await response.json()
  assert.equal(confirmed.code,200,JSON.stringify(confirmed))
  assert.equal(confirmed.data.canonical,true)
  assert.notEqual(confirmed.data.generation,before.generation)
  grant=await api(pilot)
  assert.equal(grant.fileCount,506)
  const synced=await checkCatalog(505)
  assert.equal(synced.bulk.id,catalog.bulk.id);assert.equal(synced.first.id,catalog.first.id)
  await page.goto(BASE+"/media/library?library="+lib.id)
  const card=page.locator(".ol-media-card").filter({hasText:catalog.solo.title})
  await card.waitFor()
  assert.equal(await card.locator(".ol-card-actions").count(),0)
  await card.click()
  await page.getByText("This additional source supports in-app playback, favorites and resume.",{exact:false}).waitFor()
  assert.equal(await page.getByRole("button",{name:"Subtitles",exact:true}).count(),0)
  assert.equal(await page.locator(".ol-media-detail").evaluate(el=>el.scrollWidth>el.clientWidth+2),false)
  assert.deepEqual(errors,[])
 }finally{await browser.close()}
} else {
 grant=await api(pilot+"/canonical",{generation:grant.generation})
 catalog=await checkCatalog()
 const before=grant.generation
 const sync=await api(pilot+"/preview",{syncCanonical:true})
 assert.equal(sync.canonical,true)
 const input={previewId:sync.previewId,requestId:randomUUID()}
 writeFileSync(extraFixture,bytes)
 grant=await api(pilot+"/confirm",input)
 assert(grant.canonical&&grant.generation!==before)
 assert.equal((await api(pilot+"/confirm",input)).generation,grant.generation)
 assert.equal(grant.fileCount,506)
 const synced=await checkCatalog(505)
 assert.equal(synced.bulk.id,catalog.bulk.id);assert.equal(synced.first.id,catalog.first.id)
}
assert.equal((await api(pilot)).canonical,true)
assert.deepEqual(readFileSync(extraFixture),bytes)
unlinkSync(extraFixture) // remove only the synthetic fixture just created above
const oldGeneration=grant.generation
await api("admin/storage/disable?id="+store,{})
assert.equal((await api(list)).total,1)
assert.equal((await raw(catalog.stream)).status,404)
await api("admin/storage/enable?id="+store,{})
assert.equal((await api(list)).total,1)
const next=await api(pilot+"/preview",{})
grant=await api(pilot+"/confirm",{previewId:next.previewId,requestId:randomUUID()})
assert.notEqual(grant.generation,oldGeneration)
assert.equal((await api(list)).total,1)
await api(pilot+"/canonical",{generation:oldGeneration},409)
await api(pilot+"/canonical",{generation:grant.generation})
const refreshed=await checkCatalog()
assert.equal(refreshed.bulk.id,catalog.bulk.id);assert.equal(refreshed.first.id,catalog.first.id)
assert.deepEqual(readFileSync(join(source,"extra/bulk/000.mp4")),bytes)
if(QA_RESTART_FILE)writeFileSync(QA_RESTART_FILE,JSON.stringify({libId:lib.id,extra,pilot,reservation,generation:grant.generation,bulkId:catalog.bulk.id,fileId:catalog.first.id,stream:catalog.stream,sourceFile:join(source,"extra/bulk/000.mp4"),bytes:[...bytes]}))
console.log("PASS actual canonical root: 505 initial / 506 refreshed files, atomic combined refresh, stable media IDs, owner Range/HEAD, normal catalog, hidden old generations and no writes"+(QA_API_ONLY==="1"?"":"; genuine narrow Edge management and read-only item"))

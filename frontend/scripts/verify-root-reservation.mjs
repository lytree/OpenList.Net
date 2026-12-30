import assert from "node:assert/strict"
import { mkdirSync, mkdtempSync, writeFileSync, readFileSync } from "node:fs"
import { join } from "node:path"
import { tmpdir } from "node:os"
import { randomUUID } from "node:crypto"

const {BASE, ADMIN_PASS, QA_ISOLATED, QA_API_ONLY, BROWSER_PATH, QA_RESTART_FILE}=process.env
assert.equal(QA_ISOLATED,"1")
const url=new URL(BASE)
assert.equal(url.hostname,"127.0.0.1")
assert.notEqual(url.port,"5244")
assert(ADMIN_PASS)
let token
async function raw(path,data,auth=true) {
  return fetch(BASE+"/api/"+path,{method:data===undefined?"GET":"POST",headers:{"Content-Type":"application/json",Authorization:auth?token??"":""},body:data===undefined?undefined:JSON.stringify(data)})
}
async function api(path,data,expected=200){
  const r=await raw(path,data);assert.equal(r.status,200,path);const j=await r.json();assert.equal(j.code,expected,path+" "+JSON.stringify(j));return j.data
}
token=(await api("auth/login",{username:"admin",password:ADMIN_PASS})).token
const root=mkdtempSync(join(tmpdir(),"ol-root-reservation-"))
for(const d of ["primary/show","secondary/show","nested/child","trash"])mkdirSync(join(root,d),{recursive:true})
const primaryBytes=Buffer.from([1,2,3]), secondaryBytes=Buffer.from([4,5,6,7])
const primaryFile=join(root,"primary/show/a.mp4"), secondaryFile=join(root,"secondary/show/b.mp4")
writeFileSync(primaryFile,primaryBytes);writeFileSync(secondaryFile,secondaryBytes)
const base="/qa-reservation-"+Date.now(), secondary=base+"-secondary", alias=base+"-alias"
async function storage(path,dir){
  await api("admin/storage/create",{mount_path:path,driver:"Local",addition:JSON.stringify({root_folder_path:join(root,dir)})})
  return (await api("admin/storage/list")).content.find(s=>s.mount_path===path).id
}
await storage(base,"")
const secondaryStore=await storage(secondary,"secondary")
await storage(alias,"primary")
await storage(base+"/nested/child","nested/child")
const libs="media/manage/library/libraries"
const lib=await api(libs,{name:"QA Root Reservation",path:base+"/primary",type:2,auto_scan:false,private:true})
const route=libs+"/"+lib.id+"/roots"
const staged=await api(route+"/preview",{paths:[secondary,alias,base+"/nested",base+"/missing"]})
const drafts=(await api(route+"/confirm",{previewId:staged.previewId,requestId:randomUUID()})).drafts
const get=path=>drafts.find(d=>d.path===path)
const endpoint=path=>route+"/"+get(path).id+"/reservation"
for(const path of [alias,base+"/nested",base+"/missing"])await api(endpoint(path)+"/preview",{action:"reserve"},409)
const reserve=endpoint(secondary)
const old=await api(reserve+"/preview",{action:"reserve"})
await api("admin/storage/disable?id="+secondaryStore,{})
await api("admin/storage/enable?id="+secondaryStore,{})
await api(reserve+"/confirm",{previewId:old.previewId,requestId:randomUUID()},409)
assert.equal((await raw(reserve+"/preview",{action:"reserve"},false)).status,401)
if(QA_API_ONLY!=="1"){
  const {chromium}=await import("playwright")
  const browser=await chromium.launch({headless:true,...(BROWSER_PATH?{executablePath:BROWSER_PATH}:{channel:"msedge"})})
  try{
    const page=await browser.newPage({locale:"en-US",viewport:{width:1440,height:900}})
    const errors=[];page.on("pageerror",e=>errors.push(String(e)))
    let writes=0;page.on("request",r=>{if(r.method()==="POST"&&new URL(r.url()).pathname==="/api/"+reserve+"/confirm")writes++})
    await page.addInitScript(t=>{localStorage.setItem("token",t);localStorage.setItem("lang","en")},token)
    await page.goto(BASE+"/@manage/media")
    const row=page.getByRole("row").filter({hasText:"QA Root Reservation"})
    await row.getByRole("button",{name:"Storage roots",exact:true}).click()
    const dialog=page.getByRole("dialog")
    const rootRow=dialog.getByText(secondary,{exact:true}).locator("..")
    await rootRow.getByRole("button",{name:"Reserve root",exact:true}).click()
    const panel=dialog.locator('[aria-label="Review reservation"]')
    await panel.waitFor()
    assert.equal(writes,0);assert.equal((await api(route)).drafts.find(d=>d.path===secondary).reserved,false)
    await dialog.getByRole("button",{name:"Cancel",exact:true}).click()
    await panel.waitFor({state:"hidden"});assert.equal(writes,0)
    await page.setViewportSize({width:390,height:844})
    await rootRow.getByRole("button",{name:"Reserve root",exact:true}).click()
    await panel.waitFor()
    await dialog.getByRole("button",{name:"Confirm reservation change",exact:true}).click()
    await rootRow.getByText("Reserved · inactive",{exact:true}).waitFor()
    assert.equal(writes,1);assert.equal(await rootRow.getByRole("button",{name:"Remove draft",exact:true}).isDisabled(),true)
    assert.deepEqual(errors,[])
  }finally{await browser.close()}
}else{
  const preview=await api(reserve+"/preview",{action:"reserve"})
  const confirm={previewId:preview.previewId,requestId:randomUUID()}
  await api(reserve+"/confirm",confirm)
  assert.equal((await api(reserve+"/confirm",confirm)).drafts.find(d=>d.path===secondary).reservationVersion,1)
}
const current=await api(route)
const held=current.drafts.find(d=>d.path===secondary)
assert.equal(held.reserved,true);assert.equal(held.active,false);assert.equal(current.canActivate,false)
assert.equal(held.reservationVersion,1);assert.equal(held.reservationConfigurationDigest,undefined)
await api(libs,{name:"Conflict",path:secondary.toUpperCase()+"/child",type:2,auto_scan:false},409)
const lateAlias=base+"-latealias";await storage(lateAlias,"secondary")
await api(libs,{name:"Physical conflict",path:lateAlias,type:2,auto_scan:false},409)
await api("media/manage/organize/libraries/"+lib.id+"/trash",{directory:secondary+"/trash"},400)
await api("media/manage/organize/libraries/"+lib.id+"/trash",{directory:lateAlias+"/trash"},400)
await api(route+"/preview",{paths:[alias]},409)
await api(libs+"/"+lib.id+"/delete",{},409)
await api(libs+"/"+lib.id+"/update",{include_regexes:".*"},409)
const rss={name:"QA only",url:"https://example.invalid/reservation.xml",enabled:false,auto_download:false,download_tool:"aria2",check_interval_minutes:60,staging_directory:secondary+"/stage"}
await api("media/manage/rss/subscriptions",rss,400)
const scan=libs+"/"+lib.id+"/scan";await api(scan,{})
let p;for(let i=0;i<180;i++){p=await api(scan);if(p.state!=="running")break;await new Promise(r=>setTimeout(r,100))}
assert.equal(p.state,"completed",JSON.stringify(p))
assert.equal((await api("media/items?library_id="+lib.id)).total,1)
assert.deepEqual(readFileSync(primaryFile),primaryBytes)
assert.deepEqual(readFileSync(secondaryFile),secondaryBytes)
if(QA_RESTART_FILE)writeFileSync(QA_RESTART_FILE,JSON.stringify({route,reserve,libId:lib.id,secondary,secondaryStore,secondaryFile,secondaryBytes:[...secondaryBytes]}))
else {
  const release=await api(reserve+"/preview",{action:"release"})
  await api(reserve+"/confirm",{previewId:release.previewId,requestId:randomUUID()})
}
console.log("PASS persisted inactive root reservation: alias/nested/missing and remount refused, explicit confirm, conflicts/scan and source bytes unchanged"+(QA_API_ONLY==="1"?"":"; actual Edge cancel and narrow confirm"))

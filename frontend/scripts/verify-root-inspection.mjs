import assert from "node:assert/strict"
import { mkdirSync, mkdtempSync, writeFileSync, readFileSync, symlinkSync, unlinkSync } from "node:fs"
import { join } from "node:path"
import { tmpdir } from "node:os"
import { randomUUID } from "node:crypto"
const {BASE, ADMIN_PASS, QA_ISOLATED, QA_API_ONLY, BROWSER_PATH, QA_RESTART_FILE}=process.env
assert.equal(QA_ISOLATED,"1")
const u=new URL(BASE);assert.equal(u.hostname,"127.0.0.1");assert.notEqual(u.port,"5244");assert(ADMIN_PASS)
let token
async function api(path,data,expected=200,auth=true){
  const r=await fetch(BASE+"/api/"+path,{method:data===undefined?"GET":"POST",headers:{"Content-Type":"application/json",Authorization:auth?token??"":""},body:data===undefined?undefined:JSON.stringify(data)})
  assert.equal(r.status,auth?200:401,path)
  if(!auth)return
  const j=await r.json();assert.equal(j.code,expected,path+" "+JSON.stringify(j));return j.data
}
token=(await api("auth/login",{username:"admin",password:ADMIN_PASS})).token
const root=mkdtempSync(join(tmpdir(),"ol-root-inspection-"))
for(const d of ["primary/show","primary/nested","secondary/bulk","empty","outside"])mkdirSync(join(root,d),{recursive:true})
const primaryBytes=Buffer.from([1,2,3]), additionalBytes=Buffer.from([4,5]), protectedBytes=Buffer.from([8,9])
const primaryFile=join(root,"primary/show/primary.mp4"), additionalFile=join(root,"secondary/bulk/000.mp4"), outsideFile=join(root,"outside/sentinel.mp4")
writeFileSync(primaryFile,primaryBytes)
writeFileSync(join(root,"primary/nested/foreign.mp4"),Buffer.from([9,9]))
for(let i=0;i<505;i++)writeFileSync(join(root,"secondary/bulk/"+String(i).padStart(3,"0")+".mp4"),additionalBytes)
writeFileSync(join(root,"secondary/bulk/omit.mp4"),Buffer.from([6]))
writeFileSync(join(root,"secondary/bulk/notes.nfo"),Buffer.from("not parsed"))
writeFileSync(outsideFile,protectedBytes)
const base="/qa-inspection-"+Date.now(), second=base+"-secondary", empty=base+"-empty"
async function mount(path,folder){
  await api("admin/storage/create",{mount_path:path,driver:"Local",addition:JSON.stringify({root_folder_path:join(root,folder)})})
  return (await api("admin/storage/list")).content.find(row=>row.mount_path===path).id
}
await mount(base,"")
const secondaryStore=await mount(second,"secondary")
await mount(empty,"empty")
const libs="media/manage/library/libraries"
const lib=await api(libs,{name:"QA Root Inspection",path:base+"/primary",type:2,auto_scan:false,private:true,exclude_regexes:"omit\\.mp4$"})
await api(libs,{name:"Nested owner",path:base+"/primary/nested",type:2,auto_scan:false,private:true})
const route=libs+"/"+lib.id+"/roots", inspect=route+"/inspection"
await api(inspect,{},409)
const stage=await api(route+"/preview",{paths:[second,empty]})
const drafts=(await api(route+"/confirm",{previewId:stage.previewId,requestId:randomUUID()})).drafts
for(const d of drafts){
  const reservation=route+"/"+d.id+"/reservation"
  const p=await api(reservation+"/preview",{action:"reserve"})
  await api(reservation+"/confirm",{previewId:p.previewId,requestId:randomUUID()})
}
await api(inspect,{},200,false)
function verify(report){
  assert.equal(report.status,"complete_read_only")
  assert.equal(report.canActivate,false)
  assert.equal(report.roots.length,3)
  const p=report.roots.find(r=>r.kind==="primary"), s=report.roots.find(r=>r.path===second), z=report.roots.find(r=>r.path===empty)
  assert.equal(p.videos,1);assert.equal(p.bytes,3);assert.equal(p.skippedBoundaries,1)
  assert.equal(s.videos,505);assert.equal(s.bytes,1010);assert.equal(s.filteredVideos,1);assert.equal(s.entries,508)
  assert.equal(z.videos,0);assert.equal(z.directories,1)
  assert(!JSON.stringify(report).includes("000.mp4"));assert(!JSON.stringify(report).includes("digest"))
}
let first
if(QA_API_ONLY!=="1"){
  const {chromium}=await import("playwright")
  const browser=await chromium.launch({headless:true,...(BROWSER_PATH?{executablePath:BROWSER_PATH}:{channel:"msedge"})})
  try{
    const page=await browser.newPage({locale:"en-US",viewport:{width:1440,height:900}})
    const errors=[];page.on("pageerror",e=>errors.push(String(e)))
    let writes=0;page.on("request",r=>{if(r.method()==="POST"&&new URL(r.url()).pathname.startsWith("/api/media/manage/"))writes++})
    await page.addInitScript(t=>{localStorage.setItem("token",t);localStorage.setItem("lang","en")},token)
    await page.goto(BASE+"/@manage/media")
    const row=page.getByRole("row").filter({hasText:"QA Root Inspection"})
    await row.getByRole("button",{name:"Storage roots",exact:true}).click()
    const dialog=page.getByRole("dialog")
    const inspection=dialog.locator('[aria-label="Multi-root inspection"]')
    await inspection.getByRole("button",{name:"View last inspection",exact:true}).click()
    await inspection.getByText("No completed inspection",{exact:true}).waitFor()
    assert.equal(writes,0)
    await page.setViewportSize({width:390,height:844})
    await inspection.getByRole("button",{name:"Inspect all roots",exact:true}).click()
    await inspection.getByText("Complete · read-only",{exact:true}).waitFor({timeout:55000})
    await inspection.getByText("505 videos",{exact:false}).waitFor()
    assert.equal(writes,1)
    const history=await api(inspect+"/latest")
    first={...history,status:"complete_read_only"}
    assert.equal(history.status,"historical_read_only")
    await inspection.getByRole("button",{name:"View last inspection",exact:true}).click()
    await inspection.getByText("Historical · read-only",{exact:true}).waitFor()
    assert.equal(writes,1)
    assert.deepEqual(errors,[])
  }finally{await browser.close()}
}else first=await api(inspect,{})
verify(first)
assert.equal((await api("media/items?library_id="+lib.id)).total,0)
assert.equal((await api(libs+"/"+lib.id+"/scan/logs")).length,0)
assert.equal((await api(inspect+"/latest")).id,first.id)
const link=join(root,"secondary","linked")
symlinkSync(join(root,"outside"),link,process.platform==="win32"?"junction":"dir")
await api(inspect,{},409)
assert.equal((await api(inspect+"/latest")).id,first.id)
assert.deepEqual(readFileSync(outsideFile),protectedBytes)
unlinkSync(link)
await api("admin/storage/disable?id="+secondaryStore,{})
await api(inspect,{},409)
assert.equal((await api(inspect+"/latest")).id,first.id)
await api("admin/storage/enable?id="+secondaryStore,{})
const fresh=await api(inspect,{});verify(fresh);assert.notEqual(fresh.id,first.id)
assert.equal((await api(route)).drafts.every(d=>d.reserved&&!d.active),true)
assert.equal((await api("media/items?library_id="+lib.id)).total,0)
assert.deepEqual(readFileSync(primaryFile),primaryBytes)
assert.deepEqual(readFileSync(additionalFile),additionalBytes)
if(QA_RESTART_FILE)writeFileSync(QA_RESTART_FILE,JSON.stringify({route,inspect,libId:lib.id,report:{...fresh,status:"historical_read_only"},additionalFile,additionalBytes:[...additionalBytes]}))
console.log("PASS real all-root inspection: 505 videos across pages, filter and nested owner respected, linked/disabled source rejected without partial history, zero catalog writes"+(QA_API_ONLY==="1"?"":"; actual Edge narrow inspection and historical summary"))

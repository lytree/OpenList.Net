import assert from "node:assert/strict"
import {mkdirSync,mkdtempSync,writeFileSync,readFileSync,symlinkSync,unlinkSync} from "node:fs"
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
const source=mkdtempSync(join(tmpdir(),"ol-root-pilot-"))
for(const d of ["primary","extra/bulk","outside"])mkdirSync(join(source,d),{recursive:true})
const content=Buffer.from([1,2,3,4,5]), sentinel=Buffer.from([5,4,3,2,1])
writeFileSync(join(source,"primary/primary.mp4"),Buffer.from([9,9]))
writeFileSync(join(source,"outside/sentinel.mp4"),sentinel)
for(let i=0;i<505;i++)writeFileSync(join(source,"extra/bulk/"+String(i).padStart(3,"0")+".mp4"),content)
writeFileSync(join(source,"extra/bulk/excluded.mp4"),Buffer.from([9]))
writeFileSync(join(source,"extra/bulk/metadata.nfo"),Buffer.from("not parsed"))
const base="/qa-pilot-"+Date.now(), extra=base+"-extra"
async function mount(vfs,local){
  await api("admin/storage/create",{mount_path:vfs,driver:"Local",addition:JSON.stringify({root_folder_path:join(source,local)})})
  return (await api("admin/storage/list")).content.find(s=>s.mount_path===vfs).id
}
await mount(base,"primary");const store=await mount(extra,"extra")
const libs="media/manage/library/libraries"
const lib=await api(libs,{name:"QA Root Pilot",path:base,type:2,auto_scan:false,private:true,exclude_regexes:"excluded\\.mp4$"})
const roots=libs+"/"+lib.id+"/roots"
const p=await api(roots+"/preview",{paths:[extra]})
const draft=(await api(roots+"/confirm",{previewId:p.previewId,requestId:randomUUID()})).drafts[0]
const reservation=roots+"/"+draft.id+"/reservation"
const reserve=await api(reservation+"/preview",{action:"reserve"})
await api(reservation+"/confirm",{previewId:reserve.previewId,requestId:randomUUID()})
const pilot=roots+"/"+draft.id+"/pilot"
assert.equal((await api(pilot)).status,"not_indexed")
async function reindex(){
 const preview=await api(pilot+"/preview",{})
 return await api(pilot+"/confirm",{previewId:preview.previewId,requestId:randomUUID()})
}
let grant
if(QA_API_ONLY!=="1"){
 const {chromium}=await import("playwright")
 const browser=await chromium.launch({headless:true,...(BROWSER_PATH?{executablePath:BROWSER_PATH}:{channel:"msedge"})})
 try{
  const page=await browser.newPage({locale:"en-US",viewport:{width:1440,height:900}})
  const errors=[];page.on("pageerror",e=>errors.push(String(e)))
  await page.addInitScript(t=>{localStorage.setItem("token",t);localStorage.setItem("lang","en")},token)
  await page.goto(BASE+"/@manage/media")
  const row=page.getByRole("row").filter({hasText:"QA Root Pilot"})
  await row.getByRole("button",{name:"Storage roots",exact:true}).click()
  const dialog=page.getByRole("dialog")
  await dialog.getByRole("button",{name:"Read-only root index",exact:true}).click()
  const section=dialog.locator('[aria-label="Read-only root index"]')
  await section.getByText("Not indexed",{exact:true}).waitFor()
  await page.setViewportSize({width:390,height:844})
  await section.getByRole("button",{name:"Preview read-only index",exact:true}).click()
  await section.getByRole("button",{name:"Confirm read-only indexing",exact:true}).waitFor()
  assert.equal((await api(pilot)).status,"not_indexed")
  await section.getByRole("button",{name:"Confirm read-only indexing",exact:true}).click()
  await section.getByText("Read-only enabled",{exact:true}).waitFor({timeout:90000})
  await section.getByText("bulk/000.mp4",{exact:true}).waitFor()
  const link=section.getByRole("link",{name:"Open source",exact:true}).first()
  assert((await link.getAttribute("href")).includes("preview=video"))
  await section.getByRole("button",{name:"Next",exact:true}).click()
  await section.getByText("bulk/030.mp4",{exact:true}).waitFor()
  assert.equal(await section.evaluate(el=>el.scrollWidth>el.clientWidth+2),false)
  assert.deepEqual(errors,[])
  grant=await api(pilot)
  await page.goto(BASE+"/media/library?library="+lib.id)
  const browsing=page.locator('section[aria-label="Additional read-only sources"]')
  await browsing.getByRole("button",{name:"Additional read-only sources (1)",exact:true}).click()
  await browsing.getByText("bulk/000.mp4",{exact:true}).waitFor()
  await browsing.getByRole("button",{name:"Next",exact:true}).click()
  await browsing.getByText("bulk/030.mp4",{exact:true}).waitFor()
  assert.equal(await browsing.getByRole("button",{name:"Disable read-only index",exact:true}).count(),0)
  assert.equal(await browsing.getByRole("button",{name:"Confirm read-only indexing",exact:true}).count(),0)
  assert.equal(await browsing.evaluate(el=>el.scrollWidth>el.clientWidth+2),false)
  assert.deepEqual(errors,[])
 }finally{await browser.close()}
}else grant=await reindex()
assert.equal(grant.status,"ready");assert.equal(grant.fileCount,505);assert.equal(grant.bytes,2525);assert.equal(grant.canonical,false)
const browse="media/libraries/"+lib.id+"/additional-sources"
const sources=await api(browse);assert.equal(sources.length,1);assert.equal(sources[0].generation,grant.generation)
const sourcePage=await api(browse+"/"+draft.id+"/files?generation="+grant.generation+"&page=6&perPage=100")
assert.equal(sourcePage.content.length,5);assert.equal(sourcePage.content[0].relativePath,"bulk/500.mp4")
const sourceRange=await raw(browse+"/"+draft.id+"/"+grant.generation+"/files/1/stream",undefined,"GET",{Range:"bytes=1-3"})
assert.equal(sourceRange.status,206);assert.deepEqual(Buffer.from(await sourceRange.arrayBuffer()),Buffer.from([2,3,4]))
assert.equal((await api("media/items?library_id="+lib.id)).total,0)
assert.equal((await api(libs+"/"+lib.id+"/scan/logs")).length,0)
const page=await api(pilot+"/files?generation="+grant.generation+"&page=6&perPage=100");assert.equal(page.total,505);assert.equal(page.content.length,5);assert.equal(page.content[0].relativePath,"bulk/500.mp4")
const stream=g=>pilot+"/"+g+"/files/1/stream"
let r=await raw(stream(grant.generation),undefined,"GET",{Range:"bytes=1-3"});assert.equal(r.status,206);assert.deepEqual(Buffer.from(await r.arrayBuffer()),Buffer.from([2,3,4]))
r=await raw(stream(grant.generation),undefined,"HEAD");assert.equal(r.status,200);assert.equal(r.headers.get("content-length"),"5")
await api(reservation+"/preview",{action:"release"},409)
const stale=grant.generation
await api("admin/storage/disable?id="+store,{})
assert.equal((await api(pilot)).status,"requires_reindex")
assert.deepEqual(await api(browse),[])
await api(pilot+"/files?generation="+stale,undefined,409)
assert.equal((await raw(stream(stale))).status,404)
await api("admin/storage/enable?id="+store,{})
assert.equal((await api(pilot)).status,"requires_reindex")
grant=await reindex();assert.equal(grant.status,"ready");assert.notEqual(grant.generation,stale)
assert.equal((await raw(stream(stale))).status,404)
const link=join(source,"extra","linked")
symlinkSync(join(source,"outside"),link,process.platform==="win32"?"junction":"dir")
const unsafe=await api(pilot+"/preview",{});await api(pilot+"/confirm",{previewId:unsafe.previewId,requestId:randomUUID()},409)
unlinkSync(link)
assert.equal((await api(pilot)).generation,grant.generation)
const attempted=await api(libs.replace("/library/libraries","/association/libraries")+"/"+lib.id+"/selection/preview",{paths:[extra+"/bulk/000.mp4"]})
assert.equal(attempted.rows[0].reason,"outside_or_filtered")
assert.equal((await api("media/items?library_id="+lib.id)).total,0)
assert.deepEqual(readFileSync(join(source,"outside/sentinel.mp4")),sentinel)
assert.deepEqual(readFileSync(join(source,"extra/bulk/000.mp4")),content)
if(QA_RESTART_FILE)writeFileSync(QA_RESTART_FILE,JSON.stringify({base,extra,libId:lib.id,pilot,reservation,generation:grant.generation,sourceFile:join(source,"extra/bulk/000.mp4"),bytes:[...content]}))
console.log("PASS actual private Local pilot: 505 indexed and paged, Range/HEAD, stale mount and generation blocked, symlink refresh atomic, canonical index and source unchanged"+(QA_API_ONLY==="1"?"":"; narrow Edge management interaction"))

import assert from "node:assert/strict"
import {mkdirSync,mkdtempSync,writeFileSync,readFileSync} from "node:fs"
import {join} from "node:path"
import {tmpdir} from "node:os"
import {randomUUID} from "node:crypto"
const {BASE,ADMIN_PASS,QA_ISOLATED,QA_API_ONLY,BROWSER_PATH,QA_RESTART_FILE}=process.env
assert.equal(QA_ISOLATED,"1");const u=new URL(BASE);assert.equal(u.hostname,"127.0.0.1");assert.notEqual(u.port,"5244");assert(ADMIN_PASS)
let token
async function raw(path,body,auth=token,headers={}){
 return fetch(BASE+"/api/"+path,{method:body===undefined?"GET":"POST",headers:{"Content-Type":"application/json",Authorization:auth??"",...headers},body:body===undefined?undefined:JSON.stringify(body)})
}
async function api(path,body,code=200,auth=token){
 const r=await raw(path,body,auth);assert.equal(r.status,200,path+" "+r.status)
 const j=await r.json();assert.equal(j.code,code,path+" "+JSON.stringify(j));return j.data
}
token=(await api("auth/login",{username:"admin",password:ADMIN_PASS})).token
const source=mkdtempSync(join(tmpdir(),"ol-content-draft-"))
for(const d of ["Movies","Movies2"])mkdirSync(join(source,d),{recursive:true})
const bytes=Buffer.from([1,2,3,4,5])
writeFileSync(join(source,"Movies/a.mp4"),bytes);writeFileSync(join(source,"Movies2/b.mp4"),bytes)
const base="/qa-grade-"+Date.now()
await api("admin/storage/create",{mount_path:base,driver:"Local",addition:JSON.stringify({root_folder_path:source})})
const libs="media/manage/library/libraries"
const lib=await api(libs,{name:"QA Content Draft",path:base,type:2,auto_scan:false,private:false})
await api(libs+"/"+lib.id+"/scan",{})
for(let i=0;i<100;i++){const p=await api(libs+"/"+lib.id+"/scan");if(p.state==="completed")break;assert.notEqual(p.state,"failed");assert(i<99);await new Promise(r=>setTimeout(r,100))}
const endpoint="media/manage/content-grade/libraries/"+lib.id
const publicList="media/items?library_id="+lib.id
const initial=await api(publicList,undefined,200,"")
assert(initial.total>0)
const initialFiles=await api(endpoint+"/files?rootDraftId=0")
const file=initialFiles.content.find(f=>f.relativePath==="Movies/a.mp4")
assert(file)
const defaultCommand={expectedRevision:0,scope:"library",rootDraftId:0,grade:"ordinary",visibility:"public",review:"approved"}
const dirCommand={expectedRevision:1,scope:"directory",rootDraftId:0,relativePath:"Movies",grade:"restricted",visibility:"private",review:"rejected"}
const fileCommand={expectedRevision:2,scope:"file",rootDraftId:0,fileId:file.fileId,category:"Manual",grade:"ordinary",visibility:"public",review:"approved"}
async function confirm(p){
 const request={previewId:p.previewId,requestId:randomUUID()}
 const result=await api(endpoint+"/confirm",request);assert.equal(result.enforced,false)
 assert.deepEqual(await api(endpoint+"/confirm",request),result)
 return result
}
if(QA_API_ONLY!=="1"){
 const {chromium}=await import("playwright")
 const browser=await chromium.launch({headless:true,...(BROWSER_PATH?{executablePath:BROWSER_PATH}:{channel:"msedge"})})
 try{
  const page=await browser.newPage({locale:"en-US",viewport:{width:390,height:844}})
  const errors=[];page.on("pageerror",e=>errors.push(String(e)))
  await page.addInitScript(t=>{localStorage.setItem("token",t);localStorage.setItem("lang","en");localStorage.setItem("theme-mode","light")},token)
  await page.goto(BASE+"/@manage/media-content-grade?library="+lib.id)
  await page.getByText("Not applied",{exact:true}).waitFor()
  await page.getByText("Draft only.",{exact:false}).waitFor()
  const card=page.locator(".ui-card").filter({has:page.getByRole("heading",{name:"Configure draft rule",exact:true})})
  assert.equal(await card.count(),1)
  async function select(n,label){await card.getByRole("combobox").nth(n).click();await page.getByRole("option",{name:label,exact:true}).click()}
  async function preview(){
   const response=page.waitForResponse(r=>r.url()===BASE+"/api/"+endpoint+"/preview"&&r.request().method()==="POST")
   await card.getByRole("button",{name:"Preview draft",exact:true}).click()
   const body=await (await response).json();assert.equal(body.code,200,JSON.stringify(body));assert.equal(body.data.enforced,false);return body.data
  }
  async function save(){
   const response=page.waitForResponse(r=>r.url()===BASE+"/api/"+endpoint+"/confirm"&&r.request().method()==="POST")
   await page.getByRole("button",{name:"Save draft only",exact:true}).click()
   const body=await (await response).json();assert.equal(body.code,200,JSON.stringify(body));assert.equal(body.data.enforced,false)
   await page.getByText("Draft saved; current access remains unchanged.",{exact:true}).waitFor()
   await page.getByText("Draft revision "+body.data.revision,{exact:true}).waitFor()
   return body.data
  }
  await select(1,"Ordinary");await select(2,"Public");await select(3,"Approved")
  const cancelled=await preview();assert.equal(cancelled.indexedFiles,2)
  await page.getByRole("button",{name:"Cancel preview",exact:true}).click()
  assert.equal((await api(endpoint)).revision,0)
  const defaults=await preview();assert.equal(defaults.proposedPublicCandidates,2)
  await save()
  await select(0,"Directory")
  await card.getByRole("textbox").first().fill("Movies")
  await select(2,"Restricted");await select(3,"Private");await select(4,"Rejected")
  const dir=await preview();assert.equal(dir.indexedFiles,1);assert.equal(dir.proposedPublicCandidates,0)
  await save()
  await select(0,"File")
  await card.getByRole("button",{name:"Find files",exact:true}).click()
  await card.getByRole("button",{name:"Movies/a.mp4",exact:true}).click()
  await card.getByRole("textbox").nth(1).fill("Manual")
  await select(2,"Ordinary");await select(3,"Public");await select(4,"Approved")
  const override=await preview()
  assert.equal(override.samples[0].after.grade,"restricted")
  assert.equal(override.samples[0].after.visibility,"private")
  assert.equal(override.samples[0].after.review,"rejected")
  assert.equal(override.samples[0].after.category,"Manual")
  await save()
  assert.deepEqual(errors,[])
  await page.close()
  // Real responsive render in both themes at desktop and phone widths.
  for(const theme of ["light","dark"])for(const width of [390,1440]){
   const view=await browser.newPage({locale:"en-US",viewport:{width,height:900}})
   await view.addInitScript(({t,theme})=>{localStorage.setItem("token",t);localStorage.setItem("lang","en");localStorage.setItem("theme-mode",theme)}, {t:token,theme})
   await view.goto(BASE+"/@manage/media-content-grade?library="+lib.id)
   await view.getByText("Draft revision 3",{exact:true}).waitFor()
   assert.equal(await view.locator("html").evaluate(e=>e.classList.contains("dark")),theme==="dark")
   assert.equal(await view.locator(".ol-media-management").evaluate(e=>e.scrollWidth>e.clientWidth+2),false)
   await view.close()
  }
 }finally{await browser.close()}
}else{
 const p=await api(endpoint+"/preview",defaultCommand);assert.equal(p.indexedFiles,2);assert.equal(p.proposedPublicCandidates,2);await confirm(p)
 const d=await api(endpoint+"/preview",dirCommand);assert.equal(d.indexedFiles,1);assert.equal(d.proposedPublicCandidates,0);await confirm(d)
 const f=await api(endpoint+"/preview",fileCommand);assert.equal(f.samples[0].after.grade,"restricted");assert.equal(f.samples[0].after.visibility,"private");assert.equal(f.samples[0].after.review,"rejected");assert.equal(f.samples[0].after.category,"Manual");await confirm(f)
}
const status=await api(endpoint);assert.equal(status.revision,3);assert.equal(status.rules.length,3);assert.equal(status.enforced,false)
await api(endpoint+"/preview",{...dirCommand,expectedRevision:3,relativePath:"movies"},409)
const old=(await api(publicList,undefined,200,""));assert.equal(old.total,initial.total)
let stream
for(const item of old.content){
 const visible=await api("media/items/"+item.id+"/files",undefined,200,"")
 if(visible.some(f=>f.id===file.fileId))stream="media/items/"+item.id+"/stream?file="+encodeURIComponent(file.path)
}
assert(stream)
const range=await raw(stream,undefined,"",{Range:"bytes=1-3"})
assert.equal(range.status,206);assert.deepEqual(Buffer.from(await range.arrayBuffer()),bytes.subarray(1,4))
assert.deepEqual(readFileSync(join(source,"Movies/a.mp4")),bytes)
if(QA_RESTART_FILE)writeFileSync(QA_RESTART_FILE,JSON.stringify({endpoint,publicList,stream,status,source,bytes:[...bytes]}))
console.log("PASS actual content draft: library/default, exact directory, explicit file override, inherited restrictions, same original public list and Range, no file changes"+(QA_API_ONLY==="1"?"":"; genuine Edge 390/1440 light/dark"))

import assert from "node:assert/strict"
import {mkdirSync,mkdtempSync,writeFileSync,readFileSync} from "node:fs"
import {join} from "node:path"
import {tmpdir} from "node:os"
import {randomUUID} from "node:crypto"
const {BASE,ADMIN_PASS,QA_ISOLATED,QA_API_ONLY,BROWSER_PATH,QA_RESTART_FILE}=process.env
assert.equal(QA_ISOLATED,"1");assert.equal(new URL(BASE).hostname,"127.0.0.1");assert.notEqual(new URL(BASE).port,"5244");assert(ADMIN_PASS)
let token
async function raw(path,body,auth=token,headers={}){
 return fetch(BASE+"/api/"+path,{method:body===undefined?"GET":"POST",headers:{"Content-Type":"application/json",Authorization:auth??"",...headers},body:body===undefined?undefined:JSON.stringify(body)})
}
async function api(path,body,code=200,auth=token){
 const r=await raw(path,body,auth);assert.equal(r.status,200,path)
 const j=await r.json();assert.equal(j.code,code,path+" "+JSON.stringify(j));return j.data
}
token=(await api("auth/login",{username:"admin",password:ADMIN_PASS})).token
const source=mkdtempSync(join(tmpdir(),"ol-content-projection-"))
for(const d of ["Movies","Movies2"])mkdirSync(join(source,d),{recursive:true})
const bytes=Buffer.from([1,2,3,4,5])
writeFileSync(join(source,"Movies/a.mp4"),bytes);writeFileSync(join(source,"Movies2/b.mp4"),bytes)
const base="/qa-projection-"+Date.now()
await api("admin/storage/create",{mount_path:base,driver:"Local",addition:JSON.stringify({root_folder_path:source})})
const libs="media/manage/library/libraries"
const lib=await api(libs,{name:"QA Content Projection",path:base,type:2,auto_scan:false,private:false})
await api(libs+"/"+lib.id+"/scan",{})
for(let i=0;i<100;i++){const p=await api(libs+"/"+lib.id+"/scan");if(p.state==="completed")break;assert.notEqual(p.state,"failed");assert(i<99);await new Promise(r=>setTimeout(r,100))}
const grade="media/manage/content-grade/libraries/"+lib.id,projection=grade+"/projection",publicList="media/items?library_id="+lib.id
const initial=await api(publicList,undefined,200,"");assert(initial.total>0)
const files=await api(grade+"/files?rootDraftId=0"),file=files.content.find(f=>f.relativePath==="Movies/a.mp4");assert(file)
async function save(command){const p=await api(grade+"/preview",command);return await api(grade+"/confirm",{previewId:p.previewId,requestId:randomUUID()})}
await save({expectedRevision:0,scope:"library",rootDraftId:0,grade:"ordinary",visibility:"public",review:"approved"})
await save({expectedRevision:1,scope:"directory",rootDraftId:0,relativePath:"Movies",grade:"restricted",visibility:"private",review:"rejected"})
const denied=await raw(projection,undefined,"");assert([401,403].includes(denied.status))
let saved
if(QA_API_ONLY!=="1"){
 const {chromium}=await import("playwright")
 const browser=await chromium.launch({headless:true,...(BROWSER_PATH?{executablePath:BROWSER_PATH}:{channel:"msedge"})})
 try{
  const page=await browser.newPage({locale:"en-US",viewport:{width:390,height:844}})
  const errors=[];page.on("pageerror",e=>errors.push(String(e)))
  await page.addInitScript(t=>{localStorage.setItem("token",t);localStorage.setItem("lang","en");localStorage.setItem("theme-mode","light")},token)
  await page.goto(BASE+"/@manage/media-content-grade?library="+lib.id)
  const card=page.locator(".ui-card").filter({has:page.getByRole("heading",{name:"Visibility candidate matrix",exact:true})})
  await card.getByText("No saved candidate matrix.",{exact:true}).waitFor()
  async function preview(){
   const resp=page.waitForResponse(r=>r.url()===BASE+"/api/"+projection+"/preview"&&r.request().method()==="POST")
   await card.getByRole("button",{name:"Preview all candidates",exact:true}).click()
   const body=await (await resp).json();assert.equal(body.code,200,JSON.stringify(body));assert.equal(body.data.enforced,false);assert.equal(body.data.fileCount,2);return body.data
  }
  await preview()
  await card.getByRole("button",{name:"Cancel preview",exact:true}).click()
  assert.equal((await api(projection)).projectionId,null)
  await preview()
  const response=page.waitForResponse(r=>r.url()===BASE+"/api/"+projection+"/confirm"&&r.request().method()==="POST")
  await card.getByRole("button",{name:"Save candidate matrix only",exact:true}).click()
  const body=await (await response).json();assert.equal(body.code,200,JSON.stringify(body));saved=body.data
  await card.getByText("Candidate matrix saved; actual access is unchanged.",{exact:true}).waitFor()
  await card.getByText("Candidate evidence matches",{exact:true}).waitFor()
  await card.getByRole("button",{name:"View candidate evidence",exact:true}).click()
  await card.getByText("Resource ACL intersection required",{exact:true}).first().waitFor()
  assert.deepEqual(errors,[])
  await page.close()
  for(const theme of ["light","dark"])for(const width of [390,1440]){
   const view=await browser.newPage({locale:"en-US",viewport:{width,height:900}})
   await view.addInitScript(({t,theme})=>{localStorage.setItem("token",t);localStorage.setItem("lang","en");localStorage.setItem("theme-mode",theme)}, {t:token,theme})
   await view.goto(BASE+"/@manage/media-content-grade?library="+lib.id)
   await view.getByText("Candidate evidence matches",{exact:true}).waitFor()
   assert.equal(await view.locator("html").evaluate(e=>e.classList.contains("dark")),theme==="dark")
   assert.equal(await view.locator(".ol-media-management").evaluate(e=>e.scrollWidth>e.clientWidth+2),false)
   await view.close()
  }
 }finally{await browser.close()}
}else{
 const p=await api(projection+"/preview",{expectedRevision:2});assert.equal(p.fileCount,2)
 const request={previewId:p.previewId,requestId:randomUUID()};saved=await api(projection+"/confirm",request)
 const replay=await api(projection+"/confirm",request);assert.equal(replay.projectionId,saved.projectionId);assert.equal(replay.current,false)
}
assert.equal(saved.enforced,false);assert.equal(saved.current,true)
const status=await api(projection);assert.equal(status.projectionId,saved.projectionId);assert.equal(status.current,true)
const page=await api(projection+"/rows?projectionId="+saved.projectionId)
assert.equal(page.content.find(r=>r.fileId===file.fileId).candidate,"blocked")
assert(page.content.some(r=>r.fileId>0&&r.candidate==="public"))
assert.equal((await api(publicList,undefined,200,"")).total,initial.total)
let stream
for(const item of initial.content){
 const visible=await api("media/items/"+item.id+"/files",undefined,200,"")
 if(visible.some(f=>f.id===file.fileId))stream="media/items/"+item.id+"/stream?file="+encodeURIComponent(file.path)
}
assert(stream)
const range=await raw(stream,undefined,"",{Range:"bytes=1-3"})
assert.equal(range.status,206);assert.deepEqual(Buffer.from(await range.arrayBuffer()),bytes.subarray(1,4))
await save({expectedRevision:2,scope:"library",rootDraftId:0,grade:"ordinary",visibility:"public",review:"approved",category:"new revision"})
assert.equal((await api(projection)).current,false)
await api(projection+"/rows?projectionId="+saved.projectionId,undefined,409)
assert.deepEqual(readFileSync(join(source,"Movies/a.mp4")),bytes)
if(QA_RESTART_FILE)writeFileSync(QA_RESTART_FILE,JSON.stringify({projection,projectionId:saved.projectionId,publicList,stream,bytes:[...bytes],total:initial.total}))
console.log("PASS actual content candidate: draft revision, file/whole item evidence, cancellation, save, stale, original guest Range"+(QA_API_ONLY==="1"?"":"; genuine Edge 390/1440 light/dark"))
import assert from "node:assert/strict"
import {mkdirSync,mkdtempSync,writeFileSync,readFileSync} from "node:fs"
import {join} from "node:path"
import {tmpdir} from "node:os"
import {randomUUID,createHash} from "node:crypto"
import {spawnSync} from "node:child_process"
const {BASE,ADMIN_PASS,QA_ISOLATED,QA_API_ONLY,BROWSER_PATH}=process.env
assert.equal(QA_ISOLATED,"1");const u=new URL(BASE);assert.equal(u.hostname,"127.0.0.1");assert.notEqual(u.port,"5244");assert(ADMIN_PASS)
let token
async function raw(path,body,method=body===undefined?"GET":"POST",headers={}){
  return fetch(BASE+"/api/"+path,{method,headers:{"Content-Type":"application/json",Authorization:token??"",...headers},body:body===undefined?undefined:JSON.stringify(body)})
}
async function api(path,body,code=200){
  const r=await raw(path,body);assert.equal(r.status,200,path+" "+r.status)
  const j=await r.json();assert.equal(j.code,code,path+" "+JSON.stringify(j));return j.data
}
async function until(fn,label,timeout=18000){
 const end=Date.now()+timeout
 while(Date.now()<end){if(await fn())return;await new Promise(r=>setTimeout(r,250))}
 throw new Error("timed out: "+label)
}
token=(await api("auth/login",{username:"admin",password:ADMIN_PASS})).token
const source=mkdtempSync(join(tmpdir(),"ol-canonical-playback-"))
for(const d of ["primary","extra"])mkdirSync(join(source,d),{recursive:true})
const clip=join(source,"extra/clip.mp4")
writeFileSync(join(source,"primary/main.mp4"),Buffer.from([1,3,5]))
if(QA_API_ONLY==="1")writeFileSync(clip,Buffer.from([1,2,3,4,5,6,7,8]))
else {
 const ff=spawnSync("ffmpeg",["-hide_banner","-loglevel","error","-f","lavfi","-i","testsrc2=size=320x180:rate=24","-t","30","-an","-c:v","libx264","-pix_fmt","yuv420p","-movflags","+faststart","-y",clip],{encoding:"utf8",windowsHide:true})
 assert.equal(ff.status,0,ff.stderr||String(ff.error))
}
const initialHash=createHash("sha256").update(readFileSync(clip)).digest("hex")
const base="/qa-playback-"+Date.now(),extra=base+"-extra"
async function mount(vfs,local){
 await api("admin/storage/create",{mount_path:vfs,driver:"Local",addition:JSON.stringify({root_folder_path:join(source,local)})})
 return (await api("admin/storage/list")).content.find(s=>s.mount_path===vfs).id
}
await mount(base,"primary");const storage=await mount(extra,"extra")
const libs="media/manage/library/libraries"
const lib=await api(libs,{name:"QA Canonical Playback",path:base,type:2,auto_scan:false,private:true})
const roots=libs+"/"+lib.id+"/roots"
const plan=await api(roots+"/preview",{paths:[extra]})
const draft=(await api(roots+"/confirm",{previewId:plan.previewId,requestId:randomUUID()})).drafts[0]
const reservation=roots+"/"+draft.id+"/reservation"
const reserve=await api(reservation+"/preview",{action:"reserve"})
await api(reservation+"/confirm",{previewId:reserve.previewId,requestId:randomUUID()})
const pilot=roots+"/"+draft.id+"/pilot"
async function reindex(){
 const p=await api(pilot+"/preview",{})
 const grant=await api(pilot+"/confirm",{previewId:p.previewId,requestId:randomUUID()})
 await api(pilot+"/canonical",{generation:grant.generation})
 return grant
}
let grant=await reindex()
await api(libs+"/"+lib.id+"/scan",{})
await until(async()=>{const p=await api(libs+"/"+lib.id+"/scan");assert.notEqual(p.state,"failed");return p.state==="completed"},"primary scan")
const list="media/items?library_id="+lib.id
const item=(await api(list)).content.find(i=>i.directory_path===extra+"/clip.mp4")
assert(item?.additional_read_only)
const file=(await api("media/items/"+item.id+"/files"))[0]
const personal="media/items/"+item.id+"/state"
const fileStates="media/items/"+item.id+"/file-states"
const stream="media/items/"+item.id+"/stream?file="+encodeURIComponent(file.path)
let progress, previousWatchToken
if(QA_API_ONLY!=="1"){
 const {chromium}=await import("playwright")
 const browser=await chromium.launch({headless:true,...(BROWSER_PATH?{executablePath:BROWSER_PATH}:{channel:"msedge"})})
 try{
  const page=await browser.newPage({locale:"en-US",viewport:{width:390,height:844}})
  const errors=[], requests=[]
  page.on("pageerror",e=>errors.push(String(e)))
  page.on("request",r=>{const url=new URL(r.url());requests.push({path:url.pathname,method:r.method()});if(url.pathname==="/api/media/watch/report"){try{previousWatchToken=r.postDataJSON().token}catch{}}})
  await page.addInitScript(t=>{localStorage.setItem("token",t);localStorage.setItem("lang","en")},token)
  await page.goto(BASE+"/media/library?library="+lib.id)
  const card=page.locator(".ol-media-card").filter({hasText:item.title})
  await card.waitFor()
  await card.click()
  await page.getByText("This additional source supports in-app playback, favorites and resume.",{exact:false}).waitFor()
  await page.getByRole("button",{name:"Favorite",exact:true}).first().click()
  await until(async()=> (await api(personal)).favorite===true,"favorite persisted")
  await page.getByRole("button",{name:"Play",exact:true}).first().click()
  const video=page.locator(".ol-mediaplayer-stage video").first()
  await video.waitFor({timeout:30000})
  await until(()=>video.evaluate(v=>v.readyState>=2&&v.currentTime>1&&!v.paused),"native video decodes and plays",30000)
  assert.equal(await video.evaluate(v=>v.disableRemotePlayback),true)
  assert.equal(await page.locator(".ol-player-external").count(),0)
  assert.equal(await page.getByRole("button",{name:"Subtitles",exact:true}).count(),0)
  await video.evaluate(v=>{v.currentTime=8})
  await until(()=>video.evaluate(v=>v.currentTime>=8&&v.readyState>=2),"seek to 8s")
  await video.evaluate(v=>v.pause())
  await until(async()=>{
    const s=await api(personal);const f=await api(fileStates)
    return s.progress_seconds>=7&&f.some(x=>x.file_id===file.id&&x.position_seconds>=7)
  },"item and file resume persisted")
  const s=await api(personal);progress=s.progress_seconds
  assert(s.favorite&&s.play_count>=1)
  assert(requests.some(x=>x.path==="/api/media/items/"+item.id+"/stream"))
  assert(!requests.some(x=>x.path==="/api/fs/get"||x.path==="/api/fs/playback/plan"||x.path.includes("/media/playback/mpv")||x.path.includes("/media/playback/resolve")))
  // Re-enter from the ordinary library to prove that persisted state resumes the same file.
  await page.goto(BASE+"/media/library?library="+lib.id)
  await page.locator(".ol-media-card").filter({hasText:item.title}).click()
  await page.getByRole("button",{name:"Continue watching",exact:true}).first().click()
  const resumed=page.locator(".ol-mediaplayer-stage video").first()
  await resumed.waitFor({timeout:30000})
  await until(()=>resumed.evaluate(v=>v.readyState>=2&&v.currentTime>=7),"actual resume",30000)
  await resumed.evaluate(v=>v.pause())
  await page.goto(BASE+"/media/library?library="+lib.id)
  await until(async()=> (await api("media/watch/history")).some(x=>x.item_id===item.id),"watch history")
  assert.deepEqual(errors,[])
 }finally{await browser.close()}
}else{
 await api(personal,{favorite:true,progress_seconds:12})
 const watch={token:randomUUID(),item_id:item.id,file_id:file.id,duration_seconds:30};previousWatchToken=watch.token
 await api("media/watch/report",{...watch,position_seconds:5})
 await api("media/watch/report",{...watch,position_seconds:12,closing:true})
 const s=await api(personal);assert(s.favorite);progress=s.progress_seconds
}
assert((await api("media/home")).recently_favorited.some(i=>i.id===item.id))
assert((await api("media/watch/history")).some(x=>x.item_id===item.id))
const range=await raw(stream,undefined,"GET",{Range:"bytes=0-3"});assert.equal(range.status,206)
assert.deepEqual(Buffer.from(await range.arrayBuffer()),readFileSync(clip).subarray(0,4))
await api("admin/storage/disable?id="+storage,{})
await api(personal,undefined,404)
await api(personal,{progress_seconds:29},404)
assert(!(await api("media/watch/history")).some(x=>x.item_id===item.id))
assert.equal((await raw(stream)).status,404)
await api("admin/storage/enable?id="+storage,{})
const old=grant.generation;grant=await reindex();assert.notEqual(grant.generation,old)
const restored=(await api(list)).content.find(i=>i.directory_path===item.directory_path)
assert.equal(restored.id,item.id);assert.equal((await api("media/items/"+item.id+"/files"))[0].id,file.id)
const resumed=await api(personal);assert(resumed.favorite);assert(resumed.progress_seconds>=progress);assert(previousWatchToken);await api("media/watch/report",{token:previousWatchToken,item_id:item.id,file_id:file.id,position_seconds:29},409)
assert((await api("media/watch/history")).some(x=>x.item_id===item.id))
await api(pilot+"/disable",{})
await api(pilot+"/canonical/clear",{},409)
assert.equal(createHash("sha256").update(readFileSync(clip)).digest("hex"),initialHash)
console.log("PASS real canonical owner playback: personal favorite, file resume, history, private original Range, disabled/reindex state retained, source unchanged"+(QA_API_ONLY==="1"?"":"; actual silent MP4 decoded and resumed in Edge 390px, no external/transcode actions"))

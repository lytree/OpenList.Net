import assert from "node:assert/strict"
import { mkdtempSync, mkdirSync, writeFileSync, createWriteStream, existsSync, readFileSync } from "node:fs"
import { join, resolve, dirname } from "node:path"
import { fileURLToPath } from "node:url"
import { tmpdir } from "node:os"
import { randomUUID } from "node:crypto"
import { spawn } from "node:child_process"
import { createServer } from "node:net"
import { chromium } from "playwright"

const frontend=resolve(dirname(fileURLToPath(import.meta.url)),".."),repo=resolve(frontend,"..")
const out=mkdtempSync(join(tmpdir(),"openlist-grade-workbench-")),data=join(out,"data"),files=join(out,"synthetic")
mkdirSync(data);mkdirSync(files)
for(const dir of ["alpha","alpha/folder","extra","beta","extraBeta"])mkdirSync(join(files,dir),{recursive:true})
const payload=readFileSync(join(repo,"tests","OpenList.Tests","Fixtures","SpriteSynthetic.mp4"))
for(const path of ["alpha/folder/a.mp4","alpha/b.mp4","extra/extra.mp4","beta/c.mp4","extraBeta/additional.mp4"])writeFileSync(join(files,path),payload)
const dll=join(repo,"src","OpenList.Server","bin","Debug","net10.0","OpenList.Server.dll")
assert(existsSync(dll));assert(existsSync(join(frontend,"index.html")))
const socket=createServer();await new Promise((ok,fail)=>{socket.once("error",fail);socket.listen(0,"127.0.0.1",ok)})
const port=socket.address().port;await new Promise(ok=>socket.close(ok));assert(port!==5244&&port!==8787)
const base="http://127.0.0.1:"+port,password="Qa-"+randomUUID(),log=createWriteStream(join(out,"server.log"))
const child=spawn("dotnet",[dll],{cwd:out,windowsHide:true,env:{...process.env,AdminPassword:password,ASPNETCORE_URLS:base,
 DistDir:frontend,DataDir:data,OpenList__Database__Type:"sqlite",OpenList__Database__DBFile:join(data,"qa.db"),
 OpenList__FTP__Enable:"false",OpenList__SFTP__Enable:"false"},stdio:["ignore","pipe","pipe"]})
child.stdout.pipe(log);child.stderr.pipe(log)
let browser,token;const checks=[],wait=ms=>new Promise(ok=>setTimeout(ok,ms))
async function api(path,body,code=200,guest=false){
 const r=await fetch(base+"/api/"+path,{method:body===undefined?"GET":"POST",headers:{"Content-Type":"application/json",Authorization:guest?"":token??""},body:body===undefined?undefined:JSON.stringify(body)})
 assert.equal(r.status,200,path);const v=await r.json();assert.equal(v.code,code,path+" "+JSON.stringify(v));return v.data
}
function check(name,actual=true){assert(actual,name);checks.push({name,pass:true});console.log("PASS",name)}
async function ready(){for(let n=0;n<100;n++){if(child.exitCode!==null)throw Error("server exited");try{if((await fetch(base+"/ping")).ok)return}catch{}await wait(250)}throw Error("not ready")}
async function view(theme,width,height,id){
 const p=await browser.newPage({locale:"en-US",viewport:{width,height}}),errors=[]
 p.on("pageerror",e=>errors.push(String(e)));await p.addInitScript(({token,theme})=>{localStorage.setItem("token",token);localStorage.setItem("lang","en");localStorage.setItem("theme-mode",theme)},{token,theme})
 await p.goto(base+"/@manage/media-content-grade?library="+id)
 await p.getByRole("heading",{name:"Content classification",exact:true}).waitFor()
 await p.getByRole("heading",{name:"Configure draft rule",exact:true}).waitFor()
 return {p,errors}
}
const screenshot=(p,name)=>p.screenshot({path:join(out,name+".png"),fullPage:true})
const btn=(p,label)=>p.getByRole("button",{name:label,exact:true})
async function choose(p,label,option){
 await p.getByRole("combobox",{name:label,exact:true}).click()
 await p.getByRole("option",{name:option,exact:true}).click()
}
async function noOverflow(p,name){check(name,await p.evaluate(()=>document.documentElement.scrollWidth<=window.innerWidth+1))}
async function waitText(p,value){await p.getByText(value,{exact:true}).first().waitFor()}
async function droppedConfirm(p,url,label,retry){
 let first,second,third
 const route=async r=>{
   const body=r.request().postDataJSON()
   if(!first){first=body;const response=await r.fetch();const data=await response.json();assert.equal(data.code,200);await r.abort("failed")}
   else if(!second){second=body;await r.fulfill({status:200,contentType:"application/json",body:JSON.stringify({code:409,message:"synthetic busy"})})}
   else {third=body;await r.continue()}
 }
 await p.route(url,route)
 await btn(p,label).click()
 await p.getByText(/confirmation result is not verified/i).first().waitFor()
 await btn(p,retry).click()
 await p.getByText(/confirmation result is not verified/i).first().waitFor()
 await btn(p,retry).click()
 return async()=>{await p.unroute(url,route);check(label+" exact same request after lost response and busy",JSON.stringify(first)===JSON.stringify(second)&&JSON.stringify(second)===JSON.stringify(third))}
}
try {
 await ready();token=(await api("auth/login",{username:"admin",password})).token
 const mount="/qa-grade-"+Date.now(),libRoot=mount+"/alpha",libBase="media/manage/library/libraries"
 await api("admin/storage/create",{mount_path:mount,driver:"Local",addition:JSON.stringify({root_folder_path:files})})
 const alpha=await api(libBase,{name:"QA Alpha",path:libRoot,type:2,private:false,auto_scan:false})
 const beta=await api(libBase,{name:"QA Beta",path:mount+"/beta",type:2,private:true,auto_scan:false})
 for(const lib of [alpha,beta]){
  const scan=libBase+"/"+lib.id+"/scan";await api(scan,{})
  for(let n=0;n<100;n++){const r=await api(scan);if(r.state==="completed")break;if(r.state==="failed"||n===99)throw Error("scan failed");await wait(100)}
 }
 // The additional source is intentionally not activated: a real reservation
 // alone is not classification authority. A verified primary root suffices
 // for all three scopes and the UI must not invent extra roots.
 const roots=libBase+"/"+alpha.id+"/roots"
 const stage=await api(roots+"/preview",{paths:[mount+"/extra"]})
 const draft=(await api(roots+"/confirm",{previewId:stage.previewId,requestId:randomUUID()})).drafts[0]
 const reservation=await api(roots+"/"+draft.id+"/reservation/preview",{action:"reserve"})
 await api(roots+"/"+draft.id+"/reservation/confirm",{previewId:reservation.previewId,requestId:randomUUID()})
 const betaRoots=libBase+"/"+beta.id+"/roots"
 const betaStage=await api(betaRoots+"/preview",{paths:[mount+"/extraBeta"]})
 const betaDraft=(await api(betaRoots+"/confirm",{previewId:betaStage.previewId,requestId:randomUUID()})).drafts[0]
 const betaReserve=await api(betaRoots+"/"+betaDraft.id+"/reservation/preview",{action:"reserve"})
 await api(betaRoots+"/"+betaDraft.id+"/reservation/confirm",{previewId:betaReserve.previewId,requestId:randomUUID()})
 const betaPilot=betaRoots+"/"+betaDraft.id+"/pilot"
 const betaPlan=await api(betaPilot+"/preview",{syncCanonical:false})
 const betaGeneration=(await api(betaPilot+"/confirm",{previewId:betaPlan.previewId,requestId:randomUUID()})).generation
 await api(betaPilot+"/canonical",{generation:betaGeneration})
 const betaGrade="media/manage/content-grade/libraries/"+beta.id
 check("actual verified private additional root is exposed for grade",(await api(betaGrade)).roots.some(r=>r.draftId===betaDraft.id))
 const grade="media/manage/content-grade/libraries/"+alpha.id,projection=grade+"/projection",guestList="media/items?library_id="+alpha.id
 const baselineGuest=(await api(guestList,undefined,200,true)).total
 assert(baselineGuest>0)
 const start=await api(grade)
 check("reservation not invented as verified content root",start.roots.length===1&&start.roots[0].draftId===0)
 browser=await chromium.launch({headless:true,channel:"msedge"})
 const {p,errors}=await view("light",1440,900,alpha.id)
 await noOverflow(p,"desktop no document overflow")
 await waitText(p,"Draft revision 0")
 await screenshot(p,"desktop-light")
 await choose(p,"Content grade","Ordinary");await choose(p,"Visibility","Public");await choose(p,"Review status","Approved")
 await btn(p,"Preview draft").click();await p.getByText("Would pass classification for public display (not actual permission): 2",{exact:true}).waitFor()
 check("actual impact metadata preview does not change revision",(await api(grade)).revision===0)
 await p.locator(".ol-grade-preview").scrollIntoViewIfNeeded();await screenshot(p,"draft-preview-light")
 await btn(p,"Cancel preview").click()
 check("cancel never saves draft",(await api(grade)).revision===0)
 await btn(p,"Preview draft").click()
 const verifyGrade=await droppedConfirm(p,base+"/api/"+grade+"/confirm","Save draft only","Retry same confirmation")
 await waitText(p,"Draft revision 1");await verifyGrade()
 check("exact grade receipt committed one revision",(await api(grade)).revision===1)
 check("guest actual access remains unchanged after public draft",(await api(guestList,undefined,200,true)).total===baselineGuest)
 // Explicit file selection on current verified root.
 await btn(p,"Reset form").click();await choose(p,"Rule scope","File")
 await p.getByRole("textbox",{name:"Search indexed files"}).fill("b.mp4")
 await btn(p,"Find files").click();await btn(p,"b.mp4").click()
 await choose(p,"Content grade","Restricted");await btn(p,"Preview draft").click()
 await btn(p,"Save draft only").click();await waitText(p,"Draft revision 2")
 check("file override saved for explicit real indexed file",(await api(grade)).rules.some(r=>r.scope==="file"&&r.grade==="restricted"))
 await btn(p,"Reset form").click();await choose(p,"Rule scope","Directory")
 await p.getByRole("textbox",{name:"Relative directory (empty = selected root)"}).fill("../bad")
 await p.getByRole("textbox",{name:"Content category"}).fill("Synthetic review")
 check("invalid relative directory cannot preview",await btn(p,"Preview draft").isDisabled())
 await p.getByRole("textbox",{name:"Relative directory (empty = selected root)"}).fill("folder")
 await choose(p,"Review status","Pending review");await btn(p,"Preview draft").click()
 // Real save then fail its GET readback only; the UI must not call it a failed write.
 const saveUrl=base+"/api/"+grade+"/confirm",readUrl=base+"/api/"+grade
 let written=false,readDropped=false,writeCount=0
 const saveRoute=async route=>{writeCount++;const r=await route.fetch();written=true;await route.fulfill({response:r})}
 const readRoute=async route=>{if(written&&!readDropped){readDropped=true;await route.abort("failed")}else await route.continue()}
 await p.route(saveUrl,saveRoute);await p.route(readUrl,readRoute)
 await btn(p,"Save draft only").click();await p.getByText(/Draft confirmation received, but the latest revision/).waitFor()
 check("known confirmation with lost readback blocks new edits",writeCount===1&&readDropped&&await btn(p,"Preview draft").count()===0)
 await p.unroute(saveUrl,saveRoute);await p.unroute(readUrl,readRoute)
 await p.getByRole("button",{name:"Refresh",exact:true}).click();await waitText(p,"Draft revision 3")
 check("readback recovered existing directory rule",(await api(grade)).rules.some(r=>r.scope==="directory"&&r.relativePath==="folder"))
 // Candidate matrix is a separate saved proposal, not visibility enforcement.
 await btn(p,"Preview all candidates").click()
 const verifyProjection=await droppedConfirm(p,base+"/api/"+projection+"/confirm","Save candidate matrix only","Retry same confirmation")
 await p.getByText(/Candidate matrix saved; actual access is unchanged/).waitFor();await p.getByText("Candidate evidence matches",{exact:true}).waitFor();await verifyProjection()
 const projectionStatus=await api(projection)
 check("real saved candidate matrix is not enforced",projectionStatus.isCandidate===true&&projectionStatus.enforced===false&&projectionStatus.current===true&&projectionStatus.draftRevision===3)
 await btn(p,"View candidate evidence").click()
 await p.locator(".ol-grade-projection-row").first().waitFor()
 check("real candidate evidence visible",await p.locator(".ol-grade-projection-row").count()>0)
 await p.locator(".ol-grade-projection").scrollIntoViewIfNeeded();await screenshot(p,"projection-light")
 check("actual access unchanged after matrix",(await api(guestList,undefined,200,true)).total===baselineGuest)
 // An independent current server draft invalidates the local form version.
 await p.getByRole("textbox",{name:"Content category"}).fill("Unsubmitted local category")
 const ext=await api(grade+"/preview",{expectedRevision:3,scope:"library",rootDraftId:0,category:"External QA",grade:"ordinary",visibility:"public",review:"approved"})
 await api(grade+"/confirm",{previewId:ext.previewId,requestId:randomUUID()})
 await p.getByRole("button",{name:"Refresh",exact:true}).click()
 await waitText(p,"Draft revision 4")
 check("observed revision conflict disables old preview",await p.getByText(/draft revision changed/i).isVisible()&&await btn(p,"Preview draft").isDisabled())
 await p.getByText("Evidence changed; preview again",{exact:true}).waitFor()
 check("stale projection rows remain disabled",await btn(p,"View candidate evidence").isDisabled())
 await screenshot(p,"revision-conflict-light")
 await btn(p,"Reset form").click()
 check("reset recovers newest saved revision",await p.getByText(/draft revision changed/i).count()===0)
 check("existing default cannot be overwritten from blank form",await btn(p,"Preview draft").isDisabled()&&await btn(p,"Load existing rule").isVisible())
 // Wrong-library status must not leak prior rows: simulate a single failed GET for chosen second library.
 await p.route(base+"/api/media/manage/content-grade/libraries/"+beta.id,route=>route.abort("failed"))
 await choose(p,"Target media library","QA Beta")
 await p.getByText("The current draft could not be verified. Refresh to recover; no previous rule or scope is treated as current.",{exact:true}).first().waitFor()
 check("failed new-library read shows no retained prior rules or projection",await p.getByRole("heading",{name:"Saved draft rules",exact:true}).count()===0&&await p.getByRole("heading",{name:"Visibility candidate matrix",exact:true}).count()===0)
 await p.unroute(base+"/api/media/manage/content-grade/libraries/"+beta.id)
 await p.getByRole("button",{name:"Refresh",exact:true}).click();await waitText(p,"Draft revision 0")
 await choose(p,"Rule scope","File");await choose(p,"Verified storage root",mount+"/extraBeta")
 await p.getByRole("textbox",{name:"Search indexed files"}).fill("additional.mp4")
 await btn(p,"Find files").click();await btn(p,"additional.mp4").click();await choose(p,"Content grade","Restricted")
 await btn(p,"Preview draft").click();await btn(p,"Save draft only").click();await waitText(p,"Draft revision 1")
 check("file draft uses actual additional-root identity",(await api(betaGrade)).rules.some(r=>r.scope==="file"&&r.rootDraftId===betaDraft.id&&r.grade==="restricted"))
 await screenshot(p,"additional-root-light")
 check("desktop no JavaScript errors",errors.length===0)
 const dark=await view("dark",1440,900,alpha.id);await noOverflow(dark.p,"dark desktop no document overflow")
 await screenshot(dark.p,"desktop-dark");check("dark desktop no JS errors",dark.errors.length===0);await dark.p.close()
 for(const theme of ["light","dark"]){
   const m=await view(theme,390,844,alpha.id);await noOverflow(m.p,theme+" mobile no document overflow")
   await btn(m.p,"Load existing rule").click();await choose(m.p,"Content grade","Restricted");await btn(m.p,"Preview draft").click()
   await m.p.locator(".ol-grade-preview").scrollIntoViewIfNeeded()
   check(theme+" mobile actual preview touch targets",await m.p.locator(".ol-grade-preview button").evaluateAll(items=>items.every(e=>e.getBoundingClientRect().height>=44&&e.getBoundingClientRect().width>=44)))
   await screenshot(m.p,"mobile-preview-"+theme)
   await btn(m.p,"Cancel preview").click();check(theme+" mobile no JS errors",m.errors.length===0)
   await m.p.close()
 }
 check("mobile cancellation and stale matrix never changed current revision",(await api(grade)).revision===4&&!(await api(projection)).current)
 check("synthetic sources unchanged",readFileSync(join(files,"alpha","folder","a.mp4")).equals(payload)&&readFileSync(join(files,"alpha","b.mp4")).equals(payload))
 writeFileSync(join(out,"result.json"),JSON.stringify({checks,allPassed:true},null,2));console.log("RESULT",checks.length,out)
} catch(e){
 if(browser)for(const [i,p] of browser.contexts().flatMap(c=>c.pages()).entries())try{await screenshot(p,"failure-"+i);writeFileSync(join(out,"failure-"+i+".txt"),await p.locator("body").innerText())}catch{}
 writeFileSync(join(out,"result.json"),JSON.stringify({checks,allPassed:false,error:String(e),stack:e.stack},null,2));console.error("FAILED",out,e);process.exitCode=1
} finally {if(browser)await browser.close();if(child.exitCode===null){const stopped=new Promise(ok=>child.once("close",ok));child.kill();await Promise.race([stopped,wait(5000)])}log.end();console.log("QA_ARTIFACTS",out)}

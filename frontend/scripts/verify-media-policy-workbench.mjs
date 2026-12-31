import assert from "node:assert/strict"
import { mkdtempSync,mkdirSync,writeFileSync,createWriteStream,existsSync,readFileSync } from "node:fs"
import { join,resolve,dirname } from "node:path"
import { fileURLToPath } from "node:url"
import { tmpdir } from "node:os"
import { randomUUID } from "node:crypto"
import { spawn } from "node:child_process"
import { createServer } from "node:net"
import { chromium } from "playwright"
const frontend=resolve(dirname(fileURLToPath(import.meta.url)),".."),repo=resolve(frontend,"..")
const out=mkdtempSync(join(tmpdir(),"openlist-policy-workbench-")),data=join(out,"data"),files=join(out,"synthetic")
mkdirSync(data);mkdirSync(files);mkdirSync(join(files,"alpha"));mkdirSync(join(files,"beta"))
const payload=readFileSync(join(repo,"tests","OpenList.Tests","Fixtures","SpriteSynthetic.mp4"))
writeFileSync(join(files,"alpha","demo.mp4"),payload);writeFileSync(join(files,"beta","other.mp4"),payload)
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
async function api(path,body,code=200){
 const r=await fetch(base+"/api/"+path,{method:body===undefined?"GET":"POST",headers:{"Content-Type":"application/json",Authorization:token??""},body:body===undefined?undefined:JSON.stringify(body)})
 assert.equal(r.status,200,path);const v=await r.json();assert.equal(v.code,code,path+" "+JSON.stringify(v));return v.data
}
function check(name,actual=true){assert(actual,name);checks.push({name,pass:true});console.log("PASS",name)}
async function ready(){for(let i=0;i<100;i++){if(child.exitCode!==null)throw Error("server exited");try{if((await fetch(base+"/ping")).ok)return}catch{}await wait(250)}throw Error("not ready")}
async function view(theme,width,height,id){
 const p=await browser.newPage({locale:"en-US",viewport:{width,height}}),errors=[]
 p.on("pageerror",e=>errors.push(String(e)));await p.addInitScript(({token,theme})=>{localStorage.setItem("token",token);localStorage.setItem("lang","en");localStorage.setItem("theme-mode",theme)},{token,theme})
 await p.goto(base+"/@manage/media-policy?library="+id)
 await p.getByRole("heading",{name:"Processing policy",exact:true}).waitFor()
 await p.getByRole("heading",{name:"Field rules",exact:true}).waitFor()
 return {p,errors}
}
const screenshot=(p,name)=>p.screenshot({path:join(out,name+".png"),fullPage:true})
const btn=(p,label)=>p.getByRole("button",{name:label,exact:true})
async function choose(p,label,option){await p.getByRole("combobox",{name:label,exact:true}).click();await p.getByRole("option",{name:option,exact:true}).click()}
async function noOverflow(p,name){check(name,await p.evaluate(()=>document.documentElement.scrollWidth<=window.innerWidth+1))}
async function waitText(p,value){await p.getByText(value,{exact:true}).first().waitFor()}
try {
 await ready();token=(await api("auth/login",{username:"admin",password})).token
 const mount="/qa-policy-"+Date.now(),libBase="media/manage/library/libraries"
 await api("admin/storage/create",{mount_path:mount,driver:"Local",addition:JSON.stringify({root_folder_path:files})})
 const alpha=await api(libBase,{name:"QA Alpha",path:mount+"/alpha",type:2,private:true,auto_scan:false})
 const beta=await api(libBase,{name:"QA Beta",path:mount+"/beta",type:2,private:true,auto_scan:false})
 const scan=libBase+"/"+alpha.id+"/scan";await api(scan,{})
 for(let n=0;n<100;n++){const r=await api(scan);if(r.state==="completed")break;if(r.state==="failed"||n===99)throw Error("scan failed");await wait(100)}
 const profile="media/manage/profile/libraries/"+alpha.id,profileUrl=base+"/api/"+profile+"/profile"
 const baseline=await api(profile+"/profile");assert.equal(baseline.revision,0);assert.equal(baseline.offline,true)
 browser=await chromium.launch({headless:true,channel:"msedge"})
 const {p,errors}=await view("light",1440,900,alpha.id)
 await noOverflow(p,"desktop no document overflow")
 check("actual empty offline profile",await p.getByText("Offline: on",{exact:true}).isVisible())
 await btn(p,"Add field").click()
 await p.getByRole("textbox",{name:"Field key",exact:true}).fill("topic")
 await p.getByRole("textbox",{name:"Display name",exact:true}).fill("Synthetic topic")
 check("unsaved rules cannot start extraction",await btn(p,"Run saved rules").isDisabled())
 await screenshot(p,"desktop-light")
 await btn(p,"Preview extraction").click();await p.getByText(mount+"/alpha/demo.mp4",{exact:true}).waitFor()
 check("actual offline extraction preview is not a save",(await api(profile+"/profile")).revision===0)
 await p.locator(".ol-policy-value-row").first().scrollIntoViewIfNeeded();await screenshot(p,"preview-light")
 // Real write commits, but transport fails before receipt. A GET verifies the exact content.
 let writes=0
 const lostRoute=async route=>{if(route.request().method()!=="POST")return route.continue();writes++;const r=await route.fetch();assert.equal((await r.json()).code,200);await route.abort("failed")}
 await p.route(profileUrl,lostRoute)
 await btn(p,"Save").click();await p.getByText(/Current saved configuration matches the submitted fields/).waitFor()
 await p.unroute(profileUrl,lostRoute)
 const first=await api(profile+"/profile")
 check("real unknown response verified with only one write",writes===1&&first.revision===1&&first.fields[0].key==="topic"&&first.fields[0].label==="Synthetic topic")
 check("offline extraction remains enabled for local sources only",first.offline===true)
 // Real receipt acknowledged; intentionally lose the subsequent authoritative GET.
 await p.getByRole("textbox",{name:"Display name",exact:true}).fill("Second label")
 let acknowledged=false,readDropped=false,secondWrites=0
 const dropRead=async route=>{
  if(route.request().method()==="POST"){secondWrites++;const r=await route.fetch();acknowledged=true;await route.fulfill({response:r});return}
  if(acknowledged&&!readDropped){readDropped=true;await route.abort("failed");return}
  await route.continue()
 }
 await p.route(profileUrl,dropRead)
 await btn(p,"Save").click();await p.getByText(/Save acknowledged; current saved configuration could not be verified/).waitFor()
 check("known save with readback failure locks repeat submission",secondWrites===1&&readDropped&&await btn(p,"Save").isDisabled())
 await p.unroute(profileUrl,dropRead);await btn(p,"Verify saved state").click()
 await p.getByText(/Current saved configuration matches the submitted fields/).waitFor()
 check("explicit readback recovers actual revision 2",(await api(profile+"/profile")).revision===2)
 await p.getByRole("textbox",{name:"Display name",exact:true}).fill("Local draft")
 const current=await api(profile+"/profile")
 current.fields[0].label="Independent edit";await api(profile+"/profile",current)
 let conflictWrites=0
 const conflictRoute=async route=>{if(route.request().method()==="POST")conflictWrites++;await route.continue()}
 await p.route(profileUrl,conflictRoute);await btn(p,"Save").click();await p.getByText("Saved profile changed elsewhere. Reload the current revision before saving.",{exact:true}).waitFor()
 await p.unroute(profileUrl,conflictRoute)
 check("observed external revision blocks overwrite and retains form",conflictWrites===0&&await p.getByRole("textbox",{name:"Display name"}).inputValue()==="Local draft")
 await screenshot(p,"conflict-light")
 await btn(p,"Reload saved profile").click();await p.getByRole("alertdialog").getByRole("button",{name:"Discard edits",exact:true}).click()
 await p.getByText("v3",{exact:true}).waitFor()
 check("confirmed reload displays remote saved field",await p.getByRole("textbox",{name:"Display name"}).inputValue()==="Independent edit")
 // Existing first-party backend extraction, using only the fixture filename.
 await btn(p,"Run saved rules").click();await p.getByRole("alertdialog").getByRole("button",{name:"Run saved rules",exact:true}).click()
 let runs=[]
 for(let i=0;i<80;i++){runs=await api(profile+"/extract/runs");if(runs.some(r=>["completed","failed","cancelled"].includes(r.state)))break;await wait(500)}
 assert(runs.length>0);check("real local saved-revision task completed",runs[0].state==="completed")
 await p.getByRole("button",{name:"Refresh extraction tasks",exact:true}).click()
 await p.getByText("completed",{exact:true}).waitFor()
 const changes=await api("media/manage/profile/extract/runs/"+runs[0].id+"/changes?offset=0")
 check("actual extraction records field changes",changes.rows.some(r=>r.key==="topic"))
 await btn(p,"Review changes").click()
 await p.getByRole("heading",{name:/Review changes|View changes/}).waitFor()
 check("real task evidence remains visible")
 await p.locator(".ol-policy-editor").getByText("completed",{exact:true}).scrollIntoViewIfNeeded();await screenshot(p,"task-light")
 await btn(p,"Last 10 rule versions").click()
 await btn(p,"v1").click();await p.getByRole("alertdialog").getByRole("button",{name:"Load into draft"}).click()
 check("historical rule loaded locally without changing saved revision",(await api(profile+"/profile")).revision===3)
 // Dirty switch is explicitly confirmed; old library state must disappear.
 await choose(p,"Target media library","QA Beta")
 await p.getByRole("alertdialog").getByRole("button",{name:"Cancel",exact:true}).click()
 check("cancelled switch retains local draft",await p.getByRole("textbox",{name:"Display name"}).inputValue()==="Synthetic topic")
 await choose(p,"Target media library","QA Beta")
 await p.getByRole("alertdialog").getByRole("button",{name:"Discard edits",exact:true}).click()
 await waitText(p,"v0");check("new library has no previous fields",await p.getByRole("textbox",{name:"Display name"}).count()===0)
 check("desktop no JS errors",errors.length===0)
 const dark=await view("dark",1440,900,alpha.id);await noOverflow(dark.p,"dark desktop no overflow");await screenshot(dark.p,"desktop-dark");check("dark desktop no JS errors",dark.errors.length===0);await dark.p.close()
 for(const theme of ["light","dark"]){
  const m=await view(theme,390,844,alpha.id)
  await noOverflow(m.p,theme+" mobile no overflow")
  await m.p.getByRole("textbox",{name:"Field key",exact:true}).scrollIntoViewIfNeeded();await screenshot(m.p,"mobile-"+theme)
  check(theme+" mobile action touch target",await btn(m.p,"Save").evaluate(e=>e.getBoundingClientRect().height>=44&&e.getBoundingClientRect().width>=44))
  check(theme+" mobile no JS errors",m.errors.length===0);await m.p.close()
 }
 check("source bytes remain unchanged",readFileSync(join(files,"alpha","demo.mp4")).equals(payload)&&readFileSync(join(files,"beta","other.mp4")).equals(payload))
 writeFileSync(join(out,"result.json"),JSON.stringify({checks,allPassed:true},null,2));console.log("RESULT",checks.length,out)
}catch(e){
 if(browser)for(const [i,p] of browser.contexts().flatMap(c=>c.pages()).entries())try{await screenshot(p,"failure-"+i);writeFileSync(join(out,"failure-"+i+".txt"),await p.locator("body").innerText())}catch{}
 writeFileSync(join(out,"result.json"),JSON.stringify({checks,allPassed:false,error:String(e),stack:e.stack},null,2));console.error("FAILED",out,e);process.exitCode=1
}finally{if(browser)await browser.close();if(child.exitCode===null){const stopped=new Promise(ok=>child.once("close",ok));child.kill();await Promise.race([stopped,wait(5000)])}log.end();console.log("QA_ARTIFACTS",out)}

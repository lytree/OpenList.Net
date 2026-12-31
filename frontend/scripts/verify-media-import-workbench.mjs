import assert from "node:assert/strict"
import { mkdtempSync, mkdirSync, writeFileSync, createWriteStream, existsSync, readFileSync } from "node:fs"
import { join, resolve, dirname } from "node:path"
import { fileURLToPath } from "node:url"
import { tmpdir } from "node:os"
import { randomUUID } from "node:crypto"
import { spawn } from "node:child_process"
import { createServer } from "node:net"
import { chromium } from "playwright"

const frontend=resolve(dirname(fileURLToPath(import.meta.url)),".."), repo=resolve(frontend,"..")
const out=mkdtempSync(join(tmpdir(),"openlist-import-workbench-")), data=join(out,"data"), files=join(out,"synthetic")
mkdirSync(data);mkdirSync(files);mkdirSync(join(files,"alpha"));mkdirSync(join(files,"other"))
const payload=readFileSync(join(repo,"tests","OpenList.Tests","Fixtures","SpriteSynthetic.mp4"))
for(const path of ["alpha/already.mp4","alpha/new.mp4","alpha/another.mp4","alpha/partial.mp4","alpha/changed.mp4","other/outside.mp4"])writeFileSync(join(files,path),payload)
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
async function ready(){for(let n=0;n<100;n++){if(child.exitCode!==null)throw Error("server exited");try{if((await fetch(base+"/ping")).ok)return}catch{}await wait(250)}throw Error("not ready")}
async function view(theme,width,height){
 const p=await browser.newPage({locale:"en-US",viewport:{width,height}}),errors=[]
 p.on("pageerror",e=>errors.push(String(e)));await p.addInitScript(({token,theme})=>{localStorage.setItem("token",token);localStorage.setItem("lang","en");localStorage.setItem("theme-mode",theme)},{token,theme})
 await p.goto(base+"/@manage/media-import");await p.getByRole("heading",{name:"Media import workbench",exact:true}).waitFor()
 return {p,errors}
}
const screenshot=(p,name)=>p.screenshot({path:join(out,name+".png"),fullPage:true})
async function noOverflow(p,name){check(name,await p.evaluate(()=>document.documentElement.scrollWidth<=window.innerWidth+1))}
async function setPaths(p,list){
 await p.getByRole("textbox",{name:"Resource files",exact:true}).fill(list.join("\n"))
 const target=p.getByRole("combobox",{name:"Target media library",exact:true})
 await target.click()
 await p.getByRole("option",{name:/QA Alpha/}).click()
}
try {
 await ready();token=(await api("auth/login",{username:"admin",password})).token
 const mount="/qa-import-"+Date.now(),libRoot=mount+"/alpha",already=libRoot+"/already.mp4",newFile=libRoot+"/new.mp4",another=libRoot+"/another.mp4",outside=mount+"/other/outside.mp4"
 await api("admin/storage/create",{mount_path:mount,driver:"Local",addition:JSON.stringify({root_folder_path:files})})
 const lib=await api("media/manage/library/libraries",{name:"QA Alpha",path:libRoot,type:2,private:true,auto_scan:false})
 const manage="media/manage/association",target=manage+"/libraries/"+lib.id+"/selection"
 const prior=await api(target+"/preview",{paths:[already],filesOnly:true})
 await api(target+"/confirm",{previewId:prior.previewId,requestId:randomUUID(),paths:[already]})
 browser=await chromium.launch({headless:true,channel:"msedge"})
 const {p,errors}=await view("light",1440,900)
 await noOverflow(p,"desktop no document overflow")
 await p.getByRole("textbox",{name:"Resource files"}).fill("relative.mp4")
 await p.getByText("Enter valid absolute virtual file paths.",{exact:true}).waitFor()
 check("invalid source cannot preview",await p.getByRole("button",{name:"Preview intake"}).isDisabled())
 await setPaths(p,[already,newFile,outside])
 await screenshot(p,"desktop-light")
 const preview=p.getByRole("button",{name:"Preview intake"})
 await preview.click();await p.getByRole("dialog").getByText("1 of 3 eligible",{exact:true}).waitFor()
 const dialog=p.getByRole("dialog")
 check("real preview reports occupied and outside path",await dialog.getByText("Already linked",{exact:true}).isVisible()&&await dialog.getByText("Outside library or filtered",{exact:true}).isVisible())
 check("unavailable candidate is disabled",await dialog.getByRole("checkbox",{name:already}).isDisabled()&&await dialog.getByRole("checkbox",{name:outside}).isDisabled())
 check("nothing preselected",await dialog.getByRole("checkbox",{name:newFile}).getAttribute("aria-checked")==="false")
 await p.waitForFunction(()=>{const e=document.querySelector(".ol-import-preview-popup");return e&&getComputedStyle(e).transform==="none"})
 check("desktop preview width is compact",await dialog.evaluate(e=>e.getBoundingClientRect().width<=720))
 await screenshot(p,"preview-light")
 await dialog.getByRole("button",{name:"Cancel",exact:true}).click()
 await dialog.waitFor({state:"detached"})
 check("cancel performs no actual association",(await api(manage+"/files/links",{paths:[newFile]})).length===0)
 await preview.click();await dialog.getByRole("checkbox",{name:newFile}).click()
 let first,second,realResponse
 const url=base+"/api/"+target+"/confirm"
 const route=async r=>{const body=r.request().postDataJSON();if(!first){first=body;realResponse=await r.fetch();assert.equal((await realResponse.json()).code,200);await r.abort("failed")}else{second=body;await r.continue()}}
 await p.route(url,route)
 await dialog.getByRole("button",{name:"Add to library · 1",exact:true}).click()
 await dialog.getByText(/confirmation result is not verified/i).waitFor()
 check("uncertain confirmation locks selection",await dialog.getByRole("checkbox",{name:newFile}).isDisabled())
 check("first real write already committed",(await api(manage+"/files/links",{paths:[newFile]})).length===1)
 await dialog.getByRole("button",{name:"Retry same confirmation",exact:true}).click()
 await p.getByText("Applied 1",{exact:true}).waitFor()
 await p.unroute(url,route)
 check("retry uses same exact server idempotency request",JSON.stringify(first)===JSON.stringify(second))
 check("real receipt reports single associated file",(await api(manage+"/files/links",{paths:[newFile]})).length===1&&await p.getByText("Skipped 0",{exact:true}).isVisible())
 check("source files remain byte identical",readFileSync(join(files,"alpha","new.mp4")).equals(payload))
 await dialog.waitFor({state:"detached"})
 await screenshot(p,"receipt-light")
 const partial=libRoot+"/partial.mp4",changed=libRoot+"/changed.mp4"
 await setPaths(p,[partial,changed]);await preview.click()
 await dialog.getByText("2 of 2 eligible",{exact:true}).waitFor()
 await dialog.getByRole("button",{name:"Select page",exact:true}).click()
 writeFileSync(join(files,"alpha","changed.mp4"),Buffer.concat([payload,Buffer.from([0])]))
 await dialog.getByRole("button",{name:"Add to library · 2",exact:true}).click()
 await p.getByText("Skipped 1",{exact:true}).waitFor()
 check("real partial receipt separates changed source from applied file",await p.getByText("Applied 1",{exact:true}).isVisible()&&(await api(manage+"/files/links",{paths:[partial,changed]})).map(x=>x.path).join("")===partial)
 await dialog.waitFor({state:"detached"});await screenshot(p,"receipt-partial-light")
 check("desktop no JavaScript errors",errors.length===0)
 for(const theme of ["light","dark"]){
  const {p:mp,errors:me}=await view(theme,390,844)
  await noOverflow(mp,theme+" mobile no document overflow")
  await setPaths(mp,[another,outside]);await screenshot(mp,"mobile-"+theme)
  await mp.getByRole("button",{name:"Preview intake"}).click()
  const md=mp.getByRole("dialog");await md.getByText("1 of 2 eligible",{exact:true}).waitFor()
  await mp.waitForFunction(()=>{const e=document.querySelector(".ol-import-preview-popup");return e&&getComputedStyle(e).transform==="none"})
  check(theme+" mobile candidates stay in viewport",await md.locator(".ol-import-candidate").evaluateAll(rows=>rows.every(e=>e.getBoundingClientRect().right<=window.innerWidth+1)))
  check(theme+" mobile confirm and selection touch targets",await md.locator("button").evaluateAll(rows=>rows.filter(e=>e.classList.contains("ui-button")||e.classList.contains("ui-checkbox")).every(e=>e.getBoundingClientRect().height>=44&&e.getBoundingClientRect().width>=44)))
  await screenshot(mp,"mobile-preview-"+theme)
  await md.getByRole("button",{name:"Cancel",exact:true}).click();check(theme+" mobile no JavaScript errors",me.length===0)
  await mp.close()
 }
 check("cancelled mobile candidate remains unlinked",(await api(manage+"/files/links",{paths:[another]})).length===0)
 writeFileSync(join(out,"result.json"),JSON.stringify({checks,allPassed:true},null,2));console.log("RESULT",checks.length,out)
} catch(e) {
 if(browser)for(const [i,p] of browser.contexts().flatMap(c=>c.pages()).entries())try{await screenshot(p,"failure-"+i);writeFileSync(join(out,"failure-"+i+".txt"),await p.locator("body").innerText())}catch{}
 writeFileSync(join(out,"result.json"),JSON.stringify({checks,allPassed:false,error:String(e),stack:e.stack},null,2));console.error("FAILED",out,e);process.exitCode=1
} finally {if(browser)await browser.close();if(child.exitCode===null){const stopped=new Promise(ok=>child.once("close",ok));child.kill();await Promise.race([stopped,wait(5000)])}log.end();console.log("QA_ARTIFACTS",out)}

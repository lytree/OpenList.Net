import assert from "node:assert/strict"
import { mkdtempSync, mkdirSync, writeFileSync, createWriteStream, existsSync } from "node:fs"
import { join, resolve, dirname } from "node:path"
import { fileURLToPath } from "node:url"
import { tmpdir } from "node:os"
import { randomUUID } from "node:crypto"
import { spawn } from "node:child_process"
import { createServer } from "node:net"
import { chromium } from "playwright"

const frontend = resolve(dirname(fileURLToPath(import.meta.url)), "..")
const repo = resolve(frontend, "..")
const out = mkdtempSync(join(tmpdir(), "openlist-library-workbench-"))
const data = join(out, "data"), files = join(out, "synthetic")
mkdirSync(data); mkdirSync(files)
for (const name of ["alpha","beta","gamma","extra"]) {
  mkdirSync(join(files,name)); writeFileSync(join(files,name,"fixture.mp4"),Buffer.from([1,2,3,4,5]))
}
const dll = join(repo,"src","OpenList.Server","bin","Debug","net10.0","OpenList.Server.dll")
assert(existsSync(dll)); assert(existsSync(join(frontend,"index.html")))
const socket=createServer()
await new Promise((ok,fail)=>{socket.once("error",fail);socket.listen(0,"127.0.0.1",ok)})
const port=socket.address().port;await new Promise(ok=>socket.close(ok));assert(port!==5244 && port!==8787)
const base="http://127.0.0.1:"+port, password="Qa-"+randomUUID()
const log=createWriteStream(join(out,"server.log"))
const child=spawn("dotnet",[dll],{cwd:out,windowsHide:true,env:{...process.env,AdminPassword:password,ASPNETCORE_URLS:base,
  DistDir:frontend,DataDir:data,OpenList__Database__Type:"sqlite",OpenList__Database__DBFile:join(data,"qa.db"),
  OpenList__FTP__Enable:"false",OpenList__SFTP__Enable:"false"},stdio:["ignore","pipe","pipe"]})
child.stdout.pipe(log); child.stderr.pipe(log)
const checks=[], screenshot=(page,name)=>page.screenshot({path:join(out,name+".png"),fullPage:true})
let browser,token
const wait=ms=>new Promise(ok=>setTimeout(ok,ms))
async function api(path,body,code=200){
  const response=await fetch(base+"/api/"+path,{method:body===undefined?"GET":"POST",
    headers:{"Content-Type":"application/json",Authorization:token??""},body:body===undefined?undefined:JSON.stringify(body)})
  assert.equal(response.status,200,path)
  const value=await response.json();assert.equal(value.code,code,path+" "+JSON.stringify(value));return value.data
}
function check(name,actual=true){assert(actual,name);checks.push({name,pass:true});console.log("PASS",name)}
async function ready(){
  for(let k=0;k<100;k++){
    if(child.exitCode!==null)throw Error("Isolated server exited")
    try{const r=await fetch(base+"/ping");if(r.ok)return}catch{}
    await wait(250)
  }
  throw Error("Isolated server not ready")
}
async function noOverflow(page,name){check(name,await page.evaluate(()=>document.documentElement.scrollWidth<=window.innerWidth+1))}
async function newView(theme,width,height){
  const page=await browser.newPage({locale:"en-US",viewport:{width,height}})
  const errors=[];page.on("pageerror",e=>errors.push(String(e)))
  await page.addInitScript(({token,theme})=>{
    localStorage.setItem("token",token);localStorage.setItem("lang","en");localStorage.setItem("theme-mode",theme)
  },{token,theme})
  await page.goto(base+"/@manage/media")
  await page.getByRole("heading",{name:"Media Libraries",exact:true}).waitFor()
  await page.getByRole("button",{name:"QA Alpha",exact:true}).waitFor()
  return {page,errors}
}
try {
  await ready()
  token=(await api("auth/login",{username:"admin",password})).token
  const mount="/qa-workbench-"+Date.now(), libs="media/manage/library/libraries"
  await api("admin/storage/create",{mount_path:mount,driver:"Local",addition:JSON.stringify({root_folder_path:files})})
  const alpha=await api(libs,{name:"QA Alpha",path:mount+"/alpha",type:2,auto_scan:false,private:true})
  const beta=await api(libs,{name:"QA Beta",path:mount+"/beta",type:2,auto_scan:false,private:true})
  const roots=libs+"/"+alpha.id+"/roots"
  const staged=await api(roots+"/preview",{paths:[mount+"/extra"]})
  const draft=(await api(roots+"/confirm",{previewId:staged.previewId,requestId:randomUUID()})).drafts[0]
  const reserve=await api(roots+"/"+draft.id+"/reservation/preview",{action:"reserve"})
  await api(roots+"/"+draft.id+"/reservation/confirm",{previewId:reserve.previewId,requestId:randomUUID()})
  browser=await chromium.launch({headless:true,channel:"msedge"})
  const light=await newView("light",1440,900), p=light.page
  await p.locator(".ol-library-inspector").getByText(mount+"/extra",{exact:true}).waitFor()
  check("real root summary and initial selection",await p.getByRole("button",{name:"QA Alpha",exact:true}).getAttribute("aria-pressed")==="true")
  check("desktop split configuration layout",await p.locator(".ol-library-master-detail").evaluate(e=>{
    const a=e.children[0].getBoundingClientRect(),b=e.children[1].getBoundingClientRect()
    return b.x>=a.right && Math.abs(b.y-a.y)<2 && b.width>=360 && b.width<=420
  }))
  await noOverflow(p,"desktop no document overflow")
  check("desktop footer has opaque background",await p.locator(".ol-library-footer").evaluate(e=>{const color=getComputedStyle(e).backgroundColor;return color!=="transparent"&&!color.startsWith("rgba(")}))
  check("desktop configuration scrolls independently without covering footer",await p.locator(".ol-library-detail").evaluate(e=>{const sc=e.querySelector(".ol-library-detail-scroll"),foot=e.querySelector(".ol-library-footer");return sc.scrollHeight>sc.clientHeight&&sc.getBoundingClientRect().bottom<=foot.getBoundingClientRect().top&&foot.getBoundingClientRect().bottom<=window.innerHeight}))
  await screenshot(p,"desktop-light")
  await p.getByRole("textbox",{name:"Search library name or path"}).fill("Beta")
  check("real filter hides nonmatching row",await p.getByRole("button",{name:"QA Alpha",exact:true}).count()===0)
  await p.getByRole("button",{name:"QA Beta",exact:true}).focus();await p.keyboard.press("Enter")
  await p.getByRole("textbox",{name:"Name",exact:true}).waitFor()
  check("keyboard selects beta",await p.getByRole("textbox",{name:"Name",exact:true}).inputValue()==="QA Beta")
  await p.getByRole("textbox",{name:"Name",exact:true}).fill("QA Beta Updated")
  const save=p.waitForResponse(r=>r.url()===base+"/api/"+libs+"/"+beta.id+"/update"&&r.request().method()==="POST")
  await p.locator(".ol-library-footer").getByRole("button",{name:"Save",exact:true}).click()
  assert.equal((await (await save).json()).code,200);await p.getByRole("button",{name:"QA Beta Updated",exact:true}).waitFor()
  check("saved configuration is persisted by actual API",(await api("media/libraries")).find(l=>l.id===beta.id).name==="QA Beta Updated")
  // Actual server writes the setting, then simulate exactly one lost readback.
  // The UI must not call the update a second time or invent a returned DTO.
  let updateSeen=false, droppedReadback=false, writes=0
  const updateUrl=base+"/api/"+libs+"/"+beta.id+"/update", listUrl=base+"/api/media/libraries"
  const updateRoute=async route=>{writes++;const response=await route.fetch();updateSeen=true;await route.fulfill({response})}
  const readbackRoute=async route=>{if(updateSeen&&!droppedReadback){droppedReadback=true;await route.abort("failed")}else await route.continue()}
  await p.route(updateUrl,updateRoute);await p.route(listUrl,readbackRoute)
  await p.getByRole("textbox",{name:"Metadata language",exact:true}).fill("zh-CN")
  await p.locator(".ol-library-footer").getByRole("button",{name:"Save",exact:true}).click()
  await p.getByText("Saved, but the current configuration could not be verified.",{exact:false}).first().waitFor()
  check("successful write with lost readback is not repeated",writes===1&&droppedReadback)
  check("readback conflict disables save",await p.locator(".ol-library-footer").getByRole("button",{name:"Save",exact:true}).isDisabled())
  await p.getByRole("button",{name:"Refresh saved configuration",exact:true}).click()
  await p.getByRole("button",{name:"Refresh saved configuration",exact:true}).waitFor({state:"detached"})
  check("authoritative readback recovers persisted field",(await api("media/libraries")).find(l=>l.id===beta.id).metadata_language==="zh-CN")
  await p.unroute(updateUrl,updateRoute);await p.unroute(listUrl,readbackRoute)
  await p.getByRole("button",{name:"Scan",exact:true}).click()
  let scanLogs=[]
  for(let n=0;n<60;n++){scanLogs=await api(libs+"/"+beta.id+"/scan/logs");if(scanLogs.some(l=>l.finished_at))break;await wait(500)}
  check("actual synthetic scan emits a durable history",scanLogs.some(l=>l.finished_at))
  await p.getByRole("button",{name:"Scan history",exact:true}).click()
  await p.getByRole("dialog").getByRole("heading",{name:/^Scan history/}).waitFor()
  await p.getByRole("dialog").locator(".vxe-body--row").first().waitFor()
  check("scan history remains accessible in workbench")
  await p.keyboard.press("Escape")
  await p.getByRole("dialog").waitFor({state:"detached"})
  await p.getByRole("textbox",{name:"Search library name or path"}).fill("")
  await p.getByRole("button",{name:"QA Alpha",exact:true}).click()
  await p.locator(".ol-library-inspector").getByText(mount+"/extra",{exact:true}).waitFor()
  await p.getByRole("textbox",{name:"Name",exact:true}).fill("Unsaved Alpha")
  await p.getByRole("button",{name:"QA Beta Updated",exact:true}).click()
  await p.getByText("Discard unsaved changes?",{exact:true}).waitFor()
  await p.getByRole("alertdialog").getByRole("button",{name:"Cancel",exact:true}).click()
  check("cancel switch retains draft",await p.getByRole("textbox",{name:"Name",exact:true}).inputValue()==="Unsaved Alpha")
  await p.locator(".ol-library-footer").getByRole("button",{name:"Reset draft",exact:true}).click()
  check("reset restores real selected library",await p.getByRole("textbox",{name:"Name",exact:true}).inputValue()==="QA Alpha")

  await p.getByRole("button",{name:"Manage roots",exact:true}).click()
  await p.getByRole("button",{name:"Read-only root index",exact:true}).click()
  await p.getByText("Controlled operation status",{exact:true}).waitFor()
  await p.getByText("Formal writes closed",{exact:true}).waitFor()
  await p.locator(".ol-root-operation-gates").getByText("Closed",{exact:true}).first().waitFor()
  check("real server returns all eight gates closed",await p.locator(".ol-root-operation-gates").getByText("Closed",{exact:true}).count()===8)
  await screenshot(p,"root-closed")
  await p.getByRole("button",{name:"Preview read-only index",exact:true}).click()
  await p.getByRole("button",{name:"Confirm read-only indexing",exact:true}).click()
  await p.getByText("Read-only enabled",{exact:true}).waitFor()
  await p.locator(".ol-root-pilot-files").getByText("fixture.mp4",{exact:true}).waitFor()
  check("actual independent read-only index",await p.locator(".ol-root-pilot-files").getByText("fixture.mp4",{exact:true}).count()===1)
  await p.getByRole("button",{name:"Add to media catalog",exact:true}).click()
  await p.getByRole("button",{name:"Confirm index action",exact:true}).click()
  await p.getByText(/^In media catalog/).waitFor()
  check("real canonical index activated through existing explicit confirmation", (await api(roots+"/"+draft.id+"/pilot")).canonical===true)
  await p.getByRole("button",{name:"Close index",exact:true}).click()
  await p.getByRole("dialog").getByRole("button",{name:"Cancel",exact:true}).click()
  await p.getByRole("button",{name:"New library",exact:true}).click()
  await p.getByRole("textbox",{name:"Name",exact:true}).fill("QA Gamma")
  await p.getByRole("textbox",{name:"Path",exact:true}).fill(mount+"/gamma")
  await p.locator(".ol-library-footer").getByRole("button",{name:"Create",exact:true}).click()
  await p.getByRole("button",{name:"QA Gamma",exact:true}).waitFor()
  const gamma=(await api("media/libraries")).find(l=>l.name==="QA Gamma")
  check("safe default new library persisted private and manual scan",gamma.private===true&&gamma.auto_scan===false)
  await p.locator(".ol-library-footer").getByRole("button",{name:"Delete",exact:true}).click()
  await p.getByRole("alertdialog").getByRole("button",{name:"Delete",exact:true}).click()
  await p.getByRole("button",{name:"QA Gamma",exact:true}).waitFor({state:"detached"})
  check("explicit deletion of synthetic library only",!(await api("media/libraries")).some(l=>l.id===gamma.id))
  check("desktop no JavaScript errors",light.errors.length===0)

  const dark=await newView("dark",1440,900), dp=dark.page
  await dp.locator(".ol-library-inspector").getByRole("textbox",{name:"Name",exact:true}).waitFor()
  check("dark theme applied",await dp.evaluate(()=>document.documentElement.classList.contains("dark")))
  await noOverflow(dp,"dark desktop no document overflow");check("dark footer opaque",await dp.locator(".ol-library-footer").evaluate(e=>{const color=getComputedStyle(e).backgroundColor;return color!=="transparent"&&!color.startsWith("rgba(")}));await screenshot(dp,"desktop-dark")
  for(const theme of ["light","dark"]){
    const mobile=await newView(theme,390,844), mp=mobile.page
    check(theme+" mobile starts with list only",await mp.locator(".ol-library-inspector").count()===0)
    await noOverflow(mp,theme+" mobile list no overflow")
    await mp.getByRole("button",{name:"QA Alpha",exact:true}).click()
    await mp.locator(".ol-library-mobile-popup").getByRole("textbox",{name:"Name",exact:true}).waitFor()
    check(theme+" mobile actual configuration dialog",await mp.locator(".ol-library-mobile-popup").isVisible())
    await mp.waitForFunction(()=>{const e=document.querySelector(".ol-library-mobile-popup");return e&&getComputedStyle(e).transform==="none"})
    check(theme+" mobile action touch height and width",await mp.locator(".ol-library-footer").locator("button").evaluateAll(buttons=>buttons.every(e=>{const r=e.getBoundingClientRect();return r.height>=44&&r.width>=44})))
    check(theme+" mobile close touch target",await mp.locator(".ol-library-mobile-popup .ui-dialog__x").evaluate(e=>{const r=e.getBoundingClientRect();return r.height>=44&&r.width>=44}))
    await noOverflow(mp,theme+" mobile dialog no document overflow")
    await screenshot(mp,"mobile-"+theme)
    await mp.getByRole("button",{name:"Manage roots",exact:true}).click()
    await mp.getByRole("button",{name:"Read-only root index",exact:true}).click()
    await mp.locator(".ol-root-operation-gates").getByText("Closed",{exact:true}).first().waitFor()
    await mp.waitForFunction(()=>{const e=document.querySelector(".ol-library-root-popup");return e&&getComputedStyle(e).transform==="none"})
    await noOverflow(mp,theme+" mobile root dialog no overflow")
    check(theme+" mobile root close touch target",await mp.locator(".ol-library-root-popup .ui-dialog__x").evaluate(e=>{const r=e.getBoundingClientRect();return r.height>=44&&r.width>=44}))
    check(theme+" mobile root paths have full row",await mp.locator(".ol-library-root-record-path").evaluateAll(items=>items.length>=2&&items.every(e=>e.getBoundingClientRect().width>=e.parentElement.getBoundingClientRect().width-1)))
    await screenshot(mp,"mobile-root-"+theme)
    await mp.getByRole("button",{name:"Close index",exact:true}).click()
    await mp.locator(".ol-library-root-popup").getByRole("button",{name:"Cancel",exact:true}).click()
    await mp.locator(".ol-library-mobile-popup").getByRole("textbox",{name:"Name",exact:true}).waitFor()
    check(theme+" mobile root return preserves configuration")
    check(theme+" mobile no JavaScript errors",mobile.errors.length===0)
    await mp.close()
  }
  // A deliberately simulated legacy-server response, not a claim about the
  // actual backend: reading remains explicit, formal operations stay closed.
  await dp.getByRole("button",{name:"Manage roots",exact:true}).click()
  await dp.route("**/operations",route=>route.fulfill({status:404,contentType:"application/json",body:"{}"}))
  await dp.getByRole("button",{name:"Read-only root index",exact:true}).click()
  await dp.getByText("Operation report unavailable; experimental and external writes are unavailable.",{exact:true}).waitFor()
  check("simulated older server fails closed for operation reporting")
  check("dark no JavaScript errors",dark.errors.length===0)
  console.log("RESULT",JSON.stringify({checks:checks.length,out,allPassed:true}))
  writeFileSync(join(out,"result.json"),JSON.stringify({checks,allPassed:true},null,2))
} catch(e){
  if(browser) for(const [index,page] of browser.contexts().flatMap(c=>c.pages()).entries()) {
    try { await screenshot(page,"failure-"+index);writeFileSync(join(out,"failure-"+index+".txt"),await page.locator("body").innerText()) } catch {}
  }
  writeFileSync(join(out,"result.json"),JSON.stringify({checks,allPassed:false,error:String(e),stack:e.stack},null,2))
  console.error("FAILED",out,e);process.exitCode=1
} finally {
  if(browser)await browser.close()
  if(child.exitCode===null){const stopped=new Promise(ok=>child.once("close",ok));child.kill();await Promise.race([stopped,wait(5000)])}
  log.end()
  console.log("QA_ARTIFACTS",out)
}

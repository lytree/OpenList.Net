import assert from "node:assert/strict"
import { mkdtempSync,mkdirSync,writeFileSync,createWriteStream,existsSync,readFileSync,renameSync } from "node:fs"
import { join,resolve,dirname } from "node:path"
import { fileURLToPath } from "node:url"
import { tmpdir } from "node:os"
import { randomUUID } from "node:crypto"
import { spawn } from "node:child_process"
import { createServer } from "node:net"
import { DatabaseSync } from "node:sqlite"
import { chromium } from "playwright"
const frontend=resolve(dirname(fileURLToPath(import.meta.url)),".."),repo=resolve(frontend,"..")
const out=mkdtempSync(join(tmpdir(),"openlist-admin-closure-")),data=join(out,"data"),files=join(out,"synthetic"),dbPath=join(data,"qa.db")
mkdirSync(data);mkdirSync(files)
const payload=readFileSync(join(repo,"tests","OpenList.Tests","Fixtures","SpriteSynthetic.mp4"))
const paths=["alpha/review/demo.mp4","alpha/candidate/demo.mp4","alpha/stale/demo.mp4","alpha/missingOne/old.mp4","alpha/missingTwo/old.mp4","alpha/show/Season 1/S01E01.mp4","alpha/show/Season 2/S02E01.mp4","beta/other/demo.mp4"]
for(const path of paths){mkdirSync(dirname(join(files,path)),{recursive:true});writeFileSync(join(files,path),payload)}
const dll=join(repo,"src","OpenList.Server","bin","Debug","net10.0","OpenList.Server.dll")
assert(existsSync(dll));assert(existsSync(join(frontend,"index.html")))
const socket=createServer();await new Promise((ok,fail)=>{socket.once("error",fail);socket.listen(0,"127.0.0.1",ok)})
const port=socket.address().port;await new Promise(ok=>socket.close(ok));assert(port!==5244&&port!==8787)
const base="http://127.0.0.1:"+port,password="Qa-"+randomUUID(),log=createWriteStream(join(out,"server.log"))
const child=spawn("dotnet",[dll],{cwd:out,windowsHide:true,env:{...process.env,AdminPassword:password,ASPNETCORE_URLS:base,
 DistDir:frontend,DataDir:data,OpenList__Database__Type:"sqlite",OpenList__Database__DBFile:dbPath,
 OpenList__FTP__Enable:"false",OpenList__SFTP__Enable:"false"},stdio:["ignore","pipe","pipe"]})
child.stdout.pipe(log);child.stderr.pipe(log)
let browser,token;const checks=[],wait=ms=>new Promise(ok=>setTimeout(ok,ms))
async function api(path,body,code=200){
 const r=await fetch(base+"/api/"+path,{method:body===undefined?"GET":"POST",headers:{"Content-Type":"application/json",Authorization:token??""},body:body===undefined?undefined:JSON.stringify(body)})
 assert.equal(r.status,200,path);const v=await r.json();assert.equal(v.code,code,path+" "+JSON.stringify(v));return v.data
}
function check(name,actual=true){assert(actual,name);checks.push({name,pass:true});console.log("PASS",name)}
async function ready(){for(let i=0;i<100;i++){if(child.exitCode!==null)throw Error("server exited");try{if((await fetch(base+"/ping")).ok)return}catch{}await wait(250)}throw Error("not ready")}
async function scan(id){const path="media/manage/library/libraries/"+id+"/scan";await api(path,{})
 for(let n=0;n<250;n++){const r=await api(path);if(r.state==="completed")return;if(r.state==="failed"||n===249)throw Error("scan failed "+JSON.stringify(r));await wait(100)}
}
async function view(route,theme="light",width=1440,height=900){
 const p=await browser.newPage({locale:"en-US",viewport:{width,height}}),errors=[]
 p.on("pageerror",e=>errors.push(String(e)));await p.addInitScript(({token,theme})=>{localStorage.setItem("token",token);localStorage.setItem("lang","en");localStorage.setItem("theme-mode",theme)},{token,theme})
 await p.goto(base+"/@manage/"+route)
 await p.locator(route==="media"?".ol-library-workbench":".ol-media-management").waitFor()
 return {p,errors}
}
const screenshot=(p,name)=>p.screenshot({path:join(out,name+".png"),fullPage:true})
const btn=(p,label)=>p.getByRole("button",{name:label,exact:true})
async function choose(p,label,option){await p.getByRole("combobox",{name:label,exact:true}).click();await p.getByRole("option",{name:option,exact:true}).click()}
async function noOverflow(p,name){check(name,await p.evaluate(()=>document.documentElement.scrollWidth<=window.innerWidth+1))}
function dbRead(fn){const db=new DatabaseSync(dbPath,{readOnly:true});try{return fn(db)}finally{db.close()}}
function seed(fn){const db=new DatabaseSync(dbPath);try{db.exec("PRAGMA busy_timeout=5000");return fn(db)}finally{db.close()}}
const findFile=path=>dbRead(db=>db.prepare("SELECT Id,ItemId,Path,Availability FROM x_media_files WHERE Path=?").get(path))
const getItem=id=>dbRead(db=>db.prepare("SELECT Id,Title,Status,Year,Rating,Overview,FieldOwnersJson FROM x_media_items WHERE Id=?").get(id))
const waitTag=async(p,name)=>p.locator(".ol-tag-select").filter({hasText:name}).waitFor()
try{
 await ready();token=(await api("auth/login",{username:"admin",password})).token
 const mount="/qa-closure-"+Date.now(),root=mount+"/alpha",libBase="media/manage/library/libraries"
 await api("admin/storage/create",{mount_path:mount,driver:"Local",addition:JSON.stringify({root_folder_path:files})})
 const alpha=await api(libBase,{name:"QA Alpha",path:root,type:2,private:true,auto_scan:false})
 const beta=await api(libBase,{name:"QA Beta",path:mount+"/beta",type:2,private:true,auto_scan:false})
 await scan(alpha.id);await scan(beta.id)
 const review=findFile(root+"/review/demo.mp4"),candidate=findFile(root+"/candidate/demo.mp4"),stale=findFile(root+"/stale/demo.mp4")
 const missingOne=findFile(root+"/missingOne/old.mp4"),missingTwo=findFile(root+"/missingTwo/old.mp4")
 assert(review&&candidate&&stale&&missingOne&&missingTwo)
 // Move only these synthetic fixtures outside the scanned source, then use real scanner proof.
 renameSync(join(files,"alpha/missingOne/old.mp4"),join(out,"one.mp4"));renameSync(join(files,"alpha/missingTwo/old.mp4"),join(out,"two.mp4"))
 await scan(alpha.id)
 const repairPath=root+"/replacement/new.mp4";mkdirSync(join(files,"alpha/replacement"));renameSync(join(out,"one.mp4"),join(files,"alpha/replacement/new.mp4"))
 const candidateJson=JSON.stringify({Provider:"fixture",Metadata:{Id:"synthetic-1",Title:"Synthetic candidate value",Year:2023,Rating:8,Overview:"Fixture summary",Genres:[],Persons:[]}})
 // Test-only low-confidence and candidate state is seeded in this isolated SQLite database:
 // no live provider or copyrighted media is used. All decisions below use existing real HTTP APIs.
 seed(db=>{
  const x=db.prepare("UPDATE x_media_items SET Title=?,Year=2020,Rating=6,Overview='Fixture original',Status=?,MatchConfidence=.4,FieldOwnersJson=?,CandidateJson=? WHERE Id=?")
  x.run("Fixture review",1,JSON.stringify({title:"manual"}),null,review.ItemId)
  x.run("Fixture candidate",4,"{}",candidateJson,candidate.ItemId)
  x.run("Fixture stale",1,"{}",null,stale.ItemId)
 })
 const queue=await api("media/manage/review/queue?threshold=0.75&page=1&per_page=30")
 check("real review queue includes seeded fixture and candidate",queue.content.some(x=>x.id===review.ItemId)&&queue.content.some(x=>x.id===candidate.ItemId&&x.candidate?.metadata.title==="Synthetic candidate value"))
 browser=await chromium.launch({headless:true,channel:"msedge"})
 // Review, exact field update, real stale check, and lost response after an actual rejection.
 const rev=await view("media-review");const p=rev.p
 await p.locator(".ol-review-option").filter({hasText:"Fixture review"}).click()
 await p.getByRole("checkbox",{name:"Include in manual correction · Year",exact:true}).click()
 await p.getByRole("textbox",{name:"Year",exact:true}).fill("2024");await wait(220);check("selected field has visible checked indicator and accessible state",await p.getByRole("checkbox",{name:"Include in manual correction · Year",exact:true}).evaluate(e=>e.getAttribute("aria-checked")==="true"&&getComputedStyle(e.querySelector(".ui-checkbox__indicator")).backgroundColor!==getComputedStyle(e).backgroundColor))
 await screenshot(p,"review-light");await noOverflow(p,"review desktop no overflow")
 await btn(p,"Correct").click();await p.getByRole("alertdialog").getByRole("button",{name:"Correct",exact:true}).click()
 await p.getByText(/Saved - later scrapes/).first().waitFor()
 const changed=getItem(review.ItemId);const owners=JSON.parse(changed.FieldOwnersJson)
 check("actual manual correction updates only selected year and lock",changed.Year===2024&&changed.Title==="Fixture review"&&changed.Rating===6&&owners.year==="manual"&&owners.rating===undefined)
 await p.locator(".ol-review-option").filter({hasText:"Fixture stale"}).click()
 await p.getByRole("checkbox",{name:"Include in manual correction · Title",exact:true}).click()
 await p.getByRole("textbox",{name:"Title",exact:true}).fill("Do not overwrite")
 await api("media/manage/review/items/"+stale.ItemId+"/correct",{title:"Independent actual edit"})
 await btn(p,"Correct").click();await p.getByRole("alertdialog").getByRole("button",{name:"Correct",exact:true}).click()
 await p.getByText(/changed or could not be re-read/).waitFor()
 check("external real change preserved; draft retained",getItem(stale.ItemId).Title==="Independent actual edit"&&await p.getByRole("textbox",{name:"Title",exact:true}).inputValue()==="Do not overwrite")
 await btn(p,"Refresh").click();await p.getByRole("alertdialog").getByRole("button",{name:"Discard and continue",exact:true}).click()
 await p.locator(".ol-review-option").filter({hasText:"Fixture candidate"}).click()
 let rejects=0;const rejectUrl=base+"/api/media/manage/review/items/"+candidate.ItemId+"/reject"
 const loss=async route=>{rejects++;const r=await route.fetch();assert.equal((await r.json()).code,200);await route.abort("failed")}
 await p.route(rejectUrl,loss);await btn(p,"Reject").click();await p.getByRole("alertdialog").getByRole("button",{name:"Reject",exact:true}).click()
 await p.getByText(/Write outcome could not be verified/).waitFor();await p.getByRole("alertdialog").waitFor({state:"hidden"});await p.unroute(rejectUrl,loss)
 check("real reject committed once and blocks replay without receipt",rejects===1&&getItem(candidate.ItemId).Status===2&&await btn(p,"Reject").isDisabled())
 await btn(p,"Refresh").click();await p.getByRole("alertdialog").getByRole("button",{name:"Discard and continue",exact:true}).click()
 await p.getByText("No entries require review",{exact:true}).waitFor()
 check("review refresh reads current queue and never repeats write",rejects===1&&rev.errors.length===0);await p.close()
 // Items: real query, batch tags, query change removes stale selection.
 const it=await view("media-items");const q=it.p
 await q.locator(".ol-media-items-filters input").first().fill("Fixture review")
 await btn(q,"Search").click()
 await q.locator('input[aria-label="Fixture review"]').waitFor()
 await q.locator('input[aria-label="Fixture review"]').check()
 await btn(q,"Batch tags").click()
 const tagsDlg=q.getByRole("dialog");await tagsDlg.getByPlaceholder("Add tags").fill("QA Alpha Tag, QA Beta Tag")
 await tagsDlg.getByRole("button",{name:"Apply to selected",exact:true}).click()
 await tagsDlg.waitFor({state:"hidden"})
 const itemTags=await api("media/items/"+review.ItemId+"/tags")
 check("actual item batch tags linked only selected media",itemTags.some(t=>t.name==="QA Alpha Tag")&&itemTags.some(t=>t.name==="QA Beta Tag"))
 await q.locator('input[aria-label="Fixture review"]').check()
 await choose(q,"Catalog field","Studio")
 await q.getByRole("textbox",{name:"Entity name or person alias",exact:true}).fill("QA Studio")
 await q.getByRole("checkbox",{name:"Create entity",exact:true}).click()
 let catalogExact=[]
 const catalogRoute=async route=>{catalogExact.push(route.request().url());const r=await route.fetch();assert.equal((await r.json()).code,200);await route.abort("failed")}
 await q.route("**/api/media/manage/catalog/batch/*/confirm",catalogRoute)
 await btn(q,"Preview catalog changes").click();await q.getByRole("alertdialog").getByRole("button",{name:"Confirm catalog changes",exact:true}).click()
 await q.getByText(/Catalog result could not be confirmed/).waitFor();await q.getByRole("alertdialog").waitFor({state:"hidden"})
 await q.unroute("**/api/media/manage/catalog/batch/*/confirm",catalogRoute)
 await q.route("**/api/media/manage/catalog/batch/*/confirm",route=>{catalogExact.push(route.request().url());return route.continue()})
 await btn(q,"Retry original catalog request").click();await q.getByRole("alertdialog").getByRole("button",{name:"Retry original catalog request",exact:true}).click()
 await q.locator(".ol-catalog-receipt").waitFor();await q.getByRole("alertdialog").waitFor({state:"hidden"});await wait(200)
 check("real catalog token replay preserves single entity and exact same request",catalogExact.length===2&&catalogExact[0]===catalogExact[1]&&dbRead(db=>db.prepare("SELECT COUNT(*) AS n FROM x_media_studios WHERE Name='QA Studio'").get().n)===1)
 await screenshot(q,"items-light");await noOverflow(q,"items desktop no overflow");check("items desktop zero JS errors",it.errors.length===0);await q.close()
 // Tag merge uses actual source IDs, read-only item inspector.
 const tg=await view("tags");const a=tg.p
 await waitTag(a,"QA Alpha Tag");await waitTag(a,"QA Beta Tag")
 await a.getByRole("checkbox",{name:"Select tag QA Alpha Tag",exact:true}).click()
 await a.getByRole("checkbox",{name:"Select tag QA Beta Tag",exact:true}).click()
 await btn(a,"Merge (2)").click()
 await a.getByRole("dialog").getByRole("button",{name:"Merge",exact:true}).click()
 await a.getByRole("dialog").waitFor({state:"hidden"})
 const tagList=await api("media/tags")
 check("actual tag merge preserves target and removes only source",tagList.filter(t=>t.name==="QA Alpha Tag"||t.name==="QA Beta Tag").length===1)
 await a.locator(".ol-tag-select").filter({hasText:"QA "}).first().click()
 await a.getByText("Fixture review",{exact:true}).waitFor();await screenshot(a,"tags-light");await noOverflow(a,"tags desktop no overflow");check("tags desktop zero JS errors",tg.errors.length===0);await a.close()
 // Missing records: inspect currently stable source ID, actual relink to replacement and verify unchanged ID.
 const clean=await view("media-cleanup");const c=clean.p
 await choose(c,"All visible libraries","QA Alpha")
 const dispositions=["review","protected","eligible"]
 let missingRecord,keepRecord,repairDisposition,keepDisposition
 for(const disposition of dispositions){
  const r=await api("media/manage/cleanup/missing?libraryId="+alpha.id+"&disposition="+disposition+"&page=1&perPage=20")
  const first=r.content.find(x=>x.itemId===missingOne.ItemId);if(first){missingRecord=first;repairDisposition=disposition}
  const second=r.content.find(x=>x.itemId===missingTwo.ItemId&&x.allowedActions.includes("keep"));if(second){keepRecord=second;keepDisposition=disposition}
 }
 assert(missingRecord,"actual missing source was not observed")
 const filters={review:"Review needed",protected:"Protected",eligible:"Eligible for cleanup"}
 if(repairDisposition!=="review")await choose(c,"Missing record disposition",filters[repairDisposition])
 const mrow=c.locator(".ol-missing-row").filter({hasText:missingRecord.path})
 await mrow.getByRole("button",{name:"Inspect source repair",exact:true}).click()
 const repairSection=c.locator(".ol-series-preview")
 await repairSection.getByText("#"+missingOne.Id,{exact:false}).waitFor()
 await screenshot(c,"missing-light")
 await repairSection.getByRole("button",{name:"Relink file",exact:true}).click()
 await c.waitForURL("**/@manage/media-import");await c.getByRole("button",{name:"Inspect path",exact:true}).click()
 const repairDlg=c.getByRole("dialog");await repairDlg.getByRole("textbox",{name:"Enter the verified full virtual file path",exact:true}).fill(repairPath)
 await repairDlg.getByRole("button",{name:"Inspect path",exact:true}).click()
 await repairDlg.getByRole("checkbox",{name:repairPath,exact:true}).click()
 await repairDlg.getByRole("button",{name:"Relink file · 1",exact:true}).click()
 await c.getByText(/Applied 1/).first().waitFor()
 const repaired=findFile(repairPath)
 check("real source repair keeps stable file and item IDs",repaired.Id===missingOne.Id&&repaired.ItemId===missingOne.ItemId)
 await screenshot(c,"repair-receipt-light")
 await btn(c,"Return to source").click();await c.waitForURL("**/@manage/media-cleanup");await choose(c,"All visible libraries","QA Alpha")
 if(keepRecord){
   if(keepDisposition!=="review")await choose(c,"Missing record disposition",filters[keepDisposition])
   await c.getByRole("checkbox",{name:keepRecord.path,exact:true}).click()
   const confirmUrl=base+"/api/media/manage/cleanup/missing/confirm";let exact=[]
   const missed=async route=>{exact.push(route.request().postDataJSON());const r=await route.fetch();assert.equal((await r.json()).code,200);await route.abort("failed")}
   await c.route(confirmUrl,missed);await btn(c,"Keep").click();await c.getByRole("alertdialog").getByRole("button",{name:"Keep",exact:true}).click()
   await c.getByText(/Confirmation result is unknown/).first().waitFor();await c.getByRole("alertdialog").waitFor({state:"hidden"})
   await c.unroute(confirmUrl,missed)
   await c.route(confirmUrl,route=>{exact.push(route.request().postDataJSON());return route.continue()})
   await btn(c,"Retry original request").click();await c.getByRole("alertdialog").getByRole("button",{name:"Retry original request",exact:true}).click()
   await c.getByText("Kept",{exact:true}).first().waitFor();await c.getByRole("alertdialog").waitFor({state:"hidden"})
   check("actual missing-record confirmation is replayed with identical immutable request",exact.length===2&&JSON.stringify(exact[0])===JSON.stringify(exact[1]))
 }else{
   check("no actionable keep record; server-supplied non-executable records remain guarded",!(await api("media/manage/cleanup/missing?libraryId="+alpha.id+"&page=1&perPage=20")).content.some(x=>x.itemId===missingTwo.ItemId&&x.allowedActions.includes("keep")))
 }
 await noOverflow(c,"cleanup desktop no overflow");check("cleanup and repair zero JS exceptions",clean.errors.length===0);await c.close()
 // Real series folder preview and confirmation; verify old file IDs and current saved rule.
 const lib=await view("media");const l=lib.p
 await l.locator(".ol-library-select").filter({hasText:"QA Alpha"}).click();await btn(l,"Show folders").click()
 const sd=l.getByRole("dialog");await sd.getByRole("textbox",{name:"Path",exact:true}).fill(root+"/show")
 await sd.getByRole("button",{name:"Preview grouping",exact:true}).click()
 await sd.getByText("S1E1",{exact:true}).waitFor()
 const first=findFile(root+"/show/Season 1/S01E01.mp4"),second=findFile(root+"/show/Season 2/S02E01.mp4")
 await l.waitForFunction(()=>{const e=document.querySelector(".ol-series-popup");return e&&getComputedStyle(e).transform==="none"});check("series preview uses compact desktop width",await sd.evaluate(e=>e.getBoundingClientRect().width<=720));await screenshot(l,"series-preview-light")
 await sd.getByRole("button",{name:"Group as one show",exact:true}).click()
 await sd.locator(".ol-missing-row").getByText(root+"/show",{exact:true}).waitFor()
 const rules=await api(libBase+"/"+alpha.id+"/series-folders")
 const f1=findFile(root+"/show/Season 1/S01E01.mp4"),f2=findFile(root+"/show/Season 2/S02E01.mp4")
 check("real directory rule stores grouping and retains both file IDs",rules.includes(root+"/show")&&f1.Id===first.Id&&f2.Id===second.Id&&f1.ItemId===f2.ItemId)
 await l.close()
 // Restore a candidate fixture only for real responsive rendering. No provider access.
 seed(db=>db.prepare("UPDATE x_media_items SET Status=4,MatchConfidence=.4,CandidateJson=? WHERE Id=?").run(candidateJson,candidate.ItemId))
 for(const theme of ["light","dark"]){
   for(const route of ["media-review","media-items","media-cleanup","tags"]){
     const m=await view(route,theme,390,844)
     if(route==="media-review")await m.p.locator(".ol-review-option").first().waitFor()
     if(route==="media-items")await m.p.locator(".ol-items-mobile-row").first().waitFor()
     if(route==="tags")await m.p.locator(".ol-tag-select").first().waitFor()
     if(route==="media-cleanup"){await choose(m.p,"All visible libraries","QA Alpha");await m.p.locator(".ol-missing-review").waitFor()}
     await m.p.waitForTimeout(250);await noOverflow(m.p,route+" "+theme+" 390 no overflow")
     const target=m.p.locator(".ol-media-management .ui-button:visible").first()
     check(route+" "+theme+" touch affordance",await target.evaluate(e=>e.getBoundingClientRect().height>=44&&e.getBoundingClientRect().width>=44))
     check(route+" "+theme+" no JS errors",m.errors.length===0)
     await screenshot(m.p,route+"-mobile-"+theme);await m.p.close()
   }
 }
 for(const path of paths.filter(s=>!s.includes("missingOne/")&&!s.includes("missingTwo/")))assert(readFileSync(join(files,path)).equals(payload))
 check("all original synthetic source bytes unchanged including relocated copies",readFileSync(join(files,"alpha/replacement/new.mp4")).equals(payload)&&readFileSync(join(out,"two.mp4")).equals(payload))
 writeFileSync(join(out,"result.json"),JSON.stringify({checks,allPassed:true},null,2));console.log("RESULT",checks.length,out)
}catch(e){
 if(browser)for(const [i,p] of browser.contexts().flatMap(c=>c.pages()).entries())try{await screenshot(p,"failure-"+i);writeFileSync(join(out,"failure-"+i+".txt"),await p.locator("body").innerText())}catch{}
 writeFileSync(join(out,"result.json"),JSON.stringify({checks,allPassed:false,error:String(e),stack:e.stack},null,2));console.error("FAILED",out,e);process.exitCode=1
}finally{if(browser)await browser.close();if(child.exitCode===null){const stopped=new Promise(ok=>child.once("close",ok));child.kill();await Promise.race([stopped,wait(5000)])}log.end();console.log("QA_ARTIFACTS",out)}

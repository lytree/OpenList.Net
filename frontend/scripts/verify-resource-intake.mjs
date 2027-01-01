import assert from "node:assert/strict"
import { mkdtempSync, writeFileSync } from "node:fs"
import { tmpdir } from "node:os"
import { join } from "node:path"
import { chromium } from "playwright"

const [base]=process.argv.slice(2),url=new URL(base)
assert(url.hostname==="127.0.0.1"&&![5244,8787].includes(+url.port))
const queueMode=process.env.OPENLIST_RESOURCE_INTAKE_EDGE_QUEUE==="1"
const token=process.env.OPENLIST_RESOURCE_INTAKE_EDGE_TOKEN
assert(token)
const out=mkdtempSync(join(tmpdir(),"openlist-resource-intake-edge-"))
let success=false
const checks=[]
function check(name,truth){assert(truth,name);checks.push(name);console.log("PASS",name)}
const browser=await chromium.launch({headless:true,channel:"msedge"})
try{
 for(const [width,height,theme] of [[1440,900,"light"],[1440,900,"dark"],[390,844,"light"],[390,844,"dark"]]){
  const page=await browser.newPage({locale:"en-US",viewport:{width,height}})
  const errors=[];page.on("pageerror",e=>{errors.push(String(e));console.log("PAGE ERROR",String(e))}); page.on("response",async r=>{if(r.url().includes("/resource-intake/")){console.log("INTAKE",r.status(),new URL(r.url()).pathname,await r.text().catch(()=>""))}})
  await page.addInitScript(({token,theme})=>{localStorage.setItem("token",token);localStorage.setItem("lang","en");localStorage.setItem("theme-mode",theme)},{token,theme})
  await page.goto(base+"/@manage/media-import")
  await page.getByRole("button",{name:"Read-only intake candidates",exact:true}).click()
  const panel=page.locator(".ol-resource-intake")
  await panel.waitFor()
  const choose=async (index,name)=>{await panel.getByRole("combobox").nth(index).click();await page.getByRole("option",{name}).click()}
  await choose(1,/Graph QA only/)
  await panel.locator("textarea").fill("/test/qa/new.mp4")
  await panel.getByRole("button",{name:"Observe candidates",exact:true}).click()
  await panel.locator("[data-intake-preview]").waitFor().catch(async e=>{console.log("PANEL",await panel.innerText());await page.screenshot({path:join(out,"failed.png"),fullPage:true});throw e})
  check("actual manual candidate "+width+" "+theme,await panel.locator("[data-intake-preview]").getByText("Unindexed candidate",{exact:true}).count()===1)
  const review=panel.getByRole("button",{name:"Recheck selected candidates",exact:true})
  check("explicit selection required "+width+" "+theme,await review.isDisabled())
  await panel.getByRole("checkbox",{name:"/test/qa/new.mp4",exact:true}).click()
  await review.click()
  await panel.getByText("Read-only review complete.",{exact:false}).waitFor()
  check("actual manual read-only review "+width+" "+theme,await panel.getByText("Read-only review complete.",{exact:false}).count()===1)
  check("no horizontal overflow "+width+" "+theme,await page.evaluate(()=>document.documentElement.scrollWidth<=innerWidth+1))
  await page.screenshot({path:join(out,"intake-manual-"+width+"-"+theme+".png"),fullPage:true,animations:"disabled"})
  if(queueMode){
   await panel.locator("textarea").fill("/test/qa/new.mp4 ")
   await panel.locator("textarea").fill("/test/qa/new.mp4")
   await panel.getByRole("button",{name:"Observe candidates",exact:true}).click()
   await panel.locator("[data-intake-preview]").waitFor().catch(async e=>{console.log("PANEL",await panel.innerText());await page.screenshot({path:join(out,"failed.png"),fullPage:true});throw e})
   const save=panel.getByRole("button",{name:/Save to.*queue/i})
   check("queue selection required "+width+" "+theme,await save.isDisabled())
   await panel.getByRole("checkbox",{name:"/test/qa/new.mp4",exact:true}).click()
   await save.click()
   const list=panel.locator("[data-intake-queue]")
   await list.getByText("/test/qa/new.mp4",{exact:true}).waitFor()
   check("durable queue actual single observed path "+width+" "+theme,await list.getByText("/test/qa/new.mp4",{exact:true}).count()===1)
   await page.screenshot({path:join(out,"intake-queue-"+width+"-"+theme+".png"),fullPage:true,animations:"disabled"})
  }
  if(width===1440&&theme==="light"){
   await choose(0,"Preview library scan")
   await panel.getByRole("button",{name:"Observe candidates",exact:true}).click()
   await panel.locator("[data-intake-preview]").waitFor().catch(async e=>{console.log("PANEL",await panel.innerText());await page.screenshot({path:join(out,"failed.png"),fullPage:true});throw e})
   check("actual scan candidate rows but hidden excluded",await panel.getByRole("checkbox").count()===4&&await panel.getByRole("checkbox",{name:"/test/qa/hidden.mp4",exact:true}).count()===0)
   await panel.getByRole("checkbox",{name:"/test/qa/one.mp4",exact:true}).click()
   await review.click()
   await panel.getByText("Read-only review complete.",{exact:false}).waitFor()
   await page.screenshot({path:join(out,"intake-scan-review.png"),fullPage:true,animations:"disabled"})
   await choose(0,"Completed download record")
   await choose(2,/downloads/)
   await panel.getByRole("button",{name:"Observe candidates",exact:true}).click()
   await panel.locator("[data-intake-preview]").waitFor().catch(async e=>{console.log("PANEL",await panel.innerText());await page.screenshot({path:join(out,"failed.png"),fullPage:true});throw e})
   check("actual completed download only its own candidate",await panel.getByRole("checkbox").count()===1&&await panel.getByRole("checkbox",{name:"/test/qa/downloads/done.mp4",exact:true}).count()===1)
   await panel.getByRole("checkbox",{name:"/test/qa/downloads/done.mp4",exact:true}).click()
   await review.click()
   await panel.getByText("Read-only review complete.",{exact:false}).waitFor()
   await page.screenshot({path:join(out,"intake-download-review.png"),fullPage:true,animations:"disabled"})
   check("actual 3 source reviews never expose a write grant",await panel.getByText(/Nothing is copied, registered, linked or granted playback access/).count()===1)
  }
  await choose(0,"Legacy resource backfill")
  await panel.getByRole("button",{name:"Observe candidates",exact:true}).click()
  await panel.locator("[data-intake-preview]").waitFor()
  check("legacy native candidate page only existing visible files "+width+" "+theme,await panel.getByRole("checkbox",{name:"/test/qa/one.mp4",exact:true}).count()===1&&await panel.getByRole("checkbox",{name:"/test/qa/two.mp4",exact:true}).count()===1&&await panel.getByRole("checkbox",{name:"/test/qa/hidden.mp4",exact:true}).count()===0&&await panel.getByRole("checkbox",{name:"/test/qa/new.mp4",exact:true}).count()===0)
  await panel.getByRole("checkbox",{name:"/test/qa/one.mp4",exact:true}).click()
  await review.click()
  await panel.getByText("Read-only review complete.",{exact:false}).waitFor()
  check("legacy batch review preserves ordinary index "+width+" "+theme,await panel.getByText("Read-only review complete.",{exact:false}).count()===1)
  await page.screenshot({path:join(out,"intake-legacy-"+width+"-"+theme+".png"),fullPage:true,animations:"disabled"})
  await page.getByRole("button",{name:"Standard import",exact:true}).click()
  await page.getByRole("button",{name:"Preview intake",exact:true}).waitFor()
  check("existing normal import workbench retained "+width+" "+theme,await panel.count()===0)
  check("no runtime errors "+width+" "+theme,errors.length===0)
  await page.close()
 }
 success=true
}finally{
 await browser.close()
 writeFileSync(join(out,"result.json"),JSON.stringify({success,checks},null,2))
 console.log("RESOURCE_INTAKE_EDGE_ARTIFACTS",out)
}

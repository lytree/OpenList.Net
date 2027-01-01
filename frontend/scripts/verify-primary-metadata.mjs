// Runs only against a synthetic TestWebAppFactory host on a random loopback port.
import assert from "node:assert/strict"
import { chromium } from "playwright"
import { mkdtempSync, writeFileSync } from "node:fs"
import { tmpdir } from "node:os"
import { join } from "node:path"
const [base,id,library]=process.argv.slice(2);const url=new URL(base)
const token=process.env.OPENLIST_PRIMARY_METADATA_EDGE_TOKEN
assert(url.hostname==="127.0.0.1"&&url.protocol==="http:"&&![5244,8787,5432].includes(+url.port)&&token)
const browser=await chromium.launch({channel:"msedge",headless:true})
const out=mkdtempSync(join(tmpdir(),"openlist-primary-metadata-edge-"));const checks=[]
function check(name,valid){assert(valid,name);checks.push(name);console.log("PASS",name)}
try{
 for(const [width,height,theme] of [[1440,900,"light"],[1440,900,"dark"],[390,844,"light"],[390,844,"dark"]]){
  const p=await browser.newPage({locale:"en-US",viewport:{width,height}})
  const errors=[];p.on("pageerror",e=>errors.push(String(e)))
  await p.addInitScript(({token,theme})=>{localStorage.setItem("token",token);localStorage.setItem("lang","en");localStorage.setItem("theme-mode",theme)},{token,theme})
  await p.goto(base+"/@manage/media-items")
  await p.getByText("Manual title",{exact:true}).first().waitFor()
  await p.getByRole("button",{name:"Resource and work associations",exact:true}).first().click()
  const panel=p.locator("[data-primary-metadata]");await panel.waitFor()
  check("actual primary policy "+width+" "+theme,await panel.getByText(/Primary metadata/).count()===1)
  if(width===1440&&theme==="light"){
   await panel.locator("input").nth(0).fill("fixture")
   await panel.getByRole("button",{name:"Save policy",exact:true}).click()
   const history=panel.locator("[data-primary-history]")
   await history.getByText("No metadata revisions yet",{exact:true}).waitFor()
   check("real empty metadata history",await history.getByText("No metadata operations yet",{exact:true}).isVisible())
   let release;const held=new Promise(resolve=>{release=resolve})
   await p.route("**/metadata-history",async route=>{await held;try{await route.continue()}catch{}},{times:1})
   await history.getByRole("button",{name:"Reload history",exact:true}).click()
   await history.getByText("Loading…",{exact:true}).waitFor()
   await history.getByRole("button",{name:"Cancel loading",exact:true}).click()
   check("cancel loading clears history",await history.getByText("Loading cancelled",{exact:true}).isVisible())
   release()
   await history.getByRole("button",{name:"Reload history",exact:true}).click()
   await history.getByText("No metadata revisions yet",{exact:true}).waitFor()
   await p.route("**/metadata-history",async route=>{
    const actual=await route.fetch({url:base+"/api/media/manage/works/99999999/metadata-history"})
    assert.equal((await actual.json()).code,409)
    await route.fulfill({response:actual})
   },{times:1})
   await history.getByRole("button",{name:"Reload history",exact:true}).click()
   await history.getByText("Metadata history is unavailable",{exact:true}).waitFor()
   check("real unavailable history recovery",await history.getByRole("button",{name:"Reload history",exact:true}).isVisible())
   await history.getByRole("button",{name:"Reload history",exact:true}).click()
   await history.getByText("No metadata revisions yet",{exact:true}).waitFor()
  }
  await panel.getByRole("button",{name:"Search and preview",exact:true}).waitFor()
  await panel.getByRole("button",{name:"Search and preview",exact:true}).click()
  await panel.getByRole("button",{name:"Select",exact:true}).click()
  const apply=panel.getByRole("button",{name:"Apply candidate",exact:true})
  await apply.waitFor()
  check("actual metadata provider selected "+width+" "+theme,await panel.getByText("Provider title",{exact:false}).count()===1)
  const titleRow=panel.locator('[data-primary-field="title"]')
  check("current/candidate field and protection "+width+" "+theme,await titleRow.getByText("Manual title",{exact:true}).isVisible()&&await titleRow.getByText("Provider title",{exact:true}).isVisible()&&await titleRow.getByText("Protected",{exact:true}).isVisible())
  await apply.click({trial:true})
  check("scroll body and footer independent "+width+" "+theme,await apply.evaluate(el=>{
    const popup=el.closest(".ol-resource-graph-dialog"),body=popup.querySelector(":scope > .ui-dialog__body"),footer=popup.querySelector(":scope > .ui-dialog__footer")
    const a=el.getBoundingClientRect(),b=body.getBoundingClientRect(),f=footer.getBoundingClientRect(),hit=document.elementFromPoint(a.x+a.width/2,a.y+a.height/2)
    return b.bottom<=f.top+1&&a.bottom<=b.bottom+1&&a.top>=b.top-1&&el.contains(hit)&&body.scrollWidth<=body.clientWidth+2&&f.bottom<=innerHeight
  }))
  await p.screenshot({path:join(out,"preview-"+width+"-"+theme+".png"),fullPage:true,animations:"disabled"})
  if(width===390&&theme==="dark"){
   await apply.click()
   await panel.getByRole("button",{name:"Apply candidate",exact:true}).waitFor({state:"detached"})
   const history=await (await fetch(base+"/api/media/manage/works/"+id+"/metadata-history",{headers:{Authorization:token}})).json()
   check("actual metadata apply preserved manual title",history.code===200&&history.data.revisions.length===1&&JSON.parse(history.data.revisions[0].metadataJson).Title==="Manual title")
  }
  check("no page error "+width+" "+theme,errors.length===0)
  check("panel width "+width+" "+theme,await panel.evaluate(el=>el.scrollWidth<=el.clientWidth+2))
  await p.screenshot({path:join(out,"panel-"+width+"-"+theme+".png"),fullPage:true,animations:"disabled"})
  await p.close()
 }
 for(const [width,height,theme] of [[1440,900,"light"],[1440,900,"dark"],[390,844,"light"],[390,844,"dark"]]){
  const p=await browser.newPage({locale:"en-US",viewport:{width,height}});const errors=[];p.on("pageerror",e=>errors.push(String(e)))
  await p.addInitScript(({token,theme})=>{localStorage.setItem("token",token);localStorage.setItem("lang","en");localStorage.setItem("theme-mode",theme)},{token,theme})
  await p.goto(base+"/@manage/media-items");await p.getByText(/^Manual title(?:\s*\(2024\))?$/).first().waitFor()
  await p.getByRole("button",{name:"Resource and work associations",exact:true}).first().click()
  const history=p.locator("[data-primary-history]");await history.getByText("Metadata revisions · 1",{exact:true}).waitFor()
  const poster=history.locator('[data-primary-asset="poster"] img');await poster.waitFor();await poster.scrollIntoViewIfNeeded()
  await poster.evaluate(el=>el.decode())
  check("actual stored independent poster "+width+" "+theme,await poster.evaluate(el=>el.complete&&el.naturalWidth>0&&el.src.startsWith("blob:")))
  check("no stored backdrop "+width+" "+theme,await history.locator('[data-primary-asset="backdrop"]').getByText("No stored image",{exact:true}).isVisible())
  const revision=history.locator('[data-primary-revision="1"]');await revision.locator("summary").click()
  check("allowlisted accepted history "+width+" "+theme,await revision.getByText("Manual title",{exact:true}).isVisible()&&await revision.getByText("Fixture details",{exact:true}).isVisible()&&!(await revision.innerText()).includes("fixture-poster"))
  check("compact history no overflow "+width+" "+theme,await history.evaluate(el=>el.scrollWidth<=el.clientWidth+2)&&errors.length===0)
  await history.scrollIntoViewIfNeeded();await p.screenshot({path:join(out,"history-"+width+"-"+theme+".png"),fullPage:true,animations:"disabled"});await p.close()
 }
 const image=await fetch(base+"/api/media/manage/works/"+id+"/metadata-asset/poster",{headers:{Authorization:token}})
 check("actual authenticated independent asset bytes",image.status===200&&image.headers.get("content-type")==="image/png"&&(await image.arrayBuffer()).byteLength>0)
 const missing=await fetch(base+"/api/media/manage/works/"+id+"/metadata-asset/backdrop",{headers:{Authorization:token}})
 check("actual missing independent asset",missing.status===404)
 writeFileSync(join(out,"checks.json"),JSON.stringify(checks,null,2));console.log("EVIDENCE",out)
}finally{await browser.close()}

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
let offOriginRequests=0
async function localPage(options){
 const p=await browser.newPage({...options,serviceWorkers:"block"})
 await p.route("**/*",route=>{
  const requestUrl=new URL(route.request().url())
  if(requestUrl.origin===url.origin || ["data:","blob:"].includes(requestUrl.protocol))return route.continue()
  offOriginRequests++;return route.abort()
 })
 return p
}
async function localFetch(address,options){
 assert.equal(new URL(address).origin,url.origin)
 return fetch(address,{...options,redirect:"error"})
}
function check(name,valid){assert(valid,name);checks.push(name);console.log("PASS",name)}
try{
 for(const [width,height,theme] of [[1440,900,"light"],[1440,900,"dark"],[390,844,"light"],[390,844,"dark"]]){
  const p=await localPage({locale:"en-US",viewport:{width,height}})
  const errors=[];p.on("pageerror",e=>errors.push(String(e)))
  await p.addInitScript(({token,theme})=>{localStorage.setItem("token",token);localStorage.setItem("lang","en");localStorage.setItem("theme-mode",theme)},{token,theme})
  await p.goto(base+"/@manage/media-items")
  await p.getByText("Manual title",{exact:true}).first().waitFor()
  await p.getByRole("button",{name:"Resource and work associations",exact:true}).first().click()
  const panel=p.locator("[data-primary-metadata]");await panel.waitFor()
  check("actual primary policy "+width+" "+theme,await panel.getByText(/Primary metadata/).count()===1)
  check("source controls fit "+width+" "+theme,await panel.locator("[data-primary-sources]").evaluate(el=>el.scrollWidth<=el.clientWidth+2))
  if(width===1440&&theme==="light"){
   const priority=panel.locator("[data-primary-sources]")
   check("catalog has actual statuses",await priority.getByText("Configured",{exact:true}).count()===1&&await priority.getByText("Not configured",{exact:true}).count()===1)
   const save=panel.getByRole("button",{name:"Save policy",exact:true})
   check("empty selection cannot save",await save.isDisabled())
   await priority.getByRole("button",{name:"Add fixture",exact:true}).click()
   await priority.getByRole("button",{name:"Add spare",exact:true}).click()
   await priority.getByRole("button",{name:"Move up spare",exact:true}).click()
   check("ordered draft not yet saved",JSON.stringify(await priority.locator("[data-primary-source]").evaluateAll(rows=>rows.map(r=>r.getAttribute("data-primary-source"))))===JSON.stringify(["spare","fixture"]))
   const policyPath="/api/media/manage/library/"+library+"/primary-metadata-policy"
   const readPolicy=async()=>{
    const response=await localFetch(base+policyPath,{headers:{Authorization:token},cache:"no-store"})
    assert.equal(response.status,200)
    const body=await response.json()
    assert.equal(body.code,200)
    return body.data
   }
   const saveAndReadback=async expected=>{
    // Playwright's async waitForFunction predicate can yield a truthy Promise before
    // its boolean resolves. Observe one real PUT, then await authoritative GETs.
    const [response]=await Promise.all([
     p.waitForResponse(r=>r.request().method()==="PUT"&&new URL(r.url()).origin===url.origin&&new URL(r.url()).pathname===policyPath),
     save.click(),
    ])
    assert.equal(response.status(),200)
    assert.equal((await response.json()).code,200)
    const deadline=Date.now()+30_000
    let actual
    do{
     actual=(await readPolicy()).sources
     if(JSON.stringify(actual)===JSON.stringify(expected))return
     await new Promise(resolve=>setTimeout(resolve,100))
    }while(Date.now()<deadline)
    assert.deepEqual(actual,expected,"saved source array did not match authoritative readback")
   }
   check("no implicit source selection", (await readPolicy()).sources.length===0)
   await saveAndReadback(["spare","fixture"])
   await panel.getByRole("button",{name:"Search and preview",exact:true}).waitFor()
   check("actual stored priority",JSON.stringify((await readPolicy()).sources)===JSON.stringify(["spare","fixture"]))
   await priority.getByRole("button",{name:"Move down spare",exact:true}).click()
   await saveAndReadback(["fixture","spare"])
   await priority.getByRole("button",{name:"Remove spare",exact:true}).waitFor()
   check("actual explicit saved reordered priority",JSON.stringify((await readPolicy()).sources)===JSON.stringify(["fixture","spare"]))
   await priority.getByRole("button",{name:"Remove spare",exact:true}).click()
   await saveAndReadback(["fixture"])
   check("explicit removal persisted",JSON.stringify((await readPolicy()).sources)===JSON.stringify(["fixture"]))
   await p.waitForFunction(()=>{const b=[...document.querySelectorAll("[data-primary-metadata] button")].find(x=>x.textContent.trim()==="Save policy");return b&&!b.disabled})
   const history=panel.locator("[data-primary-history]")
   await history.getByRole("button",{name:"Reload history",exact:true}).waitFor()
   await history.getByText("No metadata revisions yet",{exact:true}).waitFor()
   check("real empty metadata history",await history.getByText("No metadata operations yet",{exact:true}).isVisible())
   let release;const held=new Promise(resolve=>{release=resolve})
   await p.route("**/metadata-history",async route=>{assert.equal(new URL(route.request().url()).origin,url.origin);await held;try{await route.continue()}catch{}},{times:1})
   await history.getByRole("button",{name:"Reload history",exact:true}).click()
   await history.getByText("Loading…",{exact:true}).waitFor()
   await history.getByRole("button",{name:"Cancel loading",exact:true}).click()
   check("cancel loading clears history",await history.getByText("Loading cancelled",{exact:true}).isVisible())
   release()
   await history.getByRole("button",{name:"Reload history",exact:true}).click()
   await history.getByText("No metadata revisions yet",{exact:true}).waitFor()
   await p.route("**/metadata-history",async route=>{
    assert.equal(new URL(route.request().url()).origin,url.origin); const actual=await route.fetch({url:base+"/api/media/manage/works/99999999/metadata-history",maxRedirects:0})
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
   const history=await (await localFetch(base+"/api/media/manage/works/"+id+"/metadata-history",{headers:{Authorization:token}})).json()
   check("actual metadata apply preserved manual title",history.code===200&&history.data.revisions.length===1&&JSON.parse(history.data.revisions[0].metadataJson).Title==="Manual title")
  }
  check("no page error "+width+" "+theme,errors.length===0)
  check("panel width "+width+" "+theme,await panel.evaluate(el=>el.scrollWidth<=el.clientWidth+2))
  await p.screenshot({path:join(out,"panel-"+width+"-"+theme+".png"),fullPage:true,animations:"disabled"})
  await p.close()
 }
 for(const [width,height,theme] of [[1440,900,"light"],[1440,900,"dark"],[390,844,"light"],[390,844,"dark"]]){
  const p=await localPage({locale:"en-US",viewport:{width,height}});const errors=[];p.on("pageerror",e=>errors.push(String(e)))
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
 // The same priority editor is also exposed directly inside media-library management.
 for(const [width,height,theme] of [[1440,900,"light"],[390,844,"dark"]]){
  const p=await localPage({locale:"en-US",viewport:{width,height}})
  await p.addInitScript(({token,theme})=>{localStorage.setItem("token",token);localStorage.setItem("lang","en");localStorage.setItem("theme-mode",theme)},{token,theme})
  await p.goto(base+"/@manage/media")
  await p.getByRole("button",{name:"Primary QA",exact:true}).click()
  const priority=p.locator("[data-primary-sources]");await priority.waitFor()
  check("library management reads persisted priority "+width+" "+theme,await priority.locator('[data-primary-source="fixture"]').isVisible()&&await priority.getByText("Configured",{exact:true}).isVisible())
  check("library priority layout "+width+" "+theme,await priority.evaluate(el=>el.scrollWidth<=el.clientWidth+2))
  await priority.scrollIntoViewIfNeeded();await p.screenshot({path:join(out,"priority-library-"+width+"-"+theme+".png"),fullPage:true,animations:"disabled"});await p.close()
 }
 // Compatibility projections of the actual persisted GET, not fabricated saves.
 for(const legacy of ["without-catalog","missing-selected-source"]){
  const p=await localPage({locale:"en-US",viewport:{width:390,height:844}})
  await p.addInitScript(({token})=>{localStorage.setItem("token",token);localStorage.setItem("lang","en")},{token})
  await p.route("**/primary-metadata-policy",async route=>{
   if(route.request().method()!=="GET")throw Error("unexpected policy write in compatibility case")
   assert.equal(new URL(route.request().url()).origin,url.origin);const actual=await route.fetch({maxRedirects:0}); const json=await actual.json()
   assert.deepEqual(json.data.sources,["fixture"])
   if(legacy==="without-catalog")delete json.data.sourceCatalog
   else json.data.sourceCatalog=json.data.sourceCatalog.filter(x=>x.source!=="fixture")
   await route.fulfill({response:actual,json})
  })
  await p.goto(base+"/@manage/media-items")
  await p.getByText(/^Manual title(?:\s*\(2024\))?$/).first().waitFor()
  await p.getByRole("button",{name:"Resource and work associations",exact:true}).first().click()
  const priority=p.locator("[data-primary-sources]");await priority.waitFor()
  check("unknown persisted priority retained "+legacy,await priority.locator('[data-primary-source="fixture"]').getByText("Unknown source",{exact:true}).isVisible())
  check("no unsafe save "+legacy,await p.locator("[data-primary-metadata]").getByRole("button",{name:"Save policy",exact:true}).isDisabled())
  if(legacy==="without-catalog")check("old server read-only priority",await priority.getByText(/did not supply a provider catalog/).isVisible()&&await priority.getByRole("button").count()===0)
  await p.close()
 }
 const image=await localFetch(base+"/api/media/manage/works/"+id+"/metadata-asset/poster",{headers:{Authorization:token}})
 check("actual authenticated independent asset bytes",image.status===200&&image.headers.get("content-type")==="image/png"&&(await image.arrayBuffer()).byteLength>0)
 const missing=await localFetch(base+"/api/media/manage/works/"+id+"/metadata-asset/backdrop",{headers:{Authorization:token}})
 check("actual missing independent asset",missing.status===404)
 check("no off-origin requests",offOriginRequests===0)
 writeFileSync(join(out,"checks.json"),JSON.stringify(checks,null,2));console.log("EVIDENCE",out)
}finally{await browser.close()}

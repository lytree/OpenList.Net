import assert from "node:assert/strict"
import { chromium } from "playwright"
import { mkdtempSync, writeFileSync } from "node:fs"
import { tmpdir } from "node:os"
import { join } from "node:path"
const [url]=process.argv.slice(2),base=new URL(url),token=process.env.OPENLIST_RESOURCE_GRAPH_EDGE_TOKEN
assert(base.hostname==="127.0.0.1"&&![5244,8787].includes(+base.port)&&token)
const out=mkdtempSync(join(tmpdir(),"openlist-resource-identity-edge-")),checks=[];let success=false
function check(n,ok){assert(ok,n);checks.push(n);console.log("PASS",n)}
const browser=await chromium.launch({headless:true,channel:"msedge"})
try{
 for(const [width,height,theme] of [[1440,900,"light"],[1440,900,"dark"],[390,844,"light"],[390,844,"dark"]]){
  const p=await browser.newPage({locale:"en-US",viewport:{width,height}}),old=`/test/qa/identity-${width}-${theme}.mp4`,next=`/test/qa/rebound-${width}-${theme}.mp4`,errors=[]
  p.on("pageerror",e=>errors.push(String(e)));await p.addInitScript(({token,theme})=>{localStorage.setItem("token",token);localStorage.setItem("lang","en");localStorage.setItem("theme-mode",theme)},{token,theme})
  await p.goto(base.origin+"/@manage/media-items");await p.getByText("Synthetic work",{exact:true}).first().waitFor();await p.getByRole("button",{name:"Resource and work associations",exact:true}).first().click()
  const dialog=p.getByRole("dialog",{name:"Resource and work associations"});await dialog.waitFor();await dialog.locator(".ol-graph-source").filter({hasText:old}).getByRole("button",{name:"Identity / rebind",exact:true}).click()
  const panel=dialog.locator("[data-graph-identity]");await panel.getByRole("combobox").click();await p.getByRole("option",{name:"Rebind an already renamed source",exact:true}).click()
  check(`requires explicit observed path ${width} ${theme}`,await panel.getByRole("button",{name:"Preview identity action"}).isDisabled())
  await panel.locator("input").fill(next);await panel.getByRole("button",{name:"Preview identity action"}).click();const preview=panel.locator("[data-graph-identity-preview]");await preview.waitFor()
  check(`actual same object preview ${width} ${theme}`,await preview.getByText(old,{exact:true}).count()===1&&await preview.getByText(next,{exact:true}).count()===1)
  check(`no horizontal overflow ${width} ${theme}`,await dialog.evaluate(el=>{const r=el.getBoundingClientRect();return r.left>=-1&&r.right<=innerWidth+1&&el.scrollWidth<=el.clientWidth+1}));await p.screenshot({path:join(out,`identity-${width}-${theme}.png`),fullPage:true,animations:"disabled"})
  if(width===1440&&theme==="light"){
   const requests=[],pattern="**/resource-graph/identity/rebind/confirm",lost=async route=>{requests.push(route.request().postDataJSON());const r=await route.fetch();assert.equal((await r.json()).code,200);await route.abort("failed")}
   await p.route(pattern,lost);await preview.getByRole("button",{name:"Confirm identity action"}).click();await preview.getByRole("button",{name:"Retry same request"}).waitFor();await panel.getByText("Confirmation outcome is unknown.",{exact:false}).waitFor();
   await p.unroute(pattern,lost);await p.route(pattern,async route=>{requests.push(route.request().postDataJSON());await route.continue()});await preview.getByRole("button",{name:"Retry same request"}).click();await dialog.getByText("Same resource rebound to verified path",{exact:true}).waitFor();
   check("real receipt lost then replayed exactly",requests.length===2&&JSON.stringify(requests[0])===JSON.stringify(requests[1]));await p.unroute(pattern)
  }else{await preview.getByRole("button",{name:"Confirm identity action"}).click();await dialog.getByText("Same resource rebound to verified path",{exact:true}).waitFor()}
  await dialog.locator(".ol-graph-source").filter({hasText:next}).waitFor();check(`actual rebind updated path ${width} ${theme}`,await dialog.locator(".ol-graph-source").filter({hasText:old}).count()===0);check(`no runtime errors ${width} ${theme}`,errors.length===0)
  await p.close()
 }
 success=true
}finally{await browser.close();writeFileSync(join(out,"result.json"),JSON.stringify({success,checks},null,2));console.log("RESOURCE_IDENTITY_EDGE_ARTIFACTS",out)}
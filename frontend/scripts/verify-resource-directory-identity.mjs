import assert from "node:assert/strict"
import { chromium } from "playwright"
import { mkdtempSync, writeFileSync } from "node:fs"
import { tmpdir } from "node:os"
import { join } from "node:path"
const [url]=process.argv.slice(2),base=new URL(url),token=process.env.OPENLIST_RESOURCE_GRAPH_EDGE_TOKEN
assert(base.hostname==="127.0.0.1"&&![5244,8787].includes(+base.port)&&token)
const out=mkdtempSync(join(tmpdir(),"openlist-resource-directory-identity-edge-")),checks=[];let success=false
function check(n,ok){assert(ok,n);checks.push(n);console.log("PASS",n)}
const browser=await chromium.launch({headless:true,channel:"msedge"})
try{
 for(const [width,height,theme] of [[1440,900,"light"],[1440,900,"dark"],[390,844,"light"],[390,844,"dark"]]){
  const p=await browser.newPage({locale:"en-US",viewport:{width,height}}),title=`Directory QA ${width} ${theme}`,old=`/test/qa/dir-${width}-${theme}-old`,next=`/test/qa/dir-${width}-${theme}-new`,errors=[];p.on("pageerror",e=>errors.push(String(e)))
  await p.addInitScript(({token,theme})=>{localStorage.setItem("token",token);localStorage.setItem("lang","en");localStorage.setItem("theme-mode",theme)},{token,theme});await p.goto(base.origin+"/@manage/media-items")
  await p.getByText(title,{exact:true}).first().waitFor();await (width===390?p.locator(".ol-items-mobile-row"):p.getByRole("row")).filter({hasText:title}).getByRole("button",{name:"Resource and work associations",exact:true}).click()
  const dialog=p.getByRole("dialog",{name:"Resource and work associations"});await dialog.waitFor();await dialog.locator(".ol-graph-source").filter({hasText:old+"/a.mp4"}).getByRole("button",{name:"Identity / rebind",exact:true}).click()
  const panel=dialog.locator("[data-graph-identity]");await panel.getByRole("combobox").click();await p.getByRole("option",{name:"Rebind an already moved directory",exact:true}).click();check(`requires explicit directory ${width} ${theme}`,await panel.getByRole("button",{name:"Preview identity action"}).isDisabled())
  await panel.locator("input").fill(next);await panel.getByRole("button",{name:"Preview identity action"}).click();const preview=panel.locator("[data-graph-identity-preview]");await preview.waitFor()
  check(`all two sources previewed ${width} ${theme}`,await preview.getByText(next+"/a.mp4",{exact:true}).count()===1&&await preview.getByText(next+"/sub/b.mp4",{exact:true}).count()===1)
  check(`no overflow ${width} ${theme}`,await dialog.evaluate(el=>el.scrollWidth<=el.clientWidth+1));await p.screenshot({path:join(out,`directory-${width}-${theme}.png`),fullPage:true,animations:"disabled"})
  await preview.getByRole("button",{name:"Confirm identity action"}).click();await dialog.getByText("Complete directory rebound preserving every source identity",{exact:true}).waitFor();await dialog.locator(".ol-graph-source").filter({hasText:next+"/sub/b.mp4"}).waitFor()
  check(`actual both sources rebound ${width} ${theme}`,await dialog.locator(".ol-graph-source").filter({hasText:old}).count()===0&&await dialog.locator(".ol-graph-source").filter({hasText:next}).count()===2);check(`no runtime errors ${width} ${theme}`,errors.length===0);await p.close()
 }
 success=true
}finally{await browser.close();writeFileSync(join(out,"result.json"),JSON.stringify({success,checks},null,2));console.log("RESOURCE_DIRECTORY_IDENTITY_EDGE_ARTIFACTS",out)}
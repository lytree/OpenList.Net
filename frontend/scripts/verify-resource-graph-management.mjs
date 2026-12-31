// Real Kestrel + Edge acceptance for the isolated synthetic resource graph.
import assert from "node:assert/strict"
import { chromium } from "playwright"
import { mkdtempSync, writeFileSync } from "node:fs"
import { tmpdir } from "node:os"
import { join } from "node:path"
const [url, itemArg, fileArg] = process.argv.slice(2)
const base = new URL(url)
const itemId = Number(itemArg), fileId = Number(fileArg)
const token = process.env.OPENLIST_RESOURCE_GRAPH_EDGE_TOKEN
assert(base.protocol === "http:" && ["127.0.0.1","localhost"].includes(base.hostname) &&
  !["5244","8787","5432"].includes(base.port) && Number.isInteger(itemId) && Number.isInteger(fileId) && token)
const out = mkdtempSync(join(tmpdir(), "openlist-resource-graph-edge-"))
const checks = []
function check(name, good) { assert(good, name); checks.push(name); console.log("PASS", name) }
const root = base.origin + "/api/media/manage/works/" + itemId + "/resource-graph"
async function status() {
  const response = await fetch(root,{headers:{Authorization:token}})
  assert.equal(response.status, 200)
  const result = await response.json()
  assert.equal(result.code,200)
  return result.data
}
let success = false
const browser = await chromium.launch({headless:true, channel:"msedge"})
try {
  for (const [width,height,theme] of [[1440,900,"light"],[1440,900,"dark"],[390,844,"light"],[390,844,"dark"]]) {
    const p=await browser.newPage({locale:"en-US",viewport:{width,height}})
    const errors=[]
    p.on("pageerror",e=>errors.push(String(e)))
    await p.addInitScript(({token,theme})=>{localStorage.setItem("token",token);localStorage.setItem("lang","en");localStorage.setItem("theme-mode",theme)},{token,theme})
    await p.goto(base.origin+"/@manage/media-items")
    await p.getByText("Synthetic work",{exact:true}).first().waitFor()
    const entry=p.getByRole("button",{name:"Resource and work associations",exact:true}).first()
    await entry.click()
    const dialog=p.getByRole("dialog",{name:"Resource and work associations"})
    await dialog.waitFor()
    await p.waitForFunction(()=>{const el=document.querySelector(".ol-resource-graph-dialog");return el&&Number(getComputedStyle(el).opacity)>=.99})
    await dialog.getByText("Graph QA only",{exact:true}).waitFor()
    check("actual graph status "+width+" "+theme,await dialog.getByText("Experimental associations only.",{exact:false}).count()===1)
    check("current hidden source excluded "+width+" "+theme,await dialog.getByText("/test/qa/hidden.mp4",{exact:true}).count()===0)
    check("dialog stable opaque "+width+" "+theme,await dialog.evaluate(el=>Number(getComputedStyle(el).opacity)>=.99))
    check("dialog no horizontal overflow "+width+" "+theme,await dialog.evaluate(el=>{const r=el.getBoundingClientRect();return r.left>=-1&&r.right<=innerWidth+1&&el.scrollWidth<=el.clientWidth+1}))
    await p.screenshot({path:join(out,"graph-"+width+"-"+theme+".png"),fullPage:true,animations:"disabled"})
    if(width===1440&&theme==="light"){
      await dialog.getByRole("combobox").first().click()
      await p.getByRole("option",{name:"/test/qa/one.mp4",exact:true}).click()
      await dialog.getByRole("button",{name:"Verify and preview",exact:true}).click()
      await dialog.getByText("Review this association",{exact:true}).waitFor()
      check("actual manual preview",await dialog.locator("[data-graph-preview]").getByText("/test/qa/one.mp4",{exact:true}).count()===1)
      await p.screenshot({path:join(out,"graph-preview.png"),fullPage:true,animations:"disabled"})
      const observed=[], pattern="**/resource-graph/association/confirm"
      const lost=async route=>{
        observed.push(route.request().postDataJSON())
        const resp=await route.fetch()
        const result=await resp.json()
        assert.equal(result.code,200,"actual commit")
        await route.abort("failed")
      }
      await p.route(pattern,lost)
      await dialog.getByRole("button",{name:"Confirm association",exact:true}).click()
      const retry=dialog.getByRole("button",{name:"Retry same request",exact:true})
      await retry.waitFor()
      await dialog.getByText("Confirmation outcome is unknown.",{exact:false}).waitFor()
      check("actual response loss original commit",Boolean((await status()).files.find(f=>f.fileId===fileId)?.resourceId))
      check("uncertain UI keeps exact command and locks closing",await dialog.getByRole("button",{name:"Close",exact:true}).isDisabled()&&observed.length===1)
      await p.screenshot({path:join(out,"graph-unknown.png"),fullPage:true,animations:"disabled"})
      await p.unroute(pattern,lost)
      await p.route(pattern,async route=>{observed.push(route.request().postDataJSON());await route.continue()})
      await retry.click()
      await dialog.getByText("Association confirmed.",{exact:false}).waitFor()
      check("real retry reuses exact ticket and request",observed.length===2&&JSON.stringify(observed[0])===JSON.stringify(observed[1]))
      await p.screenshot({path:join(out,"graph-confirmed.png"),fullPage:true,animations:"disabled"})
    }else{
      check("new dialog reads linked state "+width+" "+theme,await dialog.getByText("Linked (experimental)",{exact:true}).count()>=1)
    }
    check("no runtime JS errors "+width+" "+theme,errors.length===0)
    await p.close()
  }
  success=true
}finally{
 await browser.close()
 writeFileSync(join(out,"result.json"),JSON.stringify({success,checks},null,2))
 console.log("GRAPH_EDGE_QA_ARTIFACTS",out)
}

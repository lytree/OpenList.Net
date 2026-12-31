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
      await dialog.getByRole("button",{name:"Include in another library",exact:true}).click()
      const include=p.getByRole("dialog",{name:"Include in another library"})
      await include.waitFor()
      await include.getByRole("combobox").first().click()
      await p.getByRole("option",{name:/QA target A/}).click()
      await include.getByRole("combobox").nth(1).click()
      await p.getByRole("option",{name:"Explicitly select verified sources",exact:true}).click()
      check("actual inclusion only presents verified linked sources",await include.getByRole("checkbox",{name:"/test/qa/one.mp4",exact:true}).count()===1&&await include.getByRole("checkbox",{name:"/test/qa/two.mp4",exact:true}).count()===0)
      await include.getByRole("checkbox",{name:"/test/qa/one.mp4",exact:true}).click()
      await include.getByRole("button",{name:"Verify and preview",exact:true}).click()
      await include.locator("[data-membership-preview]").waitFor()
      check("actual membership target and explicit source preview",await include.locator("[data-membership-preview]").getByText("QA target A",{exact:true}).count()===1&&await include.locator("[data-membership-preview]").getByText("/test/qa/one.mp4",{exact:true}).count()===1)
      await p.screenshot({path:join(out,"membership-preview.png"),fullPage:true,animations:"disabled"})
      const membershipObserved=[], membershipPattern="**/resource-graph/memberships/confirm"
      const lostMembership=async route=>{
        membershipObserved.push(route.request().postDataJSON())
        const resp=await route.fetch()
        const result=await resp.json()
        assert.equal(result.code,200,"actual membership commit")
        await route.abort("failed")
      }
      await p.route(membershipPattern,lostMembership)
      await include.getByRole("button",{name:"Confirm inclusion",exact:true}).click()
      const membershipRetry=include.getByRole("button",{name:"Retry same request",exact:true})
      await membershipRetry.waitFor()
      await include.getByText("Confirmation outcome is unknown.",{exact:false}).waitFor()
      const committedMembership=(await status()).memberships.find(m=>m.libraryName==="QA target A")
      check("actual inclusion commit retains only chosen source",committedMembership?.plannedFileIds.length===1&&committedMembership.plannedFileIds[0]===fileId)
      check("actual inclusion unknown locks closing",await include.getByRole("button",{name:"Close",exact:true}).isDisabled())
      await p.screenshot({path:join(out,"membership-unknown.png"),fullPage:true,animations:"disabled"})
      await p.unroute(membershipPattern,lostMembership)
      await p.route(membershipPattern,async route=>{membershipObserved.push(route.request().postDataJSON());await route.continue()})
      await membershipRetry.click()
      await include.getByText("Explicit inclusion recorded.",{exact:false}).waitFor()
      check("actual inclusion exact receipt replay",membershipObserved.length===2&&JSON.stringify(membershipObserved[0])===JSON.stringify(membershipObserved[1]))
      await p.screenshot({path:join(out,"membership-confirmed.png"),fullPage:true,animations:"disabled"})
      await include.getByRole("button",{name:"Close",exact:true}).click()
      await include.waitFor({state:"hidden"})
      await dialog.getByText(/Included library QA target A/).waitFor()
      check("actual parent workbench refresh shows selected source count",await dialog.getByText(/Included library QA target A.*Explicitly selected sources 1/).count()===1)
    }else{
      check("new dialog reads linked state "+width+" "+theme,await dialog.getByText("Linked (experimental)",{exact:true}).count()>=1)
      check("new dialog reads explicit membership "+width+" "+theme,await dialog.getByText(/Included library QA target A.*Explicitly selected sources 1/).count()===1)
      if(width===390){
        await dialog.getByRole("button",{name:"Include in another library",exact:true}).click()
        const include=p.getByRole("dialog",{name:"Include in another library"})
        await include.waitFor()
        await include.getByRole("combobox").first().click()
        await p.getByRole("option",{name:/QA target B/}).click()
        await include.getByRole("combobox").nth(1).click()
        await p.getByRole("option",{name:"Metadata only (0 sources)",exact:true}).click()
        await include.getByRole("button",{name:"Verify and preview",exact:true}).click()
        await include.locator("[data-membership-preview]").waitFor()
        check("mobile metadata-only selection "+theme,await include.getByRole("checkbox").count()===0&&await include.locator("[data-membership-preview]").getByText("Metadata only (0 sources)",{exact:true}).count()===1)
        check("mobile membership dialog no horizontal overflow "+theme,await include.evaluate(el=>{const r=el.getBoundingClientRect();return r.left>=-1&&r.right<=innerWidth+1&&el.scrollWidth<=el.clientWidth+1}))
        await p.screenshot({path:join(out,"membership-390-"+theme+".png"),fullPage:true,animations:"disabled"})
        await include.getByRole("button",{name:"Close",exact:true}).click()
        await include.waitFor({state:"hidden"})
        check("mobile close preview creates no membership "+theme,!(await status()).memberships.some(x=>x.libraryName==="QA target B"))
      }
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

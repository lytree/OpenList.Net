import assert from "node:assert/strict"
import { mkdtempSync, writeFileSync } from "node:fs"
import { tmpdir } from "node:os"
import { join } from "node:path"
import { chromium } from "playwright"
const [base,item,first,second]=process.argv.slice(2),url=new URL(base)
assert(url.hostname==="127.0.0.1"&&![5244,8787].includes(+url.port))
const token=process.env.OPENLIST_GRAPH_READER_EDGE_TOKEN;assert(token)
const out=mkdtempSync(join(tmpdir(),"openlist-resource-graph-reader-edge-")),checks=[]
let success=false
function check(name,truth){assert(truth,name);checks.push(name);console.log("PASS",name)}
const browser=await chromium.launch({headless:true,channel:"msedge"})
try{
 for(const [width,height,theme] of [[1440,900,"light"],[1440,900,"dark"],[390,844,"light"],[390,844,"dark"]]){
  const page=await browser.newPage({locale:"en-US",viewport:{width,height}})
  const errors=[]; page.on("pageerror",e=>errors.push(String(e)))
  await page.addInitScript(({token,theme})=>{localStorage.setItem("token",token);localStorage.setItem("lang","en");localStorage.setItem("theme-mode",theme)},{token,theme})
  await page.goto(base+"/media/item/"+item+"?library_id="+first)
  await page.getByRole("heading",{name:"Synthetic work",exact:true}).waitFor({timeout:25000})
  const scope=page.locator("[data-graph-library-scope]")
  await scope.waitFor()
  const label=width+" "+theme
  check("authorized membership options "+label,(await scope.locator("option").allTextContents()).join(" ").includes("QA target B"))
  check("hidden membership absent "+label,!(await scope.locator("option").allTextContents()).join(" ").includes("Graph QA only"))
  const versions=page.locator(".ol-media-file .ol-version-select")
  await versions.waitFor()
  check("explicit same-unit sources "+label,await versions.locator("option").count()===2)
  await page.screenshot({path:join(out,"detail-"+width+"-"+theme+".png"),fullPage:true,animations:"disabled"})
  await scope.selectOption(second)
  await page.waitForURL(u=>u.searchParams.get("library_id")===second)
  await page.getByText("one.mp4",{exact:false}).first().waitFor()
  await page.waitForFunction(()=>document.querySelectorAll(".ol-media-file .ol-version-select").length===0)
  check("scoped single source "+label,await page.locator(".ol-media-file").count()===1)
  check("no layout overflow "+label,await page.evaluate(()=>document.documentElement.scrollWidth<=innerWidth+1))
  check("no runtime error "+label,errors.length===0)
  await page.screenshot({path:join(out,"scoped-"+width+"-"+theme+".png"),fullPage:true,animations:"disabled"})
  await page.close()
 }
 success=true
}finally{await browser.close();writeFileSync(join(out,"result.json"),JSON.stringify({success,checks},null,2));console.log("GRAPH_READER_EDGE_ARTIFACTS",out)}

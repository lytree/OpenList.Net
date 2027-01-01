import assert from "node:assert/strict"
import { chromium } from "playwright"
import { mkdtempSync,writeFileSync } from "node:fs"
import { tmpdir } from "node:os"
import { join } from "node:path"
const [url,libraryId]=process.argv.slice(2),base=new URL(url),token=process.env.OPENLIST_STANDALONE_UI_TOKEN
assert(base.protocol==="http:"&&base.hostname==="127.0.0.1"&&Number(base.port)>1024&&![5244,8787].includes(Number(base.port))&&token&&Number(libraryId)>0)
const out=mkdtempSync(join(tmpdir(),"openlist-standalone-work-ui-")),checks=[];let offOriginRequests=0
function check(label,value){assert(value,label);checks.push(label);console.log("PASS",label)}
const browser=await chromium.launch({channel:"msedge",headless:true})
try{
 for(const [width,height,theme] of [[1440,900,"light"],[1440,900,"dark"],[390,844,"light"],[390,844,"dark"]]){
  const p=await browser.newPage({locale:"en-US",viewport:{width,height},serviceWorkers:"block"}),errors=[],requests=[]
  await p.route("**/*",route=>{
   const requestUrl=new URL(route.request().url())
   if(requestUrl.origin===base.origin || ["data:","blob:"].includes(requestUrl.protocol))return route.continue()
   offOriginRequests++;return route.abort()
  })
  p.on("pageerror",e=>errors.push(String(e)));p.on("request",r=>requests.push({url:r.url(),method:r.method()}))
  await p.addInitScript(({token,theme})=>{localStorage.setItem("token",token);localStorage.setItem("lang","en");localStorage.setItem("theme-mode",theme)},{token,theme})
  await p.goto(base.origin+"/@manage/media-items")
  const launch=p.getByRole("button",{name:"Standalone works (no files)",exact:true});await launch.waitFor({timeout:20000})
  check("no library fetch before opening "+width+" "+theme,!requests.some(r=>r.url.includes("/standalone-works/libraries")))
  await launch.click();const d=p.getByRole("dialog",{name:"Standalone works (no files)"});await d.waitFor()
  check("explicit library before create "+width+" "+theme,await d.getByRole("button",{name:"Create work",exact:true}).isDisabled())
  await d.getByRole("combobox").first().click();await p.getByRole("option",{name:"Synthetic Edge private",exact:true}).click()
  await d.getByRole("combobox").nth(1).waitFor()
  await d.getByRole("combobox").nth(1).click();await p.getByRole("option",{name:"Movie",exact:true}).click()
  await d.getByRole("textbox",{name:"Title (required)",exact:true}).fill("Synthetic Edge standalone")
  check("create disabled before preview "+width+" "+theme,await d.getByRole("button",{name:"Create work",exact:true}).isDisabled())
  await d.getByRole("button",{name:"Preview creation"}).click();await d.locator("[data-standalone-preview]").waitFor()
  check("preview metadata-only "+width+" "+theme,(await d.locator("[data-standalone-preview]").innerText()).includes("No files"))
  check("dialog fits viewport "+width+" "+theme,await d.evaluate(el=>{const r=el.getBoundingClientRect();return r.left>=-1&&r.right<=innerWidth+1&&el.scrollWidth<=el.clientWidth+1}))
  check("footer reachable "+width+" "+theme,await d.evaluate(el=>{const b=el.querySelector(":scope > .ui-dialog__body").getBoundingClientRect(),f=el.querySelector(":scope > .ui-dialog__footer").getBoundingClientRect();return b.bottom<=f.top+1&&f.bottom<=innerHeight+1}))
  await p.screenshot({path:join(out,`standalone-${width}-${theme}.png`),animations:"disabled"})
  if(width===1440&&theme==="light"){
   await d.getByRole("button",{name:"Create work",exact:true}).click();await d.getByText(/Standalone work created #/).waitFor({timeout:20000})
   check("one explicit real create",requests.filter(r=>r.method==="POST"&&r.url.endsWith("/confirm")).length===1)
  }else{
   check("no extra create on other viewport",!requests.some(r=>r.method==="POST"&&r.url.endsWith("/confirm")))
   check("created work appears in explicit library",await d.getByText(/Synthetic Edge standalone #/).count()===1)
  }
  check("no runtime errors "+width+" "+theme,errors.length===0)
  await p.close()
 }
 const response=await fetch(base.origin+`/api/media/manage/standalone-works/libraries/${libraryId}`,{headers:{Authorization:token},redirect:"error"}),data=await response.json()
 check("exact one real admin work",data.code===200&&data.data.works.length===1&&data.data.works[0].title==="Synthetic Edge standalone")
 check("no off-origin requests",offOriginRequests===0)
 writeFileSync(join(out,"summary.json"),JSON.stringify({checks,excludedOffOriginRequests:offOriginRequests,success:true},null,2));console.log("EVIDENCE",out)
}finally{await browser.close()}

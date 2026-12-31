// Opt-in real Edge against a Kestrel test host, preinstalled synthetic sample plugins only.
import assert from "node:assert/strict"
import { mkdtempSync, writeFileSync } from "node:fs"
import { tmpdir } from "node:os"
import { join } from "node:path"
import { chromium } from "playwright"

const [base] = process.argv.slice(2)
const url = new URL(base)
assert(url.hostname==="127.0.0.1"&&![5244,8787].includes(+url.port))
const token=process.env.OPENLIST_PLUGIN_DISPATCH_EDGE_TOKEN
assert(token, "synthetic test token required")
const out=mkdtempSync(join(tmpdir(),"openlist-plugin-dispatch-edge-"))
const checks=[]
function check(name,value){assert(value,name);checks.push(name);console.log("PASS",name)}
async function status(id){
 const r=await fetch(base+"/api/admin/plugins",{headers:{Authorization:token}})
 const body=await r.json()
 assert.equal(body.code,200)
 return body.data.plugins.find(x=>x.id===id)
}
const browser=await chromium.launch({headless:true,channel:"msedge"})
let success=false
try {
 for(const [width,height,theme] of [[1440,900,"light"],[1440,900,"dark"],[390,844,"light"],[390,844,"dark"]]){
  const page=await browser.newPage({locale:"en-US",viewport:{width,height}})
  const errors=[];page.on("pageerror",e=>errors.push(String(e)))
  await page.addInitScript(({token,theme})=>{localStorage.setItem("token",token);localStorage.setItem("lang","en");localStorage.setItem("theme-mode",theme)},{token,theme})
  await page.goto(base+"/@manage/plugins")
  const storage=page.locator(".ol-plugins-card").filter({hasText:"official.readonly-storage"})
  const scraper=page.locator(".ol-plugins-card").filter({hasText:"official.offline-scraper"})
  const builtin=page.locator(".ol-plugins-card").filter({hasText:"official.legacy-storage-local"})
  await builtin.getByText("Built-in bridge",{exact:true}).waitFor()
  check("actual eleven trusted compiled-in bridges "+width+" "+theme,
    (await page.getByText("Built-in bridge",{exact:true}).count())===11)
  check("actual builtin scope and no uninstall "+width+" "+theme,
    (await builtin.getByText("SDK calls require an authorized mount/source binding. Existing legacy consumers and settings are unchanged.",{exact:true}).count())===1 &&
    (await builtin.getByRole("button",{name:"Uninstall",exact:true}).count())===0)
  await storage.getByText("Host dispatch available",{exact:true}).waitFor()
  await scraper.getByText("New calls blocked until restart",{exact:true}).waitFor()
  check("actual ready storage and blocked scraper "+width+" "+theme,
    await storage.getByText(/storage\/readonly-sample.*Dispatch available/).count()===1&&
    await scraper.getByText(/scraper\/offline-sample.*Dispatch blocked/).count()===1)
  check("actual separate host counters "+width+" "+theme,await storage.getByText("Host call counts",{exact:true}).count()===1)
  check("no horizontal overflow "+width+" "+theme,await page.evaluate(()=>document.documentElement.scrollWidth<=innerWidth+1))
  const readable=await page.locator(".ol-plugins-meta").first().evaluate(el=>{
   const rgba=value=>(value.match(/[\d.]+/g)||[]).map(Number)
   const color=rgba(getComputedStyle(el).color)
   let bg=[], at=el
   while(at){bg=rgba(getComputedStyle(at).backgroundColor);if(bg.length===3||bg[3]>0.99)break;at=at.parentElement}
   const lum=rgb=>rgb.slice(0,3).map(v=>{v/=255;return v<=0.04045?v/12.92:((v+0.055)/1.055)**2.4}).reduce((sum,v,i)=>sum+v*[0.2126,0.7152,0.0722][i],0)
   const a=lum(color), b=lum(bg)
   return (Math.max(a,b)+0.05)/(Math.min(a,b)+0.05)
  })
  check("normal secondary text contrast >= 4.5 "+width+" "+theme,readable>=4.5)

  await page.screenshot({path:join(out,"dispatch-"+width+"-"+theme+".png"),fullPage:true,animations:"disabled"})
  if(width===1440&&theme==="light"){
   await builtin.getByRole("button",{name:"Disable",exact:true}).click()
   await page.getByRole("alertdialog").getByRole("button",{name:"Confirm",exact:true}).click()
   await builtin.getByText("New calls blocked until restart",{exact:true}).waitFor()
   check("actual builtin disable blocks scope-bound dispatch",!(await status("official.legacy-storage-local")).dispatchAvailable)
   await builtin.getByRole("button",{name:"Enable",exact:true}).click()
   await page.getByRole("alertdialog").getByRole("button",{name:"Confirm",exact:true}).click()
   await builtin.getByText("Pending restart",{exact:true}).waitFor()
   check("actual builtin reenable cannot revive old dispatch", (await status("official.legacy-storage-local")).dispatchQuiesced)
   await scraper.getByRole("button",{name:"Enable",exact:true}).click()
   const dialog=page.getByRole("alertdialog")
   await dialog.getByRole("button",{name:"Confirm",exact:true}).click()
   await scraper.getByText("Pending restart",{exact:true}).waitFor()
   const current=await status("official.offline-scraper")
   check("actual re-enable requires restart; old dispatch remains blocked",current.enabled&&current.dispatchQuiesced&&!current.dispatchAvailable&&current.status==="pendingRestart")
   check("unrelated storage remains available",(await status("official.readonly-storage")).dispatchAvailable)
   await page.screenshot({path:join(out,"dispatch-reenable-pending.png"),fullPage:true,animations:"disabled"})
  }
  check("no JS errors "+width+" "+theme,errors.length===0)
  await page.close()
 }
 success=true
}finally {
 await browser.close()
 writeFileSync(join(out,"result.json"),JSON.stringify({success,checks},null,2))
 console.log("PLUGIN_DISPATCH_EDGE_ARTIFACTS",out)
}

// Actual isolated Edge, real Kestrel admission events; never target an existing running service.
import assert from "node:assert/strict"
import { mkdtempSync,writeFileSync } from "node:fs"
import { tmpdir } from "node:os"
import { join } from "node:path"
import { chromium } from "playwright"
const [base,library,ids]=process.argv.slice(2),url=new URL(base),token=process.env.OPENLIST_EVENT_REVIEW_EDGE_TOKEN
assert(url.hostname==="127.0.0.1"&&![5244,8787].includes(+url.port)&&token&&Number(library)>0)
const events=ids.split(",");assert(events.length===4&&events.every(e=>/^[A-F0-9]{64}$/.test(e)))
const output=mkdtempSync(join(tmpdir(),"openlist-admission-event-review-edge-")),checks=[]
const ck=(label,truth)=>{assert(truth,label);checks.push(label);console.log("PASS",label)}
const browser=await chromium.launch({channel:"msedge",headless:true})
let success=false
try{
 for(const [index,[width,height,theme]] of [[1440,900,"light"],[1440,900,"dark"],[390,844,"light"],[390,844,"dark"]].entries()){
  const label=width+"-"+theme, page=await browser.newPage({locale:"en-US",viewport:{width,height}}),errors=[],writes=[]
  page.on("pageerror",e=>errors.push(String(e)))
  page.on("request",r=>{if(r.url().includes("/event-review/")&&r.method()==="POST")writes.push(r.url().split("/").at(-1))})
  await page.addInitScript(({token,theme})=>{localStorage.setItem("token",token);localStorage.setItem("lang","en");localStorage.setItem("theme-mode",theme)},{token,theme})
  await page.goto(base+"/@manage/media-import")
  await page.getByRole("button",{name:"Read-only intake candidates",exact:true}).click()
  const intake=page.locator(".ol-resource-intake")
  await intake.getByRole("combobox").nth(1).click();await page.getByRole("option",{name:/Graph QA only/}).click()
  const panel=page.getByTestId("admission-event-review")
  await panel.waitFor()
  const row=panel.getByTestId("admission-event-row").filter({hasText:events[index].slice(0,16)})
  for(let i=0;i<4&&!(await row.count());i++){
   const next=panel.getByRole("button",{name:"More verified events",exact:true})
   const moreResponse=page.waitForResponse(r=>r.url().includes("/event-reviews?")&&r.request().method()==="GET");await next.click();await moreResponse
   await page.waitForTimeout(200)
  }
  await row.waitFor()
  ck(label+" scoped opaque event only",!(await panel.innerText()).includes("a.mp4")&&!(await panel.innerText()).includes("Synthetic title")&&await row.getByText("Awaiting review",{exact:true}).count()===1)
  ck(label+" no writes before explicit preview",writes.length===0)
  let planned
  // The observer shares the same fail-closed library lease. An explicit preview may
  // be refused while it is busy; retry only this read-only preview, never a confirm.
  for(let attempt=0;attempt<4;attempt++){
   const previewResponse=page.waitForResponse(r=>r.url().endsWith("/event-review/preview")&&r.request().method()==="POST")
   await row.getByRole("button",{name:"Review event",exact:true}).click()
   planned=await(await previewResponse).json()
   if(planned.code===200)break
   assert([409,503].includes(planned.code),"unexpected preview response: "+planned.code)
   console.log("REVIEW_PREVIEW_RECHECK",label,planned.code)
   await page.waitForTimeout(300)
  }
  assert.equal(planned.code,200,"preview unavailable after bounded fresh observations")
  const detail=panel.getByTestId("admission-event-detail")
  await detail.getByRole("button",{name:"Record review only",exact:true}).waitFor()
  ck(label+" authentic preview",planned.code===200&&planned.data.eventId===events[index]&&planned.data.dispatchAllowed===false&&planned.data.executionAllowed===false)
  ck(label+" preview target and ACL",await detail.getByText(/sample.offline-capabilities/).count()===1&&await detail.getByText(/Current ACL revisions/).count()===1&&writes.every(x=>x==="preview")&&writes.length>=1)
  ck(label+" responsive panel",await panel.evaluate(el=>{const r=el.getBoundingClientRect();return r.left>=-1&&r.right<=innerWidth+1&&el.scrollWidth<=el.clientWidth+1}))
  await detail.screenshot({path:join(output,"preview-"+label+".png"),animations:"disabled"})
  const confirmResponse=page.waitForResponse(r=>r.url().endsWith("/event-review/confirm")&&r.request().method()==="POST")
  await detail.getByRole("button",{name:"Record review only",exact:true}).click()
  const confirmed=await(await confirmResponse).json();await detail.getByText("Review recorded",{exact:true}).waitFor()
  ck(label+" recorded non-executable",confirmed.code===200&&confirmed.data.state==="recorded-review-only"&&confirmed.data.proposalCount===0&&confirmed.data.dispatchAllowed===false&&confirmed.data.executionAllowed===false)
  const historyResponse=page.waitForResponse(r=>r.url().endsWith("/event-review/history")&&r.request().method()==="POST")
  await detail.getByRole("button",{name:"Read original review receipt",exact:true}).click()
  const history=await(await historyResponse).json();await detail.getByText("Historical review only",{exact:true}).waitFor()
  ck(label+" history has no confirm replay",history.code===200&&history.data.state==="historical-review-only"&&writes.slice(-2).join(",")==="confirm,history"&&writes.slice(0,-2).every(x=>x==="preview")&&await detail.getByRole("button",{name:"Record review only",exact:true}).count()===0)
  await detail.screenshot({path:join(output,"history-"+label+".png"),animations:"disabled"})
  ck(label+" no runtime errors",errors.length===0)
  await page.close()
 }
 success=true
}finally{await browser.close();writeFileSync(join(output,"result.json"),JSON.stringify({success,checks},null,2));console.log("ADMISSION_EVENT_REVIEW_EDGE_ARTIFACTS",output)}

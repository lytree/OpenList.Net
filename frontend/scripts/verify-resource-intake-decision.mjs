import assert from "node:assert/strict"
import { mkdtempSync, writeFileSync } from "node:fs"
import { tmpdir } from "node:os"
import { join } from "node:path"
import { chromium } from "playwright"
const [base]=process.argv.slice(2),url=new URL(base);assert(url.hostname==="127.0.0.1"&&![5244,8787].includes(+url.port))
const token=process.env.OPENLIST_RESOURCE_INTAKE_EDGE_TOKEN;assert(token)
const out=mkdtempSync(join(tmpdir(),"openlist-resource-decision-edge-"));const checks=[];let success=false
function check(name,truth){assert(truth,name);checks.push(name);console.log("PASS",name)}
const browser=await chromium.launch({headless:true,channel:"msedge"})
try{
 for(const [width,height,theme] of [[1440,900,"light"],[1440,900,"dark"],[390,844,"light"],[390,844,"dark"]]){
  const page=await browser.newPage({locale:"en-US",viewport:{width,height}});const errors=[];page.on("pageerror",e=>errors.push(String(e)))
  await page.addInitScript(({token,theme})=>{localStorage.setItem("token",token);localStorage.setItem("lang","en");localStorage.setItem("theme-mode",theme)},{token,theme})
  await page.goto(base+"/@manage/media-import");await page.getByRole("button",{name:"Read-only intake candidates",exact:true}).click()
  const panel=page.locator(".ol-resource-intake"),path=`/test/qa/decision-${width}-${theme}/a.mp4`
  await panel.getByRole("combobox").nth(1).click();await page.getByRole("option",{name:/Graph QA only/}).click()
  await panel.locator("textarea").fill(path);await panel.getByRole("button",{name:"Observe candidates"}).click();await panel.locator("[data-intake-preview]").waitFor()
  await panel.getByRole("checkbox",{name:path,exact:true}).click();await panel.getByRole("button",{name:"Save to pending queue"}).click()
  const list=panel.locator("[data-intake-queue]");await list.getByText(path,{exact:true}).waitFor();await list.getByRole("button",{name:"Review decision",exact:true}).click()
  const form=panel.locator("[data-intake-decision]");await form.getByRole("combobox").first().click();await page.getByRole("option",{name:"Create new work"}).click()
  check(`requires explicit title and type ${width} ${theme}`,await form.getByRole("button",{name:"Preview decision"}).isDisabled())
  await form.locator("[data-decision-field=decision_work_title] input").fill(`QA ${width} ${theme}`);await form.getByRole("combobox").nth(1).click();await page.getByRole("option",{name:"Movie",exact:true}).click()
  await form.getByRole("button",{name:"Preview decision",exact:true}).click();const planned=form.locator("[data-intake-decision-preview]");await planned.waitFor();check(`actual decision preview ${width} ${theme}`,await planned.getByText(path,{exact:true}).count()===1)
  check(`no overflow ${width} ${theme}`,await page.evaluate(()=>document.documentElement.scrollWidth<=innerWidth+1));await page.screenshot({path:join(out,`decision-${width}-${theme}.png`),fullPage:true,animations:"disabled"})
  await planned.getByRole("button",{name:"Confirm exact decision"}).click();await panel.getByText("Candidate explicitly admitted",{exact:true}).waitFor();await list.getByText(path,{exact:true}).waitFor({state:"hidden"});
  check(`explicit admission removed pending row ${width} ${theme}`,await list.getByText(path,{exact:true}).count()===0);check(`no runtime errors ${width} ${theme}`,errors.length===0)
  await page.close()
 }
 success=true
}finally{await browser.close();writeFileSync(join(out,"result.json"),JSON.stringify({success,checks},null,2));console.log("RESOURCE_INTAKE_DECISION_EDGE_ARTIFACTS",out)}
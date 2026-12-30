import { chromium } from "playwright"
import { execFileSync } from "node:child_process"
import { join } from "node:path"
import { mkdtempSync, writeFileSync } from "node:fs"
import { tmpdir } from "node:os"
import assert from "node:assert/strict"

const { BASE, ADMIN_PASS } = process.env
assert.equal(new URL(BASE).hostname, "127.0.0.1")
assert(ADMIN_PASS)
const root = mkdtempSync(join(tmpdir(), "openlist-media-"))
const name = "zzWorkflow.S01E01.mp4"
for (let i=0; i<88; i++) writeFileSync(join(root, "fixture"+i+".txt"),"fixture")
execFileSync("ffmpeg", ["-loglevel","error","-f","lavfi","-i","testsrc2=duration=7:size=320x180:rate=24","-an","-c:v","libx264","-pix_fmt","yuv420p","-movflags","+faststart",join(root,name)])
let token
async function api(path, data) {
  const res = await fetch(BASE+"/api/"+path, { method:data?"POST":"GET",
    headers:{"Content-Type":"application/json", Authorization:token ?? ""}, body:JSON.stringify(data) })
  const body = await res.json()
  assert.equal(body.code,200,path+" "+body.message)
  return body.data
}
token = (await api("auth/login",{username:"admin",password:ADMIN_PASS})).token
const mount = "/fixture-"+Date.now()
const path = mount+"/"+name
await api("admin/storage/create",{mount_path:mount,driver:"Local",addition:JSON.stringify({root_folder_path:root})})
const lib = await api("media/manage/library/libraries",{name:mount.slice(1),path:mount,type:2,auto_scan:false})
const selection = "media/manage/association/libraries/"+lib.id+"/selection/"
const preview = await api(selection+"preview",{paths:[mount]})
await api(selection+"confirm",{paths:[path],previewId:preview.previewId,requestId:crypto.randomUUID()})
const [link] = await api("media/manage/association/files/links",{paths:[path]})
console.log("fixture",link.itemId,link.fileId)
if (process.env.FIXTURE_IDS) writeFileSync(process.env.FIXTURE_IDS,JSON.stringify([link.itemId,link.fileId]),{flag:"wx"})
const browser = await chromium.launch({channel:"msedge",headless:true})
try {
  const page = await browser.newPage({locale:"en-US",viewport:{width:390,height:844}})
  page.setDefaultTimeout(12000)
  await page.addInitScript(t=>{
    localStorage.setItem("token",t)
    localStorage.setItem("lang","en")
    localStorage.setItem("files.showMedia","1")
  },token)
  await page.goto(BASE+"/media")
  const settings = page.locator(".ol-home-section-setting")
  await page.locator(".ol-home-sections summary").click()
  assert.equal(await settings.count(),4)
  const first = await settings.first().locator("label").innerText()
  await settings.first().locator("input").uncheck()
  await settings.first().locator("button").last().click()
  await page.reload()
  await page.locator(".ol-home-sections summary").click()
  assert.equal(await settings.nth(1).locator("label").innerText(),first)
  assert.equal(await settings.nth(1).locator("input").isChecked(),false)
  console.log("PASS home section preferences")
  await page.goto(BASE+"/files?"+new URLSearchParams({path:mount,focus:path}))
  const row = page.locator('[data-result-path="'+path+'"]:visible').first()
  await row.waitFor()
  await page.waitForFunction(p=>document.activeElement.dataset.resultPath===p,path)
  await row.getByRole("button",{name:link.title,exact:true}).click()
  await page.waitForURL("**/media/item/"+link.itemId+"*")
  await page.goBack()
  await row.waitFor()
  assert(await row.evaluate(el=>el.getBoundingClientRect().top<innerHeight))
  console.log("PASS phone focus and return")
  await page.setViewportSize({width:1280,height:900})
  await page.goto(BASE+"/media/item/"+link.itemId)
  let blockVideo = true
  await page.route("**/*",route=>blockVideo && route.request().resourceType()==="media" ? route.abort() : route.continue())
  await page.locator(".ol-detail-play button").first().click()
  const retry = page.locator(".ol-mediaplayer-problem-actions button").first()
  await retry.waitFor()
  let count=0
  await page.route("**/api/fs/get*",async route=>{
    count++
    if(count===1) await route.fulfill({json:{code:409,message:"fixture unavailable"}})
    else { blockVideo=false; await route.continue() }
  })
  await retry.click()
  await page.waitForFunction(()=>!document.querySelector(".ol-mediaplayer-problem-actions button")?.disabled)
  await retry.click()
  await page.waitForFunction(()=>document.querySelector("video")?.readyState>=2 && !document.querySelector(".ol-mediaplayer-problem-actions"))
  assert.equal(count,2)
  console.log("PASS playback resolution failure and retry")
} finally { await browser.close() }

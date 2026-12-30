import assert from "node:assert/strict"
import { chromium } from "playwright"

const { BASE, ADMIN_PASS, QA_ISOLATED, BROWSER_PATH } = process.env
assert.equal(QA_ISOLATED, "1")
const uri = new URL(BASE)
assert.equal(uri.hostname, "127.0.0.1")
assert.notEqual(uri.port, "5244")
assert(ADMIN_PASS)
let token
async function raw(path, data, auth=true) {
  return fetch(BASE+"/api/"+path,{method:data===undefined?"GET":"POST",
    headers:{"Content-Type":"application/json",Authorization:auth?token??"":""},
    body:data===undefined?undefined:JSON.stringify(data)})
}
async function api(path,data) {
  const res=await raw(path,data)
  assert.equal(res.status,200,path)
  const json=await res.json()
  assert.equal(json.code,200,path+" "+json.message)
  return json.data
}
token=(await api("auth/login",{username:"admin",password:ADMIN_PASS})).token
const feed=await api("media/manage/rss/subscriptions",{
  name:"QA Offline RSS",url:"https://feed.example/rss",enabled:false,auto_download:false,auto_organize:false,
})
assert.equal(feed.enabled,false)
assert.equal(feed.auto_download,false)
assert(Array.isArray(await api("media/manage/scrape/providers")))
assert.equal((await raw("media/scrape/providers")).status,404)
assert.equal((await raw("media/rss/subscriptions")).status,404)
assert.equal((await raw("media/manage/rss/subscriptions",undefined,false)).status,401)
if (process.env.QA_API_ONLY === "1") {
  console.log("PASS isolated API only: disabled RSS fixture, provider reads, retired routes and guest rejection; browser not run")
  process.exit(0)
}
const browser=await chromium.launch({headless:true,...(BROWSER_PATH?{executablePath:BROWSER_PATH}:{channel:"msedge"})})
try {
  const page=await browser.newPage({locale:"en-US",viewport:{width:1440,height:900}})
  const errors=[]
  page.on("pageerror",e=>errors.push(String(e)))
  await page.addInitScript(t=>{localStorage.setItem("token",t);localStorage.setItem("lang","en")},token)
  await page.goto(BASE+"/media/follow")
  assert.equal(await page.locator(".ol-rss").count(),0)
  const response=page.waitForResponse(r=>new URL(r.url()).pathname==="/api/media/manage/rss/subscriptions" && r.request().method()==="GET")
  await page.getByRole("button",{name:"RSS feeds",exact:true}).click()
  await page.waitForURL("**/@manage/media-rss")
  assert.equal((await (await response).json()).code,200)
  await page.getByText("QA Offline RSS",{exact:true}).waitFor()
  assert.equal(await page.locator(".ol-rss").count(),1)
  assert.deepEqual(errors,[])
  assert.equal((await api("media/manage/rss/subscriptions/"+feed.id)).enabled,false)
  console.log("PASS administrator RSS navigation, canonical reads, source providers, guest/retired routes; no external feed check or downloads")
} finally {await browser.close()}

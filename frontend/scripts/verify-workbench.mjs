import { chromium } from "playwright"
import { randomUUID } from "node:crypto"
import { execFileSync } from "node:child_process"
import { join } from "node:path"
import { mkdirSync, writeFileSync } from "node:fs"
import assert from "node:assert/strict"

const { BASE, ADMIN_PASS, FIXTURE_ROOT } = process.env
assert.ok(BASE && ADMIN_PASS && FIXTURE_ROOT, "Use an isolated test server and fixture")
const browser = await chromium.launch({ channel: "msedge", headless: true })
try {
  const page = await browser.newPage({ locale: "en-US" })
  const errors = []
  page.on("pageerror", e => errors.push(e.message))
  let token
  async function api(path, data, guest = false) {
    const r = await page.request.fetch(BASE + "/api" + path, { method: data ? "POST" : "GET", data,
      headers: guest || !token ? {} : { Authorization: token } })
    assert.equal(r.status(), 200, path)
    const body = await r.json()
    assert.equal(body.code, 200, path + " " + body.message)
    return body.data
  }
  token = (await api("/auth/login", { username: "admin", password: ADMIN_PASS })).token
  await page.addInitScript(value => localStorage.setItem("token", value), token)
  const mount = "/profile-" + randomUUID()
  const root = join(FIXTURE_ROOT, mount.slice(1))
  const folder = join(root, "Season 1")
  mkdirSync(folder, { recursive: true })
  for (const episode of ["S01E01", "S01E03"]) {
    execFileSync("ffmpeg", ["-loglevel","error","-f","lavfi","-i","color=c=blue:s=640x360:r=24","-f","lavfi","-i","sine=frequency=400",
      "-f","lavfi","-i","sine=frequency=800","-t","18","-map","0:v","-map","1:a","-map","2:a","-c:v","libx264","-preset","ultrafast","-c:a","aac",join(folder,episode+".mp4")])
  }
  writeFileSync(join(folder,"metadata.json"), JSON.stringify({ details: { title: "TestSubject" } }))
  await api("/admin/storage/create", { mount_path: mount, driver:"Local", addition: JSON.stringify({ root_folder_path:root, transcode:true }) })
  const lib = await api("/media/manage/library/libraries", { name:mount, path:mount, type:2, auto_scan:false })
  const url = "/media/manage/library/libraries/" + lib.id
  const profileUrl = "/media/manage/profile/libraries/" + lib.id
  const fields = [
    { key:"subject",label:"Subject",type:"text",source:"json",selector:"details.title",guest:true },
    { key:"episode",label:"Episode",type:"number",source:"filename",pattern:"E([0-9]+)" },
    { key:"minutes",label:"Minutes",type:"number",source:"probe",selector:"duration" }
  ]
  if (process.env.TEST_SCRIPT) fields.push({key:"script",label:"Script",source:"javascript",type:"text",script:"function extract(input){return {script: input.folder}}" })
  const profile = { revision:0, offline:true, fields }
  assert.equal(await api(profileUrl+"/profile",profile),1)
  await api(url+"/scan",{})
  async function until(fn) {
    for(let i=0;i<100;i++) { if(await fn()) return; await page.waitForTimeout(250) }
    throw Error("poll timeout")
  }
  await until(async()=> (await api(url+"/scan"))?.state==="completed")
  const item = (await api("/media/items?library_id="+lib.id)).content[0]
  const endpoint = "/media/items/"+item.id
  const preview = await api(profileUrl+"/extract/preview",profile)
  console.log("preview",preview[0].fields)
  assert.equal(preview[0].fields[0].after,"TestSubject")
  assert.equal(preview[0].fields[1].after,"1")
  if (process.env.TEST_SCRIPT) assert.equal(preview[0].fields[3].after,"Season 1")
  assert.equal((await api(endpoint+"/fields",null,true)).length,1)
  assert.equal((await api("/media/items?library_id="+lib.id+"&field=subject&field_value=TestSubject")).total,1)
  await api("/media/manage/profile/items/"+item.id+"/fields",{key:"episode",value:"99",locked:true})
  writeFileSync(join(folder,"metadata.json"), JSON.stringify({ details: { title: "After" } }))
  const run = await api(profileUrl+"/extract/run",{})
  await until(async()=> (await api(profileUrl+"/extract/runs"))[0].state==="completed")
  const values = async()=> (await api(endpoint+"/fields")).map(f=>f.value)
  assert.deepEqual((await values()).slice(0,2),["After","99"])
  await api("/media/manage/profile/extract/runs/"+run.id+"/rollback",{})
  assert.deepEqual((await values()).slice(0,2),["TestSubject","99"])
  console.log("offline fields PASS")
  const files = await api(endpoint+"/files")
  assert.equal(files.length,2)
  const playback = await api("/media/playback/resolve",{itemId:item.id,fileId:files[1].id})
  assert.equal(playback.probe.audio.length,2)
  const src = new URL((await api("/fs/get",{path:files[1].path})).raw_url,BASE)
  src.searchParams.set("type","hls")
  src.searchParams.set("q","auto")
  src.searchParams.set("audio","1")
  const master = await (await page.request.get(src.href)).text()
  assert.match(master,/#EXT-X-STREAM-INF/)
  const firstLink = text => new URL(text.split("\n").find(s=>s.trim() && !s.startsWith("#")),BASE).href
  const manifest = await (await page.request.get(firstLink(master))).text()
  const segment = await page.request.get(firstLink(manifest))
  assert.equal(segment.status(),200)
  assert.ok((await segment.body()).length>1024)
  console.log("HLS PASS")
  await page.goto(BASE+"/media/item/"+item.id+"?start=resume")
  await page.locator(".ol-mediaplayer video").waitFor()
  await page.waitForFunction(()=>document.querySelector(".ol-mediaplayer video")?.currentTime>0)
  await page.locator(".ol-mediaplayer video").evaluate(v=>{v.pause(); v.dispatchEvent(new Event("ended"))})
  await page.waitForTimeout(9000)
  assert.equal(await page.locator(".ol-next-countdown").count(),0)
  assert.ok(await page.locator(".ol-mediaplayer video").count())
  await until(async()=> (await api(endpoint+"/file-states")).some(f=>f.file_id===files[0].id && f.watched))
  assert.equal((await api(endpoint+"/state")).watched,false)
  for (const width of [390,768,1366,1920]) {
    await page.setViewportSize({width,height:850})
    await page.waitForTimeout(200)
    assert.ok(await page.evaluate(()=>document.documentElement.scrollWidth<=innerWidth+1), "overflow "+width)
  }
  assert.deepEqual(errors,[])
  console.log("playback and layout PASS")
} finally { await browser.close() }

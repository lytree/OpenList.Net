// 从 frontend 运行 node scripts/verify-video10.mjs，使用独立的 SQLite、挂载和 SPA。
import { build } from "vite"
import { chromium } from "playwright"
import { spawn, execFileSync } from "node:child_process"
import { randomUUID } from "node:crypto"
import { mkdirSync, writeFileSync, mkdtempSync, openSync } from "node:fs"
import { resolve, join } from "node:path"
import { createServer } from "node:net"
import assert from "node:assert/strict"
import { setTimeout as sleep } from "node:timers/promises"

process.chdir(resolve(import.meta.dirname, ".."))
mkdirSync(resolve("../.e2e"), { recursive: true })
const dir = mkdtempSync(resolve("../.e2e/video10-"))
const dist = join(dir,"spa")
await build({logLevel:"error",build:{outDir:dist,emptyOutDir:false,copyPublicDir:false}})
const root = join(dir, "library")
mkdirSync(root)
const pass = randomUUID()
const socket = createServer()
await new Promise(done => socket.listen(0, "127.0.0.1", done))
const base = "http://127.0.0.1:" + socket.address().port
await new Promise(done => socket.close(done))
const log = openSync(join(dir, "server.log"), "a")
const server = spawn("dotnet", [resolve("../src/OpenList.Server/bin/Debug/net10.0/OpenList.Server.dll")], {
  cwd: dir, stdio: ["ignore", log, log], windowsHide: true,
  env: { ...process.env, ASPNETCORE_URLS: base, AdminPassword: pass, DistDir: dist },
})
console.log(dir)
let browser, page, token
async function api(path, data) {
  const res = await fetch(base + "/api" + path, {
    method: data ? "POST" : "GET", headers: { "Content-Type": "application/json", Authorization: token || "" },
    body: JSON.stringify(data),
  })
  const body = await res.json()
  assert.equal(body.code, 200, path + " " + body.message)
  return body.data
}
async function until(label, fn) {
  for (let n = 0; n < 80; n++) {
    if (await fn()) return console.log("PASS", label)
    await sleep(250)
  }
  throw Error("Timeout " + label)
}
try {
  const name = "Test.S01E01"
  writeFileSync(join(root,name+".en.srt"), "1\n00:00:00,100 --> 00:00:29,000\nOpenList subtitle\n\n")
  writeFileSync(join(root,name+".danmaku.xml"), "<i>" + Array.from({length:30},(_,i)=>`<d p="${i}.2,1,25,16777215,0,0,0,0">OpenList ${i}</d>`).join("") + "</i>")
  writeFileSync(join(dir,"embedded.srt"),"1\n00:00:00,100 --> 00:00:29,000\nEmbedded subtitle\n\n")
  execFileSync("ffmpeg", ["-loglevel","error","-f","lavfi","-i",`color=c=blue:s=${process.env.PORTRAIT ? "720x1280" : "1280x720"}:r=24`,"-f","lavfi","-i","sine=frequency=400","-i",join(dir,"embedded.srt"),"-c:s","mov_text","-t","30","-c:v","libx264","-preset","ultrafast","-c:a","aac",join(root,name+".mp4")])
  await until("server",()=>fetch(base+"/ping").then(r=>r.ok).catch(()=>false))
  token = (await api("/auth/login",{username:"admin",password:pass})).token
  await api("/admin/storage/create",{mount_path:"/test",driver:"Local",addition:JSON.stringify({root_folder_path:root,transcode:true})})
  const lib = await api("/media/manage/library/libraries",{name:"Video10",path:"/test",type:2,auto_scan:false})
  const scan = "/media/manage/library/libraries/"+lib.id+"/scan"
  await api(scan,{})
  await until("scan",async()=> (await api(scan)).state==="completed")
  browser = await chromium.launch({channel:"msedge",args:["--autoplay-policy=no-user-gesture-required"]})
  page = await browser.newPage({locale:"en-US"})
  page.setDefaultTimeout(6000)
  const errors = []
  page.on("pageerror", e=>{errors.push(e.message);console.log(e.message)})
  await page.addInitScript(t=>localStorage.setItem("token",t),token)
  const failures = []
  let segments = 0
  page.on("response", r=>{
    const u = new URL(r.url())
    if(u.searchParams.get("type")==="hls") {
      if(r.ok() && u.searchParams.has("seg")) segments++
      if(r.status()===415) failures.push(u.searchParams.get("_r"))
    }
  })
  await page.goto(base+"/files?path="+encodeURIComponent("/test/"+name+".mp4"),{waitUntil:"domcontentloaded"})
  const media = page.locator("ol-lazy-video > :is(video,hlsjs-video,native-hls-video)")
  await media.evaluate(v=>{void v.play()})
  const ink = () => page.evaluate(()=>{
    const c=document.querySelector(".ol-danmaku-canvas")
    return c && new Uint32Array(c.getContext("2d").getImageData(0,0,c.width,c.height).data.buffer).some(Boolean)
  })
  await until("danmaku pixels",ink)
  const buttons = page.locator(".ol-stage-actions button")
  const originalViewport = page.viewportSize()
  await page.setViewportSize({width: 1920, height: 780})
  await page.locator(".ol-vjs-fit").hover()
  await until("wide window controls inside player", async () => {
    const frame = await page.locator(".ol-vjs-fit").boundingBox()
    const slider = await page.locator("media-time-slider").boundingBox()
    return frame && slider && slider.width > 100 && slider.y >= frame.y &&
      slider.y + slider.height <= frame.y + frame.height + 1 && frame.height <= 780 * .78 + 1
  })
  const checkFit = async () => {
    const frame = await page.locator(".ol-vjs-fit").boundingBox()
    const box = await media.boundingBox()
    console.log("frame", frame, "video", box)
    assert.ok(frame.height > 100 && Math.abs(box.height - frame.height) <= 1 && Math.abs(box.width - frame.width) <= 1)
    assert.equal(await media.evaluate(v => getComputedStyle(v).objectFit), "contain")
  }
  await checkFit()
  assert.equal(await buttons.count(), 2)
  await page.setViewportSize(originalViewport)
  for (const mode of ["ol-wide", "ol-web-fullscreen"]) {
    await page.locator(".ol-vjs-fit").hover()
    await page.locator("." + mode).click()
    await until(mode, () => page.evaluate(mode => {
      const box = document.querySelector(".ol-vjs-fit").getBoundingClientRect()
      const player = document.querySelector(".ol-mediaplayer")
      return player.classList.contains("is-theater") && box.bottom <= innerHeight + 1 &&
        box.height >= innerHeight * .85 && (mode !== "ol-web-fullscreen" || Math.abs(box.height - innerHeight) <= 1)
    }, mode))
    await checkFit()
    await page.keyboard.press("Escape")
    await page.locator(".ol-mediaplayer:not(.is-theater)").waitFor()
  }
  await page.mouse.move(355,320); await page.locator("media-captions-button").click(); await media.evaluate(v=>{v.currentTime=8})
  const subtitle = () => media.evaluate(v=>Array.from(v.textTracks).some(t=>t.mode!=="disabled" && t.activeCues?.[0]?.text==="OpenList subtitle"))
  await until("SRT cue",subtitle)
  const quality = async index=>{
    await page.locator(".ol-vjs-fit").hover()
    await page.locator(".video-controls-settings-button").click()
    await page.locator(".ol-quality-trigger").click()
    await page.locator(".ol-quality-item").nth(index).click()
  }
  await quality(1)
  await until("HLS playback",()=>media.evaluate(v=>v.localName==="hlsjs-video" && !v.paused && v.currentTime>8))
  assert.ok(segments > 0, "Expected FFmpeg HLS segments")
  await until("HLS danmaku",ink)
  await until("HLS subtitles",subtitle)
  await quality(0)
  await until("original",()=>media.evaluate(v=>v.localName==="video" && !v.paused && v.currentTime>8))
  // 仅改测试请求中的音轨序号，让真实转码端点返回 415，保留网络和重试链路。
  await page.route("**/*",route=>{
    const u=new URL(route.request().url())
    if(u.searchParams.get("type")==="hls") {
      u.searchParams.set("audio","999")
      return route.continue({url:u.href})
    }
    return route.continue()
  })
  const position = await media.evaluate(v=>v.currentTime)
  await quality(1)
  await until("fallback",()=>media.evaluate(v=>v.localName==="video" && !v.paused && v.currentTime>8))
  assert.ok(await media.evaluate(v=>v.currentTime) >= position - 0.5, "Fallback lost position")
  assert.deepEqual([...new Set(failures)],[null,"1","2"])
  await until("fallback subtitles",subtitle)
  await until("fallback danmaku",ink)
  await media.evaluate(v=>v.pause())
  const locate = () => api("/media/playback/locate",{path:"/test/"+name+".mp4"})
  const {item_id} = await locate()
  await until("progress saved",async()=> (await locate()).progress_seconds>=8)
  const embedded = page.locator("video > track[src*='type=vtt']").first()
  await embedded.evaluate(el=>{el.track.mode="hidden"})
  await until("embedded VTT",()=>embedded.evaluate(el=>el.track.cues?.[0]?.text==="Embedded subtitle"))
  await page.goto(base+"/media/item/"+item_id+"?start=resume",{waitUntil:"domcontentloaded"})
  await until("library resume",()=>media.evaluate(v=>v.currentTime>=8))
  await until("library danmaku",ink)
  await until("library subtitle",()=>media.evaluate(v=>Array.from(v.textTracks).some(t=>t.label.endsWith(".srt"))))
  await media.evaluate(v=>{Array.from(v.textTracks).find(t=>t.label.endsWith(".srt")).mode="showing"})
  await until("library SRT cue",subtitle)
  await page.route("**/playback/resolve", route => route.fulfill({
    json: { code: 200, data: { enabled: false, qualities: [{ id: "720p", label: "720P" }] } },
  }))
  await page.reload()
  await page.locator(".ol-vjs-fit").hover()
  await page.locator(".video-controls-settings-button").click()
  await page.locator(".media-settings-menu-trigger").waitFor()
  assert.equal(await page.locator(".ol-quality-trigger, .ol-quality-panel").count(), 0)
  assert.equal(await page.locator(".ol-stage-actions").innerText(), "")
  assert.deepEqual(errors,[])
} catch(e) {
  console.error("Inspect isolated server log:",join(dir,"server.log"))
  throw e
} finally {
  try { await browser?.close() } finally { server.kill() }
}

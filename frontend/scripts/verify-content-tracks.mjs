import assert from "node:assert/strict"
import { appendFileSync } from "node:fs"
import { chromium } from "playwright"

const [base, item, mode, neighbor, playlist] = process.argv.slice(2)
const token = process.env.OPENLIST_TRACK_EDGE_TOKEN || ""
assert.equal(new URL(base).hostname, "127.0.0.1")
assert.notEqual(new URL(base).port, "5244")
assert([item, neighbor, playlist].every(v => /^\d+$/.test(v)))
assert(["primary","primary-owner","tampered","hidden","extra","denied","playlist"].includes(mode))
const browser = await chromium.launch({ headless: true, channel: "msedge", args: ["--autoplay-policy=no-user-gesture-required"] })
try {
  for (const theme of ["light","dark"]) for (const width of [390,1440]) {
    const page = await browser.newPage({ locale: "en-US", viewport: { width, height: 900 } })
    const errors = [], forbidden = [], tracks = [], streams = [], responses = []
    page.on("pageerror", e => errors.push(String(e).replaceAll(token || "NO_TOKEN_MATCH", "<redacted>")))
    page.on("request", req => {
      const u = new URL(req.url())
      if (!["http:", "https:"].includes(u.protocol)) return
      if (u.origin !== base) forbidden.push("remote:" + u.origin)
      if (u.pathname.startsWith("/d/") || u.pathname.startsWith("/p/") || u.pathname.includes("/thumb") ||
          /^\/api\/fs\/(?:get|playback|video)/.test(u.pathname) ||
          /\/(?:sprite|danmaku\/bili|subtitles\/search|playback\/locate|mpv|signature)(?:\/|$)/.test(u.pathname))
        forbidden.push(req.method()+" "+u.pathname)
      if (/\/api\/media\/items\/\d+\/(?:danmaku|subtitles)(?:\/raw)?$/.test(u.pathname)) {
        if(req.method()!=="GET") forbidden.push(req.method()+" "+u.pathname)
        if(u.pathname.endsWith("/raw")) {
          const key=u.searchParams.get("file")
          if(!/^published:[0-9a-f]{32}$/.test(key||"")) forbidden.push("non-evidence raw request")
          tracks.push({kind:u.pathname.includes("/subtitles/")?"subtitle":"danmaku",id:u.pathname.split("/")[4]})
        }
      }
      if (/\/api\/media\/items\/\d+\/stream$/.test(u.pathname)) {
        streams.push({id:u.pathname.split("/")[4],auth:Boolean(u.searchParams.get("access_token"))})
      }
    })
    page.on("response", response => {
      const u = new URL(response.url())
      if (/\/api\/media\/items\/\d+\/(?:subtitles|danmaku)\/raw$/.test(u.pathname))
        responses.push({kind:u.pathname.includes("/subtitles/")?"subtitle":"danmaku",status:response.status()})
      if (/\/api\/media\/items\/\d+\/stream$/.test(u.pathname) && [200,206].includes(response.status()) &&
          response.headers()["cache-control"] !== "no-store") forbidden.push("protected stream cacheable")
    })
    await page.addInitScript(({token,theme}) => {
      if(token) localStorage.setItem("token",token); else localStorage.removeItem("token")
      localStorage.setItem("lang","en")
      localStorage.setItem("theme-mode",theme)
      localStorage.removeItem("player_danmaku")
      localStorage.setItem("media.layout","detail")
    }, {token,theme})
    if (mode==="playlist") {
      await page.goto(base + "/media/playlists/" + playlist)
      await page.getByRole("button",{name:"Play from first",exact:true}).click({timeout:20000})
    } else await page.goto(base + "/media/play/" + item+"?start=begin")
    if (mode==="denied") {
      await page.locator(".ol-media-immersive-empty").waitFor({timeout:20000})
      await page.waitForFunction(() => document.querySelector(".ol-media-immersive-empty")?.textContent?.includes("No"))
      assert.equal(await page.locator(".ol-vjs-host").count(),0)
      assert.equal(streams.length,0)
      assert.equal(tracks.length,0)
    } else {
      const host=page.locator(".ol-vjs-host")
      await host.waitFor({timeout:20000})
      const media=page.locator("ol-lazy-video video")
      await media.waitFor({state:"attached",timeout:20000})
      await media.evaluate(el => new Promise((resolve,reject) => {
        if(el.readyState>=2) return resolve()
        const timer=setTimeout(()=>reject(new Error("video did not decode")),15000)
        el.addEventListener("loadeddata",()=>{clearTimeout(timer);resolve()},{once:true})
      })).catch(async err => {
        const state=await media.evaluate(el => {
          const native=el.querySelector("video")||el.shadowRoot?.querySelector("video")
          return {ready:el.readyState,native: native ? {ready:native.readyState,error:native.error?.code,network:native.networkState,src: Boolean(native.currentSrc)}:null,
            error:el.error?.code,network:el.networkState,childTags:[...el.children].map(c=>c.tagName),shadowTags:[...(el.shadowRoot?.children||[])].map(c=>c.tagName),problem:document.querySelector(".ol-mediaplayer-problem")?.textContent}
        })
        throw new Error("video fixture decode: "+JSON.stringify({state,streams,tracks,forbidden,errors})+" "+err.message)
      })
      const expected = mode==="primary" || mode==="primary-owner" ? 2 : 1
      await page.waitForFunction(n=>document.querySelector("ol-lazy-video video")?.querySelectorAll("track").length===n,expected)
      const captions=page.locator("ol-video-skin").locator("media-captions-button")
      await host.hover()
      if (await captions.isVisible()) await captions.click({timeout:10000})
      else {
        const skin=page.locator("ol-video-skin")
        await skin.locator(".video-controls-settings-button").click({timeout:10000})
        await skin.locator("media-menu-item.media-menu-trigger-item").filter({has:page.locator('media-text[token="menu.captions"]')}).click({timeout:10000})
        await skin.locator("media-captions-radio-group media-menu-radio-item").nth(1).click({timeout:10000})
      }
      await page.waitForFunction(()=>[...document.querySelector("ol-lazy-video video").textTracks].some(track=>track.mode==="showing"))
      await page.keyboard.press("Escape")
      // Verify WebVTT is decoded into actual browser TextTrack cues, not just fetched.
      const cues=await media.evaluate(async el => {
        const tracks=Array.from(el.querySelectorAll("track"))
        for(const track of tracks) if(track.track.mode==="disabled") track.track.mode="hidden"
        await Promise.all(tracks.map(track => new Promise((resolve,reject)=>{
          if(track.readyState===2) return resolve()
          const timer=setTimeout(()=>reject(new Error("caption did not decode")),8000)
          track.addEventListener("load",()=>{clearTimeout(timer);resolve()},{once:true})
          track.addEventListener("error",()=>{clearTimeout(timer);reject(new Error("caption decode failed"))},{once:true})
        })))
        return tracks.flatMap(track=>Array.from(track.track.cues||[]).map(c=>c.text)).sort()
      })
      const want=mode==="extra"||mode==="playlist"?["Private"]:mode==="hidden"||mode==="tampered"?["Second"]:["First","Second"]
      assert.deepEqual(cues,want)
      await media.evaluate(el => {el.pause();el.currentTime=1.6})
      const canvas=page.locator(".ol-danmaku-canvas")
      await canvas.waitFor({timeout:12000})
      await page.waitForFunction(()=>{
        const c=document.querySelector(".ol-danmaku-canvas")
        if(!c?.width||!c.height)return false
        return c.getContext("2d").getImageData(0,0,c.width,c.height).data.some((v,i)=>i%4===3 && v>0)
      },{},{timeout:10000})
      // Settings menu opens the local-only panel: no external pull/save/clear controls.
      await host.hover()
      await page.locator("ol-video-skin").locator(".video-controls-settings-button").click({timeout:10000})
      for (const selector of ['[data-panel="tools"]','[data-panel="info"]','[data-panel="quality"]','media-cast-button']) {
        const control=page.locator("ol-video-skin").locator(selector)
        if(await control.count()) assert.equal(await control.isVisible(),false,selector)
      }
      await page.locator("ol-video-skin").locator('[data-panel="danmaku"]').click({timeout:10000})
      const panel=page.locator(".ol-danmaku-panel")
      await panel.waitFor()
      assert.equal(await panel.locator(".ol-danmaku-online").count(),0)
      const toggle=panel.getByRole("checkbox",{name:"Show danmaku"})
      assert(await toggle.isChecked())
      await toggle.uncheck()
      await page.waitForFunction(()=>{
        const c=document.querySelector(".ol-danmaku-canvas")
        return c?.width&&c.height&&!c.getContext("2d").getImageData(0,0,c.width,c.height).data.some((v,i)=>i%4===3 && v>0)
      })
      await toggle.check()
      await panel.locator(".ol-danmaku-close").click()
      assert.equal(await page.locator(".ol-player-external").count(),0)
      assert(await streams.some(s=>s.id===item && s.auth===Boolean(token)))
      assert(tracks.some(t=>t.kind==="subtitle"&&t.id===item))
      assert(tracks.some(t=>t.kind==="danmaku"&&t.id===item))
      if(mode==="tampered") assert(responses.some(r=>r.kind==="subtitle"&&r.status===404))
      if(mode==="hidden") assert.equal(responses.filter(r=>r.kind==="subtitle").length,1)
      if(Number(neighbor)>0 && mode==="primary") {
        // Navigation in the same context removes old player and evidence.
        await page.goto(base+"/media/play/"+neighbor+"?start=begin")
        await page.locator("ol-lazy-video video").waitFor({state:"attached",timeout:20000})
        await page.waitForFunction(()=>document.querySelector("ol-lazy-video video")?.querySelectorAll("track").length===1)
        assert.equal(await page.locator(".ol-danmaku-canvas").count(),0)
      }
    }
    assert.equal(await page.locator("html").evaluate(e=>e.classList.contains("dark")),theme==="dark")
    assert.equal(await page.evaluate(()=>document.documentElement.scrollWidth>innerWidth+2),false)
    assert.deepEqual(forbidden,[])
    assert.deepEqual(errors,[])
    const result=JSON.stringify({mode,theme,width,streams:streams.length,tracks:tracks.length,result:"pass"})
    console.log(result)
    if(process.env.OPENLIST_TRACK_EDGE_REPORT) appendFileSync(process.env.OPENLIST_TRACK_EDGE_REPORT,result+"\n")
    await page.close()
  }
} finally { await browser.close() }

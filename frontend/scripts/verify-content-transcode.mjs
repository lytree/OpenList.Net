import assert from "node:assert/strict"
import { appendFileSync } from "node:fs"
import { chromium } from "playwright"
const [base,item,file,mode,playlist] = process.argv.slice(2)
const token = process.env.OPENLIST_TRANSCODE_EDGE_TOKEN || ""
const prefix = "/api/media/playback/protected"
assert.equal(new URL(base).hostname,"127.0.0.1")
assert.notEqual(new URL(base).port,"5244")
assert([item,file,playlist].every(v=>/^\d+$/.test(v)))
assert(["owner","guest","denied","unsupported","playlist"].includes(mode))
const browser=await chromium.launch({headless:true,channel:"msedge",args:["--autoplay-policy=no-user-gesture-required"]})
try {
  for (const theme of ["light","dark"]) for (const width of [390,1440]) {
    const page=await browser.newPage({locale:"en-US",viewport:{width,height:900}})
    const errors=[],bad=[],requests=[]
    page.on("pageerror",()=>errors.push("page error"))
    page.on("request",r=>{
      const u=new URL(r.url())
      if (!["http:","https:"].includes(u.protocol))return
      if(u.origin!==base)bad.push("external")
      if(u.pathname.startsWith("/d/")||u.pathname.startsWith("/p/")||
        /\/api\/fs\/(?:video|playback|resolve)/.test(u.pathname))bad.push("legacy path")
      if(u.pathname.startsWith(prefix)){
        requests.push({path:u.pathname,auth:!!r.headers().authorization})
        if(u.pathname.endsWith("/transcode-stream")&&
          (!/^\?grant=[a-f0-9]{64}$/.test(u.search)||r.headers().authorization))bad.push("bad scoped URL")
      }
    })
    await page.addInitScript(({token,theme})=>{
      if(token)localStorage.setItem("token",token);else localStorage.removeItem("token")
      localStorage.setItem("lang","en");localStorage.setItem("theme-mode",theme)
      localStorage.setItem("media.layout","detail")
    },{token,theme})
    if(mode==="playlist"){
      await page.goto(base+"/media/playlists/"+playlist)
      await page.getByRole("button",{name:"Play from first",exact:true}).click({timeout:20000})
    } else await page.goto(base+"/media/play/"+item+"?start=begin")
    let decoded=0,dropped=0
    const button=page.locator(".ol-player-compatibility")
    if(mode==="denied"){
      await page.locator(".ol-media-immersive-empty").waitFor({timeout:20000})
      assert.equal(await page.locator(".ol-vjs-host").count(),0)
      assert.equal(await button.count(),0)
    }else {
      const host=page.locator(".ol-vjs-host");await host.waitFor({timeout:20000})
      if(mode==="guest"||mode==="unsupported"){
        assert.equal(await button.count(),0)
      }else{
        const media=page.locator("ol-lazy-video video")
        await media.waitFor({state:"attached",timeout:20000})
        await media.evaluate(el=>new Promise((resolve,reject)=>{
          if(el.readyState>=2)return resolve()
          const timer=setTimeout(()=>reject(new Error("original decode timeout")),15000)
          el.addEventListener("loadeddata",()=>{clearTimeout(timer);resolve()},{once:true})
        }))
        await media.evaluate(el=>{el.pause();el.playbackRate=1.25;el.currentTime=1})
        await page.waitForFunction(()=>{const el=document.querySelector("ol-lazy-video video");return el&&!el.seeking&&el.currentTime>=.8})
        await host.hover()
        assert.equal(requests.length,0)
        await button.click({timeout:15000})
        await page.waitForFunction(()=>{const v=document.querySelector("ol-lazy-video video");return v&&v.currentSrc.includes("/transcode-stream?grant=")&&v.readyState>=2},{},{timeout:45000})
        await page.waitForFunction(()=>{const v=document.querySelector("ol-lazy-video video");return v&&v.paused&&!v.seeking&&v.currentTime>=.8&&v.currentTime<=1.3})
        assert.equal(await button.getAttribute("aria-pressed"),"true")
        const state=await media.evaluate(el=>({url:el.currentSrc,time:el.currentTime,rate:el.playbackRate,paused:el.paused}))
        assert.equal(state.rate,1.25)
        assert(state.paused&&!state.url.includes(token))
        const read=await page.evaluate(async url=>{
          const r=await fetch(url,{headers:{Range:"bytes=0-31"},credentials:"omit",cache:"no-store"})
          return {code:r.status,cache:r.headers.get("cache-control"),len:(await r.arrayBuffer()).byteLength}
        },state.url)
        assert.deepEqual(read,{code:206,cache:"no-store",len:32})
        const quality=await media.evaluate(el=>new Promise(async(resolve,reject)=>{
          // Speed preservation was verified above. Measure normal-speed
          // playback separately; 59.94fps × 1.25 can exceed a 60Hz display.
          el.playbackRate=1
          const initial=el.getVideoPlaybackQuality()
          await el.play().catch(reject)
          let frames=0
          const timeout=setTimeout(()=>reject(new Error("compat frame decode timeout")),10000)
          function step(){frames++;if(frames>=12){clearTimeout(timeout);el.pause();const q=el.getVideoPlaybackQuality();resolve({frames:q.totalVideoFrames-initial.totalVideoFrames,dropped:q.droppedVideoFrames-initial.droppedVideoFrames})}else el.requestVideoFrameCallback(step)}
          el.requestVideoFrameCallback(step)
        }))
        decoded=quality.frames;dropped=quality.dropped;assert(decoded>=12)
        await host.hover();await button.click()
        await page.waitForFunction(()=>{const v=document.querySelector("ol-lazy-video video");return v&&!v.currentSrc.includes("/transcode-stream?grant=")&&v.readyState>=2})
        assert.equal(await button.getAttribute("aria-pressed"),"false")
        await page.waitForFunction(async url=>(await fetch(url,{credentials:"omit",cache:"no-store"})).status===404,state.url)
        // Explicit generation and actual server revoke; then force the media
        // error to exercise the exact fallback without waiting for a tiny file's buffer to empty.
        await host.hover();await button.click()
        await page.waitForFunction(()=>{const v=document.querySelector("ol-lazy-video video");return v&&v.currentSrc.includes("/transcode-stream?grant=")&&v.readyState>=2},{},{timeout:45000})
        const revokedUrl=await media.evaluate(el=>el.currentSrc)
        await page.evaluate(async ({url,prefix,token})=>{
          const grant=new URL(url).searchParams.get("grant")
          await fetch(prefix+"/revoke",{method:"POST",headers:{Authorization:token,"Content-Type":"application/json"},body:JSON.stringify({token:grant})})
          document.querySelector("ol-lazy-video video")?.dispatchEvent(new Event("error"))
        },{url:revokedUrl,prefix,token})
        await page.waitForFunction(()=>{const v=document.querySelector("ol-lazy-video video");return v&&!v.currentSrc.includes("/transcode-stream?grant=")&&v.readyState>=2})
        assert.equal(await button.getAttribute("aria-pressed"),"false")
        assert(requests.some(r=>r.path===prefix+"/transcode"&&r.auth))
      }
    }
    if(mode==="guest"||mode==="denied"||mode==="unsupported")assert.equal(requests.length,0)
    assert.equal(await page.locator("html").evaluate(e=>e.classList.contains("dark")),theme==="dark")
    assert.equal(await page.evaluate(()=>document.documentElement.scrollWidth>innerWidth+2),false)
    assert.deepEqual(errors,[]);assert.deepEqual(bad,[])
    const result=JSON.stringify({mode,theme,width,requests:requests.length,decoded,dropped,result:"pass"})
    console.log(result);if(process.env.OPENLIST_TRANSCODE_EDGE_REPORT)appendFileSync(process.env.OPENLIST_TRANSCODE_EDGE_REPORT,result+"\n")
    await page.close()
  }
} finally {await browser.close()}

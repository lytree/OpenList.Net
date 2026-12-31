import assert from "node:assert/strict"
import { appendFileSync } from "node:fs"
import { chromium } from "playwright"
const [base,item,file,mode,playlist] = process.argv.slice(2)
const token=process.env.OPENLIST_HLS_EDGE_TOKEN||""
const prefix="/api/media/playback/protected"
assert.equal(new URL(base).hostname,"127.0.0.1");assert.notEqual(new URL(base).port,"5244")
assert([item,file,playlist].every(v=>/^\d+$/.test(v)))
assert(["owner","guest","denied","playlist","large-owner"].includes(mode))
const large=mode==="large-owner",initialTime=large?1.5:9,seekTime=large?8:45
const browser=await chromium.launch({headless:true,channel:"msedge",args:["--autoplay-policy=no-user-gesture-required"]})
try {
  for(const theme of (process.env.OPENLIST_HLS_EDGE_QUICK?["light"]:["light","dark"]))for(const width of (process.env.OPENLIST_HLS_EDGE_QUICK?[390]:[390,1440])){
    const page=await browser.newPage({locale:"en-US",viewport:{width,height:900}})
    const errors=[],bad=[],requests=[],parts=new Set(),statuses=[]
    const trace=async(label)=>{
      if(!process.env.OPENLIST_HLS_EDGE_DEBUG)return
      const state=await page.evaluate(()=>{
        const {host,tech,video}=window.__media?.()??{}
        return {src:host?.getAttribute("src")?.split("?")[0],tag:tech?.localName,ready:video?.readyState,
          media:video?.currentSrc?.split("?")[0].replace(/blob:.*/,"blob:"),time:tech?.currentTime,
          error:video?.error?.code,button:document.querySelector(".ol-player-compatibility")?.textContent,
          problem:document.querySelector(".ol-mediaplayer-problem")?.textContent}
      }).catch(()=>({state:"unavailable"}))
      appendFileSync(process.env.OPENLIST_HLS_EDGE_DEBUG,JSON.stringify({label,mode,theme,width,state,requests,statuses,bad,errors})+"\n")
    }
    page.on("pageerror",()=>errors.push("page error"))
    page.on("request",r=>{
      const u=new URL(r.url())
      if(!["http:","https:"].includes(u.protocol))return
      if(u.origin!==base)bad.push("external")
      if(u.pathname.startsWith("/d/")||u.pathname.startsWith("/p/")||/\/api\/fs\/(?:video|playback|resolve)/.test(u.pathname))bad.push("legacy")
      if(u.pathname.startsWith(prefix)){
        requests.push(u.pathname)
        if(u.pathname.startsWith(prefix+"/hls/")){
          if(!/^\?grant=[a-f0-9]{64}$/.test(u.search)||r.headers().authorization)bad.push("invalid HLS capability")
          if(/\/s\d+\.m4s$/.test(u.pathname))parts.add(u.pathname.split("/").at(-1))
        }
      }
    })
    page.on("response",r=>{const u=new URL(r.url());if(u.pathname.startsWith(prefix))statuses.push({path:u.pathname.split("/").at(-1),code:r.status()})})
    await page.addInitScript(({token,theme})=>{
      if(token)localStorage.setItem("token",token);else localStorage.removeItem("token")
      localStorage.setItem("lang","en");localStorage.setItem("theme-mode",theme);localStorage.setItem("media.layout","detail")
      window.__media=()=>{
        const host=document.querySelector("ol-lazy-video");const tech=host?.firstElementChild
        return {host,tech,video:tech?.querySelector("video")??tech?.shadowRoot?.querySelector("video")??tech}
      }
    },{token,theme})
    if(mode==="playlist"){
      await page.goto(base+"/media/playlists/"+playlist)
      await page.getByRole("button",{name:"Play from first",exact:true}).click({timeout:20000})
    }else await page.goto(base+"/media/play/"+item+"?start=begin")
    const button=page.locator(".ol-player-compatibility")
    let frames=0,dropped=0
    if(mode==="denied"){
      await page.locator(".ol-media-immersive-empty").waitFor({timeout:20000})
      assert.equal(await button.count(),0);assert.equal(await page.locator(".ol-vjs-host").count(),0)
    }else{
      const host=page.locator(".ol-vjs-host");await host.waitFor({timeout:20000})
      if(mode==="guest")assert.equal(await button.count(),0)
      else{
        await page.waitForFunction(()=>window.__media().video?.readyState>=2,{},{timeout:20000})
        if(large)assert.equal(await page.locator(".ol-player-external").count(),0)
        await page.evaluate(time=>{const {tech}=window.__media();tech.pause();tech.currentTime=time;tech.playbackRate=1.25},initialTime)
        await page.waitForFunction(time=>{const {tech}=window.__media();return tech&&!tech.seeking&&Math.abs(tech.currentTime-time)<.4},initialTime)
        await host.hover()
        assert.match(await button.innerText(),/Segmented compatibility|分片兼容转码/)
        await trace("original ready")
        await button.click({timeout:15000})
        try{
          await page.waitForFunction(()=>{const {host,video}=window.__media();return host?.getAttribute("src")?.includes("/hls/index.m3u8?grant=")&&video?.readyState>=2},{},{timeout:process.env.OPENLIST_HLS_EDGE_QUICK?25000:90000})
        }catch(e){await trace("switch timeout");throw e}
        await trace("HLS ready")
        await page.waitForFunction(time=>{const {tech}=window.__media();return tech.paused&&!tech.seeking&&Math.abs(tech.currentTime-time)<.5},initialTime,{timeout:20000})
        assert.equal(await button.getAttribute("aria-pressed"),"true")
        const state=await page.evaluate(()=>{const {host,tech,video}=window.__media();return {manifest:host.getAttribute("src"),time:tech.currentTime,rate:tech.playbackRate,actual:video.currentSrc}})
        assert.equal(state.rate,1.25)
        assert(state.manifest.startsWith(base+prefix+"/hls/index.m3u8?grant=")&&!state.manifest.includes(token))
        assert(statuses.some(r=>r.path==="index.m3u8"&&r.code===200))
        assert(statuses.some(r=>r.path==="init.mp4"&&[200,206].includes(r.code)))

        await page.evaluate(time=>{const {tech}=window.__media();tech.playbackRate=1;tech.currentTime=time},seekTime)
        await page.waitForFunction(time=>{const {tech,video}=window.__media();return !tech.seeking&&Math.abs(tech.currentTime-time)<.5&&video.readyState>=2},seekTime,{timeout:20000})
        const quality=await page.evaluate(()=>new Promise(async(resolve,reject)=>{
          const {tech,video}=window.__media(),before=video.getVideoPlaybackQuality()
          await tech.play().catch(reject)
          let count=0;const timeout=setTimeout(()=>reject(new Error("HLS decode timeout")),10000)
          function tick(){if(++count>=12){clearTimeout(timeout);tech.pause();const q=video.getVideoPlaybackQuality();resolve({frames:q.totalVideoFrames-before.totalVideoFrames,dropped:q.droppedVideoFrames-before.droppedVideoFrames})}else video.requestVideoFrameCallback(tick)}
          video.requestVideoFrameCallback(tick)
        }))
        frames=quality.frames;dropped=quality.dropped;assert(frames>=12);assert(parts.size>=2);assert(large?parts.has("s2.m4s"):(parts.has("s11.m4s")||parts.has("s12.m4s")||parts.has("s10.m4s")),"seek did not fetch later fragment")
        await host.hover();await button.click()
        await page.waitForFunction(()=>{const {host,video}=window.__media();return !host?.getAttribute("src")?.includes("/hls/index.m3u8?grant=")&&video?.readyState>=2})
        assert.equal(await button.getAttribute("aria-pressed"),"false")
        await page.waitForFunction(async url=>(await fetch(url,{credentials:"omit",cache:"no-store"})).status===404,state.manifest)
        // Revoke the second explicit session, then trigger the player's real
        // failure path (the small fixture may already be fully buffered).
        await host.hover();await trace("second before");await button.click()
        await trace("second clicked")
        try { await page.waitForFunction(()=>{const {host,video}=window.__media();return host?.getAttribute("src")?.includes("/hls/index.m3u8?grant=")&&video?.readyState>=2},{},{timeout:process.env.OPENLIST_HLS_EDGE_QUICK?30000:90000}) }
        catch(e){await trace("second switch timeout");throw e}
        const second=await page.evaluate(()=>window.__media().host.getAttribute("src"))
        await page.evaluate(async ({url,prefix,token})=>{
          const grant=new URL(url).searchParams.get("grant")
          const r=await fetch(prefix+"/revoke",{method:"POST",headers:{Authorization:token,"Content-Type":"application/json"},body:JSON.stringify({token:grant})})
          if(r.status!==200)throw new Error("isolated revoke failed")
          window.__media().tech.dispatchEvent(new Event("error"))
        },{url:second,prefix,token})
        await page.waitForFunction(()=>{const {host,video}=window.__media();return !host?.getAttribute("src")?.includes("/hls/index.m3u8?grant=")&&video?.readyState>=2})
        assert.equal(await button.getAttribute("aria-pressed"),"false")
        assert(requests.includes(prefix+"/hls"))
      }
    }
    if(mode==="guest"||mode==="denied")assert.equal(requests.length,0)
    assert.equal(await page.locator("html").evaluate(e=>e.classList.contains("dark")),theme==="dark")
    assert.equal(await page.evaluate(()=>document.documentElement.scrollWidth>innerWidth+2),false)
    assert.deepEqual(errors,[]);assert.deepEqual(bad,[])
    const outcome=JSON.stringify({mode,theme,width,requests:requests.length,parts:parts.size,frames,dropped,result:"pass"})
    console.log(outcome);if(process.env.OPENLIST_HLS_EDGE_REPORT)appendFileSync(process.env.OPENLIST_HLS_EDGE_REPORT,outcome+"\n")
    await page.close()
  }
}finally{await browser.close()}

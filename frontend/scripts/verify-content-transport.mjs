import assert from "node:assert/strict"
import { appendFileSync } from "node:fs"
import { chromium } from "playwright"
const [base,item,file,mode,playlist] = process.argv.slice(2)
const token = process.env.OPENLIST_TRANSPORT_EDGE_TOKEN || ""
const prefix = "/api/media/playback/protected"
assert.equal(new URL(base).hostname,"127.0.0.1")
assert.notEqual(new URL(base).port,"5244")
assert([item,file,playlist].every(v=>/^\d+$/.test(v)))
assert(["owner","guest","denied","playlist"].includes(mode))
const browser=await chromium.launch({headless:true,channel:"msedge",args:["--autoplay-policy=no-user-gesture-required"]})
try {
  for (const theme of ["light","dark"]) for (const width of [390,1440]) {
    const page=await browser.newPage({locale:"en-US",viewport:{width,height:900}})
    const errors=[],bad=[],grants=[]
    page.on("pageerror",()=>errors.push("page error"))
    page.on("request",r=>{
      const u=new URL(r.url())
      if (!["http:","https:"].includes(u.protocol))return
      if (u.origin!==base)bad.push("external request")
      if (u.pathname.startsWith("/d/")||u.pathname.startsWith("/p/")||
          /\/api\/media\/playback\/(?:mpv|locate|signature)(?:\/|$)/.test(u.pathname)) bad.push("legacy consumer")
      if (u.pathname.startsWith(prefix)) {
        if (u.searchParams.has("access_token"))bad.push("JWT in URL")
        grants.push({path:u.pathname,authorization:!!r.headers().authorization})
      }
    })
    await page.addInitScript(({token,theme})=>{
      if(token)localStorage.setItem("token",token);else localStorage.removeItem("token")
      localStorage.setItem("lang","en");localStorage.setItem("theme-mode",theme)
      localStorage.setItem("media.layout","detail")
      window.__prompts=[]
      window.__copied=""
      window.prompt=(message,value)=>{window.__prompts.push({message,value});return window.__cancel?null:value}
      Object.defineProperty(navigator,"clipboard",{value:{writeText:async value=>{window.__copied=value}},configurable:true})
      window.alert=()=>{window.__alerted=true}
    },{token,theme})
    if(mode==="playlist"){
      await page.goto(base+"/media/playlists/"+playlist)
      await page.getByRole("button",{name:"Play from first",exact:true}).click({timeout:20000})
    } else await page.goto(base+"/media/play/"+item+"?start=begin")
    if(mode==="denied"){
      await page.locator(".ol-media-immersive-empty").waitFor({timeout:20000})
      assert.equal(await page.locator(".ol-vjs-host").count(),0)
      assert.equal(await page.locator(".ol-player-external").count(),0)
    } else {
      const host=page.locator(".ol-vjs-host");await host.waitFor({timeout:20000})
      const media=page.locator("ol-lazy-video video");await media.waitFor({state:"attached",timeout:20000})
      await media.evaluate(el=>new Promise((resolve,reject)=>{
        if(el.readyState>=2)return resolve()
        const timer=setTimeout(()=>reject(new Error("video did not decode")),15000)
        el.addEventListener("loadeddata",()=>{clearTimeout(timer);resolve()},{once:true})
      }))
      await media.evaluate(el=>el.pause())
      await host.hover()
      assert.equal(grants.length,0)
      if(mode==="guest")assert.equal(await page.locator(".ol-player-external").count(),0)
      else {
        await page.locator(".ol-player-external").click({timeout:15000})
        const items=page.getByRole("menuitem")
        await items.first().waitFor()
        assert.equal(await items.count(),2)
        assert.match(await items.nth(0).innerText(),/Copy temporary URL|复制临时直链/)
        assert.match(await items.nth(1).innerText(),/Local mpv|本机 mpv/)
        await items.nth(0).click()
        await page.waitForFunction(()=>window.__prompts.length===1&&!!window.__copied)
        const direct=await page.evaluate(()=>window.__copied)
        assert(new RegExp("^"+base.replaceAll(".","\\.")+prefix+"/direct-stream\\?grant=[a-f0-9]{64}$").test(direct),"invalid scoped URL")
        assert(!direct.includes(token)&&!direct.includes(".mp4"))
        const read=await page.evaluate(async url=>{
          const response=await fetch(url,{headers:{Range:"bytes=0-31"},cache:"no-store",credentials:"omit"})
          return {status:response.status,cache:response.headers.get("cache-control"),length:(await response.arrayBuffer()).byteLength}
        },direct)
        assert.deepEqual(read,{status:206,cache:"no-store",length:32})
        // Direct capability is secret: neither it nor the session token goes into logs or the report.
        await page.evaluate(async ({prefix,direct,token})=>{await fetch(prefix+"/revoke",{method:"POST",headers:{Authorization:token,"Content-Type":"application/json"},body:JSON.stringify({token:new URL(direct).searchParams.get("grant")})})},{prefix,direct,token})
        await host.hover()
        await page.locator(".ol-player-external").click()
        await items.nth(1).click()
        await page.waitForFunction(()=>window.__prompts.length===2)
        const handoff=await page.evaluate(()=>window.__prompts[1].value)
        assert(/^[a-f0-9]{64}$/.test(handoff)&&!handoff.includes(token))
        const consumed=await page.evaluate(async ({prefix,handoff,token})=>{
          const response=await fetch(prefix+"/mpv/consume",{method:"POST",headers:{Authorization:token,"Content-Type":"application/json"},body:JSON.stringify({code:handoff})})
          const json=await response.json()
          if(response.status!==200)return false
          const {url,token:grant}=json.data
          const ranged=await fetch(url,{headers:{"X-OpenList-Playback-Grant":grant,Range:"bytes=0-15"},credentials:"omit",cache:"no-store"})
          const repeated=await fetch(prefix+"/mpv/consume",{method:"POST",headers:{Authorization:token,"Content-Type":"application/json"},body:JSON.stringify({code:handoff})})
          await fetch(prefix+"/revoke",{method:"POST",headers:{Authorization:token,"Content-Type":"application/json"},body:JSON.stringify({token:grant})})
          return url===prefix+"/mpv-stream"&&ranged.status===206&&(await ranged.arrayBuffer()).byteLength===16&&repeated.status===404
        },{prefix,handoff,token})
        assert(consumed)
        await page.evaluate(()=>{window.__cancel=true})
        await host.hover();await page.locator(".ol-player-external").click();await items.nth(0).click()
        await page.waitForFunction(()=>window.__prompts.length===3)
        const canceled=await page.evaluate(()=>window.__prompts[2].value)
        await page.waitForFunction(async url=>(await fetch(url,{credentials:"omit",cache:"no-store"})).status===404,canceled)
        assert(!await page.evaluate(()=>window.__alerted))
        assert(grants.every(r=>r.authorization===!r.path.endsWith("-stream")))
      }
    }
    assert.equal(await page.locator("html").evaluate(e=>e.classList.contains("dark")),theme==="dark")
    assert.equal(await page.evaluate(()=>document.documentElement.scrollWidth>innerWidth+2),false)
    assert.deepEqual(errors,[]);assert.deepEqual(bad,[])
    const result=JSON.stringify({mode,theme,width,requests:grants.length,result:"pass"})
    console.log(result);if(process.env.OPENLIST_TRANSPORT_EDGE_REPORT)appendFileSync(process.env.OPENLIST_TRANSPORT_EDGE_REPORT,result+"\n")
    await page.close()
  }
} finally {await browser.close()}

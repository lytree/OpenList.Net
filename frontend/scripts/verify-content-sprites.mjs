import assert from "node:assert/strict"
import { appendFileSync } from "node:fs"
import { chromium } from "playwright"

const [base,item,file,mode,playlist] = process.argv.slice(2)
const token = process.env.OPENLIST_SPRITE_EDGE_TOKEN || ""
assert.equal(new URL(base).hostname,"127.0.0.1")
assert.notEqual(new URL(base).port,"5244")
assert([item,file,playlist].every(v=>/^\d+$/.test(v)))
assert(["primary","owner","tampered","hidden","extra","denied","playlist"].includes(mode))
const browser=await chromium.launch({headless:true,channel:"msedge",args:["--autoplay-policy=no-user-gesture-required"]})
try {
  for(const theme of ["light","dark"]) for(const width of [390,1440]) {
    const page=await browser.newPage({locale:"en-US",viewport:{width,height:900}})
    const errors=[],forbidden=[],sprites=[],streams=[],responses=[]
    page.on("pageerror",e=>errors.push(String(e).replaceAll(token||"NO_TOKEN_MATCH","<redacted>")))
    page.on("request",r=>{
      const u=new URL(r.url());if(!["http:","https:"].includes(u.protocol))return
      if(u.origin!==base)forbidden.push("remote:"+u.origin)
      if(u.pathname.startsWith("/d/")||u.pathname.startsWith("/p/")||/^\/api\/fs\/(?:get|playback|video)/.test(u.pathname)||
          /\/(?:danmaku\/bili|subtitles\/search|playback\/locate|mpv|signature)(?:\/|$)/.test(u.pathname))forbidden.push(u.pathname)
      if(/\/api\/media\/items\/\d+\/stream$/.test(u.pathname))streams.push(u.pathname)
      if(/\/api\/media\/items\/\d+\/sprite$/.test(u.pathname)) {
        sprites.push({path:u.pathname,file:u.searchParams.get("file_id"),auth:!!r.headers().authorization})
        if(u.pathname!=="/api/media/items/"+item+"/sprite"||u.searchParams.get("file_id")!==file||
            u.searchParams.has("access_token")||u.searchParams.has("meta"))forbidden.push("invalid-sprite-request")
      }
    })
    page.on("response",r=>{
      if(new URL(r.url()).pathname.endsWith("/sprite"))responses.push({status:r.status(),cache:r.headers()["cache-control"],mime:r.headers()["content-type"]})
    })
    await page.addInitScript(({token,theme})=>{
      if(token)localStorage.setItem("token",token);else localStorage.removeItem("token")
      localStorage.setItem("lang","en");localStorage.setItem("theme-mode",theme)
      localStorage.setItem("media.layout","detail")
    },{token,theme})
    if(mode==="playlist"){
      await page.goto(base+"/media/playlists/"+playlist)
      await page.getByRole("button",{name:"Play from first",exact:true}).click({timeout:20000})
    }else await page.goto(base+"/media/play/"+item+"?start=begin")
    if(mode==="hidden"||mode==="denied"){
      await page.locator(".ol-media-immersive-empty").waitFor({timeout:20000})
      assert.equal(await page.locator(".ol-vjs-host").count(),0)
      assert.equal(sprites.length,0);assert.equal(streams.length,0)
    }else{
      const host=page.locator(".ol-vjs-host");await host.waitFor({timeout:20000})
      const media=page.locator("ol-lazy-video video");await media.waitFor({state:"attached",timeout:20000})
      await media.evaluate(el=>new Promise((res,rej)=>{
        if(el.readyState>=2)return res()
        const timer=setTimeout(()=>rej(new Error("video did not decode")),15000)
        el.addEventListener("loadeddata",()=>{clearTimeout(timer);res()},{once:true})
      }))
      await media.evaluate(el=>el.pause())
      await host.hover()
      assert.equal(sprites.length,0,"no protected preview until hover")
      const slider=page.locator("ol-video-skin").locator("media-time-slider")
      await slider.waitFor({state:"visible",timeout:10000})
      const pending=page.waitForResponse(r=>new URL(r.url()).pathname.endsWith("/sprite"),{timeout:15000})
      await slider.hover({force:true})
      await page.waitForFunction(()=>document.querySelector(".ol-vjs-sprite")&&!document.querySelector(".ol-vjs-sprite").hidden)
      await pending
      if(mode==="tampered"){
        assert(responses.some(r=>r.status===404))
        assert(await page.locator(".ol-vjs-sprite").evaluate(el=>el.classList.contains("is-time-only")&&!el.style.backgroundImage))
      }else{
        await page.waitForFunction(()=>document.querySelector(".ol-vjs-sprite")?.style.backgroundImage.includes("blob:"),{},{timeout:15000})
        const sprite=await page.locator(".ol-vjs-sprite").evaluate(async el=>{
          const url=el.style.backgroundImage.match(/blob:[^"')]+/)?.[0]
          if(!url)throw new Error("no blob")
          const img=new Image();img.src=url;await img.decode()
          return {url,w:img.naturalWidth,h:img.naturalHeight,visible:!el.hidden,
            timeOnly:el.classList.contains("is-time-only"),rect:el.getBoundingClientRect().width}
        })
        assert.deepEqual([sprite.w,sprite.h],[1600,900]);assert(sprite.visible&&!sprite.timeOnly&&sprite.rect>0)
        assert.equal(sprites.length,1,"single decode per hover")
        assert(responses.some(r=>r.status===200&&r.cache==="no-store"&&r.mime?.startsWith("image/jpeg")))
        await host.hover({position:{x:5,y:5},force:true})
        await page.waitForFunction(()=>!document.querySelector(".ol-vjs-sprite")?.style.backgroundImage)
        assert(await page.evaluate(async url=>{try{await fetch(url);return false}catch{return true}},sprite.url),"revoke sprite blob on leave")
      }
      assert(sprites.every(r=>r.auth===Boolean(token)))
    }
    assert.equal(await page.locator("html").evaluate(e=>e.classList.contains("dark")),theme==="dark")
    assert.equal(await page.evaluate(()=>document.documentElement.scrollWidth>innerWidth+2),false)
    assert.deepEqual(errors,[]);assert.deepEqual(forbidden,[])
    const result=JSON.stringify({mode,theme,width,streams:streams.length,sprites:sprites.length,statuses:responses.map(r=>r.status),result:"pass"})
    console.log(result);if(process.env.OPENLIST_SPRITE_EDGE_REPORT)appendFileSync(process.env.OPENLIST_SPRITE_EDGE_REPORT,result+"\n")
    await page.close()
  }
} finally { await browser.close() }

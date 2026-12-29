// Real Edge acceptance with synthetic image and silent video. No production API or media.
import assert from "node:assert/strict"
import { createServer } from "vite"
import { chromium } from "playwright"
import { mkdtempSync, readFileSync } from "node:fs"
import { spawnSync } from "node:child_process"
import { tmpdir } from "node:os"
import { join } from "node:path"

process.env.DEV_PROXY_TARGET = "http://127.0.0.1:1"
const qaPath = "/__preview_toolbar_qa.html", entry = "virtual:ol-preview-toolbar-qa"
const code = [
'import {createApp,h} from "vue"',
'import {createPinia} from "pinia"',
'import {createRouter,createWebHistory,useRoute} from "vue-router"',
'import PreviewHost from "~/pages/home/previews/PreviewHost.tsx"',
'import {ObjType} from "~/api/types"',
'import "~/styles/tokens.scss"',
'import "~/ui/styles/index.scss"',
'import "~/styles/layout.scss"',
'import "~/styles/player.scss"',
'import "~/styles/preview-extra.scss"',
'import "~/styles/responsive.scss"',
'import "~/styles/mist.scss"',
'const router=createRouter({history:createWebHistory(),routes:[{path:"'+qaPath+'",component:{render:()=>null}}]})',
'const App={setup(){const route=useRoute();return ()=>{const path=String(route.query.path||"/qa/1.png"),video=path.endsWith(".webm");return h("div",{class:"ol-home-main"},[h("div",{class:"ui-card"},[h(PreviewHost,{path,obj:{name:path.split("/").pop(),size:1,type:video?ObjType.VIDEO:ObjType.IMAGE,is_dir:false,modified:"2026-01-01",raw_url:location.origin+(video?"/__qa_video.webm":"/__qa_image.png")},password:"qa-only"})])])}}}',
'createApp(App).use(createPinia()).use(router).mount("#app")',
].join("\n")
const plugin = {
 name:"openlist-isolated-preview-toolbar-qa",
 resolveId(id){if(id===entry)return "\0"+entry},
 load(id){if(id==="\0"+entry)return code},
 configureServer(server){server.middlewares.use(async(req,res,next)=>{
  if(req.url?.split("?")[0]!==qaPath)return next()
  const html='<!doctype html><html lang="zh"><meta charset="UTF-8"><meta name="viewport" content="width=device-width,initial-scale=1"><div id="app"></div><script>window.OPENLIST_CONFIG={api:location.origin};localStorage.setItem("lang","zh");document.documentElement.classList.add("dark");localStorage.setItem("media.panel.folded","false");localStorage.setItem("media.autoNext","true")</script><script type="module" src="/@id/__x00__'+entry+'"></script></html>'
  res.setHeader("Content-Type","text/html; charset=utf-8");res.end(await server.transformIndexHtml(qaPath,html))
 })}
}
const server=await createServer({plugins:[plugin],server:{host:"127.0.0.1",port:0,strictPort:false},logLevel:"error"})
let browser
try {
 await server.listen()
 const origin="http://127.0.0.1:"+server.httpServer.address().port
 browser=await chromium.launch({...(process.env.QA_BROWSER ? {executablePath: process.env.QA_BROWSER} : {channel:"msedge"}),headless:true})
 const page=await browser.newPage({viewport:{width:1440,height:900},locale:"zh-CN",hasTouch:true})
 const shots=mkdtempSync(join(tmpdir(),"OpenListToolbarQA-"))
 const videoPath=join(shots,"synthetic.webm")
 const generated=spawnSync(process.env.FFMPEG||"ffmpeg",["-hide_banner","-loglevel","error","-f","lavfi","-i",process.env.QA_RESUME ? "color=c=navy:size=160x90:rate=2" : "testsrc2=size=320x180:rate=12","-t",process.env.QA_RESUME?"1200":"2","-an","-c:v","libvpx-vp9",videoPath],{windowsHide:true})
 assert.equal(generated.status,0,String(generated.stderr))
 const png=await page.evaluate(()=>{
  const c=document.createElement("canvas");c.width=320;c.height=180
  const ctx=c.getContext("2d");ctx.fillStyle="#7664a0";ctx.fillRect(0,0,320,180)
  ctx.fillStyle="#f6f5f8";ctx.fillRect(40,30,240,120)
  ctx.fillStyle="#23212b";ctx.font="24px Arial";ctx.fillText("Synthetic image",65,95)
  return c.toDataURL("image/png").split(",")[1]
 })
 const video=readFileSync(videoPath),pixel=Buffer.from(png,"base64")
 const errors=[],calls=[],writes=[],refreshes=[]
 page.on("pageerror",e=>errors.push(String(e)))
 const item=(name,type)=>({name,is_dir:false,type,size:1,thumb:"",modified:"2026-01-01",created:"2026-01-01"})
 // Use actual ObjType values from the application enum: 5=image, 2=video.
 const content=[item("1.png",5),item("2.webm",2),item("3.png",5)]
 await page.route("**/*",async route=>{
  const u=new URL(route.request().url());if(u.origin!==origin)return route.abort()
  if(u.pathname.includes("/media/watch/") || u.pathname.endsWith("/state"))writes.push(u.pathname)
  if(process.env.QA_RESUME && u.pathname==="/api/fs/get"){
    refreshes.push(route.request().postDataJSON().path)
    return route.fulfill({json:{code:200,data:{raw_url:origin+"/__qa_video.webm?new=1"}}})
  }
  if(u.pathname==="/api/fs/list"){const body=route.request().postDataJSON();assert.equal(body.path,"/qa");assert.equal(body.password,"qa-only");calls.push(body.path);return route.fulfill({json:{code:200,data:{content}}})}
  if(["/__qa_image.png","/p/qa/1.png","/p/qa/3.png"].includes(u.pathname))return route.fulfill({contentType:"image/png",body:pixel})
  if(u.pathname==="/__qa_video.webm"){
    const range=route.request().headers()["range"]?.match(/^bytes=(\d+)-(\d*)$/)
    if(range){const start=Number(range[1]),end=range[2]?Math.min(Number(range[2]),video.length-1):video.length-1;return route.fulfill({status:206,contentType:"video/webm",headers:{"Content-Range":"bytes "+start+"-"+end+"/"+video.length,"Accept-Ranges":"bytes"},body:video.subarray(start,end+1)})}
    return route.fulfill({contentType:"video/webm",headers:{"Accept-Ranges":"bytes"},body:video})
  }
  if(u.pathname.startsWith("/api/")&&!/\.(?:ts|tsx|js)$/.test(u.pathname))return route.fulfill({json:{code:200,data:{}}})
  return route.continue()
 })
 if (process.env.QA_RESUME) {
   await page.goto(origin+qaPath+"?path="+encodeURIComponent("/qa/2.webm")+"&preview=video")
   const ready=()=>page.waitForFunction(()=>document.querySelector("video")?.duration>=1199)
   await ready()
   await page.evaluate(()=>{ const v=document.querySelector("video"); v.pause();v.currentTime=1122 })
   await page.waitForFunction(()=>Object.keys(localStorage).some(k=>k.startsWith("ol.resume.")&&JSON.parse(localStorage[k]).seconds===1122))
   await page.reload()
   await ready()
   await page.getByRole("button",{name:/继续播放.*18:42/}).click()
   await page.waitForFunction(()=>Math.abs(document.querySelector("video").currentTime-1122)<2)
   const actual=await page.evaluate(()=>document.querySelector("video").currentTime)
   await page.evaluate(()=>{
     const v=document.querySelector("video")
     v.pause()
     v.volume=0.4
     v.playbackRate=1.5
     v.dispatchEvent(new Event("error"))
   })
   await page.waitForFunction(()=>{
     const v=document.querySelector("video")
     return v?.currentSrc.includes("new=1") && Math.abs(v.currentTime-1122)<2 && v.paused && Math.abs(v.volume-0.4)<0.01 && v.playbackRate===1.5
   })
   assert.deepEqual(refreshes,["/qa/2.webm"])
   await page.reload()
   await ready()
   await page.getByRole("button",{name:"从头播放",exact:true}).click()
   await ready()
   assert((await page.evaluate(()=>document.querySelector("video").currentTime))<2)
   assert.deepEqual(writes,[])
   assert.deepEqual(errors,[])
   console.log(JSON.stringify({actual,writes,errors,refreshes}))
 } else {
 await page.goto(origin+qaPath+"?path="+encodeURIComponent("/qa/1.png")+"&preview=image")
 const common=page.locator(".ol-preview-actions.is-media"),quick=page.locator(".ol-preview-quick")
 const waitKind=async(kind)=>{await page.locator(kind==="image"?".ol-image-stage":".ol-mediaplayer-stage").waitFor();await page.waitForFunction(()=>document.querySelectorAll(".ol-preview-quick button").length===5)}
 const geometry=async()=>common.evaluate(el=>[...el.children].map(n=>{const r=n.getBoundingClientRect();return [Math.round(r.x),Math.round(r.y),Math.round(r.width)]}).concat([...el.querySelectorAll(".ol-preview-quick button")].map(n=>{const r=n.getBoundingClientRect();return [Math.round(r.x),Math.round(r.y),Math.round(r.width)]})))
 const next=()=>common.getByRole("button",{name:"下一个",exact:true})
 const prev=()=>common.getByRole("button",{name:"上一个",exact:true})
 const assertStable=(a,b)=>{assert.equal(a.length,b.length);for(let i=0;i<a.length;i++)for(let j=0;j<3;j++)assert(Math.abs(a[i][j]-b[i][j])<=1, "Toolbar slot shifted: "+JSON.stringify({i,a:a[i],b:b[i]}))}
 await waitKind("image")
 assert.equal(await page.locator(".ol-preview-specific input[type=number]").count(),0)
 // Compare computed colors rather than screenshot media pixels, using synthetic content.
 const palette=async(kind)=>{
  const panel=page.locator(".ol-directory-panel")
  if(!await panel.isVisible())await common.locator(".ol-directory-tools button").first().click()
  await panel.locator("button[aria-current]").waitFor()
  return page.evaluate(kind=>{
   const read=sel=>{const e=document.querySelector(sel);if(!e)throw Error("Missing "+sel);const s=getComputedStyle(e);return [s.backgroundColor,s.color,s.borderColor,s.boxShadow]}
   const canvas=document.querySelector(kind==="image"?".ol-image-stage":".ol-vjs-fit")
   return {canvas:getComputedStyle(canvas).backgroundColor,panel:read(".ol-directory-panel"),head:read(".ol-directory-head"),filter:read(".ol-directory-filter input"),row:read(".ol-directory-list button:not([aria-current])"),current:read(".ol-directory-list button[aria-current]")}
  },kind)
 }
 if(process.env.OPENLIST_PREVIEW_PALETTE_ONLY==="1"){
  const comparisons=[]
  for(const dark of [false,true])for(const width of [1440,390]){
   await page.setViewportSize({width,height:900})
   await page.goto(origin+qaPath+"?path="+encodeURIComponent("/qa/1.png")+"&preview=image")
   await page.evaluate(dark=>{document.documentElement.classList.toggle("dark",dark);localStorage.setItem("files.panel.folded.mobile","false")},dark)
   await waitKind("image");await page.evaluate(dark=>document.documentElement.classList.toggle("dark",dark),dark);await page.waitForTimeout(250);const image=await palette("image")
   await page.goto(origin+qaPath+"?path="+encodeURIComponent("/qa/2.webm")+"&preview=video")
   await page.evaluate(dark=>document.documentElement.classList.toggle("dark",dark),dark)
   await waitKind("video");await page.locator(".ol-vjs-fit").waitFor({state:"attached"})
   await page.evaluate(dark=>document.documentElement.classList.toggle("dark",dark),dark);await page.waitForTimeout(250);const video=await palette("video")
   assert.deepEqual(video,image,JSON.stringify({dark,width,video,image}))
   assert.equal(video.canvas,"rgb(0, 0, 0)")
   comparisons.push({dark,width,palette:video})
  }
  assert.deepEqual(errors,[])
  console.log(JSON.stringify({paletteComparisons:comparisons,errors,shots}))
 }else{
 const positions=await geometry()
 await page.locator(".ol-image-stage").hover();await page.mouse.wheel(0,-100)
 await page.waitForFunction(()=>document.querySelector(".ol-image-scale")?.textContent==="112%")
 await page.mouse.wheel(0,100);await page.waitForFunction(()=>document.querySelector(".ol-image-scale")?.textContent==="100%")
 await page.screenshot({path:join(shots,"desktop-image.png")})
 await next().click();await waitKind("video")
 await page.locator("video").first().waitFor({state:"attached"})
 await page.locator("video").first().evaluate(v=>{v.muted=true;void v.play().catch(()=>{})})
 await page.waitForFunction(()=>document.querySelector("video")?.readyState>=2)
 assertStable(positions,await geometry())
 await quick.locator(".ol-preview-rotate button").click()
 await page.screenshot({path:join(shots,"desktop-video.png")})
 const skin=page.locator("ol-video-skin")
 const settings=skin.locator(".video-controls-settings-button")
 const sheet=page.locator(".ol-tool-sheet")
 const checkMenu=async()=>{
  const menu=skin.locator(".media-menu-resizable-popup")
  await page.locator(".ol-tools-trigger").waitFor({timeout:4000})
  await menu.evaluate(async el=>{await Promise.allSettled(el.getAnimations().map(a=>a.finished))})
  assert(await menu.evaluate(el=>el.scrollHeight<=el.clientHeight+3),"Menu height must include custom actions")
 }
 const checkPanel=async()=>{
  const frame=await skin.boundingBox(),panel=await sheet.boundingBox()
  assert(panel && panel.y>=frame.y-1 && panel.y+panel.height<=frame.y+frame.height+1)
  assert(await sheet.evaluate(el=>el.scrollWidth<=el.clientWidth+1))
 }
 await skin.hover()
 await page.locator(".ol-wide").click()
 await page.locator(".is-file-preview.is-theater").waitFor()
 await skin.hover()
 await page.locator(".ol-web-fullscreen").click()
 await page.locator(".is-file-preview.is-web-fullscreen").waitFor()
 await skin.hover()
 await settings.focus()
 await page.keyboard.press("Enter")
 await checkMenu()
 await page.screenshot({path:join(shots,"settings-menu.png")})
 for(let i=0;i<3 && !await skin.locator('[data-panel="tools"]:focus').count();i++) await page.keyboard.press("ArrowDown")
 assert(await skin.locator('[data-panel="tools"]:focus').count(),"Playback settings must be reachable by keyboard")
 await page.keyboard.press("Enter")
 await sheet.waitFor({timeout:3000})
 await checkPanel()
 await sheet.getByRole("button",{name:"裁切"}).click()
 assert.equal(await page.locator("video").first().evaluate(v=>v.style.objectFit),"cover")
 await page.screenshot({path:join(shots,"settings.png")})
 await page.keyboard.press("Escape")
 await sheet.waitFor({state:"hidden"})
 assert(await settings.evaluate(el=>el.matches(":focus")))
 assert(await page.locator(".is-web-fullscreen").count())
 await page.keyboard.press("Enter")
 await checkMenu()
 await page.keyboard.press("Escape")
 assert(await page.locator(".is-web-fullscreen").count(),"Closing settings must preserve web fullscreen")
 await page.keyboard.press("Escape")
 await page.locator(".is-theater:not(.is-web-fullscreen)").waitFor()
 await page.keyboard.press("Escape")
 await page.locator(".is-file-preview:not(.is-theater)").waitFor()
 await quick.locator("button").last().click()
 await page.waitForFunction(()=>!!document.fullscreenElement,null,{timeout:4000})
 await skin.hover()
 await skin.locator("media-fullscreen-button").first().click()
 await page.waitForFunction(()=>!document.fullscreenElement)
 await next().click();await waitKind("image");assertStable(positions,await geometry())
 await prev().click();await waitKind("video");assertStable(positions,await geometry())
 await page.setViewportSize({width:390,height:844});await page.waitForTimeout(150)
 const narrowVideo=await geometry()
 await skin.hover()
 await settings.tap({timeout:4000})
 await checkMenu()
 await page.screenshot({path:join(shots,"mobile-menu.png")})
 await page.locator(".ol-tools-trigger").tap({timeout:3000})
 await checkPanel()
 await sheet.getByRole("button",{name:"字幕与声音"}).tap()
 assert.equal(await sheet.locator("input").first().getAttribute("type"),"number")
 await page.screenshot({path:join(shots,"mobile-settings.png")})
 await sheet.locator("header button").tap()
 await prev().click();await waitKind("image");assertStable(narrowVideo,await geometry())
 assert(await page.evaluate(()=>document.documentElement.scrollWidth<=innerWidth))
 assert(await common.evaluate(el=>el.scrollWidth<=el.clientWidth+1),"All shared tools must fit mobile without horizontal scrolling")
 await page.evaluate(()=>window.scrollTo(0,0))
 await page.screenshot({path:join(shots,"mobile-toolbar.png")})
 const viewportBefore=await page.evaluate(()=>({scale:visualViewport?.scale??1,width:innerWidth,scroll:document.documentElement.scrollWidth}))
 // Dispatch real touch input through Edge CDP, starting with two contact points.
 const cdp=await page.context().newCDPSession(page)
 const box=await page.locator(".ol-image-stage").boundingBox()
 const x=box.x+box.width/2,y=box.y+Math.min(box.height/2,130)
 const swipe=async(dx,dy=0)=>{
  await cdp.send("Input.dispatchTouchEvent",{type:"touchStart",touchPoints:[{x,y,id:1}]})
  await cdp.send("Input.dispatchTouchEvent",{type:"touchMove",touchPoints:[{x:x+dx,y:y+dy,id:1}]})
  await cdp.send("Input.dispatchTouchEvent",{type:"touchEnd",touchPoints:[]})
 }
 const current=()=>new URL(page.url()).searchParams.get("path")
 const waitImage=name=>page.waitForFunction(name=>document.querySelector(".ol-image-slide:not(.is-neighbor) img")?.alt===name,name,{timeout:4000})
 await page.waitForFunction(()=>document.querySelector(".ol-image-slide.is-neighbor img")?.naturalWidth>0)
 await swipe(-28);await swipe(-65,100)
 assert.equal(current(),"/qa/1.png")
 await swipe(-110);await waitImage("3.png")
 await quick.locator("button").last().click()
 await page.waitForFunction(()=>!!document.fullscreenElement)
 await swipe(110);await waitImage("1.png")
 await page.evaluate(()=>document.exitFullscreen())
 await page.evaluate(()=>window.scrollTo(0,0))
 await cdp.send("Input.dispatchTouchEvent",{type:"touchStart",touchPoints:[{x:x-35,y,id:1},{x:x+35,y,id:2}]})
 await cdp.send("Input.dispatchTouchEvent",{type:"touchMove",touchPoints:[{x:x-70,y,id:1},{x:x+70,y,id:2}]})
 await cdp.send("Input.dispatchTouchEvent",{type:"touchEnd",touchPoints:[]})
 await page.waitForFunction(()=>Number(document.querySelector(".ol-image-scale")?.textContent?.replace("%",""))>150)
 const viewportAfter=await page.evaluate(()=>({scale:visualViewport?.scale??1,width:innerWidth,scroll:document.documentElement.scrollWidth}))
 assert.deepEqual(viewportAfter,viewportBefore,"Pinch must zoom only the image, not the browser viewport")
 await swipe(-110)
 assert.equal(current(),"/qa/1.png")
 await page.evaluate(()=>window.scrollTo(0,0))
 await page.screenshot({path:join(shots,"mobile-pinch.png")})
 assert.deepEqual(errors,[])
 console.log(JSON.stringify({pass:true,desktopCommonSlots:positions.length,mobileCommonSlots:narrowVideo.length,realVideo:true,wheel:true,pinch:true,narrowNoOverflow:true,calls,errors,shots}))
 }
 }
}finally{await browser?.close();await server.close()}

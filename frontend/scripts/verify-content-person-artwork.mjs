import assert from "node:assert/strict"
import { appendFileSync } from "node:fs"
import { chromium } from "playwright"
const [base,person,noArt,mode]=process.argv.slice(2)
const token=process.env.OPENLIST_PERSON_ARTWORK_EDGE_TOKEN || ""
assert.equal(new URL(base).hostname,"127.0.0.1")
assert.notEqual(new URL(base).port,"5244")
assert([person,noArt].every(v=>/^\d+$/.test(v)))
assert(["visible","tampered","hidden","extra"].includes(mode))
const browser=await chromium.launch({headless:true,channel:"msedge"})
try {
  for(const theme of ["light","dark"]) for(const width of [390,1440]){
    const page=await browser.newPage({viewport:{width,height:900},locale:"en-US"})
    const errors=[],forbidden=[],requests=[],statuses=[]
    page.on("pageerror",e=>errors.push(String(e).replaceAll(token||"NO_TOKEN_MATCH","<redacted>")))
    page.on("request",req=>{
      const u=new URL(req.url())
      if(!["http:","https:"].includes(u.protocol))return
      if(u.origin!==base)forbidden.push("remote:"+u.origin)
      if(u.pathname.startsWith("/d/")||u.pathname.startsWith("/p/")||u.pathname.includes("/thumb")||u.pathname==="/api/fs/get")
        forbidden.push(u.pathname)
      if(/^\/api\/media\/persons\/\d+\/image$/.test(u.pathname))requests.push(u.pathname.split("/")[4])
    })
    page.on("response",res=>{
      const u=new URL(res.url())
      if(/^\/api\/media\/persons\/\d+\/image$/.test(u.pathname))statuses.push({id:u.pathname.split("/")[4],status:res.status()})
    })
    await page.addInitScript(({theme,token})=>{
      if(token)localStorage.setItem("token",token);else localStorage.removeItem("token")
      localStorage.setItem("theme-mode",theme);localStorage.setItem("lang","en")
    },{theme,token})
    const name=mode==="extra"?"Extra Portrait":"Proof Person"
    const badName=mode==="extra"?"Main no portrait":"Wrong Person"
    const good=mode==="visible"||mode==="extra"
    const imagePath="/api/media/persons/"+person+"/image"
    async function loaded(locator){
      await locator.waitFor({state:"attached",timeout:15000})
      await locator.scrollIntoViewIfNeeded()
      await locator.evaluate(img=>{
        if(img.complete&&img.naturalWidth>0)return
        return new Promise((resolve,reject)=>{
          const timer=setTimeout(()=>reject(new Error("portrait did not decode")),10000)
          img.addEventListener("load",()=>{clearTimeout(timer);resolve()},{once:true})
          img.addEventListener("error",()=>{clearTimeout(timer);reject(new Error("portrait failed"))},{once:true})
        })
      })
      assert(await locator.evaluate(img=>img.naturalWidth>0))
    }
    async function checkAvatar(wrapper,css){
      if(good)await loaded(wrapper.locator(css+'[src*="'+imagePath+'"]'))
      else await wrapper.locator(css).waitFor({state:"detached",timeout:15000})
    }
    const tamperResponse=()=>mode==="tampered"?page.waitForResponse(r=>new URL(r.url()).pathname===imagePath&&r.status()===404,{timeout:15000}):null
    const listFailure=tamperResponse()
    await page.goto(base+"/media/persons")
    const card=page.locator(".ol-media-person-card").filter({has:page.locator(".ol-media-person-name",{hasText:name})})
    await card.waitFor({timeout:18000})
    if(good)await loaded(card.locator("img"))
    else{
      await card.scrollIntoViewIfNeeded()
      if(listFailure)await listFailure
      await card.locator(".ol-media-avatar").waitFor()
      await card.locator("img").waitFor({state:"detached",timeout:15000})
      assert(await card.locator(".ol-media-avatar").textContent())
    }
    if(Number(noArt)>0) {
      const bad=page.locator(".ol-media-person-card").filter({has:page.locator(".ol-media-person-name",{hasText:badName})})
      await bad.waitFor()
      assert.equal(await bad.locator("img").count(),0)
    }
    const detailFailure=tamperResponse()
    await page.goto(base+"/media/persons/"+person)
    const detail=page.locator(".ol-media-person-head")
    await detail.waitFor({timeout:18000})
    await detail.scrollIntoViewIfNeeded()
    if(detailFailure)await detailFailure
    await checkAvatar(detail,"img.ol-person-avatar-img")
    const searchFailure=tamperResponse()
    await page.goto(base+"/media/search?q="+encodeURIComponent(name))
    const chip=page.locator(".ol-search-chip.is-person").filter({hasText:name})
    await chip.waitFor({timeout:20000})
    if(good)await loaded(chip.locator("img.ol-search-avatar"))
    else {
      await chip.scrollIntoViewIfNeeded()
      if(searchFailure)await searchFailure
      await chip.locator(".ol-search-avatar.is-letter").waitFor({timeout:15000})
    }
    if(mode==="hidden")assert(!requests.includes(person))
    if(mode==="tampered")assert.equal(statuses.filter(r=>r.id===person&&r.status===404).length,3)
    if(good)assert(statuses.some(r=>r.id===person&&r.status===200))
    if(Number(noArt)>0)assert(!requests.includes(noArt))
    assert.deepEqual(forbidden,[])
    assert.deepEqual(errors,[])
    assert.equal(await page.locator("html").evaluate(e=>e.classList.contains("dark")),theme==="dark")
    assert.equal(await page.evaluate(()=>document.documentElement.scrollWidth>innerWidth+2),false)
    const result=JSON.stringify({mode,theme,width,requests:requests.filter(x=>x===person).length,result:"pass"})
    console.log(result)
    if(process.env.OPENLIST_PERSON_ARTWORK_EDGE_REPORT)appendFileSync(process.env.OPENLIST_PERSON_ARTWORK_EDGE_REPORT,result+"\n")
    await page.close()
  }
} finally {await browser.close()}

import assert from "node:assert/strict"
import { randomUUID } from "node:crypto"
import { mkdtempSync, mkdirSync, readFileSync, writeFileSync, statSync } from "node:fs"
import { resolve, join, sep, extname } from "node:path"
import { tmpdir } from "node:os"
import { createServer } from "node:http"
import { deflateSync } from "node:zlib"
import { build } from "vite"
import vueJsx from "vue-jsx/vite"
import { chromium } from "playwright"

// Independent synthetic component harness, not a full deployed application.
// Never use the repository's Vite config/dev proxy or production endpoint.
const frontend=resolve(import.meta.dirname,".."), src=join(frontend,"src")
const qaRoot=mkdtempSync(join(tmpdir(),"OpenListQA-B13b1-Edge-")), input=join(qaRoot,"input"), output=join(qaRoot,"site")
mkdirSync(input);mkdirSync(output)
console.log("EVIDENCE",qaRoot)
writeFileSync(join(input,"index.html"),'<!doctype html><html lang="en"><head><meta charset="UTF-8"><meta name="viewport" content="width=device-width,initial-scale=1"><title>Isolated poster UI QA</title></head><body><div id="app"></div><script type="module" src="/harness.tsx"></script></body></html>')
writeFileSync(join(input,"harness.tsx"),`
import { createApp } from "vue"
import "~/styles/tokens.scss"
import "~/ui/styles/index.scss"
import "~/styles/layout.scss"
import "~/styles/media-shell.scss"
import "~/styles/media-extra.scss"
import "~/styles/responsive.scss"
import "~/styles/mist.scss"
import "~/pages/manage/media/mediaManagement.scss"
import StandaloneWorkPanel from "~/pages/manage/media/StandaloneWorkPanel"
import { setToken } from "~/api/client"
import { setLocale } from "~/i18n"
setLocale("en")
document.documentElement.classList.toggle("dark",new URLSearchParams(location.search).get("theme")==="dark")
setToken("synthetic-poster-qa-admin")
Object.defineProperty(window,"qaSwitchActor",{value:()=>setToken("synthetic-poster-qa-other")})
createApp(StandaloneWorkPanel).mount("#app")
`)
await build({configFile:false,root:input,publicDir:false,resolve:{alias:[{find:/^~\//,replacement:src.replaceAll("\\","/")+"/"},{find:/^vue$/,replacement:join(frontend,"node_modules/vue/dist/vue.esm-bundler.js").replaceAll("\\","/")}]},plugins:[vueJsx({vapor:false})],build:{outDir:output,emptyOutDir:false,sourcemap:false}})

// Programmatically generated only, no real image or external asset.
function crc32(data){let crc=0xffffffff;for(const v of data){crc^=v;for(let n=0;n<8;n++)crc=(crc>>>1)^((crc&1)?0xedb88320:0)}return (crc^0xffffffff)>>>0}
function chunk(type,data){const name=Buffer.from(type),len=Buffer.alloc(4),crc=Buffer.alloc(4);len.writeUInt32BE(data.length);crc.writeUInt32BE(crc32(Buffer.concat([name,data])));return Buffer.concat([len,name,data,crc])}
const width=96,height=144,raw=Buffer.alloc(height*(1+width*3)),ihdr=Buffer.alloc(13)
ihdr.writeUInt32BE(width,0);ihdr.writeUInt32BE(height,4);ihdr[8]=8;ihdr[9]=2
for(let y=0;y<height;y++)for(let x=0;x<width;x++){const n=y*(1+width*3)+1+x*3;raw[n]=(x*2+40)%256;raw[n+1]=(y+70)%256;raw[n+2]=(x+y+110)%256}
const png=Buffer.concat([Buffer.from([137,80,78,71,13,10,26,10]),chunk("IHDR",ihdr),chunk("IDAT",deflateSync(raw)),chunk("IEND",Buffer.alloc(0))])
const paths={base:"/api/media/manage/standalone-works",library:"/api/media/manage/standalone-works/libraries/7",poster:"/api/media/manage/standalone-works/libraries/7/works/42/metadata/poster-read"}
let enabled=false,proposal=null,fixtureRequests=[],checks=[],excluded=0
const headers={"Cache-Control":"no-store","X-Content-Type-Options":"nosniff","Cross-Origin-Resource-Policy":"same-origin","Referrer-Policy":"no-referrer"}
function response(res,status,body,contentType="application/json"){res.writeHead(status,{...headers,...(body?{"Content-Type":contentType,"Content-Length":Buffer.byteLength(body)}:{"Content-Length":0})});res.end(body)}
function json(res,value){response(res,200,JSON.stringify(value))}
function envelope(res,data){json(res,{code:200,message:"ok",data})}
async function body(req){const data=Buffer.alloc(1025);let length=0;for await(const v of req){if(v.length>1024-length)throw Error("oversize");v.copy(data,length);length+=v.length}return JSON.parse(data.subarray(0,length).toString("utf8"))}
const work={itemId:42,libraryId:7,revision:3,title:"Synthetic QA poster work",type:0,originalTitle:null,year:null,overview:null,createdAt:"2027-01-01T00:00:00Z"}
const exact=(obj,keys)=>obj&&typeof obj==="object"&&Object.keys(obj).length===keys.length&&keys.every(k=>Object.hasOwn(obj,k))
const mime={".html":"text/html; charset=utf-8",".js":"application/javascript",".css":"text/css",".svg":"image/svg+xml",".woff2":"font/woff2",".woff":"font/woff",".png":"image/png",".ico":"image/x-icon"}
const server=createServer(async(req,res)=>{
  try{
    const u=new URL(req.url,"http://127.0.0.1"), path=u.pathname, method=req.method, admin=req.headers.authorization==="synthetic-poster-qa-admin"
    if(path.startsWith("/api/")){
      fixtureRequests.push({path,method});if(u.search||req.headers.range||req.headers["if-range"]||!admin){response(res,404);return}
      if(method==="GET"&&path===paths.base+"/capability")return envelope(res,{enabled:true,isolatedOnly:true,manualMetadataEnabled:true})
      if(method==="GET"&&path===paths.base+"/poster-read/capability")return json(res,{enabled})
      if(method==="GET"&&path===paths.base+"/libraries")return envelope(res,{libraries:[{id:7,name:"Synthetic private",type:2}],nextAfterId:null})
      if(method==="GET"&&path===paths.library)return envelope(res,{works:[work,{...work,itemId:43,revision:1,title:"Synthetic no poster"}],nextAfterId:null})
      if(method!=="POST"||!enabled||req.headers["content-type"]!=="application/json"||!path.startsWith(paths.poster+"/")){response(res,404);return}
      const obj=await body(req)
      if(obj.textRevision!==3||obj.assetRevision!==1||obj.kind!=="poster"){response(res,404);return}
      if(path===paths.poster+"/prepare"&&exact(obj,["textRevision","assetRevision","kind"])&&!proposal){proposal=randomUUID();return json(res,{libraryId:7,itemId:42,textRevision:3,assetRevision:1,kind:"poster",nonce:proposal,expiresAt:new Date(Date.now()+55_000).toISOString()})}
      if(path===paths.poster+"/confirm"&&exact(obj,["textRevision","assetRevision","kind","nonce","approved"])&&obj.approved===true&&proposal&&obj.nonce===proposal){proposal=null;return response(res,200,png,"image/png")}
      response(res,404);return
    }
    const file=resolve(output,"."+(path==="/"?"/index.html":decodeURIComponent(path)))
    if(method!=="GET"||!file.startsWith(output+sep)||!Object.hasOwn(mime,extname(file))||!statSync(file,{throwIfNoEntry:false})?.isFile()){response(res,404);return}
    response(res,200,readFileSync(file),mime[extname(file)])
  }catch{if(!res.headersSent)response(res,404);else res.destroy()}
})
let browser
const check=(label,value)=>{assert(value,label);checks.push(label);console.log("PASS",label)}
try{
  await new Promise((ok,fail)=>{server.once("error",fail);server.listen(0,"127.0.0.1",ok)})
  const address=server.address();assert(address&&typeof address!=="string"&&address.address==="127.0.0.1"&&address.port>=49152&&address.port<=65535)
  const origin=`http://127.0.0.1:${address.port}`;console.log("LOOPBACK",origin)
  browser=await chromium.launch({channel:"msedge",headless:true})
  for(const [w,h,theme] of [[1440,900,"light"],[1440,900,"dark"],[390,844,"light"],[390,844,"dark"]]){
    const label=`${w}-${theme}`,context=await browser.newContext({viewport:{width:w,height:h},locale:"en-US",serviceWorkers:"block"}),p=await context.newPage(),errors=[],requests=[]
    try{
      await context.route("**/*",r=>{const u=new URL(r.request().url());if(u.origin===origin||["blob:","data:"].includes(u.protocol))return r.continue();excluded++;return r.abort()})
      p.on("pageerror",e=>errors.push(e.name));p.on("request",r=>{const u=new URL(r.url());if(u.protocol==="http:")requests.push({path:u.pathname,method:r.method(),hasQuery:u.search.length>0})})
      await p.addInitScript(()=>{const create=URL.createObjectURL.bind(URL),revoke=URL.revokeObjectURL.bind(URL);window.qaBlobCounts={created:0,revoked:0};URL.createObjectURL=(...a)=>{window.qaBlobCounts.created++;return create(...a)};URL.revokeObjectURL=(...a)=>{window.qaBlobCounts.revoked++;return revoke(...a)}})
      const choose=async()=>{await p.goto(origin+`/?theme=${theme}`);await p.getByRole("button",{name:"Standalone works (no files)",exact:true}).click();const d=p.getByRole("dialog",{name:"Standalone works (no files)"});await d.waitFor();await d.getByRole("combobox").first().click();await p.getByRole("option",{name:"Synthetic private",exact:true}).click();await d.getByText("Synthetic QA poster work #42",{exact:true}).waitFor();return d}
      enabled=false;proposal=null;fixtureRequests=[];let dialog=await choose()
      check(`${label} default capability hidden`,await dialog.getByRole("button",{name:"Poster",exact:true}).count()===0&&await dialog.getByRole("button",{name:"Edit metadata and history",exact:true}).count()===2)
      check(`${label} no automatic prepare`,!fixtureRequests.some(x=>x.method==="POST"));await p.screenshot({path:join(qaRoot,`${label}-closed.png`),animations:"disabled"})
      enabled=true;fixtureRequests=[];dialog=await choose();await dialog.getByRole("button",{name:"Poster",exact:true}).click();const panel=dialog.locator("[data-standalone-poster-reader]");await panel.waitFor()
      check(`${label} only selected eligible row`,await dialog.getByRole("button",{name:"Poster",exact:true}).count()===1&&await panel.getByRole("button",{name:"Allow one read"}).count()===0)
      check(`${label} every work row action contained and readable`,await dialog.locator(".ol-standalone-work-row").evaluateAll((rows,w)=>rows.length===2&&rows.every(row=>{
        const r=row.getBoundingClientRect(),title=row.querySelector(".ol-standalone-work-title"),actions=row.querySelector(".ol-standalone-work-actions");if(!title||!actions)return false;
        const t=title.getBoundingClientRect(),a=actions.getBoundingClientRect(),bounds=x=>x.left>=r.left-1&&x.right<=r.right+1&&x.width>0;
        return bounds(t)&&bounds(a)&&row.scrollWidth<=row.clientWidth+1&&actions.scrollWidth<=actions.clientWidth+1&&[...actions.querySelectorAll("button")].every(button=>bounds(button.getBoundingClientRect()))&&
          (w>600||a.top>=t.bottom-1&&t.width>=r.width/2)
      }),w));
      check(`${label} selection no read`,!fixtureRequests.some(x=>x.method==="POST"));await panel.getByRole("button",{name:"Prepare poster read"}).click();await panel.getByRole("button",{name:"Allow one read"}).waitFor()
      check(`${label} prepare only`,fixtureRequests.filter(x=>x.method==="POST").map(x=>x.path).join(",")===paths.poster+"/prepare"&&await panel.locator("img").count()===0)
      await p.screenshot({path:join(qaRoot,`${label}-prepare.png`),animations:"disabled"});await panel.getByRole("button",{name:"Allow one read"}).click();await panel.locator("img").waitFor();await panel.locator("img").evaluate(img=>img.decode())
      check(`${label} actual transient blob`,await panel.locator("img").evaluate(img=>img.src.startsWith("blob:")&&img.naturalWidth===96&&img.naturalHeight===144)&&await p.evaluate(()=>window.qaBlobCounts.created===1))
      check(`${label} explicit exactly one confirm`,fixtureRequests.filter(x=>x.method==="POST").map(x=>x.path).join(",")===[paths.poster+"/prepare",paths.poster+"/confirm"].join(","))
      check(`${label} dialog fits width`,await dialog.evaluate(el=>{const r=el.getBoundingClientRect();return r.left>=-1&&r.right<=innerWidth+1&&el.scrollWidth<=el.clientWidth+1}))
      check(`${label} theme`,await p.evaluate(t=>document.documentElement.classList.contains("dark")===(t==="dark"),theme));await panel.scrollIntoViewIfNeeded();await p.screenshot({path:join(qaRoot,`${label}-image.png`),animations:"disabled"})
      await p.evaluate(()=>window.qaSwitchActor());await panel.waitFor({state:"detached"});check(`${label} revoke on actor switch`,await p.evaluate(()=>window.qaBlobCounts.revoked===1)&&await p.locator("img[src^='blob:']").count()===0)
      check(`${label} no source, query ticket or runtime error`,!requests.some(x=>x.path.startsWith("/api/")&&(x.hasQuery||/\/(playback|hls|transcode|stream|file-grants|metadata-asset)\//.test(x.path)))&&errors.length===0)
      await p.screenshot({path:join(qaRoot,`${label}-revoked.png`),animations:"disabled"})
    }finally{await context.close()}
  }
  check("no off-origin requests",excluded===0)
  writeFileSync(join(qaRoot,"summary.json"),JSON.stringify({checks,excluded,success:true,scope:"actual component with synthetic local b0 contract; not production"},null,2))
}finally{if(browser)await browser.close();await new Promise(ok=>{server.close(ok);server.closeAllConnections()});console.log("QA loopback stopped",!server.listening)}

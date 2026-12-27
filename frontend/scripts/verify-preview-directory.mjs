// Isolated real Edge acceptance for PreviewHost directory browsing and manual sibling-folder navigation.
// No production API, mount or database access. Run from frontend: node scripts/verify-preview-directory.mjs
import assert from "node:assert/strict"
import { createServer } from "vite"
import { chromium } from "playwright"
import { mkdtempSync } from "node:fs"
import { tmpdir } from "node:os"
import { join } from "node:path"

process.env.DEV_PROXY_TARGET = "http://127.0.0.1:1"
const qaPath = "/__preview_directory_qa.html"
const entry = "virtual:ol-preview-directory-qa"
const code = [
  'import {createApp,h} from "vue"',
  'import {createPinia} from "pinia"',
  'import {createRouter,createWebHistory,useRoute} from "vue-router"',
  'import PreviewHost from "~/pages/home/previews/PreviewHost.tsx"',
  'import {ObjType} from "~/api/types"',
  'import "~/styles/tokens.scss"',
  'import "~/ui/styles/index.scss"',
  'import "~/styles/layout.scss"',
  'import "~/styles/preview-extra.scss"',
  'import "~/styles/responsive.scss"',
  'const router=createRouter({history:createWebHistory(),routes:[{path:"'+qaPath+'",component:{render:()=>null}}]})',
  'const App={setup(){const route=useRoute();return ()=>{const path=String(route.query.path||"/qa/02/2.png");return h("div",{class:"ol-home-main"},[h(PreviewHost,{path,obj:{name:path.split("/").pop(),size:1,type:ObjType.IMAGE,is_dir:false,modified:"2026-01-01",raw_url:location.origin+"/__qa_image.png"},password:"qa-only"})])}}}',
  'createApp(App).use(createPinia()).use(router).mount("#app")',
].join("\n")
const plugin = {
  name: "openlist-isolated-preview-directory-qa",
  resolveId(id) { if (id === entry) return "\0" + entry },
  load(id) { if (id === "\0" + entry) return code },
  configureServer(server) {
    server.middlewares.use(async (req, res, next) => {
      if (req.url?.split("?")[0] !== qaPath) return next()
      const html = '<!doctype html><html lang="zh"><meta charset="UTF-8"><meta name="viewport" content="width=device-width,initial-scale=1"><div id="app"></div><script>window.OPENLIST_CONFIG={api:location.origin};localStorage.setItem("lang","zh");document.documentElement.classList.add("dark");localStorage.setItem("media.panel.folded","false")</script><script type="module" src="/@id/__x00__'+entry+'"></script></html>'
      res.setHeader("Content-Type", "text/html; charset=utf-8")
      res.end(await server.transformIndexHtml(qaPath, html))
    })
  },
}
const server = await createServer({ plugins:[plugin], server:{host:"127.0.0.1",port:0,strictPort:false}, logLevel:"error" })
let browser
try {
  await server.listen()
  const origin = "http://127.0.0.1:" + server.httpServer.address().port
  browser = await chromium.launch({channel:"msedge",headless:true})
  const page = await browser.newPage({viewport:{width:1440,height:900},locale:"zh-CN",hasTouch:true})
  const errors = [], calls = []
  page.on("pageerror", e=>errors.push(String(e)))
  const item = (name, dir=false)=>({name,is_dir:dir,type:dir?1:5,size:dir?0:1,thumb:"",modified:"2026-01-01",created:"2026-01-01"})
  const dirs = {"/":[item("qa",true)],"/qa":[item("10",true),item("02",true),item("01",true)],"/qa/02":[item("1.png"),item("2.png")],"/qa/10":[item("10.png"),item("2.png"),item("nested",true)],"/qa/01":[item("9.png")]}
  dirs["/"].push(item("large",true))
  dirs["/large"] = [...Array.from({length:1615},(_,i)=>item(i+"_start_20261226_231137",true)),item("_job.json"),item("_summary.json")]
  dirs["/large/1614_start_20261226_231137"] = [item("test.png")]
  const pixel = Buffer.from("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+a31sAAAAASUVORK5CYII=","base64")
  await page.route("**/*",async route=>{
    const u=new URL(route.request().url())
    if(u.origin!==origin) return route.abort()
    if(u.pathname==="/api/fs/list"){
      const body=route.request().postDataJSON()
      assert.equal(body.password,"qa-only")
      assert.equal(body.page,1);assert.equal(body.per_page,0)
      calls.push(body.path)
      return route.fulfill({json:dirs[body.path]?{code:200,data:{content:dirs[body.path]}}:{code:404,message:"synthetic not found"}})
    }
    if (u.pathname === "/__qa_image.png") return route.fulfill({contentType:"image/png",body:pixel})
    if (u.pathname.startsWith("/api/") && !/\.(?:ts|tsx|js)$/.test(u.pathname)) return route.fulfill({json:{code:200,data:{}}})
    return route.continue()
  })
  await page.goto(origin+qaPath+"?path="+encodeURIComponent("/qa/02/2.png")+"&preview=image")
  const panel=page.locator(".ol-directory-panel"), up=panel.locator(".ol-directory-parent"), list=panel.locator(".ol-directory-list"), path=panel.locator(".ol-directory-path")
  const waitPath=async value=>page.waitForFunction(v=>document.querySelector(".ol-directory-path")?.textContent===v,value)
  const previewPath=()=>new URL(page.url()).searchParams.get("path")
  await waitPath("/qa/02")
  await list.locator('button[title="2.png"]').waitFor()
  await up.click();await waitPath("/qa");await list.locator('button[title="10"]').waitFor()
  assert.equal(previewPath(),"/qa/02/2.png")
  await up.click();await waitPath("/");await list.locator('button[title="qa"]').waitFor()
  assert.equal(await up.isDisabled(),true)
  await list.locator('button[title="qa"]').click();await waitPath("/qa");await list.locator('button[title="02"]').click();await waitPath("/qa/02")
  const next=()=>page.locator(".ol-preview-actions").getByRole("button",{name:"下一个",exact:true})
  const prev=()=>page.locator(".ol-preview-actions").getByRole("button",{name:"上一个",exact:true})
  await next().click(); await page.getByText("切换同级目录？",{exact:true}).waitFor()
  assert.match(await page.getByRole("alertdialog").innerText(),/\/qa\/10/)
  await page.getByRole("alertdialog").getByRole("button",{name:"否",exact:true}).click(); await page.getByRole("alertdialog").waitFor({state:"hidden"})
  assert.equal(previewPath(),"/qa/02/2.png")
  assert.equal(calls.filter(x=>x==="/qa/10").length,0)
  await next().click();await page.getByRole("alertdialog").getByRole("button",{name:"是",exact:true}).click();await page.getByRole("alertdialog").waitFor({state:"hidden"});await waitPath("/qa/10")
  assert.equal(previewPath(),"/qa/10/2.png")
  await prev().click();await page.getByRole("alertdialog").getByRole("button",{name:"是",exact:true}).click();await page.getByRole("alertdialog").waitFor({state:"hidden"});await waitPath("/qa/02")
  assert.equal(previewPath(),"/qa/02/2.png")
  const shots = mkdtempSync(join(tmpdir(),"OpenListDirectoryQA-")); await page.screenshot({path:join(shots,"desktop-dark.png")})
  await page.setViewportSize({width:390,height:844})
  const toggle=page.locator(".ol-directory-tools button").first()
  if(await toggle.getAttribute("aria-expanded")==="false")await toggle.click()
  await up.waitFor()
  assert.equal(await page.evaluate(()=>document.documentElement.scrollWidth<=innerWidth),true)
  const shot=join(shots,"mobile.png")
  await page.screenshot({path:shot})
  await up.tap(); await waitPath("/qa"); await up.tap(); await waitPath("/")
  await list.locator('[title="large"]').first().waitFor()
  const metrics = await page.evaluate(async () => {
    const list = document.querySelector(".ol-directory-list")
    const start = performance.now()
    list.querySelector("button[title=large]").click()
    while (!list.querySelector("button[title^='0_start']")) {
      if (performance.now()-start>5000) throw Error("Directory did not render")
      await new Promise(requestAnimationFrame)
    }
    return {rows:list.querySelectorAll("button").length,height:list.scrollHeight,ms:Math.round(performance.now()-start)}
  })
  console.log(metrics)
  assert.ok(metrics.rows < 40)
  assert.equal(metrics.height,1617*44)
  await list.evaluate(el=>{el.scrollTop=el.scrollHeight})
  const tail=list.locator('button[title="_summary.json"]')
  await tail.waitFor()
  await list.locator('button[title^="1614_"]').tap()
  await list.locator('button[title="test.png"]').waitFor()
  await up.tap()
  await list.locator("button.is-return").waitFor()
  assert.equal(await list.locator("button.is-return").getAttribute("data-row"),"1614")
  const search=panel.locator("input")
  await search.fill("_job")
  await list.locator('button[title="_job.json"]').waitFor()
  assert.equal(await list.locator("button").count(),1)
  await search.fill("")
  await page.setViewportSize({width:1440,height:900})
  await tail.waitFor()
  await tail.press("Home")
  await list.locator('button[data-row="0"]:focus').waitFor()
  await page.keyboard.press("ArrowDown")
  await list.locator('button[data-row="1"]:focus').waitFor()
  await page.keyboard.press("End")
  await list.locator('button[data-row="1616"]:focus').waitFor()
  await page.keyboard.press("Escape")
  await panel.waitFor({state:"hidden"})
  assert.ok(await toggle.evaluate(el=>el===document.activeElement))
  await toggle.press("Enter")
  await path.locator("button").first().click()
  await waitPath("/")
  assert.equal(previewPath(),"/qa/02/2.png")
  assert.deepEqual(errors,[])
  console.log(JSON.stringify({pass:true,parentAndRoot:true,cancelUnchanged:true,nextFirst:true,previousLast:true,mobileNoOverflow:true,readOnlyCalls:calls,errors,shot}))
} finally {await browser?.close(); await server.close()}

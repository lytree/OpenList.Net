// Actual single-file published-server plugin acceptance (Windows QA).
// Each apphost uses a fresh temporary SQLite DB and its adjacent official packages.
// External fixtures are independently compiled against SDK DLLs only; no real provider/credentials.
import assert from "node:assert/strict"
import { createServer } from "node:net"
import { mkdtempSync, mkdirSync, writeFileSync, readFileSync, existsSync, createWriteStream, statSync } from "node:fs"
import { dirname, join, resolve, basename } from "node:path"
import { fileURLToPath } from "node:url"
import { tmpdir } from "node:os"
import { spawn, spawnSync } from "node:child_process"
import { randomUUID } from "node:crypto"
import { zipSync } from "fflate"
import { chromium } from "playwright"

const frontend = resolve(dirname(fileURLToPath(import.meta.url)), "..")
const repo = resolve(frontend, "..")
const [headlessArg, desktopArg] = process.argv.slice(2)
assert(headlessArg && desktopArg, "Usage: node frontend/scripts/verify-plugin-published.mjs <isolated-server-apphost> <isolated-desktop-root-server-apphost>")
const executables = [resolve(headlessArg), resolve(desktopArg)]
assert(executables.every(p => basename(p).toLowerCase() === "openlist.server.exe" && existsSync(p)), "Expected two published Windows server executables")
const out = mkdtempSync(join(tmpdir(), "openlist-published-plugins-"))
const checks = []
const password = "Qa-" + randomUUID()
const wait = ms => new Promise(ok => setTimeout(ok, ms))
function check(name, value) { assert(value, name); checks.push(name); console.log("PASS", name) }
function make(dir) { mkdirSync(dir, { recursive: true }); return dir }
function xml(value) { return value.replaceAll("&", "&amp;").replaceAll("<", "&lt;").replaceAll(">", "&gt;").replaceAll('"', "&quot;") }

function buildFixture(index) {
  const dir = make(join(out, "standalone-" + index))
  const dep = make(join(dir, "private"))
  const plugin = make(join(dir, "entry"))
  const version = index + ".0.0"
  const marker = "PRIVATE-SDK-QA-v" + index
  writeFileSync(join(dir, "NuGet.Config"), '<configuration><packageSources><clear /></packageSources></configuration>')
  writeFileSync(join(dep, "Private.csproj"), '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework><AssemblyName>Qa.Plugin.Private</AssemblyName><Version>' + version + '</Version></PropertyGroup></Project>')
  writeFileSync(join(dep, "Marker.cs"), 'namespace QaPrivate; public static class Marker { public static string Get() => "' + marker + '"; }')
  const sdk = name => join(repo, "src", name, "bin", "Release", "net10.0", name + ".dll")
  const references = ["OpenList.Plugin.Abstractions", "OpenList.Plugin.Scraper"].map(name => {
    const path = sdk(name); assert(existsSync(path), "Build SDK first: " + name)
    return '<Reference Include="' + name + '"><HintPath>' + xml(path) + '</HintPath><Private>false</Private></Reference>'
  }).join("")
  writeFileSync(join(plugin, "Entry.csproj"), '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework><AssemblyName>Qa.Plugin.External</AssemblyName><ImplicitUsings>enable</ImplicitUsings><Nullable>enable</Nullable></PropertyGroup><ItemGroup>' + references + '<ProjectReference Include="../private/Private.csproj" /></ItemGroup></Project>')
  writeFileSync(join(plugin, "Entry.cs"), [
    "using OpenList.Plugin.Abstractions; using OpenList.Plugin.Scraper;",
    "namespace QaExternal; public sealed class Entry : IScraperPlugin {",
    'public void Initialize(IPluginEnvironment environment) { var result = QaPrivate.Marker.Get(); if (result != "' + marker + '" || typeof(QaPrivate.Marker).Assembly.GetName().Version!.ToString() != "' + version + '.0") throw new InvalidOperationException("private dependency mismatch"); environment.Host.CreateLogger("qa").Information(result); }',
    "public Task<ScraperSearchResult> SearchAsync(ScraperSearchRequest request, CancellationToken cancellationToken) => Task.FromResult(new ScraperSearchResult());",
    "public Task<ScraperDetails> GetDetailsAsync(ScraperDetailsRequest request, CancellationToken cancellationToken) => Task.FromResult(new ScraperDetails());",
    "public Task<ScraperArtworkContent> OpenArtworkAsync(ScraperArtworkRequest request, CancellationToken cancellationToken) => Task.FromResult(new ScraperArtworkContent()); }",
  ].join("\n"))
  const build = spawnSync("dotnet", ["build", join(plugin, "Entry.csproj"), "-c", "Release", "--configfile", join(dir, "NuGet.Config")], { cwd: dir, encoding: "utf8", windowsHide: true, timeout: 90000, env:{...process.env,DOTNET_CLI_TELEMETRY_OPTOUT:"1"} })
  writeFileSync(join(dir, "build.log"), (build.stdout ?? "") + (build.stderr ?? ""))
  assert.equal(build.status, 0, "Standalone SDK build failed: " + marker)
  const output = join(plugin, "bin", "Release", "net10.0")
  check("independent SDK-only compile " + marker, existsSync(join(output, "Qa.Plugin.External.dll")) && existsSync(join(output, "Qa.Plugin.Private.dll")))
  return output
}

function makePackage(output, suffix, missingPrivate = false) {
  const id = "qa.external-" + suffix
  const manifest = {
    id, version: "1.0.0", displayName: {"en-US":"QA independent " + suffix},
    sdkRange: ">=1.0.0 <2.0.0", targetFramework: "net10.0", runtimeIds: ["any"],
    entryAssembly: "Qa.Plugin.External.dll", entryType: "QaExternal.Entry",
    capabilities: [{type:"scraper",providerId:"qa-provider-"+suffix,contractVersion:"1.0",configSchemaVersion:1}],
    settings:[{key:"note",kind:"string",label:{"en-US":"QA note"}}],
  }
  const entries = {
    "plugin.json": Buffer.from(JSON.stringify(manifest)),
    "Qa.Plugin.External.dll": readFileSync(join(output,"Qa.Plugin.External.dll")),
    "Qa.Plugin.External.deps.json": readFileSync(join(output,"Qa.Plugin.External.deps.json")),
  }
  if (!missingPrivate) entries["Qa.Plugin.Private.dll"] = readFileSync(join(output,"Qa.Plugin.Private.dll"))
  const bytes = zipSync(entries)
  const file = join(out, id+".zip"); writeFileSync(file,bytes)
  return {id,bytes,file}
}
async function freePort(){
  const socket=createServer()
  await new Promise((ok,fail)=>{socket.once("error",fail);socket.listen(0,"127.0.0.1",ok)})
  const port=socket.address().port
  await new Promise(ok=>socket.close(ok))
  assert(port!==5244&&port!==8787)
  return port
}
async function start(exe,data,label,skip=false) {
  const dir=make(join(out,label)), port=await freePort(), base="http://127.0.0.1:"+port
  const logfile=join(dir,"server.log")
  const log=createWriteStream(logfile)
  const env={...process.env,AdminPassword:password,OpenList__AdminPassword:password,ASPNETCORE_URLS:base,DistDir:frontend,DataDir:data,
    OpenList__Database__Type:"sqlite",OpenList__Database__DBFile:join(data,"qa.db"),
    OpenList__FTP__Enable:"false",OpenList__SFTP__Enable:"false",
    OpenList__Plugins__DataDirectory:join(data,"plugins"),OpenList__Plugins__SkipExternal:String(skip)}
  // Test real preinstalled lookup relative to the published apphost, never a source-tree override.
  for (const key of Object.keys(env)) if (key.toLowerCase()==="openlist__plugins__preinstalleddirectory") delete env[key]
  const child=spawn(exe,[],{cwd:dir,windowsHide:true,env,stdio:["ignore","pipe","pipe"]})
  let spawnError=null;child.once("error",e=>{spawnError=e})
  child.stdout.pipe(log,{end:false});child.stderr.pipe(log,{end:false})
  async function stop(){
    if(child.exitCode===null&&child.signalCode===null){
      const terminated=new Promise(ok=>child.once("close",ok));child.kill();await Promise.race([terminated,wait(5000)])
    }
    await new Promise(ok=>log.end(ok))
    if(existsSync(logfile))writeFileSync(logfile,readFileSync(logfile,"utf8").replaceAll(password,"[synthetic password redacted]"))
    assert(child.exitCode!==null||child.signalCode!==null||spawnError,"isolated child did not stop")
    let reachable=false;try{reachable=(await fetch(base+"/ping",{signal:AbortSignal.timeout(1500)})).ok}catch{}
    assert(!reachable,"isolated port remained reachable")
  }
  let token
  async function api(path,body,code=200){
    const response=await fetch(base+"/api/"+path,{method:body===undefined?"GET":"POST",
      headers:{"Content-Type":"application/json",Authorization:token??""},body:body===undefined?undefined:JSON.stringify(body)})
    assert.equal(response.status,200,path)
    const result=await response.json()
    assert.equal(result.code,code,path+" code="+result.code+" "+result.message)
    return result.data
  }
  try {
    let ready=false
    for(let i=0;i<120;i++){if(spawnError||child.exitCode!==null)throw Error("published child exited: "+label);try{if((await fetch(base+"/ping")).ok){ready=true;break}}catch{}await wait(250)}
    assert(ready,"published apphost not ready "+label)
    const anonymous=await fetch(base+"/api/admin/plugins")
    check(label+" anonymous denied",anonymous.status===401)
    token=(await api("auth/login",{username:"admin",password})).token
    assert(token)
    return {base,token,api,stop,logfile}
  }catch(e){await stop();throw e}
}
const byId=(overview,id)=>overview.plugins.find(p=>p.id===id)
function assertOfficial(overview,label) {
  for(const id of ["official.readonly-storage","official.offline-scraper"]){
    const plugin=byId(overview,id)
    check(label+" startup "+id,plugin?.status==="loaded"&&plugin.source==="preinstalled"&&plugin.capabilities.every(c=>c.implemented))
  }
}
async function upload(s,pkg){
  const form=new FormData()
  form.append("package",new Blob([pkg.bytes],{type:"application/zip"}),pkg.id+".zip")
  const raw=await fetch(s.base+"/api/admin/plugins/install/preview",{method:"POST",headers:{Authorization:s.token},body:form})
  assert.equal(raw.status,200)
  const preview=(await raw.json()).data
  assert(preview?.valid,"synthetic independent package pre-check failed "+pkg.id)
  const result=await s.api("admin/plugins/install/confirm",{previewId:preview.previewId,requestId:randomUUID()})
  check("actual install staged "+pkg.id,result.pluginId===pkg.id&&result.requiresRestart)
}
async function browserAcceptance(s, pkg) {
  const browser=await chromium.launch({headless:true,channel:"msedge"})
  try {
    for(const [width,height,theme] of [[1440,900,"light"],[1440,900,"dark"],[390,844,"light"],[390,844,"dark"]]){
      const p=await browser.newPage({locale:"en-US",viewport:{width,height}})
      const errors=[];p.on("pageerror",e=>errors.push(String(e)))
      await p.addInitScript(({token,theme})=>{localStorage.setItem("token",token);localStorage.setItem("lang","en");localStorage.setItem("theme-mode",theme)},{token:s.token,theme})
      await p.goto(s.base+"/@manage/plugins")
      await p.locator(".ol-plugins-page").waitFor()
      await p.getByText("official.readonly-storage",{exact:true}).waitFor()
      await p.getByText("official.offline-scraper",{exact:true}).waitFor()
      check("real Edge plugin page "+width+" "+theme,await p.locator(".ol-plugins-card").count()>=2)
      check("real Edge no horizontal overflow "+width+" "+theme,await p.evaluate(()=>document.documentElement.scrollWidth<=window.innerWidth+1))
      await p.screenshot({path:join(out,"plugin-"+width+"-"+theme+".png"),fullPage:true})
      if(width===1440&&theme==="light"){
        const card=p.locator(".ol-plugins-card").filter({hasText:"official.readonly-storage"})
        await card.getByRole("button",{name:"Settings",exact:true}).click()
        const form=card.locator(".ol-plugins-settings-form")
        await form.locator("input[type=text]").fill("QA browser label")
        await form.locator("input[type=password]").fill("QA synthetic write-only token")
        await form.getByRole("button",{name:"Save settings",exact:true}).click()
        await p.waitForFunction(()=>document.querySelector(".ol-plugins-settings-form input[type=password]")?.value==="")
        const config=await s.api("admin/plugins/official.readonly-storage/instances/default/settings?lang=en-US")
        check("real Edge settings save and secret masking",config.fields.some(f=>f.key==="rootLabel"&&f.value==="QA browser label")&&
          config.fields.some(f=>f.key==="readOnlyNotice"&&f.value===null&&f.hasValue))
        await p.screenshot({path:join(out,"plugin-real-settings.png"),fullPage:true})

        // Submit to the real service and intentionally drop its successful
        // network response. Retry must send the exact same preview/request.
        const observed=[]
        const pattern="**/api/admin/plugins/install/confirm"
        const lostHandler=async route=>{
          observed.push(route.request().postDataJSON())
          const response=await route.fetch()
          const body=await response.json()
          if(body.code!==200)throw Error("actual confirm did not commit: "+body.code)
          await route.abort("failed")
        }
        await p.route(pattern,lostHandler)
        await p.locator("input[type=file]").setInputFiles(pkg.file)
        const dialog=p.getByRole("alertdialog")
        await dialog.waitFor()
        await dialog.getByRole("button",{name:"Confirm",exact:true}).click()
        const retry=p.getByRole("button",{name:"Retry same request",exact:true})
        await retry.waitFor()
        check("real Edge lost response retains original command",await p.getByRole("button",{name:"Upload package",exact:true}).isDisabled()&&observed.length===1)
        check("real server committed despite dropped response",byId(await s.api("admin/plugins"),pkg.id)?.status==="pendingRestart")
        await p.screenshot({path:join(out,"plugin-unknown-receipt.png"),fullPage:true})
        await p.unroute(pattern,lostHandler)
        await p.route(pattern,async route=>{observed.push(route.request().postDataJSON());await route.continue()})
        await retry.click()
        await retry.waitFor({state:"hidden"})
        await p.getByText(pkg.id,{exact:true}).waitFor()
        check("real Edge exact receipt replay",observed.length===2&&JSON.stringify(observed[0])===JSON.stringify(observed[1]))
        check("actual UI install staged "+pkg.id,byId(await s.api("admin/plugins"),pkg.id)?.status==="pendingRestart")
      }
      check("real Edge no JS error "+width+" "+theme,errors.length===0)
      await p.close()
    }
  }finally{await browser.close()}
}
let current=null,success=false
try{
  const first=buildFixture(1),second=buildFixture(2)
  const packages=[makePackage(first,"one"),makePackage(second,"two"),makePackage(first,"missing",true)]
  const data=make(join(out,"headless-data"))
  current=await start(executables[0],data,"server-initial")
  assertOfficial(await current.api("admin/plugins"),"headless")
  await browserAcceptance(current,packages[0])
  for(const pkg of packages.slice(1)) await upload(current,pkg)
  const pending=await current.api("admin/plugins")
  check("SDK fixtures stay pending until restart",packages.every(p=>byId(pending,p.id)?.status==="pendingRestart"))
  await current.stop();current=null
  current=await start(executables[0],data,"server-restart")
  const loaded=await current.api("admin/plugins")
  assertOfficial(loaded,"headless restart")
  check("two independent same-named dependencies both loaded",packages.slice(0,2).every(p=>byId(loaded,p.id)?.status==="loaded"))
  check("missing private dependency isolated",byId(loaded,packages[2].id)?.status!=="loaded" && byId(loaded,packages[2].id)?.capabilities.every(c=>!c.implemented))
  const settingsPath="admin/plugins/"+packages[0].id+"/instances/default/settings"
  const snap=await current.api(settingsPath)
  await current.api(settingsPath,{values:{note:"synthetic-retained"},expectedRevision:snap.revision})
  const actionPath="admin/plugins/"+packages[0].id+"/actions"
  const action=await current.api(actionPath,{action:"disable"})
  await current.api(actionPath,{action:"disable",previewId:action.previewId,requestId:randomUUID()})
  const log=current.logfile
  await current.stop();current=null
  const logger=readFileSync(log,"utf8")
  check("real apphost executed both private version probes",logger.includes("PRIVATE-SDK-QA-v1")&&logger.includes("PRIVATE-SDK-QA-v2"))
  current=await start(executables[0],data,"server-disabled")
  const disabled=await current.api("admin/plugins")
  check("disabled fixture not reloaded",byId(disabled,packages[0].id)?.status==="disabled"&&byId( disabled,packages[1].id)?.status==="loaded")
  check("disable preserves instance values",(await current.api(settingsPath)).fields[0].value==="synthetic-retained")
  await current.stop();current=null
  current=await start(executables[0],data,"server-safe-mode",true)
  const safe=await current.api("admin/plugins")
  assertOfficial(safe,"safe mode")
  check("safe mode skips external packages",safe.skipExternal&&
    byId(safe,packages[0].id)?.status==="disabled"&&packages.slice(1).every(p=>byId(safe,p.id)?.status==="skipped")&&
    packages.every(p=>byId(safe,p.id)?.capabilities.every(c=>!c.implemented)))
  await current.stop();current=null
  current=await start(executables[1],make(join(out,"desktop-data")),"desktop-core")
  assertOfficial(await current.api("admin/plugins"),"desktop-root published core")
  await upload(current,packages[0])
  await current.stop();current=null
  current=await start(executables[1],join(out,"desktop-data"),"desktop-core-restart")
  const desktop=await current.api("admin/plugins")
  check("desktop-root core independently loads external SDK package after restart",byId(desktop,packages[0].id)?.status==="loaded")
  await current.stop();current=null
  success=true
}catch(e){console.error(e);process.exitCode=1}
finally{
 if(current)await current.stop()
 writeFileSync(join(out,"result.json"),JSON.stringify({success,checks,headlessBytes:statSync(executables[0]).size,desktopCoreBytes:statSync(executables[1]).size},null,2))
 console.log("PUBLISHED_PLUGIN_QA_ARTIFACTS",out)
}


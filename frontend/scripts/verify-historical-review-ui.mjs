import assert from "node:assert/strict"
import { chromium } from "playwright"
import { mkdtempSync,mkdirSync,writeFileSync,readFileSync } from "node:fs"
import { join } from "node:path"
import { tmpdir } from "node:os"

const { BASE, ADMIN_PASS, QA_ISOLATED, BROWSER_PATH }=process.env
assert.equal(QA_ISOLATED,"1")
const url=new URL(BASE)
assert.equal(url.hostname,"127.0.0.1")
assert.notEqual(url.port,"5244")
assert(ADMIN_PASS)
let token
async function api(path,data) {
  const res=await fetch(BASE+"/api/"+path,{method:data===undefined?"GET":"POST",
    headers:{"Content-Type":"application/json",Authorization:token??""},
    body:data===undefined?undefined:JSON.stringify(data)})
  assert.equal(res.status,200,path)
  const json=await res.json()
  assert.equal(json.code,200,path+" "+JSON.stringify(json))
  return json.data
}
token=(await api("auth/login",{username:"admin",password:ADMIN_PASS})).token
const dir=mkdtempSync(join(tmpdir(),"openlist-history-review-"))
mkdirSync(join(dir,"library","show"),{recursive:true})
const physical=join(dir,"library","show","movie.mp4"), bytes=Buffer.from([4,3,2,1])
writeFileSync(physical,bytes)
const mount="/qa-review-"+Date.now()
await api("admin/storage/create",{mount_path:mount,driver:"Local",addition:JSON.stringify({root_folder_path:dir})})
const library=await api("media/manage/library/libraries",{name:"QA History Review",path:mount+"/library",type:2,auto_scan:false,private:true})
const base="media/manage/library/libraries/"+library.id, org="media/manage/organize/libraries/"+library.id
await api(base+"/scan",{})
let state
for(let i=0;i<200;i++){state=await api(base+"/scan");if(state.state!=="running")break;await new Promise(r=>setTimeout(r,100))}
assert.equal(state.state,"completed")
const item=(await api("media/items?library_id="+library.id)).content[0]
const file=(await api("media/items/"+item.id+"/files"))[0]
const old=await api(org+"/preview",{fileId:file.id,name:"past"})
const batch=await api(org+"/plan",{preset:"movie",pattern:"{title}/renamed"})
assert.equal((await api(org+"/operations")).find(x=>x.id===old.id).reviewRequired,false)
assert.equal((await api("media/manage/organize/batches/"+batch.id)).reviewRequired,false)
await api(base+"/update",{include_regexes:".*"})
assert.equal((await api(org+"/operations")).find(x=>x.id===old.id).reviewRequired,true)
assert.equal((await api("media/manage/organize/batches/"+batch.id)).reviewRequired,true)
const browser=await chromium.launch({headless:true,...(BROWSER_PATH?{executablePath:BROWSER_PATH}:{channel:"msedge"})})
let replay=0
try {
  for(const width of [390,1440]) {
    const page=await browser.newPage({locale:"en-US",viewport:{width,height:900}})
    const errors=[]
    page.on("pageerror",e=>errors.push(String(e)))
    page.on("request",r=>{if(r.method()==="POST"&&/\/(apply|undo|confirm)$/.test(new URL(r.url()).pathname)&&r.url().includes("/media/manage/organize/"))replay++})
    await page.addInitScript(t=>{localStorage.setItem("token",t);localStorage.setItem("lang","en")},token)
    await page.goto(BASE+"/@manage/media-cleanup")
    await page.getByRole("combobox").first().click()
    await page.getByRole("option",{name:library.name,exact:true}).click()
    await page.getByText("Review required",{exact:true}).first().waitFor()
    assert.equal(await page.getByRole("button",{name:"Apply",exact:true}).count(),0)
    await page.getByRole("button",{name:"View",exact:true}).click()
    const dialog=page.getByRole("dialog")
    await dialog.getByRole("alert").waitFor()
    assert.match(await dialog.getByRole("alert").textContent(),/Select the current file/)
    assert.equal(await dialog.getByRole("button",{name:/Confirm|Undo/}).count(),0)
    await dialog.getByRole("button",{name:"Review current files",exact:true}).click()
    await page.waitForURL("**/@manage/media-items")
    assert.deepEqual(errors,[])
    await page.close()
  }
  assert.equal(replay,0)
  assert.deepEqual(readFileSync(physical),bytes)
  assert.equal((await api(org+"/operations")).find(x=>x.id===old.id).state,"preview")
  assert.equal((await api("media/manage/organize/batches/"+batch.id)).state,"preview")
  console.log("PASS real Edge historical review: wide/narrow, stale single and batch read-only, fresh-selection navigation, zero replay requests and original bytes unchanged")
} finally {await browser.close()}

import assert from "node:assert/strict"
import { chromium } from "playwright"
import { mkdtempSync, mkdirSync, writeFileSync, readFileSync } from "node:fs"
import { join } from "node:path"
import { tmpdir } from "node:os"

const { BASE, ADMIN_PASS, QA_ISOLATED, BROWSER_PATH } = process.env
assert.equal(QA_ISOLATED, "1")
const uri = new URL(BASE)
assert.equal(uri.hostname, "127.0.0.1")
assert.notEqual(uri.port, "5244")
assert(ADMIN_PASS)
const root=mkdtempSync(join(tmpdir(),"openlist-ops-"))
mkdirSync(join(root,"library"))
mkdirSync(join(root,"trash"))
const filename="movie.mp4", sample=Buffer.from([1,2,3,4])
writeFileSync(join(root,"library",filename),sample)
let token
async function raw(path, data, auth=true) {
  return fetch(BASE+"/api/"+path,{method:data===undefined?"GET":"POST",
    headers:{"Content-Type":"application/json",Authorization:auth?token??"":""},
    body:data===undefined?undefined:JSON.stringify(data)})
}
async function api(path,data) {
  const res=await raw(path,data)
  assert.equal(res.status,200,path)
  const json=await res.json()
  assert.equal(json.code,200,path+" "+json.message)
  return json.data
}
token=(await api("auth/login",{username:"admin",password:ADMIN_PASS})).token
const mount="/qa-ops-"+Date.now(), libraryPath=mount+"/library"
await api("admin/storage/create",{mount_path:mount,driver:"Local",addition:JSON.stringify({root_folder_path:root})})
const library=await api("media/manage/library/libraries",{name:"QA Operations",path:libraryPath,type:2,auto_scan:false,private:true})
const lib="media/manage/organize/libraries/"+library.id
await api(lib+"/trash",{directory:mount+"/trash"})
assert.equal((await api(lib+"/trash")).directory,mount+"/trash")
assert.deepEqual(await api(lib+"/operations"),[])
assert.deepEqual(await api(lib+"/batches"),[])
assert.equal((await raw("media/libraries/"+library.id+"/trash")).status,404)
assert.equal((await raw("media/tasks")).status,404)
assert.equal((await raw("media/manage/tasks/scan",undefined,false)).status,401)
assert((await api("media/manage/tasks/scan")).some(x=>x.library_id===library.id))
assert((await api("media/manage/tasks/scrape")).some(x=>x.library_id===library.id))
const browser=await chromium.launch({headless:true,...(BROWSER_PATH?{executablePath:BROWSER_PATH}:{channel:"msedge"})})
try {
  const page=await browser.newPage({locale:"en-US",viewport:{width:1440,height:900}})
  const errors=[]
  page.on("pageerror",e=>errors.push(String(e)))
  await page.addInitScript(t=>{localStorage.setItem("token",t);localStorage.setItem("lang","en")},token)
  const responseFor=path=>page.waitForResponse(r=>new URL(r.url()).pathname==="/api/"+path && r.request().method()==="GET")
  const taskReads=Promise.all([responseFor("media/manage/tasks/scan"),responseFor("media/manage/tasks/scrape")])
  await page.goto(BASE+"/@manage/tasks")
  for (const response of await taskReads) assert.equal((await response.json()).code,200)
  await page.goto(BASE+"/@manage/media-cleanup")
  const reads=Promise.all(["trash","operations","batches"].map(s=>responseFor(lib+"/"+s)))
  await page.getByRole("combobox").first().click()
  await page.getByRole("option",{name:"QA Operations",exact:true}).click()
  for (const response of await reads) assert.equal((await response.json()).code,200)
  assert.deepEqual(readFileSync(join(root,"library",filename)),sample)
  assert.deepEqual(errors,[])
  console.log("PASS task-center and cleanup actual canonical requests, retired paths, guest rejection, original source unchanged")
} finally {await browser.close()}

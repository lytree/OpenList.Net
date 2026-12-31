import assert from "node:assert/strict"
import { chromium } from "playwright"
import { mkdtempSync, writeFileSync, readFileSync } from "node:fs"
import { join } from "node:path"
import { tmpdir } from "node:os"

const { BASE, ADMIN_PASS, QA_ISOLATED } = process.env
assert.equal(QA_ISOLATED, "1", "Requires a newly created isolated server")
const uri = new URL(BASE)
assert.equal(uri.hostname, "127.0.0.1")
assert.notEqual(uri.port, "5244")
assert(ADMIN_PASS)
const root = mkdtempSync(join(tmpdir(), "openlist-management-"))
const name = "QaManagement.S01E01.mp4"
const bytes = Buffer.from([1, 2, 3, 4])
writeFileSync(join(root,name),bytes)
let token
async function api(path, data) {
  const res = await fetch(BASE+"/api/"+path,{method:data?"POST":"GET",headers:{"Content-Type":"application/json",Authorization:token??""},body:JSON.stringify(data)})
  const body=await res.json()
  assert.equal(body.code,200,path+" "+body.message)
  return body.data
}
token=(await api("auth/login",{username:"admin",password:ADMIN_PASS})).token
const mount="/qa-management-"+Date.now(), path=mount+"/"+name
await api("admin/storage/create",{mount_path:mount,driver:"Local",addition:JSON.stringify({root_folder_path:root})})
const library=await api("media/manage/library/libraries",{name:"QA Management",path:mount,type:2,auto_scan:false,private:true})
const canonical="media/manage/association/"
const links=()=>api(canonical+"files/links",{paths:[path]})
const browser=await chromium.launch({channel:"msedge",headless:true})
try {
  const page=await browser.newPage({locale:"en-US",viewport:{width:390,height:844}})
  const errors=[]
  page.on("pageerror",e=>errors.push(String(e)))
  page.setDefaultTimeout(15000)
  await page.addInitScript(t=>{localStorage.setItem("token",t);localStorage.setItem("lang","en");localStorage.setItem("files.showMedia","1")},token)
  await page.goto(BASE+"/files?"+new URLSearchParams({path:mount}))
  const row=page.locator('[data-result-path="'+path+'"]:visible').first()
  await row.waitFor()
  await row.locator(".ol-row-check").click()
  await page.getByRole("button",{name:"Add to library",exact:true}).click()
  await page.waitForURL("**/@manage/media-import")
  assert.equal(new URL(page.url()).search,"")
  await page.locator(".ol-media-management").waitFor()
  assert.equal(await page.locator(".ol-media-management textarea").inputValue(),path)
  assert.equal((await links()).length,0)
  await page.locator(".ol-media-management [role=combobox]").click()
  await page.getByRole("option",{name:"QA Management · "+mount}).click()
  await page.getByRole("button",{name:"Preview intake",exact:true}).click()
  await page.getByRole("dialog").waitFor()
  assert.equal((await links()).length,0)
  await page.getByRole("dialog").getByRole("button",{name:"Cancel",exact:true}).click()
  assert.equal((await links()).length,0)
  await page.getByRole("button",{name:"Preview intake",exact:true}).click()
  await page.getByRole("dialog").getByRole("checkbox",{name:path,exact:true}).click()
  await page.getByRole("dialog").getByRole("button",{name:/Add to library · 1/}).click()
  await page.locator(".ol-media-management").getByText("This receipt reports only the explicit selection. Source files remain unchanged.",{exact:true}).waitFor()
  const [linked]=await links()
  assert(linked.fileId)
  assert.deepEqual(readFileSync(join(root,name)),bytes)
  assert.equal(await page.evaluate(()=>document.documentElement.scrollWidth<=innerWidth+1),true)
  await page.setViewportSize({width:1440,height:900})
  assert.equal(await page.evaluate(()=>document.documentElement.scrollWidth<=innerWidth+1),true)
  await page.setViewportSize({width:390,height:844})
  await page.getByRole("button",{name:"Return to source",exact:true}).click()
  await page.waitForURL("**/files?*")
  await row.locator(".ol-display-link").waitFor()
  await row.locator(".ol-row-more").click()
  await page.getByText("Hide in media library",{exact:true}).click()
  await page.waitForURL("**/@manage/media-import")
  assert.equal((await links())[0].hidden,false)
  await page.getByRole("button",{name:"Hide in media library",exact:true}).click()
  await page.locator(".ol-media-management").getByText("Operation confirmed. Source files remain unchanged.",{exact:true}).waitFor()
  assert.equal((await links())[0].hidden,true)
  assert.equal((await links())[0].fileId,linked.fileId)
  assert.deepEqual(readFileSync(join(root,name)),bytes)
  const profileBefore=await api("media/manage/profile/libraries/"+library.id+"/profile")
  await page.goto(BASE+"/@manage/media-policy?library="+library.id)
  const editor=page.locator(".ol-policy-editor")
  await editor.getByText("Disable online metadata matching",{exact:true}).waitFor()
  assert.equal(await editor.getByRole("checkbox",{name:"Disable online metadata matching",exact:true}).isChecked(),true)
  assert.deepEqual(await api("media/manage/profile/libraries/"+library.id+"/profile"),profileBefore)
  assert.equal(await page.evaluate(()=>document.documentElement.scrollWidth<=innerWidth+1),true)
  await page.setViewportSize({width:1440,height:900})
  assert.equal(await page.evaluate(()=>document.documentElement.scrollWidth<=innerWidth+1),true)
  const [orphanReply, duplicateReply] = await Promise.all([
    page.waitForResponse(r=>new URL(r.url()).pathname==="/api/media/manage/cleanup/orphans"),
    page.waitForResponse(r=>new URL(r.url()).pathname==="/api/media/manage/cleanup/duplicates"),
    page.goto(BASE+"/@manage/media-cleanup"),
  ])
  assert.equal((await orphanReply.json()).code,200)
  assert.equal((await duplicateReply.json()).code,200)
  const [reviewReply] = await Promise.all([
    page.waitForResponse(r=>new URL(r.url()).pathname==="/api/media/manage/review/queue"),
    page.goto(BASE+"/@manage/media-review"),
  ])
  assert.equal((await reviewReply.json()).code,200)
  await page.goto(BASE+"/@manage/tags")
  await page.getByPlaceholder("Tag name",{exact:true}).fill("QA migrated tag")
  const [tagReply] = await Promise.all([
    page.waitForResponse(r=>r.request().method()==="POST" && new URL(r.url()).pathname==="/api/media/manage/tagging/tags"),
    page.getByRole("button",{name:"Add tag",exact:true}).click(),
  ])
  assert.equal((await tagReply.json()).code,200)
  assert((await api("media/tags")).some(x=>x.name==="QA migrated tag"))
  const headers={Authorization:token,"Content-Type":"application/json"}
  const retired=await page.request.get(BASE+"/api/media/cleanup/orphans",{headers})
  assert.equal(retired.status(),404)
  assert.equal((await retired.json()).code,404)
  const oldWrite=await page.request.post(BASE+"/api/media/tags",{headers,data:{name:"must-not-create"}})
  assert([404,405].includes(oldWrite.status()))
  assert(!(await api("media/tags")).some(x=>x.name==="must-not-create"))
  const [hidden]=await links()
  await api(canonical+"files/"+hidden.fileId+"/display",{libraryId:hidden.libraryId,itemId:hidden.itemId,path:hidden.path,revision:hidden.revision,hidden:false,requestId:crypto.randomUUID()})
  await api("media/manage/profile/libraries/"+library.id+"/profile",{revision:0,offline:true,fields:[{key:"qa",label:"QA manual field",type:"text",source:"manual",visible:true}]})
  await page.goto(BASE+"/media/item/"+linked.itemId)
  const fields=page.locator(".ol-custom-fields").first()
  await fields.getByText(/QA manual field/).waitFor()
  await fields.getByRole("button",{name:"Edit",exact:true}).click()
  await page.getByLabel("QA manual field",{exact:true}).fill("Verified canonical write")
  const [fieldReply]=await Promise.all([
    page.waitForResponse(r=>r.request().method()==="POST" && new URL(r.url()).pathname==="/api/media/manage/profile/items/"+linked.itemId+"/fields"),
    fields.getByRole("button",{name:"Save",exact:true}).click()
  ])
  assert.equal((await fieldReply.json()).code,200)
  const publicFields=await api("media/items/"+linked.itemId+"/fields")
  assert.equal(publicFields.find(x=>x.key==="qa").value,"Verified canonical write")
  await page.goto(BASE+"/@manage/media")
  const libRow=page.locator(".vxe-body--row").filter({hasText:"QA Management"}).first()
  await libRow.waitFor()
  const libraryEndpoint="/api/media/manage/library/libraries/"+library.id
  await page.getByRole("button",{name:"QA Management",exact:true}).click()
  await page.getByRole("textbox",{name:"Name",exact:true}).fill("QA Management renamed")
  const [libraryWrite]=await Promise.all([
    page.waitForResponse(r=>r.request().method()==="POST" && new URL(r.url()).pathname===libraryEndpoint+"/update"),
    page.locator(".ol-library-footer").getByRole("button",{name:"Save",exact:true}).click(),
  ])
  assert.equal((await libraryWrite.json()).code,200)
  assert.equal((await api("media/libraries/"+library.id)).name,"QA Management renamed")
  const renamed=page.locator(".vxe-body--row").filter({hasText:"QA Management renamed"}).first()
  await renamed.waitFor()
  const [scanRequest]=await Promise.all([
    page.waitForResponse(r=>r.request().method()==="POST" && new URL(r.url()).pathname===libraryEndpoint+"/scan"),
    page.getByRole("button",{name:"Scan",exact:true}).click(),
  ])
  assert.equal((await scanRequest.json()).code,200)
  let scanState
  for(let i=0;i<80;i++) {
    scanState=await api("media/manage/library/libraries/"+library.id+"/scan")
    if(scanState.state==="completed" || scanState.state==="failed") break
    await page.waitForTimeout(250)
  }
  assert.equal(scanState.state,"completed")
  assert((await api("media/manage/library/libraries/"+library.id+"/scan/logs")).length>0)
  assert.deepEqual(readFileSync(join(root,name)),bytes)
  const oldScan=await page.request.get(BASE+"/api/media/libraries/"+library.id+"/scan",{headers})
  assert.equal(oldScan.status(),404)
  assert.deepEqual(errors,[])
  console.log("PASS resource handoff, explicit preview/cancel, confirm, source return, visibility change, source integrity, responsive layouts, embedded processing policy, canonical cleanup/review/tagging/field-write and library update/scan/logs network, retired route 404/405 and no page errors")
} finally { await browser.close() }

import assert from "node:assert/strict"
import { randomUUID } from "node:crypto"
import { mkdtempSync, writeFileSync } from "node:fs"
import { tmpdir } from "node:os"
import { join } from "node:path"
import { chromium } from "playwright"

const [url, libraryId, itemId, readerId] = process.argv.slice(2)
const base = new URL(url), admin = process.env.OPENLIST_EDGE_ADMIN_TOKEN,
  reader = process.env.OPENLIST_EDGE_READER_TOKEN, other = process.env.OPENLIST_EDGE_OTHER_TOKEN
assert(base.protocol === "http:" && base.hostname === "127.0.0.1" && Number(base.port) > 1024 &&
  ![5244, 8787].includes(Number(base.port)) && [libraryId, itemId, readerId].every(x => /^\d+$/.test(x) && Number(x)>0) && admin && reader && other)
const out = mkdtempSync(join(tmpdir(), "openlist-standalone-full-edge-")), checks = [], warnings = []
const oldTitle = "Synthetic original work", newTitle = "Synthetic corrected work"
const managePath = `/api/media/manage/standalone-metadata/libraries/${libraryId}/works/${itemId}`
const listPath = `/api/media/standalone-metadata/libraries/${libraryId}/works`
const detailPath = `${listPath}/${itemId}`
const libraryUrl = base.origin + `/media/library?library=${libraryId}`
const scopes = [[1440,900,"light"],[1440,900,"dark"],[390,844,"light"],[390,844,"dark"]]
function check(label, value) { assert(value, label); checks.push(label); console.log("PASS", label) }
async function api(path, token, body, code=200) {
  assert(path.startsWith("/api/") && !path.startsWith("//"))
  const response = await fetch(base.origin + path, { method:body===undefined?"GET":"POST", headers:{Authorization:token,...(body===undefined?{}:{"Content-Type":"application/json"})}, body:body===undefined?undefined:JSON.stringify(body), redirect:"error" })
  const json = await response.json()
  assert.equal(response.status,200); assert.equal(json.code,code)
  return json.data
}
async function grant(allowed) {
  const result = await api(managePath+"/readers",admin)
  const row = result.readers.find(r=>r.userId===Number(readerId));assert(row)
  const changed = await api(managePath+"/grant",admin,{requestId:randomUUID(),userId:Number(readerId),allowed,libraryRevision:row.libraryRevision,expectedRevision:row.revision,scopeDigest:row.scopeDigest})
  assert(changed.allowed===allowed&&changed.sourceGrant===false)
}
const browser = await chromium.launch({channel:"msedge",headless:true})
async function page(token, width=1440, height=900, theme="light") {
  const context=await browser.newContext({locale:"en-US",viewport:{width,height}}), p=await context.newPage(), errors=[], requests=[]
  // A real application/real loopback API, not a response stub. Abort any
  // off-origin connection, because this fixture must never access an external service.
  await context.route("**/*", r=>{
    const u=new URL(r.request().url());
    if(u.origin===base.origin || ["data:","blob:"].includes(u.protocol))return r.continue()
    warnings.push("off-origin request prevented: "+u.origin); return r.abort()
  })
  p.on("pageerror",e=>errors.push(String(e)));p.on("request",r=>requests.push({path:new URL(r.url()).pathname,method:r.method()}))
  await p.addInitScript(({token,theme})=>{localStorage.setItem("token",token);localStorage.setItem("lang","en");localStorage.setItem("theme-mode",theme)},{token,theme})
  return {context,p,errors,requests}
}
function assertNoSource(label, requests) {
  check(label, !requests.some(r=>r.path===`/api/media/items/${itemId}` || r.path.startsWith(`/api/media/items/${itemId}/`) || /\/(playback|hls|transcode|stream|file-grants|metadata-asset)\//.test(r.path)))
}
async function openReader(f, title) {
  await f.p.goto(libraryUrl)
  const panel=f.p.locator("[data-standalone-metadata-panel]")
  await panel.waitFor({timeout:25000})
  assert.equal(await panel.locator("[data-standalone-metadata-row]").count(),0)
  assert.equal(await panel.getByText(title,{exact:true}).count(),0)
  await panel.getByRole("button",{name:"Metadata-only works",exact:true}).click()
  await panel.locator("[data-standalone-metadata-row]").getByRole("button",{name:title,exact:true}).waitFor({timeout:20000})
  await panel.locator("[data-standalone-metadata-row]").getByRole("button",{name:title,exact:true}).click()
  const detail=panel.locator("[data-standalone-metadata-detail]")
  await detail.getByText(title,{exact:true}).waitFor({timeout:20000})
  assert.equal(await detail.locator("video,audio,img,a[href]").count(),0)
  assert.equal(await detail.getByText("No source added",{exact:true}).count(),1)
  return {panel,detail}
}
async function adminEditor(f) {
  await f.p.goto(base.origin+"/@manage/media-items")
  await f.p.getByRole("button",{name:"Standalone works (no files)",exact:true}).click({timeout:25000})
  const dialog=f.p.getByRole("dialog",{name:"Standalone works (no files)"})
  await dialog.waitFor(); await dialog.getByRole("combobox").first().click()
  await f.p.getByRole("option",{name:"Synthetic full Edge private",exact:true}).click()
  await dialog.getByRole("button",{name:"Edit metadata and history",exact:true}).click({timeout:20000})
  const editor=dialog.locator("[data-standalone-manual-editor]"), history=editor.locator("[data-manual-history]")
  await history.waitFor({timeout:20000})
  return {dialog,editor,history}
}
try {
  const before=await page(reader); const initial=await openReader(before,oldTitle)
  check("initial metadata-only exact detail", (await initial.detail.innerText()).includes("2025") && (await initial.detail.innerText()).includes("Initial synthetic overview"))
  assertNoSource("initial user detail never requests source",before.requests)
  await before.p.screenshot({path:join(out,"reader-initial-1440-light.png"),animations:"disabled"})
  const first=await page(admin); const {dialog,editor,history}=await adminEditor(first)
  check("initial original creation snapshot",(await history.innerText()).includes(oldTitle) && (await history.innerText()).includes("No manual edits yet."))
  await editor.getByRole("textbox",{name:"Title (required)",exact:true}).fill(newTitle)
  await editor.getByRole("textbox",{name:"Year",exact:true}).fill("")
  await editor.getByRole("textbox",{name:"Original title",exact:true}).fill("Synthetic manually set original")
  check("preview before manual confirm",await editor.locator("[data-manual-preview]").count()===0)
  await editor.getByRole("button",{name:"Preview changes",exact:true}).click()
  const preview=editor.locator("[data-manual-preview]"); await preview.waitFor({timeout:20000})
  check("manual compare before and after",(await preview.innerText()).includes(oldTitle)&&(await preview.innerText()).includes(newTitle)&&(await preview.innerText()).includes("Not set"))
  await first.p.screenshot({path:join(out,"admin-manual-preview-1440-light.png"),animations:"disabled"})
  await editor.getByRole("button",{name:"Confirm manual edit",exact:true}).click()
  await history.getByText("History revision 1 · Work revision 2",{exact:true}).waitFor({timeout:20000})
  const persisted=await api(`/api/media/manage/standalone-works/libraries/${libraryId}/works/${itemId}/metadata/history`,admin)
  check("real manual history persisted once",persisted.creation.title===oldTitle&&persisted.revisions.length===1&&persisted.current.title===newTitle&&persisted.fields.year==="manual"&&persisted.current.year===null&&persisted.fileCount===0&&persisted.sourceGrant===false)
  check("exact single manual confirm",first.requests.filter(r=>r.method==="POST"&&r.path.endsWith("/metadata/confirm")).length===1)
  check("manual editor no runtime errors",first.errors.length===0)
  await first.context.close()
  // Existing S2 grant is revision-bound. The old panel must not retain stale
  // content when it re-queries, and the old grant must not revive itself.
  await api(detailPath,reader,undefined,404)
  await initial.detail.getByRole("button",{name:"Back to metadata list",exact:true}).click()
  await initial.panel.waitFor({state:"detached",timeout:20000})
  check("old grant expires after metadata update and panel clears",await before.p.getByText(oldTitle,{exact:true}).count()===0)
  await before.context.close()
  // Explicit synthetic work-grant revoke and regrant under the current exact
  // API scope, not a change to real ACL, and no unit/file grants are accepted.
  await grant(false); await grant(true)
  for(const [width,height,theme] of scopes) {
    const a=await page(admin,width,height,theme), e=await adminEditor(a)
    check(`manual history ${width} ${theme}`,(await e.history.innerText()).includes(oldTitle)&&(await e.history.innerText()).includes(newTitle)&&(await e.history.innerText()).includes("History revision 1"))
    check(`manual dialog viewport ${width} ${theme}`,await e.dialog.evaluate(el=>{const r=el.getBoundingClientRect();return r.left>=-1&&r.right<=innerWidth+1&&el.scrollWidth<=el.clientWidth+1}))
    await e.history.scrollIntoViewIfNeeded(); await a.p.screenshot({path:join(out,`admin-history-${width}-${theme}.png`),animations:"disabled"})
    check(`manual read-only repeat ${width} ${theme}`,a.requests.filter(r=>r.method==="POST"&&r.path.endsWith("/metadata/confirm")).length===0&&a.errors.length===0)
    await a.context.close()
    const r=await page(reader,width,height,theme), v=await openReader(r,newTitle)
    check(`reader current exact metadata ${width} ${theme}`,(await v.detail.innerText()).includes("Synthetic manually set original")&&(await v.detail.innerText()).includes("Not set")&&!((await v.detail.innerText()).includes(oldTitle)))
    check(`reader panel within viewport ${width} ${theme}`,await v.panel.evaluate(el=>{const rect=el.getBoundingClientRect();return rect.left>=-1&&rect.right<=innerWidth+1&&el.scrollWidth<=el.clientWidth+1}))
    await r.p.screenshot({path:join(out,`reader-detail-${width}-${theme}.png`),animations:"disabled"})
    assertNoSource(`reader no source ${width} ${theme}`,r.requests)
    check(`reader runtime ${width} ${theme}`,r.errors.length===0)
    await r.context.close()
  }
  const denied=await page(other)
  const listReply=denied.p.waitForResponse(r=>new URL(r.url()).pathname===listPath,{timeout:25000})
  await denied.p.goto(libraryUrl);const response=await listReply;const json=await response.json()
  check("same library other account gets no metadata",json.code===200&&json.data.works.length===0)
  check("other account has no visible standalone panel",await denied.p.locator("[data-standalone-metadata-panel]").count()===0&&await denied.p.getByText(newTitle,{exact:true}).count()===0)
  await denied.context.close()
  const revoked=await page(reader), current=await openReader(revoked,newTitle)
  await grant(false); await api(detailPath,reader,undefined,404)
  await current.detail.getByRole("button",{name:"Back to metadata list",exact:true}).click()
  await current.panel.waitFor({state:"detached",timeout:20000})
  check("explicit revocation clears current panel",await revoked.p.getByText(newTitle,{exact:true}).count()===0)
  await revoked.context.close()
  check("actual manual history and exact metadata-only panel",true)
  writeFileSync(join(out,"summary.json"),JSON.stringify({checks,excludedOffOriginRequests:warnings.length,success:true},null,2))
  console.log("EVIDENCE",out)
} finally { await browser.close() }

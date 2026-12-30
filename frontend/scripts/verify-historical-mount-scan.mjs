import assert from "node:assert/strict"
import { mkdirSync, mkdtempSync, writeFileSync, readFileSync } from "node:fs"
import { join } from "node:path"
import { tmpdir } from "node:os"

const { BASE, ADMIN_PASS, QA_ISOLATED } = process.env
assert.equal(QA_ISOLATED, "1")
const u = new URL(BASE)
assert.equal(u.hostname, "127.0.0.1")
assert.notEqual(u.port, "5244")
assert(ADMIN_PASS)
let token
async function req(path, body, expected = 200) {
  const r = await fetch(BASE + "/api/" + path, {method: body === undefined ? "GET" : "POST",
    headers: {"Content-Type": "application/json", Authorization: token ?? ""},
    body: body === undefined ? undefined : JSON.stringify(body)})
  assert.equal(r.status, 200, path)
  const j = await r.json()
  assert.equal(j.code, expected, path + " " + JSON.stringify(j))
  return j.data
}
token = (await req("auth/login", {username: "admin", password: ADMIN_PASS})).token
const root = mkdtempSync(join(tmpdir(), "openlist-historical-mount-"))
for (const p of ["parent/library/nested", "parent/library/nested-other", "child", "unrelated"]) mkdirSync(join(root,p), {recursive:true})
const real = join(root,"child/real.mp4"), fallback = join(root,"parent/library/nested/fallback.mp4")
const safe = join(root,"parent/library/nested-other/safe.mp4")
const realBytes=Buffer.from([1,2,3,4]), fallbackBytes=Buffer.from([9,8,7]), safeBytes=Buffer.from([5,6])
writeFileSync(real,realBytes); writeFileSync(fallback,fallbackBytes); writeFileSync(safe,safeBytes)
const mount = "/qa-historical-" + Date.now()
const nested = mount + "/library/nested"
async function storage(path, dir) {
  await req("admin/storage/create", {mount_path:path,driver:"Local",addition:JSON.stringify({root_folder_path:join(root,dir)})})
  const rows = (await req("admin/storage/list")).content
  return rows.find(x=>x.mount_path===path).id
}
await storage(mount,"parent")
const childId = await storage(nested,"child")
const siblingId = await storage(mount+"-other","unrelated")
await req("admin/storage/disable?id="+siblingId,{})
const lib = await req("media/manage/library/libraries", {name:"QA historical mount",path:mount+"/library",type:2,auto_scan:false,private:true})
const base = "media/manage/library/libraries/"+lib.id
const selection = "media/manage/association/libraries/"+lib.id+"/selection"
async function scan(expected) {
  await req(base+"/scan",{})
  let state
  for(let i=0;i<200;i++) {
    state=await req(base+"/scan")
    if(state.state!=="running") break
    await new Promise(r=>setTimeout(r,100))
  }
  assert.equal(state.state,expected,JSON.stringify(state))
  return state
}
async function files() {
  const items=(await req("media/items?library_id="+lib.id)).content
  const rows=(await Promise.all(items.map(i=>req("media/items/"+i.id+"/files")))).flat()
  return rows.sort((a,b)=>a.path.localeCompare(b.path))
}
assert.equal((await scan("completed")).coverage,"complete")
const initial=await files()
assert.deepEqual(initial.map(f=>f.path).sort(),[nested+"/real.mp4",nested+"-other/safe.mp4"].sort())
const extra=join(root,"child/extra.mp4")
writeFileSync(extra,Buffer.from([11,12,13]))
const extraPath=nested+"/extra.mp4"
const plan=await req(selection+"/preview",{paths:[extraPath]})
assert.equal(plan.rows[0].reason,null)
await req("admin/storage/disable?id="+childId,{})
const blocked=await scan("failed")
assert.equal(blocked.coverage,"incomplete")
assert.equal(blocked.failureCode??blocked.failure_code,"submount_missing")
assert.equal(blocked.missingCount??blocked.missing_count,0)
assert.deepEqual((await files()).map(f=>[f.id,f.path,f.availability]),initial.map(f=>[f.id,f.path,f.availability]))
await req(selection+"/preview",{paths:[nested+"/fallback.mp4"]},409)
await req(selection+"/confirm",{previewId:plan.previewId,requestId:"stale-mount",paths:[extraPath]},409)
assert.deepEqual(readFileSync(real),realBytes)
assert.deepEqual(readFileSync(fallback),fallbackBytes)
assert.deepEqual(readFileSync(safe),safeBytes)
await req("admin/storage/enable?id="+childId,{})
await req(selection+"/confirm",{previewId:plan.previewId,requestId:"still-stale",paths:[extraPath]},409)
assert.equal((await scan("completed")).coverage,"complete")
const final=await files()
assert(final.some(f=>f.path===extraPath))
assert(!final.some(f=>f.path===nested+"/fallback.mp4"))
for(const old of initial) assert.equal(final.find(f=>f.path===old.path).id,old.id)
assert.deepEqual(readFileSync(real),realBytes)
assert.deepEqual(readFileSync(fallback),fallbackBytes)
console.log("PASS real Local parent/child mount: disabled sibling independent; disabled child scan incomplete, no fallback import/missing classification, association stale refused even after remount, fresh scan preserves IDs and bytes")

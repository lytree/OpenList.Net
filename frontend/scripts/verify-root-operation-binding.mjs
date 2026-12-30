import assert from "node:assert/strict"
import { mkdirSync, mkdtempSync, writeFileSync, readFileSync, existsSync } from "node:fs"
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
const root = mkdtempSync(join(tmpdir(), "openlist-root-binding-"))
for (const path of ["primary/show", "trash", "trash-new"]) mkdirSync(join(root,path), {recursive:true})
const origin = join(root,"primary/show/a.mp4")
const bytes = Buffer.from([7,8,11,12])
writeFileSync(origin, bytes)
const mount = "/qa-operation-binding-" + Date.now()
await req("admin/storage/create", {mount_path: mount, driver:"Local", addition: JSON.stringify({root_folder_path:root})})
const libs = "media/manage/library/libraries"
const lib = await req(libs, {name:"QA Binding", path:mount+"/primary", type:2, auto_scan:false, private:true})
const base = libs + "/" + lib.id
const org = "media/manage/organize/libraries/" + lib.id
const operation = id => "media/manage/organize/operations/" + id
await req(org + "/trash", {directory: mount+"/trash"})
await req(base + "/scan", {})
let status
for (let i=0; i<150; i++) {
  status = await req(base+"/scan")
  if (status.state !== "running") break
  await new Promise(r=>setTimeout(r,200))
}
assert.equal(status.state,"completed")
const items = (await req("media/items?library_id="+lib.id)).content
assert.equal(items.length, 1)
const fid = (await req("media/items/"+items[0].id+"/files"))[0].id
const stale = await req(org+"/preview", {fileId:fid,name:"renamed"})
assert.equal(stale.rootBindingJson,undefined)
const trashRelative = join("trash",mount.slice(1),"primary/show")
mkdirSync(join(root,trashRelative),{recursive:true})
const trashed = join(root,trashRelative,"restore.mp4")
const restoreBytes = Buffer.from([44,55,66])
writeFileSync(trashed,restoreBytes)
const trashPath = mount+"/trash"+mount+"/primary/show/restore.mp4"
const staleRestore = await req(org+"/preview",{trashPath})
await req(base+"/update",{include_regexes:".*"})
await req(operation(stale.id)+"/apply",{},409)
await req(operation(staleRestore.id)+"/apply",{},409)
let history = await req(org+"/operations")
assert.equal(history.find(o=>o.id===stale.id).reviewRequired,true)
assert.equal(history.find(o=>o.id===staleRestore.id).reviewRequired,true)
assert.equal(history.find(o=>o.id===stale.id).rootBindingJson,undefined)
assert.deepEqual(readFileSync(origin),bytes)
assert.deepEqual(readFileSync(trashed),restoreBytes)
assert.equal(existsSync(join(root,"primary/show/renamed.mp4")),false)
const fresh = await req(org+"/preview",{fileId:fid,name:"renamed"})
history = await req(org+"/operations")
assert.equal(history.find(o=>o.id===fresh.id).reviewRequired,false)
assert.equal(history.find(o=>o.id===stale.id).reviewRequired,true)
await req(operation(fresh.id)+"/apply",{})
assert.deepEqual(readFileSync(join(root,"primary/show/renamed.mp4")),bytes)
await req(operation(fresh.id)+"/undo",{})
assert.deepEqual(readFileSync(origin),bytes)
const restored = await req(org+"/preview",{trashPath})
await req(operation(restored.id)+"/apply",{})
assert.deepEqual(readFileSync(join(root,"primary/show/restore.mp4")),restoreBytes)
await req(operation(restored.id)+"/undo",{})
assert.deepEqual(readFileSync(trashed),restoreBytes)
const previousTrash = await req(org+"/preview",{trashPath})
await req(org+"/trash",{directory:mount+"/trash-new"})
await req(operation(previousTrash.id)+"/apply",{},409)
assert.deepEqual(readFileSync(trashed),restoreBytes)
const positive = await req(org+"/preview",{fileId:fid,name:"new"})
await req(operation(positive.id)+"/apply",{})
await req(base+"/update",{include_regexes:".*mp4$"})
await req(operation(positive.id)+"/undo",{},409)
assert.deepEqual(readFileSync(join(root,"primary/show/new.mp4")),bytes)
assert.equal(existsSync(origin),false)
assert.equal((await req("media/items/"+items[0].id+"/files"))[0].path,mount+"/primary/show/new.mp4")
console.log("PASS root version stale rename/restore and undo refused, changed trash rejected, fresh rename/restore/undo, original bytes and indexed identity retained")

import assert from "node:assert/strict"
import { mkdirSync, mkdtempSync, writeFileSync, readFileSync, existsSync } from "node:fs"
import { join, resolve, relative } from "node:path"
import { tmpdir } from "node:os"

const { BASE, ADMIN_PASS, QA_ISOLATED } = process.env
assert.equal(QA_ISOLATED, "1")
const url = new URL(BASE)
assert.equal(url.hostname, "127.0.0.1")
assert.notEqual(url.port, "5244")
assert(ADMIN_PASS)
let token
async function req(path, body, expected = 200) {
  const response = await fetch(BASE + "/api/" + path, {
    method: body === undefined ? "GET" : "POST",
    headers: { "Content-Type": "application/json", Authorization: token ?? "" },
    body: body === undefined ? undefined : JSON.stringify(body),
  })
  assert.equal(response.status, 200, path)
  const json = await response.json()
  assert.equal(json.code, expected, path + " " + JSON.stringify(json))
  return json.data
}
token = (await req("auth/login", { username: "admin", password: ADMIN_PASS })).token
const root = mkdtempSync(join(tmpdir(), "openlist-root-ops-"))
for (const dir of ["primary/nested", "primary/nested-other", "trash"]) mkdirSync(join(root, dir), { recursive: true })
const protectedFile = join(root, "primary/nested/protected.mp4")
const safeFile = join(root, "primary/nested-other/safe.mp4")
const original = Buffer.from([21, 22, 23, 24])
const safe = Buffer.from([31, 32, 33, 34])
writeFileSync(protectedFile, original)
writeFileSync(safeFile, safe)
const mount = "/qa-root-ops-" + Date.now()
await req("admin/storage/create", { mount_path: mount, driver: "Local", addition: JSON.stringify({ root_folder_path: root }) })
const libraries = "media/manage/library/libraries"
const parent = await req(libraries, { name: "QA Root Ops Parent", path: mount + "/primary", type: 2, auto_scan: false, private: true })
const organize = "media/manage/organize/libraries/" + parent.id
await req(organize + "/trash", { directory: mount + "/trash" })
await req(libraries + "/" + parent.id + "/scan", {})
let state
for (let i = 0; i < 150; i++) {
  state = await req(libraries + "/" + parent.id + "/scan")
  if (state.state !== "running") break
  await new Promise(r => setTimeout(r, 200))
}
assert.equal(state.state, "completed")
assert.equal(state.coverage, "complete")
const { content } = await req("media/items?library_id=" + parent.id)
assert.equal(content.length, 2)
const oldItem = content.find(i => i.directory_path === mount + "/primary/nested" || i.directory_path === mount + "/primary/nested/protected.mp4")
const safeItem = content.find(i => i.directory_path === mount + "/primary/nested-other" || i.directory_path === mount + "/primary/nested-other/safe.mp4")
assert(oldItem && safeItem)
const oldFile = (await req("media/items/" + oldItem.id + "/files"))[0]
const currentSafe = (await req("media/items/" + safeItem.id + "/files"))[0]
const stale = await req(organize + "/preview", { fileId: oldFile.id, name: "must-not-move" })

const trashRelative = join("trash", mount.slice(1), "primary/nested")
mkdirSync(join(root, trashRelative), { recursive: true })
const trashed = join(root, trashRelative, "restore.mp4")
writeFileSync(trashed, Buffer.from([41, 42, 43]))
const staleRestore = await req(organize + "/preview", { trashPath: mount + "/trash" + mount + "/primary/nested/restore.mp4" })

// New child root now owns the old source. A stale preview, item deletion and restoration
// destination must all fail closed, even though the parent still has an indexed row.
const child = await req(libraries, { name: "QA New Nested Owner", path: mount + "/primary/nested", type: 2, auto_scan: false, private: true })
assert(child.id)
await req("media/manage/organize/operations/" + stale.id + "/apply", {}, 409)
await req("media/manage/organize/operations/" + staleRestore.id + "/apply", {}, 409)
await req("media/manage/cleanup/items/" + oldItem.id + "/delete", { delete_files: true }, 409)
await req("media/manage/cleanup/items/" + oldItem.id + "/delete", { delete_files: false }, 409)
await req(organize + "/preview", { fileId: oldFile.id, name: "must-not-move" }, 400)
await req(organize + "/trash", { directory: mount + "/primary/nested" }, 400)
await req(organize + "/trash", { directory: mount }, 400)
await req(libraries, { name: "Unsafe trash as library", path: mount + "/trash/nested", type: 2, auto_scan: false, private: true }, 409)
assert.equal((await req(organize + "/trash")).directory, mount + "/trash")
await req(organize + "/preview", { trashPath: mount + "/trash" + mount + "/primary/nested/restore.mp4" }, 400)

// A sibling with the same prefix is still owned by the parent, so valid rename/undo works.
const positive = await req(organize + "/preview", { fileId: currentSafe.id, name: "renamed" })
await req("media/manage/organize/operations/" + positive.id + "/apply", {})
assert.deepEqual(readFileSync(join(root, "primary/nested-other/renamed.mp4")), safe)
assert.equal(existsSync(safeFile), false)
await req("media/manage/organize/operations/" + positive.id + "/undo", {})
assert.deepEqual(readFileSync(safeFile), safe)
assert.deepEqual(readFileSync(protectedFile), original)
assert.deepEqual(readFileSync(trashed), Buffer.from([41, 42, 43]))
// Historical parent catalog rows must no longer be exposed through the consumer read path after child ownership changes.
await req("media/items/" + oldItem.id + "/files", undefined, 404)
if(process.env.QA_DB_FILE){const location=relative(resolve(tmpdir()),resolve(process.env.QA_DB_FILE)).split(String.fromCharCode(92)).join("/");assert(/^openlist-readiness-[^/]+\/verify-root-operation-boundaries\/data\/qa\.db$/.test(location),"only the isolated readiness DB is allowed");const {DatabaseSync}=await import("node:sqlite");const db=new DatabaseSync(process.env.QA_DB_FILE,{readOnly:true});try{const kept=db.prepare("SELECT Id,ItemId,Path FROM x_media_files WHERE Id=?").get(oldFile.id);assert.equal(kept.ItemId,oldItem.id);assert.equal(kept.Path,mount+"/primary/nested/protected.mp4")}finally{db.close()}}
console.log("PASS isolated API: stale parent rename/delete/restore refused, unsafe trash and overlapping new root refused, same-prefix sibling rename/undo works, all protected bytes retained, historical parent reads rejected")

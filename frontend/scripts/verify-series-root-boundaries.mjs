import assert from "node:assert/strict"
import { mkdirSync, mkdtempSync, writeFileSync, readFileSync, existsSync } from "node:fs"
import { join } from "node:path"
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
const root = mkdtempSync(join(tmpdir(), "openlist-series-root-"))
for (const dir of ["primary/show/Season 02", "primary/show-other"]) mkdirSync(join(root, dir), { recursive: true })
const episode = join(root, "primary/show/Season 02/EP03.mp4")
const direct = join(root, "primary/show/01.mp4")
const safe = join(root, "primary/show-other/01.mp4")
for (const file of [episode, direct, safe]) writeFileSync(file, Buffer.from([11, 22, 33]))
const mount = "/qa-series-root-" + Date.now()
await req("admin/storage/create", { mount_path: mount, driver: "Local", addition: JSON.stringify({ root_folder_path: root }) })
const libraries = "media/manage/library/libraries"
const path = mount + "/primary"
const parent = await req(libraries, { name: "QA Series Parent", path, type: 2, auto_scan: false, private: true })
const series = libraries + "/" + parent.id + "/series-folders"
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
const originalItem = content.find(i => i.directory_path === path + "/show/Season 02")
assert(originalItem)
const originalFile = (await req("media/items/" + originalItem.id + "/files"))[0]
const draft = await req(series, { path: path + "/show", enabled: true })
assert.equal(draft.total, 2)
const assoc = "media/manage/association/libraries/" + parent.id + "/selection"
const fresh = join(root, "primary/show/Season 02/fresh.mp4")
const freshPath = path + "/show/Season 02/fresh.mp4"
writeFileSync(fresh, Buffer.from([11, 22, 33]))
const assocDraft = await req(assoc + "/preview", { paths: [freshPath] })
assert.equal(assocDraft.rows[0].reason, null)
// Same physical nested directory, different logical spelling. Parent must not claim it.
const child = await req(libraries, { name: "QA Alias Nested Owner", path: path + "/show/SEASON 02", type: 2, auto_scan: false, private: true })
assert(child.id)
await req(libraries, { name: "Case-only duplicate", path: path + "/SHOW/season 02", type: 2, auto_scan: false, private: true }, 409)
await req(series, { path: path + "/show", enabled: true, version: draft.version }, 409)
await req(series, { path: path + "/show/Season 02", enabled: true }, 409)
const denied = await req(assoc + "/preview", { paths: [freshPath] })
assert.equal(denied.rows[0].reason, "outside_or_filtered")
const stale = await req(assoc + "/confirm", { previewId: assocDraft.previewId, requestId: "alias-stale", paths: [freshPath] })
assert.deepEqual(stale.applied, [])
assert.deepEqual(stale.skipped, [freshPath])
const after = (await req("media/items/" + originalItem.id + "/files"))[0]
assert.equal(after.id, originalFile.id)
assert.equal(after.path, originalFile.path)
const oldLink = (await req("media/manage/association/files/links", { paths: [originalFile.path] }))[0]
await req("media/manage/association/files/" + oldLink.fileId + "/display", {
  libraryId: parent.id, itemId: oldLink.itemId, path: oldLink.path, revision: oldLink.revision,
  hidden: true, requestId: "deny-foreign-display",
}, 409)
assert.equal((await req("media/manage/association/files/links", { paths: [originalFile.path] }))[0].hidden, false)
// Same-prefix sibling remains allowed. No physical changes.
const positive = await req(series, { path: path + "/show-other", enabled: true })
await req(series, { path: path + "/show-other", enabled: true, version: positive.version })
const undo = await req(series, { path: path + "/show-other", enabled: false })
await req(series, { path: path + "/show-other", enabled: false, version: undo.version })
for (const file of [episode, direct, safe, fresh]) assert.deepEqual(readFileSync(file), Buffer.from([11, 22, 33]))
console.log("PASS isolated API: case-only duplicate root refused; stale grouping, association and foreign display refused; historical ID and bytes retained; same-prefix sibling grouping/undo succeeded")

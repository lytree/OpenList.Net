import assert from "node:assert/strict"
import { mkdtempSync, mkdirSync, writeFileSync, readFileSync } from "node:fs"
import { tmpdir } from "node:os"
import { join } from "node:path"
import { randomUUID } from "node:crypto"

// Only a freshly started QA service; never production, real sources, or external media.
const { BASE, ADMIN_PASS, QA_ISOLATED } = process.env
assert.equal(QA_ISOLATED, "1")
const url = new URL(BASE)
assert.equal(url.hostname, "127.0.0.1")
assert.notEqual(url.port, "5244")
assert(ADMIN_PASS)
let token
async function raw(path, body, authenticated = true) {
  return fetch(BASE + "/api/" + path, {
    method: body === undefined ? "GET" : "POST",
    headers: { "Content-Type": "application/json", ...(authenticated && token ? { Authorization: token } : {}) },
    body: body === undefined ? undefined : JSON.stringify(body),
  })
}
async function api(path, body, expected = 200) {
  const response = await raw(path, body)
  assert.equal(response.status, 200, path)
  const json = await response.json()
  assert.equal(json.code, expected, path + " " + JSON.stringify(json))
  return json.data
}
token = (await api("auth/login", { username: "admin", password: ADMIN_PASS })).token
const disk = mkdtempSync(join(tmpdir(), "ol-root-version-"))
mkdirSync(join(disk, "primary", "show"), { recursive: true })
mkdirSync(join(disk, "draft"))
const data = Buffer.from([17, 22, 33, 44])
const file = join(disk, "primary", "show", "sample.mp4")
writeFileSync(file, data)
const mount = "/qa-identity-" + randomUUID().slice(0, 10)
await api("admin/storage/create", { mount_path: mount, driver: "Local", addition: JSON.stringify({ root_folder_path: disk }) })
const libraries = "media/manage/library/libraries"
const library = await api(libraries, { name: "QA identity", path: mount + "/primary", type: 2, auto_scan: false, private: true })
assert.equal(library.rootIdentity, undefined)
assert.equal(library.root_identity, undefined)
const base = libraries + "/" + library.id
const roots = base + "/roots"
const original = (await api(roots)).primary
assert.match(original.identity, /^[0-9a-f]{32}$/)
assert.equal(original.version, 1)
assert.equal(original.valid, true)
await api(base + "/update", { name: "QA renamed" })
assert.deepEqual((await api(roots)).primary, original)
const draft = await api(roots + "/preview", { paths: [mount + "/draft"] })
const associate = "media/manage/association/libraries/" + library.id + "/selection"
const selection = await api(associate + "/preview", { paths: [mount + "/primary/show/sample.mp4"] })
assert.equal(selection.rows[0].reason ?? null, null)
await api(base + "/update", { include_regexes: ".*" })
const changed = (await api(roots)).primary
assert.equal(changed.identity, original.identity)
assert.equal(changed.version, 2)
await api(roots + "/confirm", { previewId: draft.previewId, requestId: randomUUID() }, 409)
await api(associate + "/confirm", { previewId: selection.previewId, requestId: randomUUID(),
  paths: [mount + "/primary/show/sample.mp4"] }, 409)
assert.equal((await api(roots)).drafts.length, 0)
assert.equal((await api("media/items?library_id=" + library.id)).total, 0)
const fresh = await api(roots + "/preview", { paths: [mount + "/draft"] })
const staged = await api(roots + "/confirm", { previewId: fresh.previewId, requestId: randomUUID() })
assert.equal(staged.drafts[0].active, false)
assert.equal(staged.primary.version, 2)
assert.equal(staged.canActivate, false)
await api(base + "/scan", {})
let progress
for (let i = 0; i < 150; i++) {
  progress = await api(base + "/scan")
  if (progress.state !== "running") break
  await new Promise(r => setTimeout(r, 200))
}
assert.equal(progress?.state, "completed")
const logs = await api(base + "/scan/logs")
assert.equal(logs[0].coverage, "complete")
assert.equal(logs[0].root_identity, changed.identity)
assert.equal(logs[0].root_version, changed.version)
assert.equal((await raw(roots, undefined, false)).status, 401)
assert.deepEqual(readFileSync(file), data)
await api(base + "/delete", {})
const replacement = await api(libraries, { name: "QA replacement", path: mount + "/primary", type: 2, auto_scan: false })
const newRoot = (await api(libraries + "/" + replacement.id + "/roots")).primary
assert.notEqual(newRoot.identity, original.identity)
assert.equal(newRoot.version, 1)
assert.deepEqual(readFileSync(file), data)
console.log("PASS actual isolated API: root ID survives rename, scope version increments, stale draft and association rejected, complete scan identity/version bound, recreated root distinct, guest denied and bytes retained")

import assert from "node:assert/strict"
import { mkdirSync, mkdtempSync, writeFileSync, readFileSync } from "node:fs"
import { join } from "node:path"
import { tmpdir } from "node:os"
import { randomUUID } from "node:crypto"

const { BASE, ADMIN_PASS, QA_ISOLATED } = process.env
assert.equal(QA_ISOLATED, "1")
const url = new URL(BASE)
assert.equal(url.hostname, "127.0.0.1")
assert.notEqual(url.port, "5244")
assert(ADMIN_PASS)
let token
async function api(path, body) {
  const res = await fetch(BASE + "/api/" + path, {
    method: body === undefined ? "GET" : "POST",
    headers: { "Content-Type": "application/json", Authorization: token ?? "" },
    body: body === undefined ? undefined : JSON.stringify(body),
  })
  assert.equal(res.status, 200, path)
  const json = await res.json()
  assert.equal(json.code, 200, path + " " + json.message)
  return json.data
}
token = (await api("auth/login", { username: "admin", password: ADMIN_PASS })).token
const root = mkdtempSync(join(tmpdir(), "openlist-root-scan-"))
mkdirSync(join(root, "primary"))
mkdirSync(join(root, "draft"))
mkdirSync(join(root, "primary", "nested"))
const primary = join(root, "primary", "primary.mp4")
const draft = join(root, "draft", "draft.mp4")
const nested = join(root, "primary", "nested", "nested.mp4")
const primaryBytes = Buffer.from([1, 2, 3, 4])
const draftBytes = Buffer.from([5, 6, 7, 8])
const nestedBytes = Buffer.from([9, 10, 11, 12])
writeFileSync(primary, primaryBytes)
writeFileSync(draft, draftBytes)
writeFileSync(nested, nestedBytes)
const mount = "/qa-scan-root-" + Date.now()
await api("admin/storage/create", { mount_path: mount, driver: "Local", addition: JSON.stringify({ root_folder_path: root }) })
const library = await api("media/manage/library/libraries", { name: "QA Root Scope", path: mount + "/primary", type: 2, auto_scan: false, private: true })
const child = await api("media/manage/library/libraries", { name: "QA Nested Owner", path: mount + "/primary/nested", type: 2, auto_scan: false, private: true })
const route = "media/manage/library/libraries/" + library.id
const plan = await api(route + "/roots/preview", { paths: [mount + "/draft"] })
await api(route + "/roots/confirm", { previewId: plan.previewId, requestId: randomUUID() })
async function scan(rootRoute) {
  await api(rootRoute + "/scan", {})
  let state
  for (let i = 0; i < 150; i++) {
    state = await api(rootRoute + "/scan")
    if (state.state !== "running") return state
    await new Promise(resolve => setTimeout(resolve, 200))
  }
  throw new Error("isolated scan did not settle")
}
const progress = await scan(route)
assert.equal(progress.state, "completed")
assert.equal(progress.coverage, "complete")
assert.equal(progress.found, 1)
const items = await api("media/items?library_id=" + library.id)
assert.equal(items.total, 1)
assert.equal(items.content[0].directory_path, mount + "/primary/primary.mp4")
const logs = await api(route + "/scan/logs")
assert.equal(logs[0].coverage, "complete")
assert.equal(logs[0].missingCount, 0)
assert.equal((await api(route + "/roots")).drafts[0].active, false)
assert.equal((await api("media/items?library_id=" + child.id)).total, 0)
const childProgress = await scan("media/manage/library/libraries/" + child.id)
assert.equal(childProgress.state, "completed")
assert.equal(childProgress.found, 1)
const nestedItems = await api("media/items?library_id=" + child.id)
assert.equal(nestedItems.total, 1)
assert.equal(nestedItems.content[0].directory_path, mount + "/primary/nested/nested.mp4")
assert.deepEqual(readFileSync(primary), primaryBytes)
assert.deepEqual(readFileSync(draft), draftBytes)
assert.deepEqual(readFileSync(nested), nestedBytes)
console.log("PASS actual isolated production scanner: primary and nested root indexed by their own library, draft excluded, complete evidence, no source file changes")

const association = "media/manage/association/libraries/"
const parentSelection = association + library.id + "/selection"
const childSelection = association + child.id + "/selection"
const extra = join(root, "primary", "nested", "associate.mp4")
const extraBytes = Buffer.from([13, 14, 15, 16])
writeFileSync(extra, extraBytes)
const extraPath = mount + "/primary/nested/associate.mp4"
const parentPreview = await api(parentSelection + "/preview", { paths: [extraPath] })
assert.equal(parentPreview.rows[0].reason, "outside_or_filtered")
const draftPreview = await api(parentSelection + "/preview", { paths: [mount + "/draft/draft.mp4"] })
assert.equal(draftPreview.rows[0].reason, "outside_or_filtered")
const childPreview = await api(childSelection + "/preview", { paths: [extraPath] })
assert.equal(childPreview.rows[0].reason, null)
const applied = await api(childSelection + "/confirm", { previewId: childPreview.previewId, requestId: randomUUID(), paths: [extraPath] })
assert.deepEqual(applied.applied, [extraPath])
assert.equal((await api("media/items?library_id=" + child.id)).total, 2)
assert.equal((await api("media/items?library_id=" + library.id)).total, 1)
assert.deepEqual(readFileSync(extra), extraBytes)
console.log("PASS actual isolated association: parent and draft refused, child accepted, source bytes preserved")

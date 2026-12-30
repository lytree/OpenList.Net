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
const primary = join(root, "primary", "primary.mp4")
const draft = join(root, "draft", "draft.mp4")
const primaryBytes = Buffer.from([1, 2, 3, 4])
const draftBytes = Buffer.from([5, 6, 7, 8])
writeFileSync(primary, primaryBytes)
writeFileSync(draft, draftBytes)
const mount = "/qa-scan-root-" + Date.now()
await api("admin/storage/create", { mount_path: mount, driver: "Local", addition: JSON.stringify({ root_folder_path: root }) })
const library = await api("media/manage/library/libraries", { name: "QA Root Scope", path: mount + "/primary", type: 2, auto_scan: false, private: true })
const route = "media/manage/library/libraries/" + library.id
const plan = await api(route + "/roots/preview", { paths: [mount + "/draft"] })
await api(route + "/roots/confirm", { previewId: plan.previewId, requestId: randomUUID() })
await api(route + "/scan", {})
let progress
for (let i = 0; i < 100; i++) {
  progress = await api(route + "/scan")
  if (progress.state !== "running") break
  await new Promise(resolve => setTimeout(resolve, 200))
}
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
assert.deepEqual(readFileSync(primary), primaryBytes)
assert.deepEqual(readFileSync(draft), draftBytes)
console.log("PASS actual isolated production scanner: only primary indexed, draft excluded, complete evidence, no source file changes")

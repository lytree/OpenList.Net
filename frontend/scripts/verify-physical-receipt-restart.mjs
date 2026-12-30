import assert from "node:assert/strict"
import { readFileSync } from "node:fs"

const { BASE, ADMIN_PASS, QA_ISOLATED, QA_RESTART_FILE } = process.env
assert.equal(QA_ISOLATED, "1")
const u = new URL(BASE)
assert.equal(u.hostname, "127.0.0.1")
assert.notEqual(u.port, "5244")
assert(ADMIN_PASS && QA_RESTART_FILE)
const evidence = JSON.parse(readFileSync(QA_RESTART_FILE, "utf8"))
let token
async function req(path, data, expected = 200) {
  const r = await fetch(BASE + "/api/" + path, {
    method: data === undefined ? "GET" : "POST",
    headers: { "Content-Type": "application/json", Authorization: token ?? "" },
    body: data === undefined ? undefined : JSON.stringify(data),
  })
  assert.equal(r.status, 200, path)
  const j = await r.json()
  assert.equal(j.code, expected, path + " " + JSON.stringify(j))
  return j.data
}
token = (await req("auth/login", { username: "admin", password: ADMIN_PASS })).token
const route = "media/manage/cleanup/receipts"
const page = await req(route + "?libraryId=" + evidence.libraryId)
assert.deepEqual(page.content.map(r => r.id), evidence.ids)
for (const [index, id] of evidence.ids.entries()) {
  const detail = await req(route + "/" + id + "?libraryId=" + evidence.libraryId)
  assert.equal(detail.summary.status, "completed")
  assert.deepEqual(detail.entries, evidence.entries[index])
  await req(route + "/" + id + "?libraryId=" + evidence.otherLibraryId, undefined, 404)
}
console.log("PASS receipt history survives server restart, exact entries and cross-library isolation unchanged")

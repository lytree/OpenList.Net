import assert from "node:assert/strict"
import { mkdtempSync, mkdirSync, writeFileSync, readFileSync, existsSync } from "node:fs"
import { tmpdir } from "node:os"
import { join } from "node:path"

// This script never uses an actual downloader or RSS source. It only verifies
// preflight rejection and disabled subscription configuration on synthetic data.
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
  return json
}
token = (await req("auth/login", { username: "admin", password: ADMIN_PASS })).data.token
const root = mkdtempSync(join(tmpdir(), "openlist-download-root-"))
mkdirSync(join(root, "parent/sample/child"), { recursive: true })
mkdirSync(join(root, "outside"))
const file = join(root, "parent/sample/child/keep.mp4")
writeFileSync(file, Buffer.from([13, 24, 35]))
const mount = "/qa-download-root-" + Date.now()
await req("admin/storage/create", { mount_path: mount, driver: "Local", addition: JSON.stringify({ root_folder_path: root }) })
const libs = "media/manage/library/libraries"
const parent = (await req(libs, { name: "QA Parent", path: mount + "/parent", type: 2, auto_scan: false, private: true })).data
const child = (await req(libs, { name: "QA Nested", path: mount + "/parent/sample/child", type: 2, auto_scan: false, private: true })).data
assert(parent.id && child.id)
const want = (await req("media/wants", { external_id: "qa-" + mount.slice(1), media_type: "movie", title: "sample" })).data
assert(want.id)
// Synthetic magnet never reaches the offline task provider because the target subtree already belongs partly to another library.
const denied = await req("media/downloads", { want_id: want.id, library_id: parent.id, url: "magnet:?xt=urn:btih:0000000000000000000000000000000000000000", tool: "aria2" }, 409)
assert.match(denied.message, /root_conflict/)
const downloads = (await req("media/downloads")).data
assert.equal(downloads.length, 0)
assert.equal(existsSync(join(root, "parent/sample/child")), true)
assert.deepEqual(readFileSync(file), Buffer.from([13, 24, 35]))
// Neither root-free staging inside a media root nor a parent target containing a child root is valid.
const rss = "media/manage/rss/subscriptions"
const config = { name: "QA only", url: "https://example.invalid/" + mount.slice(1) + "/feed.xml", enabled: false, auto_download: false, download_tool: "aria2", check_interval_minutes: 60 }
const rootFreeDenied = await req(rss, { ...config, staging_directory: mount + "/parent/sample" }, 400)
assert.match(rootFreeDenied.message, /root_conflict/)
const parentDenied = await req(rss, { ...config, library_id: parent.id, staging_directory: mount + "/parent/sample" }, 400)
assert.match(parentDenied.message, /root_conflict/)
const allowed = await req(rss, { ...config, staging_directory: mount + "/outside" })
assert.equal(allowed.data.enabled, false)
assert.equal(allowed.data.auto_download, false)
assert.equal((await req(rss)).data.filter(s => s.id === allowed.data.id).length, 1)
console.log("PASS isolated API: nested download subtree refused before task creation, conflicting RSS staging refused, disabled separate staging allowed, original bytes unchanged")

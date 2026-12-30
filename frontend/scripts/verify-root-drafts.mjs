import assert from "node:assert/strict"
import { mkdirSync, mkdtempSync, writeFileSync, readFileSync } from "node:fs"
import { join } from "node:path"
import { tmpdir } from "node:os"
import { randomUUID } from "node:crypto"

const { BASE, ADMIN_PASS, QA_ISOLATED, QA_API_ONLY, BROWSER_PATH } = process.env
assert.equal(QA_ISOLATED, "1")
const url = new URL(BASE)
assert.equal(url.hostname, "127.0.0.1")
assert.notEqual(url.port, "5244")
assert(ADMIN_PASS)
let token
async function raw(path, body, auth = true) {
  return fetch(BASE + "/api/" + path, { method: body === undefined ? "GET" : "POST",
    headers: { "Content-Type": "application/json", Authorization: auth ? token ?? "" : "" },
    body: body === undefined ? undefined : JSON.stringify(body) })
}
async function api(path, body, code = 200) {
  const res = await raw(path, body)
  assert.equal(res.status, 200, path)
  const json = await res.json()
  assert.equal(json.code, code, path + " " + json.message)
  return json.data
}

token = (await api("auth/login", { username: "admin", password: ADMIN_PASS })).token
const root = mkdtempSync(join(tmpdir(), "openlist-root-draft-"))
mkdirSync(join(root, "primary"))
mkdirSync(join(root, "additional"))
const file = join(root, "additional", "fixture.mp4")
const bytes = Buffer.from([1, 2, 3, 4])
writeFileSync(file, bytes)
const mount = "/qa-root-" + Date.now()
await api("admin/storage/create", { mount_path: mount, driver: "Local", addition: JSON.stringify({ root_folder_path: root }) })
const library = await api("media/manage/library/libraries", { name: "QA Root Draft", path: mount + "/primary", type: 2, auto_scan: false, private: true })
const route = "media/manage/library/libraries/" + library.id + "/roots"
const proposed = mount + "/additional"
await api(route + "/preview", { paths: [mount + "/primary/child"] }, 409)
const preview = await api(route + "/preview", { paths: [proposed] })
assert.deepEqual(preview.add, [proposed])
assert.deepEqual((await api(route)).drafts, [])
const request = { previewId: preview.previewId, requestId: randomUUID() }
const staged = await api(route + "/confirm", request)
assert.equal(staged.canActivate, false)
assert.equal(staged.drafts[0].active, false)
assert.equal(staged.primary.path, mount + "/primary")
assert.deepEqual(await api(route + "/confirm", request), staged)
assert.equal((await raw(route, undefined, false)).status, 401)
assert.equal((await raw("media/libraries/" + library.id + "/roots")).status, 404)
const publicLibrary = await api("media/libraries/" + library.id)
assert.equal(publicLibrary.path, mount + "/primary")
assert.equal(publicLibrary.drafts, undefined)
assert.equal((await api("media/items?library_id=" + library.id)).total, 0)
assert.deepEqual(readFileSync(file), bytes)
console.log("PASS isolated root-draft API: preview-only, confirmed inactive draft, exact replay, permissions, no indexing or file changes")

if (QA_API_ONLY !== "1") {
  const { chromium } = await import("playwright")
  const browser = await chromium.launch({ headless: true, ...(BROWSER_PATH ? { executablePath: BROWSER_PATH } : { channel: "msedge" }) })
  try {
    const page = await browser.newPage({ locale: "en-US", viewport: { width: 1440, height: 900 } })
    await page.addInitScript(t => { localStorage.setItem("token", t); localStorage.setItem("lang", "en") }, token)
    const errors = []
    page.on("pageerror", e => errors.push(String(e)))
    await page.goto(BASE + "/@manage/media")
    const row = page.getByRole("row").filter({ hasText: "QA Root Draft" })
    await row.getByRole("button", { name: "Storage roots", exact: true }).click()
    await page.getByText(proposed, { exact: true }).waitFor()
    await page.getByRole("button", { name: "Remove draft", exact: true }).click()
    await page.getByRole("button", { name: "Preview changes", exact: true }).click()
    await page.getByText("Draft changes", { exact: true }).waitFor()
    assert.equal((await api(route)).drafts.length, 1)
    await page.getByRole("button", { name: "Save drafts", exact: true }).click()
    await page.getByText("Drafts saved without activation", { exact: true }).waitFor()
    assert.equal((await api(route)).drafts.length, 0)
    assert.deepEqual(readFileSync(file), bytes)
    assert.deepEqual(errors, [])
    console.log("PASS browser root-draft preview/removal; source unchanged")
  } finally { await browser.close() }
}

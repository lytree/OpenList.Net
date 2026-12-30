import assert from "node:assert/strict"
import { mkdtempSync, mkdirSync, writeFileSync, readFileSync } from "node:fs"
import { join } from "node:path"
import { tmpdir } from "node:os"

const { BASE, ADMIN_PASS, QA_ISOLATED } = process.env
assert.equal(QA_ISOLATED, "1")
const uri = new URL(BASE)
assert.equal(uri.hostname, "127.0.0.1")
assert.notEqual(uri.port, "5244")
assert(ADMIN_PASS)
let token
async function raw(path, data, auth = true) {
  return fetch(BASE + "/api/" + path, {
    method: data === undefined ? "GET" : "POST",
    headers: { "Content-Type": "application/json", Authorization: auth ? token ?? "" : "" },
    body: data === undefined ? undefined : JSON.stringify(data),
  })
}
async function api(path, data, code = 200) {
  const res = await raw(path, data)
  assert.equal(res.status, 200, path)
  const json = await res.json()
  assert.equal(json.code, code, path + " " + json.message)
  return json.data
}
token = (await api("auth/login", { username: "admin", password: ADMIN_PASS })).token
const root = mkdtempSync(join(tmpdir(), "openlist-governance-"))
mkdirSync(join(root, "library"))
const mount = "/qa-governance-" + Date.now()
await api("admin/storage/create", { mount_path: mount, driver: "Local", addition: JSON.stringify({ root_folder_path: root }) })
const library = await api("media/manage/library/libraries", { name: "QA Governance", path: mount + "/library", type: 3, auto_scan: false, private: true })
const issues = "media/manage/governance/libraries/" + library.id + "/issues"
assert.equal(library.type, 3)
assert.deepEqual(await api(issues), [])
assert.equal((await raw(issues, undefined, false)).status, 401)
assert.equal((await raw("media/libraries/" + library.id + "/issues")).status, 404)
const catalog = "media/manage/catalog"
await api(catalog + "/search/rebuild", {})
await api(catalog + "/batch/preview", { ids: [], field: "studio", name: "Fixture", create: true }, 400)
assert.equal((await raw("media/search/rebuild", {})).status, 404)
assert.equal((await raw(catalog + "/search/rebuild", {}, false)).status, 401)
const episode = "media/manage/episode/items/99999999"
await api(episode + "/gaps", undefined, 404)
assert.deepEqual(await api(episode + "/episode-downloads"), [])
await api(episode + "/episode-resources?season=1&episode=1&q=fixture", undefined, 409)
assert.equal((await raw("media/items/99999999/gaps")).status, 404)
assert.equal((await raw(episode + "/gaps", undefined, false)).status, 401)
console.log("PASS isolated Kestrel: governance issues, catalog maintenance, episode refusal, guest denial and retired routes; no external search/download")

if (process.env.QA_API_ONLY !== "1") {
  const { chromium } = await import("playwright")
  const sample = Buffer.from([1, 2, 3, 4])
  mkdirSync(join(root, "episode-library", "Fixture"), { recursive: true })
  const file = "Fixture.S01E03.mp4"
  writeFileSync(join(root, "episode-library", "Fixture", file), sample)
  const source = mount + "/episode-library/Fixture/" + file
  const showLibrary = await api("media/manage/library/libraries", { name: "QA Episodes", path: mount + "/episode-library", type: 1, auto_scan: false, private: true })
  const assoc = "media/manage/association/libraries/" + showLibrary.id + "/selection"
  const plan = await api(assoc + "/preview", { paths: [source] })
  await api(assoc + "/confirm", { paths: [source], previewId: plan.previewId, requestId: "governance-" + Date.now() })
  const links = await api("media/manage/association/files/links", { paths: [source] })
  const itemId = links[0].itemId
  assert(itemId > 0)
  const browser = await chromium.launch({ headless: true, ...(process.env.BROWSER_PATH ? { executablePath: process.env.BROWSER_PATH } : { channel: "msedge" }) })
  try {
    const page = await browser.newPage({ locale: "en-US", viewport: { width: 1440, height: 900 } })
    await page.addInitScript(t => { localStorage.setItem("token", t); localStorage.setItem("lang", "en") }, token)
    const errors = []
    page.on("pageerror", e => errors.push(String(e)))
    const responseFor = path => page.waitForResponse(r => new URL(r.url()).pathname === "/api/" + path && r.request().method() === "GET")
    await page.goto(BASE + "/@manage/media-cleanup")
    await page.getByRole("combobox").first().click()
    await page.getByRole("option", { name: "QA Governance", exact: true }).click()
    const issueResponse = responseFor(issues)
    await page.getByText("Task issues", { exact: true }).click()
    assert.equal((await (await issueResponse).json()).code, 200)
    await page.goto(BASE + "/media/item/" + itemId)
    const gapResponse = responseFor("media/manage/episode/items/" + itemId + "/gaps")
    const jobsResponse = responseFor("media/manage/episode/items/" + itemId + "/episode-downloads")
    await page.getByRole("button", { name: "Check missing episodes" }).click()
    assert.equal((await (await gapResponse).json()).code, 200)
    assert.equal((await (await jobsResponse).json()).code, 200)
    assert.deepEqual(readFileSync(join(root, "episode-library", "Fixture", file)), sample)
    assert.deepEqual(errors, [])
    console.log("PASS real browser: governance issue list and episode gaps/job list; original source unchanged")
  } finally { await browser.close() }
}

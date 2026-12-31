import assert from "node:assert/strict"
import { appendFileSync } from "node:fs"
import { chromium } from "playwright"

const [base, lib, good, noart, mode] = process.argv.slice(2)
assert.equal(new URL(base).hostname, "127.0.0.1")
assert.notEqual(new URL(base).port, "5244")
assert(["visible", "hidden", "tampered"].includes(mode))
assert([lib, good, noart].every(v => /^\d+$/.test(v)))
const visible = mode === "visible"
const browser = await chromium.launch({ headless: true, channel: "msedge" })
try {
  for (const theme of ["light", "dark"]) for (const width of [390, 1440]) {
    const page = await browser.newPage({ locale: "en-US", viewport: { width, height: 900 } })
    const errors = [], imageRequests = [], rawRequests = [], remoteRequests = []
    page.on("pageerror", e => errors.push(String(e)))
    page.on("request", req => {
      const u = new URL(req.url())
      if (!["http:", "https:"].includes(u.protocol)) return
      if (u.origin !== base) remoteRequests.push(u.origin)
      if (u.pathname.match(/^\/api\/media\/items\/\d+\/image$/)) imageRequests.push(u.pathname + u.search)
      if (u.pathname.startsWith("/d/") || u.pathname.includes("/thumb") || u.pathname === "/api/fs/get")
        rawRequests.push(u.pathname)
    })
    await page.addInitScript(t => {
      localStorage.removeItem("token")
      localStorage.setItem("lang", "en")
      localStorage.setItem("theme-mode", t)
      localStorage.setItem("media.layout", "detail")
    }, theme)
    const itemImage = (id, kind) => `img[src*="/api/media/items/${id}/image?kind=${kind}"]`
    async function loaded(locator) {
      await locator.first().waitFor({ state: "attached" })
      if (await locator.first().isVisible()) await locator.first().scrollIntoViewIfNeeded()
      await locator.first().evaluate(img => {
        if (img.complete && img.naturalWidth > 0) return
        return new Promise((resolve, reject) => {
          const timer = setTimeout(() => reject(new Error("image not loaded")), 12000)
          img.addEventListener("load", () => { clearTimeout(timer); resolve() }, { once: true })
          img.addEventListener("error", () => { clearTimeout(timer); reject(new Error("image error")) }, { once: true })
        })
      })
      assert(await locator.first().evaluate(img => img.naturalWidth > 0))
    }
    await page.goto(base + "/media/library?library=" + lib)
    await page.locator(".ol-media-card").first().waitFor({ timeout: 18000 })
    assert.equal(await page.locator(itemImage(noart,"poster")).count(), 0)
    if(visible) await loaded(page.locator(itemImage(good,"poster")))
    else if(mode==="tampered") {
      const card=page.locator(".ol-media-card").filter({hasText:"Good"})
      await card.first().scrollIntoViewIfNeeded()
      await card.first().locator(".ol-media-poster-fallback").waitFor()
    }
    else assert.equal(await page.locator(itemImage(good,"poster")).count(), 0)
    const listRequests = imageRequests.slice()
    await page.goto(base + "/media/item/" + good)
    await page.locator(".ol-media-detail-title").waitFor({ timeout: 18000 })
    await loaded(page.locator(itemImage(good,"backdrop")))
    if (visible) await loaded(page.locator("img.ol-media-detail-poster"))
    else {
      await page.locator(".ol-media-detail-poster.ol-mist-poster-fallback").waitFor()
      assert.equal(await page.locator(itemImage(good,"poster")).count(), 0)
    }
    assert.equal(await page.locator("html").evaluate(e => e.classList.contains("dark")), theme === "dark")
    assert.equal(await page.evaluate(() => document.documentElement.scrollWidth > innerWidth + 2), false)
    await page.goto(base + "/media/item/" + noart)
    await page.locator(".ol-media-detail-poster.ol-mist-poster-fallback").waitFor({ timeout: 18000 })
    assert.equal(await page.locator(itemImage(noart,"poster")).count(), 0)
    assert.equal(await page.locator(itemImage(noart,"backdrop")).count(), 0)
    assert(!imageRequests.some(r => r.includes(`/items/${noart}/image`)))
    if(mode==="hidden") assert(!imageRequests.some(r => r.includes(`/items/${good}/image?kind=poster`)))
    if(mode==="tampered") assert(imageRequests.some(r => r.includes(`/items/${good}/image?kind=poster`)))
    assert.deepEqual(rawRequests, [])
    assert.deepEqual(remoteRequests, [])
    assert.deepEqual(errors, [])
    const result=JSON.stringify({mode, theme, width, listRequests: listRequests.length, imageRequests: imageRequests.length, result:"pass"})
    console.log(result)
    if(process.env.OPENLIST_ARTWORK_EDGE_REPORT) appendFileSync(process.env.OPENLIST_ARTWORK_EDGE_REPORT,result+"\n")
    await page.close()
  }
} finally { await browser.close() }

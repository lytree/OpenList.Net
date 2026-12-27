// 启动 Vite 后运行 node scripts/verify-media-mobile.mjs。仅使用本地测试图和模拟 API。
import assert from "node:assert/strict"
import { execFileSync } from "node:child_process"
import { chromium } from "playwright"

const base = process.env.BASE ?? "http://127.0.0.1:5173"
const portrait = { width: 390, height: 820 }
const clip = execFileSync("ffmpeg", [
  "-v", "error", "-f", "lavfi", "-i", "testsrc2=size=480x270:rate=8",
  "-t", "12", "-c:v", "libvpx", "-deadline", "realtime", "-f", "webm", "pipe:1",
], { windowsHide: true })
const items = Array.from({ length: 9 }, (_, i) => ({
  id: i + 1, title: "Demo " + i, year: 2026, rating: 8.3, library_id: 1, poster_path: "poster",
}))
const files = items.map(({ id }) => ({
  id, path: `/Demo/Episode-${id}.webm`, season: 1, episode: id, duration_seconds: 12,
}))
const responses = {
  "/api/public/init_status": { initialized: true },
  "/api/public/settings": {},
  "/api/me": { id: 1, username: "demo" },
  "/api/media/libraries": [{ id: 1, name: "Movies" }],
  "/api/media/facets": { genres: [{ value: "Adventure", count: 9 }], years: [] },
  "/api/media/items": { content: items, total: items.length },
  "/api/media/items/1": items[0],
  "/api/media/items/1/files": files,
  "/api/media/items/1/state": {},
}

const browser = await chromium.launch({ channel: "msedge" })
try {
  const page = await browser.newPage({ locale: "en-US", hasTouch: true, viewport: portrait })
  const toggle = page.locator(".ol-player-action[aria-expanded]")
  const episodes = page.locator(".ol-player-episodes")
  const errors = []
  page.on("pageerror", error => errors.push(error.message))
  await page.addInitScript(() => {
    localStorage.setItem("token", "fixture")
    localStorage.setItem("lang", "zh")
  })
  await page.route("**/fixture/Demo/*.webm", route => route.fulfill({ body: clip, contentType: "video/webm" }))
  await page.route("**/api/**", route => {
    const path = new URL(route.request().url()).pathname
    if (path.endsWith(".ts")) return route.continue()
    if (path === "/api/fs/get") {
      // 每集使用不同地址，避免旧视频仍在播放时误判切集成功。
      const raw_url = base + "/fixture" + route.request().postDataJSON().path
      return route.fulfill({ json: { code: 200, data: { raw_url } } })
    }
    if (path.endsWith("/image")) return route.fulfill({
      contentType: "image/svg+xml",
      body: '<svg xmlns="http://www.w3.org/2000/svg" width="200" height="300"><rect width="200" height="300" fill="slateblue"/></svg>',
    })
    return route.fulfill({ json: { code: 200, message: "success", data: responses[path] ?? [] } })
  })

  for (const path of ["library", "item/1", "play/1"]) {
    // 选集面板在挂载时读取窗口宽度，不能沿用上一页最后测试的桌面视口。
    await page.setViewportSize(portrait)
    await page.goto(base + "/media/" + path)
    if (path === "library") {
      await page.tap(".ol-media-filter-more")
      await page.locator(".ol-media-facet-row").filter({ hasText: "Adventure" }).waitFor()
    } else if (path === "item/1") {
      await page.tap(".ol-tag-editor summary")
      await page.locator(".ol-tag-editor input").waitFor()
    } else {
      await page.waitForFunction(() => {
        const video = document.querySelector("video")
        return video?.currentSrc.endsWith("/Episode-1.webm") && video.currentTime > 0
      })
      assert.equal(await toggle.getAttribute("aria-expanded"), "false", "手机首次进入应收起选集")
    }
    for (const [width, height] of [[320, 640], [390, 820], [820, 390], [1440, 900]]) {
      await page.setViewportSize({ width, height })
      await page.evaluate(() => new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(resolve))))
      assert.equal(await page.evaluate(() => document.documentElement.scrollWidth), width, path)
      if (path !== "play/1") continue
      const box = await page.locator("video").boundingBox()
      assert.ok(box && box.height > height / 2 && box.width > width / 2, JSON.stringify(box))
      if (width < 512) {
        const bar = await page.locator(".ol-mediaplayer-bar").boundingBox()
        const controls = await page.locator(".video-controls-secondary").boundingBox()
        assert.ok(controls && controls.y >= bar.y + bar.height, JSON.stringify({ bar, controls }))
      }
      if (width === 390) {
        await page.mouse.move(100, 180)
        await toggle.tap()
        const panel = await episodes.boundingBox()
        assert.ok(panel.y > 0 && panel.width === width)
        await page.fill('.ol-episode-tools input[type="search"]', "Episode-7")
        await page.waitForFunction(() => document.querySelectorAll(".ol-player-episode").length === 1)
      }
      if (width === 820) {
        const panel = await episodes.boundingBox()
        assert.ok(panel.x > 0 && panel.height === height)
        assert.equal(await page.locator(".ol-player-episode").count(), 1)
        await page.keyboard.press("Escape")
        await episodes.waitFor({ state: "hidden" })
        assert.ok(await toggle.evaluate(el => el === document.activeElement))
        await toggle.tap()
        await episodes.locator(".ol-player-episode", { hasText: "Episode-7.webm" }).tap()
        await episodes.waitFor({ state: "hidden" })
        await page.waitForFunction(() => {
          const video = document.querySelector("video")
          return video?.currentSrc.endsWith("/Episode-7.webm") && video.currentTime > 0 && !video.paused
        })
        await page.setViewportSize(portrait)
        await toggle.tap()
        const active = episodes.locator('[aria-current="true"]')
        assert.match(await active.innerText(), /Episode-7\.webm/)
        const bottom = await episodes.boundingBox()
        assert.ok(bottom.y > 0 && bottom.width === portrait.width)
        await episodes.locator(".ol-list-close").tap()
        await episodes.waitFor({ state: "hidden" })
        console.log("390×820 → 820×390 → 390×820, Episode 1 → 7 OK")
      }
    }
    console.log(path, "OK")
  }
  assert.deepEqual(errors, [])
} finally {
  await browser.close()
}

import { chromium } from "playwright"

/**
 * M1 浏览体验（视图切换 / 分页 / 过滤 / README）的真机验收。
 *
 * 用法：`BASE=http://127.0.0.1:5001 TARGET=/e2e node scripts/verify-v2.mjs`
 * 前提：后端托管 `frontend/`（产物在仓库 frontend/ 根），TARGET 目录是 `verify-ops.mjs` 造的那份固定装置
 *      （40 txt + 子目录A + 空目录B + bundle.zip + README.md = 44 项，无图片）。
 *      **先跑本脚本、再跑 verify-ops**：后者会重建装置，顺序反了断言会漂。
 */

const BASE = process.env.BASE || "http://127.0.0.1:5000"

const SHOT = process.env.SHOT_DIR || "F:/Code/Dotnet/OpenList.Net/.tmp"
const TARGET = process.env.TARGET || "/e2e"
/** 目标目录的条目总数（用于分页断言）；默认 44 对应 `verify-ops.mjs` 造的固定装置。 */
const TOTAL = Number(process.env.EXPECT_TOTAL || 44)
const PAGE_SIZE = 30

const log = (...a) => console.log("[verify]", ...a)
const results = []
function check(name, ok, extra = "") {
  results.push({ name, ok, extra })
  log(ok ? "PASS" : "FAIL", name, extra)
}

const browser = await chromium.launch({ channel: "msedge", headless: true })
const page = await browser.newPage({ viewport: { width: 1440, height: 900 }, locale: "en-US" })
const errors = []
page.on("console", (msg) => {
  if (msg.type() === "error") errors.push(msg.text())
})
page.on("pageerror", (e) => errors.push(String(e)))

// 登录：文件首页默认要登录（`home_guest_access=false`，见文档 §49），游客会被弹到登录页，
// 于是「表格 / README」全是 0 命中 —— 症状看起来像渲染坏了。
const token = await page.request
  .post(`${BASE}/api/auth/login`, {
    data: { username: process.env.ADMIN_USER || "admin", password: process.env.ADMIN_PASS || "e2e12345" },
  })
  .then((r) => r.json())
  .then((body) => body.data.token)
await page.addInitScript((value) => localStorage.setItem("token", value), token)

// 视图切换已迁到自研的 UiToggleGroup（分段控件）：`.el-button-group .el-button` 只剩历史兜底。
const modeBtn = (label) =>
  page
    .locator(
      `.ui-toggle-group [data-slot="toggle-group-item"]:has-text('${label}'), .el-button-group .el-button:has-text('${label}')`,
    )
    .first()

await page.goto(`${BASE}/files?path=${encodeURIComponent(TARGET)}`, { waitUntil: "networkidle" })
await page.waitForTimeout(1500)

// --- 左侧目录树已移除：面包屑仍是当前位置的唯一导航锚点 ---
const dirName = TARGET.split("/").filter(Boolean).pop() ?? ""
const treeCount = await page.locator(".ol-home-aside, .ol-tree").count()
const crumbText = await page.locator(".ol-bar-left .ui-breadcrumb").textContent().catch(() => "")
check("不渲染左侧目录树且面包屑可见", treeCount === 0 && (crumbText || "").includes(dirName), `trees=${treeCount} crumb="${crumbText}"`)
const treeToggleCount = await page.locator(".ol-bar-left .ui-button").count()
check("目录树折叠入口已移除", treeToggleCount === 0, `buttons=${treeToggleCount}`)
const splitCount = await page.locator(".ol-home-split").count()
check("文件主区不再使用左右分栏容器", splitCount === 0, `splits=${splitCount}`)
for (const width of [320, 390, 768, 1440]) {
  await page.setViewportSize({ width, height: 900 })
  const layout = await page.locator(".ol-files-bar").evaluate(async bar => {
    await new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(resolve)))
    const viewport = document.documentElement
    const inner = bar.closest(".ol-view-inner")
    const gutter = parseFloat(getComputedStyle(inner).paddingLeft)
    return {
      overflow: viewport.scrollWidth - viewport.clientWidth,
      unused: viewport.clientWidth - 2 * gutter - bar.getBoundingClientRect().width,
    }
  })
  check(`${width}px 文件区铺满且无横向溢出`, layout.overflow === 0 && Math.abs(layout.unused) < 2, JSON.stringify(layout))
}

// --- 列表 + 分页 ---
const rows = await page.locator(".vxe-body--row").count()
check(`列表按每页 ${PAGE_SIZE} 条分页`, rows === PAGE_SIZE, `rows=${rows}`)

const totalTag = await page.locator(".ol-files-bar [data-slot=tag]").last().textContent().catch(() => "")
check("总数标签", new RegExp(`共 ${TOTAL} 项`).test(totalTag || ""), `tag="${totalTag}"`)

const pagerCount = await page.locator(".ol-pager").count()
const pagerTotal = await page.locator(".ol-pager-total").first().textContent().catch(() => "")
check("分页条出现且总数正确", pagerCount > 0 && pagerTotal.includes(String(TOTAL)), `total="${pagerTotal}"`)

if (pagerCount > 0) {
  // 分页按钮已迁到 UiButton（.ui-button），保留 EP 的类名兜底
  await page.locator(".ol-pager-actions .ui-button, .ol-pager-actions .el-button", { hasText: "2" }).first().click()
  await page.waitForTimeout(500)
  const rowsP2 = await page.locator(".vxe-body--row").count()
  check(`第 2 页只剩 ${TOTAL - PAGE_SIZE} 条`, rowsP2 === TOTAL - PAGE_SIZE, `rows=${rowsP2}`)
  await page.locator(".ol-pager-actions .ui-button, .ol-pager-actions .el-button", { hasText: "1" }).first().click()
  await page.waitForTimeout(400)
}

// --- README ---
const readmeTitle = await page.locator(".ol-readme-title").textContent().catch(() => "")
const readmeH1 = await page.locator(".ol-readme-body h1").textContent().catch(() => "")
check("README 卡片渲染（目录内 README.md 优先）", /README\.md/i.test(readmeTitle) && (readmeH1 || "").length > 0, `title="${readmeTitle}" h1="${readmeH1}"`)

// --- 网格 ---
await modeBtn("网格").click()
await page.waitForTimeout(600)
const gridCards = await page.locator(".ol-grid-card").count()
check(`网格视图渲染 ${PAGE_SIZE} 张卡（分页后）`, gridCards === PAGE_SIZE, `cards=${gridCards}`)
const dirFirst = await page.locator(".ol-grid-card .ol-grid-name").first().textContent()
check("网格里目录排在前面", !/^file-/.test(dirFirst || ""), `first="${dirFirst}"`)
await page.screenshot({ path: `${SHOT}/v2-grid.png` })

// --- 图墙 ---
await modeBtn("图墙").click()
await page.waitForTimeout(600)
const imageCards = await page.locator(".ol-grid-card").count()
const imageThumbs = await page.locator(".ol-grid-thumb img").count()
check("图墙只显示目录 + 图片（装置无图片）", imageCards === 2 && imageThumbs === 0, `cards=${imageCards} imgs=${imageThumbs}`)
await page.screenshot({ path: `${SHOT}/v2-image.png` })

// --- 过滤（图墙下输入框一直可见）---
await modeBtn("列表").click()
await page.waitForTimeout(500)
const searchInput = page.locator("input[placeholder='在当前目录筛选']")
check("过滤输入框存在", (await searchInput.count()) > 0)
if (await searchInput.count()) {
  await searchInput.fill("file-1")
  await page.waitForTimeout(500)
  const rowsFiltered = await page.locator(".vxe-body--row").count()
  const tagFiltered = await page.locator(".ol-files-bar [data-slot=tag]").last().textContent().catch(() => "")
  check("过滤命中 file-1* 10 条（file-10..file-19）", rowsFiltered === 10, `rows=${rowsFiltered}`)
  check(
    "过滤时标签切换口径",
    new RegExp(`显示 \\d+ / ${TOTAL} 项`).test(tagFiltered || ""),
    `tag="${tagFiltered}"`,
  )

  await searchInput.fill("zzz-not-exist")
  await page.waitForTimeout(500)
  const emptyMsg = await page.locator("[data-slot=empty-description]").first().textContent().catch(() => "")
  check("过滤无命中显示空态", /没有匹配/.test(emptyMsg || ""), `msg=${emptyMsg}`)
  await searchInput.fill("")
  await page.waitForTimeout(400)
}

// --- 面包屑导航：先进入子目录，再回到挂载点，最后验证浏览器后退 ---
const childPath = `${TARGET.replace(/\/+$/, "")}/子目录A`
await page.goto(`${BASE}/files?path=${encodeURIComponent(childPath)}`, { waitUntil: "networkidle" })
await page.waitForTimeout(800)
const crumb = page.locator(".ol-bar-left button.ol-crumb").last()
const current = page.locator('.ol-bar-left [aria-current="page"]')
check("面包屑显示当前目录", await current.evaluate(el =>
  el.textContent === "子目录A" && el.getBoundingClientRect().right <= el.closest(".ol-bar-left").getBoundingClientRect().right + 1))
const beforeNav = page.url()
await crumb.press("Enter")
await page.waitForTimeout(1000)
check(
  "键盘操作面包屑返回上级目录",
  new URL(page.url()).searchParams.get("path") === TARGET,
  `${beforeNav} -> ${page.url()}`,
)
await page.goBack()
await page.waitForTimeout(800)
check("浏览器后退恢复深链目录", new URL(page.url()).searchParams.get("path") === childPath, page.url())
await page.goto(`${BASE}/files?path=${encodeURIComponent(TARGET)}`, { waitUntil: "networkidle" })
await page.waitForTimeout(800)
await page.screenshot({ path: `${SHOT}/v2-root.png` })

check("控制台无错误", errors.length === 0, errors.slice(0, 3).join(" | "))

await browser.close()

const failed = results.filter((r) => !r.ok)
console.log("\n==== SUMMARY ====")
for (const r of results) console.log(`${r.ok ? "PASS" : "FAIL"} ${r.name} ${r.extra || ""}`)
console.log(`\n${results.length - failed.length}/${results.length} passed`)
process.exit(failed.length ? 1 : 0)

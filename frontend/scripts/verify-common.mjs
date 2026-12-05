import { chromium } from "playwright"

/**
 * A / E / F / G 的自动化回归：认证与守卫、管理台模块、关于页、通用外观。
 *
 * 这几块此前没有脚本 —— 其余轮次各有专门的真机验收，而「登录会不会放错人进去」
 * 「管理台每个页签是不是都能打开」「关于页报的版本与接口是否一致」只能靠人手点，
 * M5 的 A–H 就只能算口头承诺。
 *
 * 关于页没有单独一轮：它只有 10 来个字段、没有写操作，为一个纯读页面单独起一遍
 * 后端 + 数据库不划算，所以挂在「管理台页签全开」这一轮里（见 F 段）。
 *
 * 用法：`BASE=http://127.0.0.1:5055 ADMIN_PASS=e2e12345 node scripts/verify-common.mjs`
 * 前置：隔离后端托管前端产物 frontend/（临时库），无需任何挂载/装置。
 */

const BASE = process.env.BASE || "http://127.0.0.1:5055"
const PASS = process.env.ADMIN_PASS || "e2e12345"
const SHOT = process.env.SHOT_DIR || "F:/Code/Dotnet/OpenList.Net/.e2e/common"

const log = (...a) => console.log("[common]", ...a)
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

/** 导航到站内路径（history 路由：传 `/media` 这样的真实路径，不是 `#/media`）。 */
const goto = async (path) => {
  await page.goto(`${BASE}${path}`, { waitUntil: "networkidle" })
  await page.waitForTimeout(800)
}

// ---------- A. 守卫：访客默认落媒体首页（只读匿名开放），文件浏览需登录 ----------
// 产品边界（2026-10-30 起）：媒体库是站点的公开门面 —— 媒体域只读端点匿名开放，游客
// 不登录也能看库/详情/海报；文件浏览（/files）与个人页（播放列表、口味）需要账户。
// 这里同时守住「游客停在媒体页不被弹走」：页面挂载时不能去调按用户的接口（收藏/续播），
// 否则 401 → 全局处理 → 登录页，而登录页的「以访客身份浏览」又回 `/`，来回死循环。
await goto("/")
check(
  "游客打开 / 落在媒体首页（history 路由，没有 #）",
  /\/media$/.test(page.url()) && (await page.locator(".ol-auth").count()) === 0,
  page.url(),
)
check(
  "媒体门面用独立外壳（olm-shell），不是文件门面的 ol-view",
  (await page.locator(".olm-shell").count()) === 1 && (await page.locator(".ol-view").count()) === 0,
  `olm-site=${await page.locator(".olm-site").innerText().catch(() => "")}`,
)
check(
  "游客能渲染媒体页面",
  (await page.locator(".ol-media").count()) === 1,
  `ol-media=${await page.locator(".ol-media").count()}`,
)
// 访客策略的两个开关（设置 → 访问控制）默认值：媒体放行、首页要登录。
// 这两条同时钉住「路由能进但接口 401」的回归 —— 两端口径必须一致。
const anonMedia = await page.request.get(`${BASE}/api/media/items`)
check("媒体默认对游客开放（匿名 /api/media/items 200）", anonMedia.status() === 200, `${anonMedia.status()}`)
const anonFs = await page.request.post(`${BASE}/api/fs/list`, { data: { path: "/" } })
check("首页默认要求登录（匿名 /api/fs/list 401）", anonFs.status() === 401, `${anonFs.status()}`)

check(
  "游客在媒体门面看不到文件入口",
  (await page.locator('a[href*="/files"]').count()) === 0,
  `filesLinks=${await page.locator('a[href*="/files"]').count()}`,
)

await goto("/files")
check("游客进文件浏览被要求登录", /\/@login/.test(page.url()), page.url())

await goto("/@manage/storages")
// 只看 pathname：登录页会带上 `?redirect=/@manage/...`，用整串 URL 判断会把回跳参数误当成「还在管理台」。
check(
  "游客访问管理台被弹到登录页",
  new URL(page.url()).pathname === "/@login",
  page.url(),
)
check(
  "游客身份下不显示用户名",
  (await page.locator(".ol-user, .olm-user").count()) === 0,
  `user=${await page.locator(".ol-user, .olm-user").count()}`,
)

// ---------- A. 错误口令不放行 ----------
await goto("/@login")
check("直接访问登录页可渲染", (await page.locator(".ol-auth").count()) === 1, page.url())
await page.locator(".ol-auth input").first().fill("admin")
await page.locator(".ol-auth input").nth(1).fill("wrong-password")
await page.locator(".ol-auth-card button.el-button--primary").first().click()
await page.waitForTimeout(1500)
const stillLogin = await page.locator(".ol-auth").count()
const badToken = await page.evaluate(() => localStorage.getItem("token"))
check("错误口令不放行", stillLogin === 1 && !badToken, `login=${stillLogin} token=${badToken}`)
const errMsg = (await page.locator("[data-slot=alert], .el-message").first().innerText().catch(() => "")) || ""
check("错误口令有可见提示", errMsg.trim().length > 0, errMsg.replace(/\s+/g, " ").slice(0, 60))

// 正确口令
await page.locator(".ol-auth input").nth(1).fill(PASS)
await page.locator(".ol-auth-card button.el-button--primary").first().click()
await page.waitForTimeout(2500)
const token = await page.evaluate(() => localStorage.getItem("token"))
check("登录成功并落 token", Boolean(token) && !/\/@login/.test(page.url()), page.url())

// 刷新后仍登录（token 恢复 + 守卫放行）
await page.reload({ waitUntil: "networkidle" })
await page.waitForTimeout(1200)
check("刷新后保持登录", (await page.locator(".ol-auth").count()) === 0, page.url())

// ---------- E. 管理台 11 个模块都能打开 ----------
// （share / messenger 两页已移除；users 只留「列表 + 编辑」，见 §38；
//   media-cleanup 是 2026-11-30 合并 Peach 管理后新增的侧栏入口）
const ADMIN_PAGES = [
  ["/@manage/dashboard", "Dashboard"],
  ["/@manage/users", "Users"],
  ["/@manage/storages", "Storages"],
  ["/@manage/metas", "Metas"],
  ["/@manage/indexes", "Indexes"],
  ["/@manage/tasks", "Tasks"],
  ["/@manage/media", "Media"],
  ["/@manage/media-cleanup", "Cleanup"],
  ["/@manage/backup-restore", "Backup"],
  ["/@manage/settings", "Settings"],
  ["/@manage/about", "About"],
]
for (const [hash, label] of ADMIN_PAGES) {
  const before = errors.length
  await goto(hash)
  const bodyText = (await page.locator("main, .ol-manage-page").first().innerText().catch(() => "")) || ""
  const hasSurface =
    (await page.locator(".el-table, .el-form, [data-slot=card], .el-tabs").count()) > 0 || bodyText.trim().length > 0
  check(
    `管理台 /${label} 渲染`,
    hasSurface && errors.length === before,
    `surface=${hasSurface} newErrors=${errors.length - before}`,
  )
}

// ---------- E2. 用户管理：只留「编辑」，且编辑真的落库 ----------
// 后端只有 list + update（产品是个人资源管理，刻意不提供新建 / 禁用 / 删除），
// 所以这里既要验证接口契约，也要验证页面上确实没有多余入口。
await goto("/@manage/users")
await page.waitForSelector(".vxe-body--row", { timeout: 15000 })
const userRowCount = await page.locator(".vxe-body--row").count()
check("用户列表只有内置管理员一行", userRowCount === 1, `rows=${userRowCount}`)

const rowOps = await page
  .locator(".vxe-body--row")
  .first()
  .locator(".ol-manage-row-ops button")
  .allInnerTexts()
check("行操作只有「编辑」", rowOps.length === 1 && /edit/i.test(rowOps[0]), rowOps.join("|"))

const userToolbar = await page
  .locator(".ol-manage-page .ol-manage-toolbar button.el-button")
  .allInnerTexts()
check(
  "工具栏只有刷新（没有「添加」）",
  userToolbar.length === 1 && /refresh/i.test(userToolbar[0]),
  userToolbar.join("|"),
)
await page.screenshot({ path: `${SHOT.replace(/\.png$/, "")}-users.png` }).catch(() => {})

const usersResp = await page.request
  .get(`${BASE}/api/admin/user/list`, { headers: { Authorization: token } })
  .then((r) => r.json())
const adminUser = usersResp?.data?.content?.[0]
check(
  "列表下发 UserPublic（不含密码 / 哈希）",
  Boolean(adminUser) && !("password" in adminUser) && !("passwordHash" in adminUser),
  JSON.stringify(Object.keys(adminUser ?? {})),
)

// 走一遍真实的「编辑」闭环：改用户名 → 列表刷新 → 用接口改回原名。
const origName = adminUser?.username ?? ""
const renamed = `${origName}-e2e`
if (origName) {
  await page.locator(".vxe-body--row").first().locator(".ol-manage-row-ops button").first().click()
  await page.waitForSelector(".el-dialog:visible", { timeout: 10000 })
  // 弹窗有 300ms 的展开动画，等它落位再截图（否则截到半透明的空框）。
  await page.waitForTimeout(700)
  await page.screenshot({ path: `${SHOT.replace(/\.png$/, "")}-users-edit.png` }).catch(() => {})
  await page.locator(".el-dialog:visible .el-input__inner").first().fill(renamed)
  await page.locator(".el-dialog:visible .el-button--primary").last().click()
  await page.waitForTimeout(1500)
  const renamedRows = await page.locator(".vxe-body--row", { hasText: renamed }).count()
  const renamedOnDisk = await page.request
    .get(`${BASE}/api/admin/user/list`, { headers: { Authorization: token } })
    .then((r) => r.json())
    .then((r) => r?.data?.content?.[0]?.username)
  check("弹窗编辑用户名后列表与接口都更新", renamedRows === 1 && renamedOnDisk === renamed,
    `rows=${renamedRows} api=${renamedOnDisk}`)

  // 改回原名：后面的轮次 / 手工排查都假定管理员还叫 admin。
  const restored = await page.request
    .post(`${BASE}/api/admin/user/update`, {
      headers: { Authorization: token },
      data: { id: adminUser.id, username: origName },
    })
    .then((r) => r.json())
  check("改回原名成功", restored.code === 200, JSON.stringify(restored))
}

// ---------- F. 关于页：每个数字都要和接口对得上 ----------
// 这一页不放任何写死的期望值（版本号随构建变、路径随部署变，写死必然假失败），
// 断言的是「界面 == GET /api/admin/system/info」。
await goto("/@manage/about")
await page.waitForSelector(".ol-about-hero", { timeout: 15000 })
const info = await page.request
  .get(`${BASE}/api/admin/system/info`, { headers: { Authorization: token } })
  .then((r) => r.json())
  .then((b) => b.data)
check("system/info 返回版本", Boolean(info?.version) && Boolean(info?.tag), JSON.stringify(info?.tag))

const heroTag = (await page.locator(".ol-about-tag").innerText()).trim()
check("横幅版本号 == 接口 tag", heroTag === info.tag, `${heroTag} vs ${info.tag}`)
const heroCommit = ((await page.locator(".ol-about-commit").innerText()) || "").trim()
check(
  "横幅提交号 == 接口 commit 前 7 位",
  heroCommit === `#${(info.commit || "").slice(0, 7)}`,
  `${heroCommit} vs #${(info.commit || "").slice(0, 7)}`,
)

// 键值行摊平成字典：键是文案、值是展示值，逐行比对（顺序变也不影响）
const rowMap = await page.evaluate(() => {
  const out = {}
  for (const el of document.querySelectorAll(".ol-about-row")) {
    const k = el.querySelector(".ol-about-key")?.textContent?.trim() ?? ""
    const v = el.querySelector(".ol-about-val")?.textContent?.trim() ?? ""
    if (k) out[k] = v
  }
  return out
})
const rows = Object.keys(rowMap).length
check("至少 14 行键值（运行环境 + 数据库 + 路径 + 服务）", rows >= 14, `rows=${rows}`)
check("Framework == 接口 runtime", rowMap["Framework"] === info.runtime, `${rowMap["Framework"]}`)
check("Operating system == 接口 os", rowMap["Operating system"] === info.os, `${rowMap["Operating system"]}`)
check(
  "Architecture 以接口的架构开头",
  (rowMap["Architecture"] || "").startsWith(info.architecture),
  rowMap["Architecture"],
)
check("Database == 接口 type", rowMap["Database"] === info.database.type, rowMap["Database"])
check(
  "Data directory == 接口 data_dir",
  rowMap["Data directory"] === info.paths.data_dir,
  `${rowMap["Data directory"]} vs ${info.paths.data_dir}`,
)
check(
  "Frontend assets == 接口 dist_dir",
  rowMap["Frontend assets"] === info.paths.dist_dir,
  `${rowMap["Frontend assets"]} vs ${info.paths.dist_dir}`,
)
check(
  "Log file == 接口 log_file（本实例启用了文件日志）",
  info.paths.log_enabled ? rowMap["Log file"] === info.paths.log_file : true,
  `${rowMap["Log file"]}`,
)

// 运行时长与时钟偏差是现算的：只验格式，不验数值（数值每刷新一次都在变）
check("Uptime 是格式化后的时长（不是 -1s 那种原始值）", /^\d+[dhms]/.test(rowMap["Uptime"] || ""), rowMap["Uptime"])
check("Clock skew 带符号秒", /^[+-]?\d+s$/.test(rowMap["Clock skew"] || ""), rowMap["Clock skew"])

// 内置服务：5 个标签（关闭的也要列出 —— 「什么没开」同样是信息）
const capTexts = await page.locator(".ol-about-tags [data-slot=tag]").allInnerTexts()
check("内置服务 5 个标签", capTexts.length === 5, capTexts.join("|"))
check(
  "S3 标签状态 == 接口 features.s3",
  (capTexts[0] || "").includes(info.features.s3 ? "on" : "off"),
  capTexts[0],
)
check(
  "Max connections 为 0 时显示 ∞",
  info.features.max_connections === 0 ? rowMap["Max connections"] === "∞" : true,
  rowMap["Max connections"],
)

// 链接：5 条外链（仓库 / 问题 / 版本 / 上游 Peach / 上游 OpenList），必须带 target=_blank + rel=noopener（后台页面别把站内导航带走）
const links = await page.locator(".ol-about-links a").evaluateAll((els) =>
  els.map((a) => ({ href: a.getAttribute("href"), target: a.getAttribute("target"), rel: a.getAttribute("rel") })),
)
check("5 条外链", links.length === 5, links.map((l) => l.href).join(" "))
check(
  "外链都指向 GitHub 且新窗口打开",
  links.every((l) => l.href?.startsWith("https://github.com/") && l.target === "_blank" && (l.rel || "").includes("noopener")),
  JSON.stringify(links[0]),
)

// 导航：11 项、全部可点（share / messenger 已移除；users 只剩列表 + 编辑；
// media-cleanup 让「内容」分组有媒体库 + 数据清理两项）
const navTexts = await page.locator(".ol-manage-menu .ol-manage-item").allInnerTexts()
const navDisabled = await page.locator(".ol-manage-menu .ol-manage-item.is-disabled").count()
check("导航 11 项", navTexts.length === 11, navTexts.join("|"))
check("没有 (soon) 条目", !navTexts.some((t) => t.includes("(soon)")), navTexts.filter((t) => t.includes("soon")).join("|"))
check("没有禁用项", navDisabled === 0, `disabled=${navDisabled}`)

// 刷新会重新打接口（不是只改了本地状态）
let infoCalls = 0
page.on("request", (r) => {
  if (r.url().includes("/api/admin/system/info")) infoCalls += 1
})
await page.locator(".ol-manage-toolbar button.el-button").last().click()
await page.waitForTimeout(1200)
check("点刷新重新请求 system/info", infoCalls >= 1, `calls=${infoCalls}`)

// ---------- G. 外观：暗色主题 + 语言控件 ----------
await goto("/media")
const themeBtn = page.locator(".olm-header button.el-button.is-circle").last()
const darkBefore = await page.evaluate(() => document.documentElement.classList.contains("dark"))
await themeBtn.click()
await page.waitForTimeout(600)
const darkAfter = await page.evaluate(() => document.documentElement.classList.contains("dark"))
check("主题按钮切换 html.dark", darkBefore !== darkAfter, `${darkBefore} -> ${darkAfter}`)

const persisted = await page.evaluate(() => localStorage.getItem("theme-mode"))
check("主题选择持久化", Boolean(persisted), `theme-mode=${persisted}`)

// 刷新后仍是暗色（说明是「记住偏好」而不是只改了当前 DOM）
await page.reload({ waitUntil: "networkidle" })
await page.waitForTimeout(1200)
const darkKept = await page.evaluate(() => document.documentElement.classList.contains("dark"))
check("刷新后主题保持", darkKept === darkAfter, `dark=${darkKept}`)

// 切回浅色，避免影响后续截图/轮次
await page.locator(".olm-header button.el-button.is-circle").last().click()
await page.waitForTimeout(400)

const langTrigger = page.locator(".olm-header .el-dropdown").first()
check("语言控件存在", (await langTrigger.count()) > 0)
// 字典目前只有 en（见 i18n/index.ts 的 availableLanguages），因此只验证控件可用，
// 不假装验证「多语言切换」—— 那需要先有第二份字典。
const langText = (await langTrigger.innerText().catch(() => "")) || ""
check("语言控件显示当前语言", langText.trim().length > 0, langText.replace(/\s+/g, " "))

// 两个门面共用 AccountMenu：媒体顶栏显示头像/用户名，游客则显示登录按钮。
check(
  "媒体顶栏显示账户入口",
  (await page.locator(".olm-header .ol-account-trigger").count()) === 1,
  `account-trigger=${await page.locator(".olm-header .ol-account-trigger").count()}`,
)

// ---------- A. 退出登录（文件门面的共享账户菜单） ----------
await goto("/files")
const userMenu = page.locator(".ol-account-trigger").first()
check("文件门面顶栏显示账户", (await userMenu.count()) === 1, `account=${await userMenu.count()}`)
if ((await userMenu.count()) > 0) {
  await userMenu.click()
  await page.waitForTimeout(500)
  const logout = page.locator('[role="menuitem"]', { hasText: /Logout|Sign out/i }).first()
  if ((await logout.count()) > 0) {
    await logout.click()
    await page.waitForTimeout(1500)
  }
}
const afterLogout = await page.evaluate(() => localStorage.getItem("token"))
// 退出后文件门面把自己交给登录页（不再落媒体首页），所以这里断言「凭据被清掉 + 已到登录页」。
check(
  "退出登录后清 token 并离开文件门面",
  !afterLogout && /\/@login/.test(page.url()),
  `${page.url()} token=${afterLogout}`,
)

check("全程无控制台错误", errors.length === 0, errors.slice(0, 3).join(" | "))

await page.screenshot({ path: `${SHOT}.png` }).catch(() => {})
const passed = results.filter((r) => r.ok).length
log(`SUMMARY ${passed}/${results.length}`)
await browser.close()
process.exit(passed === results.length ? 0 : 1)

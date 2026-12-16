#!/usr/bin/env node
/**
 * 发布修改说明自动生成脚本。
 *
 * 三件事：
 * 1. 生成：按 Conventional Commits 汇总「上一个 v* tag → HEAD」的提交，生成中文修改说明，
 *    写入 `CHANGELOG.md` 顶部对应版本条目；可续接 git 提交 / 打 tag / 推送。
 * 2. 抽取：从 `CHANGELOG.md` 取出某个版本的修改说明（供发布正文 / 人工查看）。
 * 3. 组装：把模板（`.github/release-body.md`）里的占位符替换成版本号、提交号与修改说明，
 *    生成 GitHub Release 正文。
 *
 * 用法：
 *   node scripts/release-notes.mjs <version> [--from <tag>] [--date YYYY-MM-DD]
 *        [--write] [--force] [--commit] [--tag] [--push]
 *   node scripts/release-notes.mjs extract <version> [--with-heading]
 *   node scripts/release-notes.mjs body --version <v> --sha <sha> --template <file> [--output <file>]
 *        [--owner <github-owner>]
 *
 * 默认只把生成的条目打印到终端；`--write` 写入 CHANGELOG.md。
 * `--commit` 隐含 --write，`--tag` 隐含 --commit，`--push` 隐含 --tag。
 */
import { execFileSync } from "node:child_process"
import fs from "node:fs"
import path from "node:path"
import process from "node:process"
import { fileURLToPath } from "node:url"

export const SEMVER_RE = /^\d+\.\d+\.\d+(?:-[0-9A-Za-z]+(?:\.[0-9A-Za-z]+)*)?$/

/** 不进用户可见修改说明的提交类型（纯工程维护）。 */
const SKIP_TYPES = new Set(["docs", "style", "test", "tests", "build", "ci", "chore"])

/** 输出分组及顺序：破坏性变更置顶，其余按 Keep a Changelog 习惯。 */
const GROUPS = ["破坏性变更", "新增", "变更", "修复", "移除"]

/** 没有匹配到任何分组时的兜底说明。 */
const FALLBACK_NOTE = "- 内部维护与文档更新。"

export function normalizeVersion(input) {
  const v = String(input ?? "")
    .trim()
    .replace(/^v/i, "")
  if (!SEMVER_RE.test(v)) {
    throw new Error(`版本号不合法：${input}（应为 x.y.z 或 x.y.z-beta.1）`)
  }
  return v
}

export function localDate(date = new Date()) {
  const y = date.getFullYear()
  const m = String(date.getMonth() + 1).padStart(2, "0")
  const d = String(date.getDate()).padStart(2, "0")
  return `${y}-${m}-${d}`
}

/** 从提交正文抽出要点：列表项逐条保留，连续散行按段落合并。 */
export function extractBodyPoints(body) {
  const points = []
  if (!body) return points
  let paragraph = []
  const flush = () => {
    if (paragraph.length > 0) {
      points.push(paragraph.join(" "))
      paragraph = []
    }
  }
  for (const raw of body.split(/\r?\n/)) {
    const line = raw.trim()
    if (!line) {
      flush()
      continue
    }
    if (/^(Co-authored-by|Signed-off-by|Reviewed-by|Change-Id|Refs?):/i.test(line)) continue
    if (/^BREAKING[ -]CHANGE:/i.test(line)) continue
    if (/^[-*]\s+/.test(line)) {
      flush()
      points.push(line.replace(/^[-*]\s+/, "").trim())
      continue
    }
    paragraph.push(line)
  }
  flush()
  return points.filter(Boolean)
}

/**
 * 解析一条提交记录（`%H%x1f%s%x1f%b`）。
 * 返回 null 表示该提交不进入修改说明。
 */
export function parseCommit(hash, subject, body) {
  const m = /^([A-Za-z]+)(?:\(([^)]+)\))?(!)?:\s*(.+)$/.exec(subject.trim())
  let type = "other"
  let scope = ""
  let breaking = false
  let title = subject.trim()
  if (m) {
    type = m[1].toLowerCase()
    scope = (m[2] ?? "").trim()
    breaking = Boolean(m[3]) || /(^|\n)BREAKING[ -]CHANGE:/i.test(body ?? "")
    title = m[4].trim()
  }
  if (!m && /(^|\n)BREAKING[ -]CHANGE:/i.test(body ?? "")) breaking = true
  if (SKIP_TYPES.has(type)) return null
  // 发布提交自身不进说明
  if (type === "chore" && /^release\b/i.test(scope)) return null

  let group
  if (breaking) group = "破坏性变更"
  else if (type === "feat") group = "新增"
  else if (type === "fix" || type === "revert") group = "修复"
  else if (type === "remove") group = "移除"
  else group = "变更"

  return {
    hash,
    type,
    scope,
    title,
    breaking,
    group,
    points: extractBodyPoints(body ?? ""),
  }
}

/** 把 `git log` 的原始输出拆成提交数组。 */
export function parseGitLog(output) {
  const commits = []
  for (const record of output.split("\x1e")) {
    const trimmed = record.trim()
    if (!trimmed) continue
    const [hash, subject, ...rest] = trimmed.split("\x1f")
    if (!hash || subject === undefined) continue
    const commit = parseCommit(hash.trim(), subject, rest.join("\x1f"))
    if (commit) commits.push(commit)
  }
  return commits
}

function renderItem(commit) {
  const head = commit.scope
    ? `- **${commit.scope}**：${commit.title}`
    : `- ${commit.title}`
  const lines = [head]
  for (const point of commit.points) lines.push(`  - ${point}`)
  return lines.join("\n")
}

/** 生成一个版本的 CHANGELOG 条目（含 `## [version] - date` 标题）。 */
export function renderSection(version, date, commits) {
  const byGroup = new Map(GROUPS.map((g) => [g, []]))
  for (const commit of commits) {
    if (!byGroup.has(commit.group)) byGroup.set(commit.group, [])
    byGroup.get(commit.group).push(commit)
  }
  const parts = [`## [${version}] - ${date}`]
  let emitted = 0
  for (const group of GROUPS) {
    const items = byGroup.get(group) ?? []
    if (items.length === 0) continue
    emitted += items.length
    parts.push(`### ${group}\n\n${items.map(renderItem).join("\n")}`)
  }
  if (emitted === 0) parts.push(`### 变更\n\n${FALLBACK_NOTE}`)
  return parts.join("\n\n")
}

/** 在 CHANGELOG 文本中定位某个版本的条目区间（行下标，end 为下一节标题或末行）。 */
export function findSection(text, version) {
  const eol = text.includes("\r\n") ? "\r\n" : "\n"
  const lines = text.split(/\r?\n/)
  const heading = `## [${version}]`
  const start = lines.findIndex((line) => line.startsWith(heading) && /^## \[[^\]]+\]/.test(line))
  if (start < 0) return null
  let end = lines.length
  for (let i = start + 1; i < lines.length; i++) {
    if (/^## \[/.test(lines[i])) {
      end = i
      break
    }
  }
  return { lines, start, end, eol }
}

/** 从 CHANGELOG 文本中抽取某版本条目的正文（默认去掉 `## [version] - date` 标题）。 */
export function extractSectionBody(text, version, options = {}) {
  const section = findSection(text, version)
  if (!section) return null
  const { lines, start, end } = section
  const slice = options.withHeading ? lines.slice(start, end) : lines.slice(start + 1, end)
  return slice
    .join("\n")
    .replace(/^\s+|\s+$/g, "")
}

/**
 * 把新条目写进 CHANGELOG 文本。已有同版本条目时：
 * 默认抛错（避免覆盖人工润色）；`force` 为真则原位替换。
 */
export function upsertSection(text, version, sectionMarkdown, { force = false } = {}) {
  const existing = findSection(text, version)
  const generated = sectionMarkdown.split("\n")
  if (existing) {
    if (!force) {
      throw new Error(`CHANGELOG.md 已存在 ${version} 的条目；如需覆盖请加 --force，或直接人工修改`)
    }
    const before = existing.lines.slice(0, existing.start)
    const after = existing.lines.slice(existing.end)
    while (after.length > 0 && after[0].trim() === "") after.shift()
    const merged = [...before, ...generated, "", ...after]
    return { text: merged.join(existing.eol), replaced: true }
  }
  const lines = text.split(/\r?\n/)
  const eol = text.includes("\r\n") ? "\r\n" : "\n"
  const firstSection = lines.findIndex((line) => /^## \[/.test(line))
  let merged
  if (firstSection >= 0) {
    const before = lines.slice(0, firstSection)
    // 确保标题前言与第一个版本之间恰好空一行
    while (before.length > 0 && before[before.length - 1].trim() === "") before.pop()
    const after = lines.slice(firstSection)
    merged = [...before, "", ...generated, "", ...after]
  } else {
    while (lines.length > 0 && lines[lines.length - 1].trim() === "") lines.pop()
    merged = [...lines, "", ...generated, ""]
  }
  return { text: merged.join(eol), replaced: false }
}

/** 用模板组装 GitHub Release 正文。 */
export function renderReleaseBody({ template, version, shortSha, changelog, owner }) {
  const notes = changelog
    ? extractSectionBody(changelog, version)
    : null
  const releaseNotes = notes
    ? `## 修改说明\n\n${notes}`
    : `## 修改说明\n\n> 未在 CHANGELOG.md 中找到 ${version} 的版本条目，请查看提交记录或补充 CHANGELOG.md。`
  const values = {
    VERSION: version,
    SHORT_SHA: shortSha || "unknown",
    OWNER: owner || "owner",
    RELEASE_NOTES: releaseNotes,
  }
  return template.replace(/\{\{([A-Z_]+)\}\}/g, (whole, key) =>
    Object.prototype.hasOwnProperty.call(values, key) ? values[key] : whole,
  )
}

// ---- CLI --------------------------------------------------------------------

function git(args, options = {}) {
  return execFileSync("git", args, {
    encoding: "utf8",
    stdio: options.stdio ?? ["ignore", "pipe", "pipe"],
    maxBuffer: 64 * 1024 * 1024,
  })
}

function tryGit(args) {
  try {
    return git(args).trim()
  } catch {
    return ""
  }
}

function repoRoot() {
  return tryGit(["rev-parse", "--show-toplevel"]) || process.cwd()
}

function latestTag() {
  return tryGit(["describe", "--tags", "--abbrev=0", "--match", "v*", "HEAD"])
}

function collectCommits(fromTag) {
  const range = fromTag ? `${fromTag}..HEAD` : "HEAD"
  const out = git(["log", range, "--no-merges", "--format=%H%x1f%s%x1f%b%x1e"])
  return parseGitLog(out)
}

function parseArgs(args) {
  const options = {}
  const positional = []
  for (let i = 0; i < args.length; i++) {
    const arg = args[i]
    if (arg === "--") {
      positional.push(...args.slice(i + 1))
      break
    }
    if (!arg.startsWith("--")) {
      positional.push(arg)
      continue
    }
    const eq = arg.indexOf("=")
    const key = eq > 0 ? arg.slice(2, eq) : arg.slice(2)
    const valueFlags = new Set(["from", "date", "version", "sha", "template", "output", "owner"])
    if (valueFlags.has(key)) {
      const value = eq > 0 ? arg.slice(eq + 1) : args[++i]
      if (value === undefined) throw new Error(`--${key} 需要参数值`)
      options[key] = value
    } else if (eq > 0) {
      throw new Error(`未知选项：${arg}`)
    } else {
      options[key] = true
    }
  }
  return { options, positional }
}

function detectOwner() {
  if (process.env.GITHUB_REPOSITORY_OWNER) return process.env.GITHUB_REPOSITORY_OWNER
  const remote = tryGit(["remote", "get-url", "origin"])
  const m = /github\.com[:/]([^/]+)\//.exec(remote)
  return m ? m[1] : ""
}

const HELP = `发布修改说明生成脚本

用法：
  node scripts/release-notes.mjs <version> [选项]
      从上一个 v* tag 到 HEAD 的提交生成中文修改说明，插入 CHANGELOG.md 顶部。

  node scripts/release-notes.mjs extract <version> [--with-heading]
      输出 CHANGELOG.md 中该版本的修改说明（失败退出码 1）。

  node scripts/release-notes.mjs body --version <v> --sha <sha> --template <file>
       [--output <file>] [--owner <owner>]
      用模板组装 GitHub Release 正文（--output 省略时打印到终端）。

生成选项：
  --from <tag>       基准 tag（默认 git describe 最近的 v* tag）
  --date <YYYY-MM-DD> 条目日期（默认今天，本地时区）
  --write            写入 CHANGELOG.md（默认仅打印）
  --force            已存在同版本条目时覆盖它
  --commit           写入后提交 CHANGELOG.md（chore(release): <version>）
  --tag              提交后创建附注 tag v<version>
  --push             提交、打 tag 并推送分支与 tag
`

function cmdGenerate(versionArg, args) {
  const { options, positional } = parseArgs(args)
  if (options.help || options.h) {
    console.log(HELP)
    return
  }
  if (positional.length > 0) {
    throw new Error(`多余的参数：${positional.join(" ")}`)
  }
  const version = normalizeVersion(versionArg)
  const date = options.date ?? localDate()
  if (!/^\d{4}-\d{2}-\d{2}$/.test(date)) throw new Error(`--date 格式应为 YYYY-MM-DD：${date}`)
  const fromTag = options.from || latestTag()
  if (fromTag && !tryGit(["rev-parse", "--verify", `refs/tags/${fromTag}`])) {
    throw new Error(`找不到基准 tag：${fromTag}`)
  }
  const commits = collectCommits(fromTag)
  if (commits.length === 0 && !fromTag) {
    throw new Error("没有任何可写入修改说明的提交")
  }
  const sectionMarkdown = renderSection(version, date, commits)

  const root = repoRoot()
  const changelogPath = path.join(root, "CHANGELOG.md")
  const push = Boolean(options.push)
  const tag = Boolean(options.tag) || push
  const commit = Boolean(options.commit) || tag
  const write = Boolean(options.write) || commit

  if (!write) {
    console.log(sectionMarkdown)
    return
  }
  if (!fs.existsSync(changelogPath)) throw new Error(`找不到 ${changelogPath}`)
  const before = fs.readFileSync(changelogPath, "utf8")
  const { text: after, replaced } = upsertSection(before, version, sectionMarkdown, {
    force: Boolean(options.force),
  })
  fs.writeFileSync(changelogPath, after)
  console.error(
    `${replaced ? "已替换" : "已写入"} CHANGELOG.md 的 ${version} 条目（基准 ${fromTag ?? "首个提交"}，${commits.length} 条提交）`,
  )
  console.log(sectionMarkdown)

  if (commit) {
    if (after === before) {
      console.error("CHANGELOG.md 内容未变化，跳过提交")
    } else {
      git(["add", "--", "CHANGELOG.md"])
      git(["commit", "-m", `chore(release): ${version}`, "--", "CHANGELOG.md"])
      console.error(`已提交：chore(release): ${version}`)
    }
  }
  if (tag) {
    const tagName = `v${version}`
    if (tryGit(["rev-parse", "-q", "--verify", `refs/tags/${tagName}`])) {
      throw new Error(`tag ${tagName} 已存在`)
    }
    git(["tag", "-a", tagName, "-m", version])
    console.error(`已创建 tag：${tagName}`)
  }
  if (push) {
    git(["push", "origin", "HEAD"], { stdio: "inherit" })
    git(["push", "origin", `refs/tags/v${version}`], { stdio: "inherit" })
    console.error(`已推送分支与 tag v${version}`)
  }
}

function cmdExtract(args) {
  const { options, positional } = parseArgs(args)
  if (options.help || options.h) {
    console.log(HELP)
    return
  }
  const versionArg = positional[0]
  if (!versionArg) throw new Error("缺少版本号：release-notes.mjs extract <version>")
  const version = normalizeVersion(versionArg)
  const changelogPath = path.join(repoRoot(), "CHANGELOG.md")
  if (!fs.existsSync(changelogPath)) throw new Error(`找不到 ${changelogPath}`)
  const changelog = fs.readFileSync(changelogPath, "utf8")
  const body = extractSectionBody(changelog, version, { withHeading: Boolean(options["with-heading"]) })
  if (body === null) {
    throw new Error(`CHANGELOG.md 中没有 ${version} 的条目`)
  }
  console.log(body)
}

function cmdBody(args) {
  const { options } = parseArgs(args)
  if (options.help || options.h) {
    console.log(HELP)
    return
  }
  const version = normalizeVersion(options.version)
  const templatePath = options.template
  if (!templatePath) throw new Error("body 模式需要 --template <file>")
  const root = repoRoot()
  const template = fs.readFileSync(path.resolve(root, templatePath), "utf8")
  const changelogPath = path.join(root, "CHANGELOG.md")
  const changelog = fs.existsSync(changelogPath) ? fs.readFileSync(changelogPath, "utf8") : ""
  const body = renderReleaseBody({
    template,
    version,
    shortSha: options.sha || "",
    changelog,
    owner: options.owner || detectOwner(),
  })
  if (options.output) {
    const outPath = path.resolve(root, options.output)
    fs.mkdirSync(path.dirname(outPath), { recursive: true })
    fs.writeFileSync(outPath, body)
  } else {
    console.log(body)
  }
}

function main() {
  const argv = process.argv.slice(2)
  if (argv.length === 0 || argv[0] === "-h" || argv[0] === "--help") {
    console.log(HELP)
    return
  }
  const [first, ...rest] = argv
  if (first === "extract") {
    cmdExtract(rest)
    return
  }
  if (first === "body") {
    cmdBody(rest)
    return
  }
  cmdGenerate(first, rest)
}

const isMain = process.argv[1] && path.resolve(process.argv[1]) === fileURLToPath(import.meta.url)
if (isMain) {
  try {
    main()
  } catch (error) {
    console.error(`错误：${error?.message ?? error}`)
    process.exitCode = 1
  }
}

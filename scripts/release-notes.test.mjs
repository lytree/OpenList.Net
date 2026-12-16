import assert from "node:assert/strict"
import { describe, it } from "node:test"
import {
  extractBodyPoints,
  extractSectionBody,
  normalizeVersion,
  parseCommit,
  parseGitLog,
  renderReleaseBody,
  renderSection,
  upsertSection,
} from "./release-notes.mjs"

describe("normalizeVersion", () => {
  it("接受 x.y.z / 带 v 前缀 / 预发布版本，拒绝非法输入", () => {
    assert.equal(normalizeVersion("0.6.4"), "0.6.4")
    assert.equal(normalizeVersion("v0.6.5-beta.1"), "0.6.5-beta.1")
    assert.throws(() => normalizeVersion("next"))
    assert.throws(() => normalizeVersion(""))
  })
})

describe("parseCommit", () => {
  it("feat / fix / refactor 按分组归类并保留 scope 与正文要点", () => {
    const feat = parseCommit("a", "feat(playback): 接入统一播放决策", "- 第一条\n- 第二条")
    assert.equal(feat.group, "新增")
    assert.equal(feat.scope, "playback")
    assert.equal(feat.title, "接入统一播放决策")
    assert.deepEqual(feat.points, ["第一条", "第二条"])

    assert.equal(parseCommit("b", "fix: 修复播放失败", "").group, "修复")
    assert.equal(parseCommit("c", "refactor(files): 迁移播放列表", "").group, "变更")
    assert.equal(parseCommit("d", "perf: 提升扫描速度", "").group, "变更")
  })

  it("docs / chore / style 等工程维护提交不进说明，release 提交也排除", () => {
    assert.equal(parseCommit("a", "docs: 更新 README", ""), null)
    assert.equal(parseCommit("a", "chore(release): 0.6.3", ""), null)
    assert.equal(parseCommit("a", "chore: bump deps", ""), null)
    assert.equal(parseCommit("a", "test: 补单测", ""), null)
  })

  it("感叹号或 BREAKING CHANGE 归入破坏性变更", () => {
    assert.equal(parseCommit("a", "feat(api)!: 改接口", "").group, "破坏性变更")
    const commit = parseCommit("b", "fix: 调整默认值", "BREAKING CHANGE: 配置项改名")
    assert.equal(commit.group, "破坏性变更")
  })

  it("非 Conventional Commits 提交归入变更，不丢弃", () => {
    const commit = parseCommit("a", "Update deployment notes", "")
    assert.equal(commit.group, "变更")
    assert.equal(commit.title, "Update deployment notes")
  })
})

describe("extractBodyPoints", () => {
  it("列表项逐条保留，散行按段落合并，跳过署名行", () => {
    const points = extractBodyPoints(
      "第一段第一行\n第一段第二行\n\n- 要点一\n- 要点二\n\nCo-authored-by: someone\n",
    )
    assert.deepEqual(points, ["第一段第一行 第一段第二行", "要点一", "要点二"])
  })
})

describe("parseGitLog / renderSection", () => {
  const log = [
    "h1\x1ffeat(playback): 接入统一播放决策\x1f- 细节一\n- 细节二\x1e",
    "h2\x1fdocs: 更新文档\x1f\x1e",
    "h3\x1ffix(player): 修复首次播放不起播\x1f\x1e",
  ].join("")

  it("只保留可见改动并按固定分组顺序输出", () => {
    const commits = parseGitLog(log)
    assert.equal(commits.length, 2)
    const section = renderSection("0.6.4", "2026-12-16", commits)
    assert.match(section, /^## \[0\.6\.4\] - 2026-12-16/)
    assert.match(section, /### 新增\n\n- \*\*playback\*\*：接入统一播放决策\n  - 细节一\n  - 细节二/)
    assert.match(section, /### 修复\n\n- \*\*player\*\*：修复首次播放不起播/)
    assert.ok(section.indexOf("### 新增") < section.indexOf("### 修复"))
  })

  it("全部被过滤时给出兜底说明", () => {
    const section = renderSection("0.6.4", "2026-12-16", [])
    assert.match(section, /### 变更\n\n- 内部维护与文档更新。/)
  })
})

describe("upsertSection / extractSectionBody", () => {
  const changelog = `# 更新日志\n\n说明。\n\n## [0.6.3] - 2026-12-16\n\n### 变更\n\n- 旧条目\n\n## [0.6.2] - 2026-12-15\n\n### 新增\n\n- 更旧条目\n`

  it("新版本插在第一个版本条目之前，保留原有内容", () => {
    const { text, replaced } = upsertSection(changelog, "0.6.4", "## [0.6.4] - 2026-12-17\n\n### 新增\n\n- 新条目")
    assert.equal(replaced, false)
    assert.ok(text.indexOf("## [0.6.4]") < text.indexOf("## [0.6.3]"))
    assert.match(text, /- 新条目\n\n## \[0\.6\.3\]/)
    assert.ok(text.includes("## [0.6.2] - 2026-12-15"))
  })

  it("同版本条目默认拒绝覆盖，--force 原位替换", () => {
    assert.throws(() => upsertSection(changelog, "0.6.3", "## [0.6.3] - 2026-12-16\n\n- 覆盖"))
    const { text, replaced } = upsertSection(
      changelog,
      "0.6.3",
      "## [0.6.3] - 2026-12-16\n\n### 修复\n\n- 覆盖条目",
      { force: true },
    )
    assert.equal(replaced, true)
    assert.ok(text.includes("- 覆盖条目"))
    assert.ok(!text.includes("- 旧条目"))
    assert.ok(text.indexOf("## [0.6.3]") < text.indexOf("## [0.6.2]"))
  })

  it("按版本号精确抽取正文，不把 0.6.1 与 0.6.1-beta.1 混淆", () => {
    const multi = `${changelog}\n## [0.6.1-beta.1] - 2026-12-01\n\n- beta\n`
    assert.equal(extractSectionBody(multi, "0.6.3"), "### 变更\n\n- 旧条目")
    assert.equal(extractSectionBody(multi, "0.6.1-beta.1"), "- beta")
    assert.equal(extractSectionBody(multi, "9.9.9"), null)
  })
})

describe("renderReleaseBody", () => {
  const template = "## Version\n`{{VERSION}}` (sha `{{SHORT_SHA}}`)\n\n{{RELEASE_NOTES}}\n\n## Docker\n`ghcr.io/{{OWNER}}/openlist-net:{{VERSION}}`"
  const changelog = "# 更新日志\n\n## [0.6.3] - 2026-12-16\n\n### 变更\n\n- 条目\n"

  it("注入版本、提交号、修改说明与 owner", () => {
    const body = renderReleaseBody({
      template,
      version: "0.6.3",
      shortSha: "abc1234",
      changelog,
      owner: "lytree",
    })
    assert.match(body, /`0\.6\.3` \(sha `abc1234`\)/)
    assert.match(body, /## 修改说明\n\n### 变更\n\n- 条目/)
    assert.match(body, /ghcr\.io\/lytree\/openlist-net:0\.6\.3/)
  })

  it("CHANGELOG 缺条目时给出显式占位提示", () => {
    const body = renderReleaseBody({ template, version: "0.6.4", shortSha: "abc", changelog, owner: "o" })
    assert.match(body, /未在 CHANGELOG\.md 中找到 0\.6\.4 的版本条目/)
  })
})

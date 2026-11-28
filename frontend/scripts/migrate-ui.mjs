#!/usr/bin/env node
/**
 * 自研组件库迁移工具：把 Element Plus 的某个组件批量换成 src/ui 下的同名实现。
 *
 *   node scripts/migrate-ui.mjs ElAlert ElCard          # 只处理指定组件
 *   node scripts/migrate-ui.mjs --all                   # 处理全部已登记的组件
 *   node scripts/migrate-ui.mjs ElTag --dry             # 只报告，不写盘
 *
 * 做三件事：
 *   1. 从 `import { … } from "element-plus"` 里摘掉目标组件；
 *   2. 补一条 `import { … } from "~/ui"`；
 *   3. 把 JSX 里的 <ElXxx> 与标识符 ElXxx 改成 UiXxx。
 *
 * 只做「一对一改名」这种机械替换。凡是需要改 props 语义、结构、事件的，
 * 脚本不碰 —— 那些必须人工处理，替换后跑 typecheck 会暴露出来。
 */
import fs from "node:fs"
import path from "node:path"

const ROOT = path.resolve(import.meta.dirname, "..")
const SRC = path.join(ROOT, "src")

/** EP 组件名 → 自研组件名。新增批次时往这里加。 */
const COMPONENT_MAP = {
  ElAlert: "UiAlert",
  ElCard: "UiCard",
  ElEmpty: "UiEmpty",
  ElSkeleton: "UiSkeleton",
  ElSkeletonItem: "UiSkeleton",
  ElSpace: "UiSpace",
  ElIcon: "UiIcon",
  ElTag: "UiTag",
  // 浮层三件套：结构与 props 与 EP 一一对应（触发器 slot + dropdown slot + command 事件），
  // 所以可以整批机械替换；视觉换成 shadcn 的菜单/提示条。
  ElTooltip: "UiTooltip",
  ElDropdown: "UiDropdown",
  ElDropdownMenu: "UiDropdownMenu",
  ElDropdownItem: "UiDropdownItem",
  // 勾选与面包屑：props 与 EP 同名（modelValue / change / separator），
  // 只是根元素从 label 变成 button、从 div 变成 nav>ol>li，可整批机械替换。
  ElCheckbox: "UiCheckbox",
  ElBreadcrumb: "UiBreadcrumb",
  ElBreadcrumbItem: "UiBreadcrumbItem",
  // ElInput / ElSelect / ElForm* 故意**不登记**：它们在表单里的用法（ElFormItem 的校验
  // 注入、append/prepend 插槽、filterable/remote）需要人工逐处核对，机械改名会静默丢功能。
  // 需要迁移时按文件手工换，例如 src/pages/home/index.tsx 的工具栏与密码框。
  // ElSelect 已经全部换完（全项目 0 处），但迁移时得按所在行把 `size="small"` 改成
  // `size="xs"`（24px，与尚未迁移的 EP small 控件同高）—— 这一步脚本判不出来，所以不登记。
  // ElForm / ElFormItem 同理：ElFormItem 的插槽是 `v-slots={{ default: … }}` 对象写法，
  // 换成 <UiFormField> 的正经子节点才能被 JSX 正确识别，机械改名会把内容吞掉。
}

const args = process.argv.slice(2)
const dry = args.includes("--dry")
const all = args.includes("--all")
const requested = args.filter((a) => !a.startsWith("--"))

if (!all && requested.length === 0) {
  console.error("用法: node scripts/migrate-ui.mjs <ElXxx ...> | --all [--dry]")
  process.exit(1)
}

const targets = all ? Object.keys(COMPONENT_MAP) : requested

for (const name of targets) {
  if (!COMPONENT_MAP[name]) {
    console.error(`未登记组件: ${name}（先加到 COMPONENT_MAP）`)
    process.exit(1)
  }
}

/** 递归收集需要处理的源文件。src/ui 自身跳过。 */
function collectFiles(dir, out = []) {
  for (const entry of fs.readdirSync(dir, { withFileTypes: true })) {
    const full = path.join(dir, entry.name)

    if (entry.isDirectory()) {
      if (entry.name === "ui" && path.dirname(full) === SRC) continue
      collectFiles(full, out)
      continue
    }

    if (/\.(tsx|ts)$/.test(entry.name)) out.push(full)
  }

  return out
}

/** 解析 `import { a, b as c } from "x"` 里的 specifier 列表。 */
function parseSpecifiers(raw) {
  return raw
    .split(",")
    .map((s) => s.trim())
    .filter(Boolean)
}

const ICON_RIGHT = { from: 'class="el-icon--right"', to: 'class="ui-icon--right"' }

let changedFiles = 0
const report = []

for (const file of collectFiles(SRC)) {
  const original = fs.readFileSync(file, "utf8")
  let text = original
  const picked = [] // 本文件实际要引入的 Ui 组件名
  let insertAt = -1

  const importRe = /import\s*\{([^}]*)\}\s*from\s*(["'])element-plus\2/g
  const matches = [...text.matchAll(importRe)]

  for (const match of matches.reverse()) {
    const specifiers = parseSpecifiers(match[1])
    const keep = []
    const take = []

    for (const spec of specifiers) {
      const bare = spec.split(/\s+as\s+/)[0].trim()

      if (targets.includes(bare)) {
        take.push(spec)
        picked.push(COMPONENT_MAP[bare])
      } else {
        keep.push(spec)
      }
    }

    if (take.length === 0) continue

    const start = match.index
    const end = start + match[0].length
    const replacement =
      keep.length > 0 ? `import { ${keep.join(", ")} } from "element-plus"` : ""

    text = text.slice(0, start) + replacement + text.slice(end)
    insertAt = start + replacement.length
  }

  if (picked.length === 0) continue

  // 1) 补 / 合并 ~/ui 的 import
  const uniquePicked = [...new Set(picked)].sort((a, b) => a.localeCompare(b))
  const uiImportRe = /import\s*\{([^}]*)\}\s*from\s*(["'])~\/ui\2/

  if (uiImportRe.test(text)) {
    text = text.replace(uiImportRe, (_m, raw) => {
      const merged = [...new Set([...parseSpecifiers(raw), ...uniquePicked])].sort((a, b) =>
        a.localeCompare(b),
      )
      return `import { ${merged.join(", ")} } from "~/ui"`
    })
  } else {
    const line = `\nimport { ${uniquePicked.join(", ")} } from "~/ui"`
    const at = insertAt >= 0 ? insertAt : 0
    text = text.slice(0, at) + line + text.slice(at)
  }

  // 2) 标识符改名（含 JSX 标签）
  for (const [from, to] of Object.entries(COMPONENT_MAP)) {
    if (!targets.includes(from)) continue
    text = text.replace(new RegExp(`\\b${from}\\b`, "g"), to)
  }

  // 3) EP 的 el-icon--right 类名没有等价物，换成自研的修饰类
  text = text.split(ICON_RIGHT.from).join(ICON_RIGHT.to)

  if (text === original) continue

  changedFiles += 1
  report.push(`${path.relative(ROOT, file)}  ← ${uniquePicked.join(", ")}`)

  if (!dry) fs.writeFileSync(file, text, "utf8")
}

console.log(dry ? "[dry] 未写盘" : "已写入")
console.log(`文件数: ${changedFiles}`)
for (const line of report) console.log("  " + line)

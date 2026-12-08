#!/usr/bin/env bash
#
# 版本号的唯一来源。CI（.github/actions/resolve-version）与本地
# （bash .github/scripts/resolve-version.sh）都跑这一个脚本。
#
# 规则只有两条：
#
#   1. tag 构建 —— tag 就是版本。refs/tags/v1.2.3 -> 1.2.3
#      HEAD 正好落在某个 v* tag 上时同样按 tag 算（本地打完 tag 立刻构建的场景）。
#   2. 其它构建（分支 / PR）—— 最近 tag 的版本 + "-edge.<shortsha>"，
#      一个 tag 都没有时退到 0.0.0-edge.<shortsha>。
#
# 为什么不用 GitVersion：预发布序号会随提交数自增（beta.2 之后 11 个提交就算
# 成 beta.13），于是每次发布都会跳过一批序号，且 tag 号与计算结果永远对不上。
# 现在版本号只由 tag 决定，tag 之外一律带 -edge.<sha>，一眼能看出「这是某次
# 提交的临时构建」而不是某个正式版本。
#
# 输出：KEY=VALUE，可直接追加到 $GITHUB_OUTPUT。人类可读的摘要走 stderr。

set -euo pipefail

cd "$(git rev-parse --show-toplevel)"

ref="${GITHUB_REF:-}"
sha="$(git rev-parse HEAD)"
short_sha="${sha:0:7}"
commit_date="$(git log -1 --format=%cI)"

# --- 1. 取版本基准：tag 本身，或最近 tag 的版本号 -------------------------
# --match 'v*' 是必要的：仓库里可能有非发布用的 tag，不加限定会挑错。
tag=""
if [[ "$ref" == refs/tags/v* ]]; then
  tag="${ref#refs/tags/}"
else
  tag="$(git describe --tags --exact-match --match 'v*' 2>/dev/null || true)"
fi

if [[ -n "$tag" ]]; then
  semver="${tag#v}"
  kind="tag"
else
  base="$(git describe --tags --abbrev=0 --match 'v*' 2>/dev/null || true)"
  base="${base#v}"
  # 浅克隆里可能一个 tag 都取不到，此时仍要给出一个合法的 SemVer。
  [[ -n "$base" ]] || base="0.0.0"
  semver="${base}-edge.${short_sha}"
  kind="edge"
fi

# --- 2. 派生字段 ---------------------------------------------------------
# MAJOR.MINOR.PATCH 只取 SemVer 的核三段，忽略预发布与 build metadata。
core="${semver%%-*}"
core="${core%%+*}"
IFS='.' read -r major minor patch <<<"$core"
major="${major:-0}"
minor="${minor:-0}"
patch="${patch:-0}"

assembly_ver="${major}.${minor}.${patch}.0"
file_ver="$assembly_ver"
info_ver="${semver}+Sha.${sha}"
major_minor="${major}.${minor}"

# --- 3. 输出 -------------------------------------------------------------
# stdout 只有 KEY=VALUE（调用方直接追加到 $GITHUB_OUTPUT），摘要走 stderr。
cat <<EOF
semver=${semver}
fullSemVer=${semver}
assemblyVer=${assembly_ver}
fileVer=${file_ver}
infoVer=${info_ver}
sha=${sha}
shortSha=${short_sha}
majorMinor=${major_minor}
commitDate=${commit_date}
kind=${kind}
EOF

{
  echo "resolved ${kind} version: ${semver}"
  echo "  assembly=${assembly_ver} info=${info_ver}"
  echo "  sha=${short_sha} date=${commit_date}"
} >&2

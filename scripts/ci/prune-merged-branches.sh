#!/usr/bin/env bash
# 列出已進 main、可以刪除的遠端分支，一行一個（不含遠端名稱）；實際刪除由 .github/workflows/prune-branches.yml 做。
# 用法：bash scripts/ci/prune-merged-branches.sh [遠端，預設 origin]　離線測試：bash scripts/ci/prune-merged-branches.test.sh
#
# 判斷（與 formwright-ship 第 5 節、.plugharbor/unattended.md 收尾清理一致）：
# 1. 分支是 <遠端>/main 的祖先 → 可刪。
# 2. 同一組分支（X、X-r2、X-r3…，rebase 後改名重推）有任一條符合 1 → 同組其他分支也可刪，
#    但它每個不在 main 的 commit 都要在 main 找得到 patch 相同或主旨相同的版本；有一個找不到就保留。
# 3. 不在同一組、但每個 commit 都在 main 找得到 patch 相同的版本（用別的分支名合併）→ 可刪。
# 其餘分支一律不動。
set -euo pipefail
remote=${1:-origin}
main="$remote/main"
git rev-parse --verify -q "$main" >/dev/null || { echo "找不到 ${main}，先 fetch" >&2; exit 2; }

family() { printf '%s\n' "$1" | sed -E 's/-r[0-9]+$//'; }

branches=$(git for-each-ref --format='%(refname:strip=3)' "refs/remotes/$remote/" | grep -v -x -e HEAD -e main || true)
[ -n "$branches" ] || exit 0

merged_families=""
pending=""
while IFS= read -r b; do
  if git merge-base --is-ancestor "$remote/$b" "$main"; then
    printf '%s\n' "$b"
    merged_families+="$(family "$b")"$'\n'
  else
    pending+="$b"$'\n'
  fi
done <<< "$branches"

while IFS= read -r b; do
  [ -n "$b" ] || continue
  unpicked=$(git cherry "$main" "$remote/$b" | sed -n 's/^+ //p')
  [ -z "$unpicked" ] && { printf '%s\n' "$b"; continue; }
  printf '%s' "$merged_families" | grep -qxF -- "$(family "$b")" || continue
  base=$(git merge-base "$remote/$b" "$main")
  subjects=$(git log --format=%s "$base..$main")
  missing=0
  while IFS= read -r sha; do
    [ -n "$sha" ] || continue
    printf '%s\n' "$subjects" | grep -qxF -- "$(git log -1 --format=%s "$sha")" || { missing=1; break; }
  done <<< "$unpicked"
  [ "$missing" = 0 ] && printf '%s\n' "$b"
done <<< "$pending"

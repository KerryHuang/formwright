#!/usr/bin/env bash
# prune-merged-branches.sh 的離線測試：bash scripts/ci/prune-merged-branches.test.sh（不連 GitHub）
set -eu
here=$(cd "$(dirname "$0")" && pwd)
tmp=$(mktemp -d); trap 'rm -rf "$tmp"' EXIT
cd "$tmp" && git init -q -b main && git config user.email t@example.invalid && git config user.name t
git config commit.gpgsign false
c() { echo "$1" >> f.txt && git add f.txt && git commit -qm "$1"; } # 每次加一行、主旨即內容
fail=0

# 沒有 origin/main → exit 2，不印任何分支
c base
got=0; bash "$here/prune-merged-branches.sh" >/dev/null 2>&1 || got=$?
[ "$got" = 2 ] && echo "ok   找不到 origin/main 時 exit 2" || { echo "FAIL 找不到 origin/main 應 exit 2（實得 ${got}）"; fail=1; }

remote() { git update-ref "refs/remotes/origin/$1" "$2"; } # 模擬遠端分支
base=$(git rev-parse HEAD)

# a：fast-forward 進 main
git switch -qc a && c a1 && remote feature/a HEAD
# b：推過遠端後 rebase 改名 b-r2，b-r2 進 main；舊的 b 主旨相同但 patch 不同
git switch -q main && git switch -qc b "$base" && echo x > g.txt && git add g.txt && git commit -qm b1 && remote feature/b HEAD
# c：還在做，整組都沒進 main
git switch -qc c "$base" && c c1 && remote feature/c HEAD
# d：d-r2 進 main，但舊的 d 多一個 main 沒有的 commit → 保留
git switch -qc d "$base" && c d1 && c d-extra && remote feature/d HEAD
# e：e 進 main 後又在 e-r2 做新東西 → e-r2 保留
git switch -q main && git merge -q --ff-only a
git switch -qc b-r2 && echo y > g.txt && git add g.txt && git commit -qm b1 && remote feature/b-r2 HEAD
git switch -qc d-r2 && c d1 && remote feature/d-r2 HEAD
git switch -qc e && c e1 && remote fix/e HEAD
git switch -q main && git merge -q --ff-only e
git switch -qc e-r2 && c e2 && remote fix/e-r2 HEAD
# g：用別的分支名合併（cherry-pick 進 main），patch 相同、不同組
git switch -qc g "$base" && echo g > h.txt && git add h.txt && git commit -qm g1 && remote chore/g HEAD
git switch -q main && git cherry-pick g >/dev/null
remote main HEAD
git symbolic-ref refs/remotes/origin/HEAD refs/remotes/origin/main

out=$(bash "$here/prune-merged-branches.sh" | sort)
want=$(printf '%s\n' chore/g feature/a feature/b feature/b-r2 feature/d-r2 fix/e | sort)
if [ "$out" = "$want" ]; then echo "ok   只列已進 main、同組舊版本、patch 已在 main 的分支"; else
  echo "FAIL 清單不符"; echo "  期望：$(echo $want)"; echo "  實得：$(echo $out)"; fail=1; fi
for keep in feature/c feature/d fix/e-r2 main HEAD; do
  printf '%s\n' "$out" | grep -qxF "$keep" && { echo "FAIL 不該刪 $keep"; fail=1; } || echo "ok   保留 $keep"
done
exit $fail

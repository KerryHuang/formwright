#!/usr/bin/env bash
# nightly-commits.sh 的離線測試：bash scripts/ci/nightly-commits.test.sh（不連 GitHub，用拋棄式 repo）
set -u
here=$(cd "$(dirname "$0")" && pwd)
tmp=$(mktemp -d); trap 'rm -rf "$tmp"' EXIT
mkdir -p "$tmp/bin" "$tmp/repo"; export tmp
printf '#!/bin/sh\n[ -n "${FAKE_FAIL:-}" ] && exit 1\nprintf "%%s" "${FAKE_SHA:-}"\n' > "$tmp/bin/gh"; chmod +x "$tmp/bin/gh"
g() { git -C "$tmp/repo" -c user.name=t -c user.email=t@example.invalid -c commit.gpgsign=false "$@"; }
g init -q
for i in 1 2 3; do g commit -q --allow-empty -m "第 $i 個"; done
first=$(g rev-parse HEAD~2); head=$(g rev-parse HEAD)
fail=0
t() { [ "$2" = 0 ] && echo "ok   $1" || { echo "FAIL $1：$out"; fail=1; }; }
run() { out=$(cd "$tmp/repo" && PATH="$tmp/bin:$PATH" bash "$here/nightly-commits.sh" "$1" 2>&1); code=$?; }
FAKE_SHA=$first run "$head"
[ $code = 0 ] && [ "$(printf '%s\n' "$out" | grep -c '第 [23] 個')" = 2 ] && ! printf '%s' "$out" | grep -q '第 1 個'; t "只列上次通過之後的 commit" $?
FAKE_SHA=$head run "$head"
[ $code = 0 ] && [ -z "$out" ]; t "同一個 commit 通過過：空清單" $?
FAKE_SHA= run "$head"; [ $code = 1 ]; t "沒有通過的紀錄：exit 1" $?
FAKE_FAIL=1 run "$head"; [ $code = 1 ]; t "gh 失敗：exit 1" $?
FAKE_SHA=0000000000000000000000000000000000000001 run "$head"; [ $code = 1 ]; t "上次通過的 commit 不在 repo：exit 1" $?
exit $fail

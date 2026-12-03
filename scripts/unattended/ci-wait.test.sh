#!/usr/bin/env bash
# ci-wait.sh --can-reuse 的離線測試：bash scripts/unattended/ci-wait.test.sh（不連 GitHub）
set -eu
here=$(cd "$(dirname "$0")" && pwd)
tmp=$(mktemp -d); trap 'rm -rf "$tmp"' EXIT
cd "$tmp" && git init -q -b main && git config user.email t@example.invalid && git config user.name t
mkdir -p backend docs && echo a > backend/a.cs && echo d > docs/x.md && git add backend docs && git commit -qm base
green=$(git rev-parse HEAD)
fail=0
check() { # 期望（0 可沿用／1 要重跑） 說明
  if bash "$here/ci-wait.sh" --can-reuse "$green" HEAD >/dev/null; then got=0; else got=1; fi
  [ "$got" = "$1" ] && echo "ok   $2" || { echo "FAIL $2（期望 ${1}、實得 ${got}）"; fail=1; }
}
check 0 "同一個 commit"
echo d2 > docs/x.md && git commit -qam "只改文件"
check 0 "只差文件就沿用"
echo b > backend/a.cs && git commit -qam "改後端"
check 1 "程式碼範圍有變就重跑"
green=$(git rev-parse HEAD)
mkdir -p e2e && echo t > e2e/a.spec.ts && git add e2e && git commit -qm "改 e2e"
check 1 "只改 e2e 測試也重跑"

# #210：查 run 時 gh 出錯，timeout 訊息要帶出 gh 的錯誤，分得出「gh 出錯」與「真的沒有 run」
mkdir -p "$tmp/bin"
printf '#!/bin/sh\necho "HTTP 502: fake gh failure" >&2\nexit 1\n' > "$tmp/bin/gh"; chmod +x "$tmp/bin/gh"
out=$(PATH="$tmp/bin:$PATH" CI_WAIT_TRIES=2 CI_WAIT_SLEEP=0 bash "$here/ci-wait.sh" HEAD 2>&1) && got=0 || got=1
case "$out" in
  *"HTTP 502: fake gh failure"*) [ "$got" = 1 ] && echo "ok   gh 出錯時 timeout 訊息帶出錯誤" || { echo "FAIL gh 出錯時應 exit 1"; fail=1; } ;;
  *) echo "FAIL gh 出錯時 timeout 訊息沒帶出錯誤：$out"; fail=1 ;;
esac
printf '#!/bin/sh\nexit 0\n' > "$tmp/bin/gh"
out=$(PATH="$tmp/bin:$PATH" CI_WAIT_TRIES=2 CI_WAIT_SLEEP=0 bash "$here/ci-wait.sh" HEAD 2>&1) || true
case "$out" in
  *"找不到"*) case "$out" in *"gh 錯誤"*) echo "FAIL 沒有 run 時不該報 gh 錯誤"; fail=1 ;; *) echo "ok   真的沒有 run 時照舊報找不到" ;; esac ;;
  *) echo "FAIL 沒有 run 時應報找不到：$out"; fail=1 ;;
esac
exit $fail

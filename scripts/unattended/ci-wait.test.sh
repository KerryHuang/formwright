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

# 之後的案例都要 HEAD 已推上遠端：直接寫 refs/remotes/origin/main 模擬「推上去了」（#247）
pushed() { git update-ref refs/remotes/origin/main HEAD; }
pushed
mkdir -p "$tmp/bin"
fakegh() { printf '#!/bin/sh\necho "$*" >> "%s/gh.log"\n%s\n' "$tmp" "$1" > "$tmp/bin/gh"; chmod +x "$tmp/bin/gh"; : > "$tmp/gh.log"; }
# 帶 10 秒牆鐘上限跑（macOS 沒有 timeout）：卡住會被砍，exit 142
run() { PATH="$tmp/bin:$PATH" perl -e 'alarm 10; exec @ARGV' bash "$here/ci-wait.sh" "$@" 2>&1; }
expect() { # 說明 期望exit 輸出須含 實得exit 輸出
  if [ "$4" = "$2" ] && case "$5" in *"$3"*) true ;; *) false ;; esac; then echo "ok   $1"
  else echo "FAIL $1（期望 exit $2 含「$3」；實得 exit $4：$5）"; fail=1; fi
}
fakegh 'exit 0'
# #247-1：舊 worktree／打錯的旗標與不是 commit 的 sha，開頭就報錯，不進輪詢
out=$(CI_WAIT_TRIES=2 CI_WAIT_SLEEP=0 run --bogus "$green" HEAD) && got=0 || got=$?
expect "不認得的旗標立刻 exit 2" 2 "不認得的旗標" "$got" "$out"
out=$(CI_WAIT_TRIES=2 CI_WAIT_SLEEP=0 run no-such-ref) && got=0 || got=$?
expect "sha 不是合法 commit 立刻 exit 2" 2 "不是合法的 commit" "$got" "$out"
out=$(CI_WAIT_TRIES=2 CI_WAIT_SLEEP=0 run --reuse "$green" no-such-ref) && got=0 || got=$?
expect "--reuse 的 sha 不合法也立刻 exit 2" 2 "不是合法的 commit" "$got" "$out"
# #247-2：sha 沒推上遠端，不進輪詢（gh 一次都不該被叫）
git commit -q --allow-empty -m unpushed; unpushed=$(git rev-parse HEAD)
fakegh 'echo 123'
out=$(CI_WAIT_TRIES=60 CI_WAIT_SLEEP=5 run HEAD) && got=0 || got=$?
expect "sha 沒推上遠端立刻 exit 1" 1 "還沒推到遠端" "$got" "$out"
[ ! -s "$tmp/gh.log" ] && echo "ok   沒推上遠端時沒呼叫 gh" || { echo "FAIL 沒推上遠端時不該呼叫 gh"; fail=1; }
pushed
# #247-3：run 已找到，但 gh run view 一直失敗／run 一直不結束，不能無限 sleep
fakegh 'case "$*" in "run list"*) echo 123 ;; *) echo "gh: fake view failure" >&2; exit 1 ;; esac'
out=$(CI_WAIT_POLL=0 CI_WAIT_VIEW_FAILS=3 run HEAD) && got=0 || got=$?
expect "gh run view 連續失敗就報錯 exit 1" 1 "fake view failure" "$got" "$out"
fakegh 'case "$*" in "run list"*) echo 123 ;; *) echo "in_progress 0" ;; esac'
out=$(CI_WAIT_POLL=1 CI_WAIT_MAX_SECS=2 run HEAD) && got=0 || got=$?
expect "run 一直不結束，超過總時間上限 exit 1" 1 "timeout" "$got" "$out"
# #247-4：已推上但 gh 回空，訊息要說 workflow 還沒被觸發
fakegh 'exit 0'
out=$(CI_WAIT_TRIES=2 CI_WAIT_SLEEP=0 run HEAD) && got=0 || got=$?
expect "已推上但沒有 run，說明 workflow 還沒被觸發" 1 "還沒被觸發" "$got" "$out"

# #210：查 run 時 gh 出錯，timeout 訊息要帶出 gh 的錯誤，分得出「gh 出錯」與「真的沒有 run」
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

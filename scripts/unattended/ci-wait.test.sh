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
  bash "$here/ci-wait.sh" --can-reuse "$green" HEAD >/dev/null && got=0 || got=$? # 保留實際 exit code：0／1 以外算 FAIL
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
export tmp
# 假 gh：記錄每次呼叫；gh api（查 sha 是否已推）由環境變數 FAKE_API_ERR 決定成敗
fakegh() {
  printf '#!/bin/sh\necho "$*" >> "%s/gh.log"\nif [ "$1" = api ]; then [ -n "${FAKE_API_ERR:-}" ] && { echo "$FAKE_API_ERR" >&2; exit 1; }; exit 0; fi\n%s\n' "$tmp" "$1" > "$tmp/bin/gh"
  chmod +x "$tmp/bin/gh"; : > "$tmp/gh.log"
}
# 正常的 run：run list 回 123；status／gate 結論／失敗 job／job 表由 FAKE_STATUS、FAKE_GATE、FAKE_FAILED 決定
V='case "$*" in
  "run list"*conclusion*) echo "${FAKE_REUSE:-555 success}" ;;
  "run list"*) echo 123 ;;
  *status,jobs*) echo "${FAKE_STATUS:-completed 0}" ;;
  *gate\"*) echo "${FAKE_GATE:-success}" ;;
  *\|\ .name*) [ -n "${FAKE_FAILED:-}" ] && echo "$FAKE_FAILED"; exit 0 ;;
  *) printf "gate\t%s\t1m\n" "${FAKE_GATE:-success}" ;;
esac'
# 帶 10 秒牆鐘上限跑（macOS 沒有 timeout）：卡住會被砍，exit 142
run() { PATH="$tmp/bin:$PATH" perl -e 'alarm 10; exec @ARGV' bash "$here/ci-wait.sh" "$@" 2>&1; }
expect() { # 說明 期望exit 輸出須含 實得exit 輸出
  if [ "$4" = "$2" ] && case "$5" in *"$3"*) true ;; *) false ;; esac; then echo "ok   $1"
  else echo "FAIL $1（期望 exit $2 含「$3」；實得 exit $4：$5）"; fail=1; fi
}
expect_last() { # 說明 期望exit 最後一行 實得exit 輸出：最後一行就是結論，後面不能再有雜訊
  last=$(printf '%s\n' "$5" | tail -n 1)
  if [ "$4" = "$2" ] && [ "$last" = "$3" ]; then echo "ok   $1"
  else echo "FAIL $1（期望 exit $2、最後一行「$3」；實得 exit $4、最後一行「${last}」：$5）"; fail=1; fi
}
calls() { grep -c -- "$1" "$tmp/gh.log" || true; }
fakegh 'exit 0'
# #247-1：舊 worktree／打錯的旗標與不是 commit 的 sha，開頭就報錯，不進輪詢
out=$(CI_WAIT_TRIES=2 CI_WAIT_SLEEP=0 run --bogus "$green" HEAD) && got=0 || got=$?
expect "不認得的旗標立刻 exit 2" 2 "不認得的旗標" "$got" "$out"
out=$(CI_WAIT_TRIES=2 CI_WAIT_SLEEP=0 run no-such-ref) && got=0 || got=$?
expect "sha 不是合法 commit 立刻 exit 2" 2 "不是合法的 commit" "$got" "$out"
out=$(CI_WAIT_TRIES=2 CI_WAIT_SLEEP=0 run --reuse "$green" no-such-ref) && got=0 || got=$?
expect "--reuse 的 sha 不合法也立刻 exit 2" 2 "不是合法的 commit" "$got" "$out"
# #247-2：本機沒有 tracking ref 含這個 sha 時問 GitHub：404／422＝確定沒推，立刻報；其他錯誤不判未推
git commit -q --allow-empty -m unpushed
fakegh "$V"
out=$(FAKE_API_ERR="gh: No commit found for SHA: x (HTTP 422)" CI_WAIT_TRIES=60 CI_WAIT_SLEEP=5 run HEAD) && got=0 || got=$?
expect "GitHub 回 422 查不到 sha：立刻 exit 1" 1 "還沒推到遠端" "$got" "$out"
[ "$(calls 'run list')" = 0 ] && echo "ok   確定沒推時不進輪詢" || { echo "FAIL 確定沒推時不該呼叫 run list"; fail=1; }
out=$(FAKE_API_ERR="gh: Not Found (HTTP 404)" CI_WAIT_TRIES=60 CI_WAIT_SLEEP=5 run HEAD) && got=0 || got=$?
expect "GitHub 回 404：立刻 exit 1" 1 "還沒推到遠端" "$got" "$out"
out=$(run HEAD) && got=0 || got=$?
expect_last "tracking ref 缺但 GitHub 查得到 sha：照常等到 success" 0 success "$got" "$out"
fakegh 'exit 0'
out=$(FAKE_API_ERR="gh: Bad Gateway (HTTP 502)" CI_WAIT_TRIES=2 CI_WAIT_SLEEP=0 run HEAD) && got=0 || got=$?
expect "查 sha 遇 502 不判未推，進輪詢並在 timeout 帶出錯誤" 1 "HTTP 502" "$got" "$out"
[ "$(calls 'run list')" = 2 ] && echo "ok   502 時照常輪詢" || { echo "FAIL 502 時應照常輪詢 2 次"; fail=1; }
pushed
# #247-3：run 已找到，但 gh run view 一直失敗／run 一直不結束，不能無限 sleep
fakegh 'case "$*" in "run list"*) echo 123 ;; *) echo "gh: fake view failure" >&2; exit 1 ;; esac'
out=$(CI_WAIT_POLL=0 CI_WAIT_VIEW_FAILS=3 run HEAD) && got=0 || got=$?
expect "gh run view 連續失敗就報錯 exit 1" 1 "fake view failure" "$got" "$out"
fakegh 'case "$*" in "run list"*) echo 123 ;; *) echo "in_progress 0" ;; esac'
out=$(CI_WAIT_POLL=1 CI_WAIT_MAX_SECS=2 run HEAD) && got=0 || got=$?
expect "run 一直不結束，超過總時間上限 exit 1" 1 "timeout" "$got" "$out"
# 連續失敗要計數、成功後歸零：失敗 2 次→in_progress→失敗 2 次→completed，門檻 3 也不該放棄
fakegh 'case "$*" in *status,jobs*) n=$(cat "$tmp/n" 2>/dev/null || echo 0); n=$((n+1)); echo $n > "$tmp/n"
  case $n in 1|2|4|5) echo "gh: fake flaky" >&2; exit 1 ;; 3) echo "in_progress 0"; exit 0 ;; esac ;; esac
'"$V"
rm -f "$tmp/n"
out=$(CI_WAIT_POLL=0 CI_WAIT_VIEW_FAILS=3 run HEAD) && got=0 || got=$?
expect_last "暫時失敗後恢復，成功後計數歸零" 0 success "$got" "$out"
[ "$(calls status,jobs)" = 6 ] && echo "ok   status 查詢共 6 次" || { echo "FAIL status 應查 6 次，實得 $(calls status,jobs)"; fail=1; }
# 輪詢看到 completed 後，最後查 gate 結論暫時失敗也要重試，不回 unknown
fakegh 'case "$*" in *gate\"*) n=$(cat "$tmp/n" 2>/dev/null || echo 0); n=$((n+1)); echo $n > "$tmp/n"
  [ $n -le 2 ] && { echo "gh: fake flaky" >&2; exit 1; } ;; esac
'"$V"
rm -f "$tmp/n"
out=$(CI_WAIT_POLL=0 CI_WAIT_SLEEP=0 CI_WAIT_VIEW_FAILS=3 run HEAD) && got=0 || got=$?
expect_last "最後查 gate 結論暫時失敗會重試" 0 success "$got" "$out"
# 契約：成功／提早失敗／gate 失敗的 exit code 與最後一行
fakegh "$V"
out=$(run HEAD) && got=0 || got=$?
expect_last "gate success：exit 0、最後一行 success" 0 success "$got" "$out"
out=$(FAKE_STATUS="in_progress 1" FAKE_FAILED=build run HEAD) && got=0 || got=$?
expect_last "任一 job 提早失敗：exit 1、最後一行 failure" 1 failure "$got" "$out"
case "$out" in *"FAILED build"*) echo "ok   提早失敗列出失敗的 job" ;; *) echo "FAIL 提早失敗應列出 FAILED build：$out"; fail=1 ;; esac
out=$(FAKE_GATE=failure run HEAD) && got=0 || got=$?
expect_last "gate 跑完失敗：exit 1、最後一行 failure" 1 failure "$got" "$out"
# --reuse：tree 相同且已綠 run 是 success 就沿用；其餘照常等 CI
: > "$tmp/gh.log"
out=$(run --reuse HEAD~1 HEAD) && got=0 || got=$?
expect_last "--reuse 沿用成功：exit 0、最後一行 success" 0 success "$got" "$out"
[ "$(calls 'run list --workflow gate.yml --commit '"$(git rev-parse HEAD)")" = 0 ] && echo "ok   沿用時不查目標 sha 的 run" || { echo "FAIL 沿用時不該查目標 sha 的 run"; fail=1; }
out=$(FAKE_REUSE="555 failure" CI_WAIT_TRIES=1 run --reuse HEAD~1 HEAD) && got=0 || got=$?
expect "--reuse 已綠 run 不是 success：不沿用，照常等" 0 "不是 success" "$got" "$out"
case "$out" in *"沿用 "*) echo "FAIL 已綠 run 失敗不該沿用：$out"; fail=1 ;; *) echo "ok   已綠 run 失敗時沒有沿用" ;; esac
out=$(CI_WAIT_TRIES=1 run --reuse "$green" HEAD) && got=0 || got=$?
expect "--reuse 程式碼範圍不同：拒絕沿用，照常等並跑完" 0 "程式碼範圍和" "$got" "$out"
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

# 真的 push：fetch refspec 只追 main，功能分支 push 成功也沒有 tracking ref；有 GitHub 可查就不該被誤判未推
git init -q --bare "$tmp/r.git" && git remote add origin "$tmp/r.git" && git config remote.origin.fetch '+refs/heads/main:refs/remotes/origin/main'
git checkout -q -b feature && git commit -q --allow-empty -m feat
if git -c protocol.file.allow=always push -q origin feature 2>"$tmp/push.err"; then
  [ -z "$(git branch -r --contains HEAD)" ] || { echo "FAIL 前提不成立：push 後不該有 tracking ref"; fail=1; }
  fakegh "$V"
  out=$(run HEAD) && got=0 || got=$?
  expect_last "受限 fetch refspec 下 push 成功：不誤判未推" 0 success "$got" "$out"
else
  echo "SKIP 受限 fetch refspec 的真 push（此環境禁 file 協定：$(head -1 "$tmp/push.err")）"
fi
exit $fail

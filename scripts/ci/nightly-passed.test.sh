#!/usr/bin/env bash
# nightly-passed.sh 的離線測試：bash scripts/ci/nightly-passed.test.sh（不連 GitHub）
set -u
here=$(cd "$(dirname "$0")" && pwd)
tmp=$(mktemp -d); trap 'rm -rf "$tmp"' EXIT
mkdir -p "$tmp/bin"; export tmp
printf '#!/bin/sh\necho "$*" >> "$tmp/gh.log"\nprintf "%%s" "$FAKE_OUT"\n[ -n "${FAKE_ERR:-}" ] && { echo "$FAKE_ERR" >&2; exit 1; }\nexit 0\n' > "$tmp/bin/gh"; chmod +x "$tmp/bin/gh"
fail=0; sha=abcdef1234567890
check() { # 說明 期望exit gh輸出 [gh錯誤]
  FAKE_OUT="$3" FAKE_ERR="${4:-}" PATH="$tmp/bin:$PATH" bash "$here/nightly-passed.sh" "$sha" >/dev/null 2>&1; got=$?
  [ "$got" = "$2" ] && echo "ok   $1" || { echo "FAIL $1（期望 $2、實得 $got）"; fail=1; }
}
check "通過" 0 '[{"status":"completed","conclusion":"success"}]'
check "失敗後重跑通過" 0 '[{"status":"completed","conclusion":"failure"},{"status":"completed","conclusion":"success"}]'
check "只有失敗" 1 '[{"status":"completed","conclusion":"failure"}]'
check "這個 sha 沒跑過（no-run）" 1 '[]'
check "還在跑" 1 '[{"status":"in_progress","conclusion":""}]'
check "被取消不算通過" 1 '[{"status":"completed","conclusion":"cancelled"}]'
check "gh 失敗" 3 '' 'HTTP 502'
check "gh 失敗但吐出看似通過的內容" 3 '[{"status":"completed","conclusion":"success"}]' 'HTTP 502'
check "回傳不是 JSON" 3 'oops'
check "回傳空字串" 3 ''
check "回傳 JSON 但不是陣列" 3 '{"message":"Not Found"}'
grep -q -- "--workflow nightly.yml --commit $sha" "$tmp/gh.log" 2>/dev/null && echo "ok   只查這個 sha 的 nightly.yml" || { echo "FAIL 查詢條件不對"; fail=1; }
PATH="$tmp/bin:$PATH" bash "$here/nightly-passed.sh" >/dev/null 2>&1; got=$?
[ "$got" = 3 ] && echo "ok   沒給 sha 不當成通過" || { echo "FAIL 沒給 sha 應 exit 3，實得 $got"; fail=1; }
exit $fail

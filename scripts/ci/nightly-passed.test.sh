#!/usr/bin/env bash
# nightly-passed.sh 的離線測試：bash scripts/ci/nightly-passed.test.sh（不連 GitHub）
set -u
here=$(cd "$(dirname "$0")" && pwd)
tmp=$(mktemp -d); trap 'rm -rf "$tmp"' EXIT
mkdir -p "$tmp/bin"; export tmp
printf '#!/bin/sh\necho "$*" >> "$tmp/gh.log"\nprintf "%%s" "$FAKE_OUT"\n[ -n "${FAKE_ERR:-}" ] && { echo "$FAKE_ERR" >&2; exit 1; }\nexit 0\n' > "$tmp/bin/gh"; chmod +x "$tmp/bin/gh"
fail=0; sha=abcdef1234567890; self=
check() { # 說明 期望exit gh輸出 [gh錯誤]
  FAKE_OUT="$3" FAKE_ERR="${4:-}" PATH="$tmp/bin:$PATH" bash "$here/nightly-passed.sh" "$sha" "$self" >/dev/null 2>&1; got=$?
  [ "$got" = "$2" ] && echo "ok   $1" || { echo "FAIL $1（期望 $2、實得 $got）"; fail=1; }
}
run() { printf '{"databaseId":%s,"createdAt":"2026-12-2%sT16:00:00Z","status":"%s","conclusion":"%s"}' "$1" "$1" "$2" "$3"; } # 編號（越大越新） 狀態 結論
check "通過" 0 "[$(run 1 completed success)]"
check "失敗後又跑一次通過" 0 "[$(run 2 completed success),$(run 1 completed failure)]"
check "通過後又跑一次失敗：以最近一次為準" 1 "[$(run 2 completed failure),$(run 1 completed success)]"
check "回傳順序不影響判斷" 1 "[$(run 1 completed success),$(run 2 completed failure)]"
check "通過後又有一次還在跑" 1 "[$(run 2 in_progress ''),$(run 1 completed success)]"
same() { printf '{"databaseId":%s,"createdAt":"2026-12-21T16:00:00Z","status":"completed","conclusion":"%s"}' "$1" "$2"; }
check "同一秒建立：編號大的失敗，先回傳" 1 "[$(same 102 failure),$(same 101 success)]"
check "同一秒建立：編號大的失敗，後回傳" 1 "[$(same 101 success),$(same 102 failure)]"
check "編號不是數字" 3 '[{"databaseId":"102","status":"completed","conclusion":"success"}]'
check "狀態不是字串" 3 '[{"databaseId":102,"status":1,"conclusion":"success"}]'
check "只有失敗" 1 "[$(run 1 completed failure)]"
check "這個 sha 沒跑過（no-run）" 1 '[]'
check "還在跑" 1 "[$(run 1 in_progress '')]"
check "被取消不算通過" 1 "[$(run 1 completed cancelled)]"
self=2; check "排除自己這次：前一次通過" 0 "[$(run 2 in_progress ''),$(run 1 completed success)]"
check "排除自己這次：前一次失敗" 1 "[$(run 2 in_progress ''),$(run 1 completed failure)]"
check "排除自己這次：沒有別次" 1 "[$(run 2 in_progress '')]"; self=
check "缺欄位" 3 '[{"status":"completed","conclusion":"success"}]'
check "gh 失敗" 3 '' 'HTTP 502'
check "gh 失敗但吐出看似通過的內容" 3 "[$(run 1 completed success)]" 'HTTP 502'
check "回傳不是 JSON" 3 'oops'
check "回傳空字串" 3 ''
check "回傳 JSON 但不是陣列" 3 '{"message":"Not Found"}'
grep -q -- "--workflow nightly.yml --commit $sha" "$tmp/gh.log" 2>/dev/null && echo "ok   只查這個 sha 的 nightly.yml" || { echo "FAIL 查詢條件不對"; fail=1; }
PATH="$tmp/bin:$PATH" bash "$here/nightly-passed.sh" >/dev/null 2>&1; got=$?
[ "$got" = 3 ] && echo "ok   沒給 sha 不當成通過" || { echo "FAIL 沒給 sha 應 exit 3，實得 $got"; fail=1; }
exit $fail

#!/usr/bin/env bash
# 外洩掃描：比對 <base>..HEAD 的 diff、commit 訊息、檔名，只印命中筆數，絕不印出字串。
# 用法：bash scripts/unattended/leak-scan.sh [base，預設 origin/main]
# 字串清單放在 repo 外的本機檔，路徑由 LEAK_DENYLIST 指定；沒設定就停下（不當作通過）。
set -uo pipefail
BASE="${1:-origin/main}"
LIST="${LEAK_DENYLIST:-}"
if [ -z "$LIST" ] || [ ! -f "$LIST" ]; then
  echo "LEAK_DENYLIST 未設定或檔案不存在，掃描未執行" >&2
  exit 2
fi
incomplete() { echo "清單、範圍或比對失效，掃描未完成" >&2; exit 2; }
git rev-parse --verify --quiet --end-of-options "$BASE^{commit}" >/dev/null || incomplete
P=$(awk '!/^[[:space:]]*(#|$)/ { sub(/^regex:/, ""); if (!$0) exit 2; print }' "$LIST") || incomplete
[ -n "$P" ] || incomplete
IP='192\.168\.|10\.[0-9]+\.[0-9]+\.[0-9]+'
# 個人家目錄另用區分大小寫比對：API 路由如 /users/admin/ 不算（macOS 家目錄一定是大寫 /Users/）
H='/Users/[a-z]+/|/home/[a-z]+/'
# grep 的 1 是查無命中，其他非零與 Git 失敗都不能當作零筆。
matches() { grep "$@" 2>/dev/null || [ "$?" -eq 1 ]; }
count() {
  local a b
  a=$("$@" | matches -Ei -e "$P" -e "$IP") || return 1
  b=$("$@" | matches -E -- "$H") || return 1
  printf '%s\n' "$a" "$b" | sort -u | awk 'NF { n++ } END { print n+0 }'
}
d=$(count git diff "$BASE"..HEAD) || incomplete
l=$(count git log "$BASE"..HEAD --format=%B) || incomplete
n=$(count git diff --name-only "$BASE"..HEAD) || incomplete
echo "diff=$d log=$l names=$n"
[ "$d" -eq 0 ] && [ "$l" -eq 0 ] && [ "$n" -eq 0 ]

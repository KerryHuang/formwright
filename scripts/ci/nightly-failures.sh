#!/usr/bin/env bash
# 列出一次 run 失敗的 job 與測試名（夜間開票用）：bash scripts/ci/nightly-failures.sh <run id>
# 每個 job 一行，底下縮排列測試名（.NET 與 vitest，每個 job 最多 30 筆）。
# 取 job 清單失敗 exit 1；某個 job 的 log 取不到只註記，不影響其他 job。
# run 還沒結束時 gh run view --log 拿不到 log，所以逐個 job 用 API 取。
set -euo pipefail
run="${1:?run id}"
# 名為 gate 的彙總 job 只反映別人的失敗，不列
jobs=$(gh run view "$run" --json jobs --jq '.jobs[] | select(.conclusion == "failure" or .conclusion == "timed_out" or .conclusion == "cancelled") | select(.name | test("(^|/ )gate$") | not) | "\(.databaseId)\t\(.conclusion)\t\(.name)"') || exit 1
[ -n "$jobs" ] || exit 0
while IFS=$'\t' read -r id conclusion name; do
  echo "$name（$conclusion）"
  if ! log=$(gh api "repos/{owner}/{repo}/actions/jobs/$id/logs" </dev/null 2>/dev/null); then echo "  - log 取不到，看 run"; continue; fi
  printf '%s\n' "$log" | sed -E -e 's/\x1b\[[0-9;]*m//g' -e 's/^[0-9TZ:.-]+ //' \
    | sed -nE -e 's/^ *Failed ([A-Za-z_][A-Za-z0-9_]*\..*) \[[^]]*\] *\r?$/  - \1/p' -e 's/^ *FAIL +(.*[^ ]) *\r?$/  - \1/p' | awk '!seen[$0]++ && ++n <= 30'
done <<< "$jobs"

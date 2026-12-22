#!/usr/bin/env bash
# 這個 commit 最近一次夜間全套（nightly.yml）有沒有通過：bash scripts/ci/nightly-passed.sh <sha> [要排除的 run id]
# 只看最近一次（run id 遞增，取最大的；建立時間只到秒，會同時）：較新的失敗、取消或還在跑，不會被更早的成功蓋過。nightly 自己查時排除自己這次 run。
# 同一個 sha 的內容與 workflow 都相同，不分在哪個分支跑。
# exit 0 通過；1 沒通過、還在跑或沒跑過；3 查不到（gh 失敗、回傳不是預期格式），呼叫端不可當成通過
set -u
[ -n "${1:-}" ] || { echo "用法：nightly-passed.sh <sha> [要排除的 run id]" >&2; exit 3; }
runs=$(gh run list --workflow nightly.yml --commit "$1" --json databaseId,conclusion,status --limit 20) || { echo "查詢 $1 的夜間全套失敗" >&2; exit 3; }
printf '%s' "$runs" | jq -e 'type == "array" and all((.databaseId | type) == "number" and (.status | type) == "string")' >/dev/null 2>&1 || { echo "gh 回傳的不是執行清單" >&2; exit 3; }
printf '%s' "$runs" | jq -e --arg self "${2:-}" 'map(select((.databaseId | tostring) != $self)) | max_by(.databaseId) | .status == "completed" and .conclusion == "success"' >/dev/null || exit 1

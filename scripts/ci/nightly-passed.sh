#!/usr/bin/env bash
# 這個 commit 的夜間全套（nightly.yml）有沒有通過：bash scripts/ci/nightly-passed.sh <sha>
# exit 0 通過；1 沒通過、還在跑或沒跑過；3 查不到（gh 失敗、回傳不是預期格式），呼叫端不可當成通過
set -u
[ -n "${1:-}" ] || { echo "用法：nightly-passed.sh <sha>" >&2; exit 3; }
runs=$(gh run list --workflow nightly.yml --commit "$1" --json conclusion,status --limit 20) || { echo "查詢 $1 的夜間全套失敗" >&2; exit 3; }
printf '%s' "$runs" | jq -e 'type == "array"' >/dev/null 2>&1 || { echo "gh 回傳的不是執行清單" >&2; exit 3; }
printf '%s' "$runs" | jq -e 'any(.status == "completed" and .conclusion == "success")' >/dev/null || exit 1

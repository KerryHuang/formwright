#!/usr/bin/env bash
# 列出上次每日整測通過之後進來的 commit（開票時縮小範圍用）：bash scripts/ci/nightly-commits.sh <sha>
# 一行一個、新到舊。沒有通過的紀錄、gh 失敗、或那個 commit 不在 repo 裡：exit 1
set -euo pipefail
sha="${1:?sha}"
last=$(gh run list --workflow nightly.yml --branch main --status success --limit 1 --json headSha --jq '.[0].headSha // empty') || exit 1
[ -n "$last" ] || { echo "沒有通過的每日整測紀錄" >&2; exit 1; }
git log --format='%h %s' "$last..$sha" || exit 1

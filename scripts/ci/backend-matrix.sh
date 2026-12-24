#!/usr/bin/env bash
# 後端 job 的 matrix（gate.yml 的 scope 用 fromJSON 讀）：bash scripts/ci/backend-matrix.sh <含 PostgreSQL：true|false>
# 推分支 false：14 個 job，只跑 SQLite；夜間全套與手動 full 用 true：多 5 個 PostgreSQL 雙跑集 job（設計 2026-12-22-ci-push-scope-nightly）
set -euo pipefail
case "${1:-}" in true|false) ;; *) echo "用法：backend-matrix.sh true|false" >&2; exit 2 ;; esac
jq -c -n --argjson pg "$1" '
  def shards($project; $n; $label; $extra):
    range(1; $n + 1) | {name: ($label + (if $n > 1 then " \(.)/\($n)" else "" end)), project: $project, shard: ., shards: $n} + $extra;
  {include: [
    shards("DomainTests"; 1; "DomainTests"; {}),
    shards("ApplicationTests"; 5; "ApplicationTests"; {}),
    shards("WebAPITests"; 8; "WebAPITests"; {}),
    # WebAPITests PostgreSQL 未切份時約 14 分，切 4 份（#163；2026-12-24 切 3 份時兩份要 19～23 分、一份超過 30 分上限，#541）
    (if $pg then
      shards("ApplicationTests"; 1; "ApplicationTests PostgreSQL"; {pg: true}),
      shards("WebAPITests"; 4; "WebAPITests PostgreSQL"; {pg: true})
    else empty end)
  ]}'

#!/usr/bin/env bash
# 後端 job 的 matrix（gate.yml 的 scope 用 fromJSON 讀）：bash scripts/ci/backend-matrix.sh <light|sqlite|full>
#   light ：一般分支。DomainTests、ApplicationTests（不含產生 Demo 資料的測試），WebAPITests 只編譯：
#           輕量範圍沒有別的 job 參照 WebAPI，不編譯的話編譯錯誤會直接進 main（設計 2026-12-29-light-gate-daily-suite）
#   sqlite：三個測試專案全跑，不含 PostgreSQL（手動 full=true、pg=false）
#   full  ：sqlite 再加 7 個 PostgreSQL 雙跑集 job（每日整測、碰到高風險路徑的分支）
set -euo pipefail
case "${1:-}" in light|sqlite|full) ;; *) echo "用法：backend-matrix.sh light|sqlite|full" >&2; exit 2 ;; esac
jq -c -n --arg mode "$1" '
  def shards($project; $n; $label; $extra):
    range(1; $n + 1) | {name: ($label + (if $n > 1 then " \(.)/\($n)" else "" end)), project: $project, shard: ., shards: $n} + $extra;
  # 命令列 filter 會蓋掉 csproj 的 Category!=Benchmark，要自己再排除
  {pg: true, filter: "Category=Postgres&Category!=SqliteOnly&Category!=Benchmark"} as $pg
  | {include: [
    shards("DomainTests"; 1; "DomainTests"; {}),
    if $mode == "light" then
      shards("ApplicationTests"; 3; "ApplicationTests"; {filter: "FullyQualifiedName!~ApplicationTests.Dynamic.Demo.&Category!=Benchmark"}),
      shards("WebAPITests"; 1; "WebAPITests build"; {build: true})
    else
      shards("ApplicationTests"; 5; "ApplicationTests"; {}),
      shards("WebAPITests"; 8; "WebAPITests"; {})
    end,
    # WebAPITests PostgreSQL 切 8 份（#163；切 3、4 份時都有分片超過 30 分上限，#541；2027-01-01 切 6 份時最慢 27 分，加上 MRP 測試就逾時）
    if $mode == "full" then
      shards("ApplicationTests"; 1; "ApplicationTests PostgreSQL"; $pg),
      shards("WebAPITests"; 8; "WebAPITests PostgreSQL"; $pg)
    else empty end
  ]}'

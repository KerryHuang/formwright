#!/usr/bin/env bash
# backend-matrix.sh 的離線測試：bash scripts/ci/backend-matrix.test.sh
set -uo pipefail
here=$(cd "$(dirname "$0")" && pwd)
fail=0
r() { if [ "$1" = 0 ]; then echo "ok   $2"; else echo "FAIL $2"; fail=1; fi; }
ok() { # 說明 模式 jq條件
  bash "$here/backend-matrix.sh" "$2" 2>/dev/null | jq -e "$3" >/dev/null 2>&1; r $? "$1"
}
domain='{name: "DomainTests", project: "DomainTests", shard: 1, shards: 1}'
ok "輕量：5 個 job" light '.include | length == 5'
ok "輕量：DomainTests 一份" light "[.include[] | select(.project == \"DomainTests\")] == [$domain]"
ok "輕量：ApplicationTests 切 3 份，1..3 各一" light '[.include[] | select(.project == "ApplicationTests")] | (map(.shard) == [1,2,3]) and all(.shards == 3)'
ok "輕量：ApplicationTests 排除 Demo 與 Benchmark" light '[.include[] | select(.project == "ApplicationTests") | .filter] | all(. == "FullyQualifiedName!~ApplicationTests.Dynamic.Demo.&Category!=Benchmark")'
ok "輕量：WebAPITests 只編譯、不跑測試" light '[.include[] | select(.project == "WebAPITests")] == [{name: "WebAPITests build", project: "WebAPITests", shard: 1, shards: 1, build: true}]'
ok "輕量：沒有 PostgreSQL" light '.include | all(has("pg") | not)'
ok "SQLite 全套：14 個 job" sqlite '.include | length == 14'
ok "SQLite 全套：WebAPITests 切 8 份，1..8 各一" sqlite '[.include[] | select(.project == "WebAPITests")] | (map(.shard) == [1,2,3,4,5,6,7,8]) and all(.shards == 8)'
ok "SQLite 全套：ApplicationTests 切 5 份，1..5 各一" sqlite '[.include[] | select(.project == "ApplicationTests")] | (map(.shard) == [1,2,3,4,5]) and all(.shards == 5)'
ok "SQLite 全套：DomainTests 一份" sqlite "[.include[] | select(.project == \"DomainTests\")] == [$domain]"
ok "SQLite 全套：沒有 PostgreSQL" sqlite '.include | all(has("pg") | not)'
ok "SQLite 全套：不帶 filter、沒有只編譯的 job" sqlite '.include | all((has("filter") or has("build")) | not)'
ok "名稱帶第幾份" sqlite '[.include[].name] | index("WebAPITests 3/8") != null'
ok "全套：23 個 job" full '.include | length == 23'
ok "全套：PostgreSQL 9 筆的名稱與份數" full '[.include[] | select(.pg)] | (map(.name) == ["ApplicationTests PostgreSQL","WebAPITests PostgreSQL 1/8","WebAPITests PostgreSQL 2/8","WebAPITests PostgreSQL 3/8","WebAPITests PostgreSQL 4/8","WebAPITests PostgreSQL 5/8","WebAPITests PostgreSQL 6/8","WebAPITests PostgreSQL 7/8","WebAPITests PostgreSQL 8/8"]) and (map(.shards) == [1,8,8,8,8,8,8,8,8]) and (map(.shard) == [1,1,2,3,4,5,6,7,8])'
ok "全套：PostgreSQL 9 筆的專案" full '[.include[] | select(.pg) | .project] == ["ApplicationTests","WebAPITests","WebAPITests","WebAPITests","WebAPITests","WebAPITests","WebAPITests","WebAPITests","WebAPITests"]'
ok "全套：PostgreSQL 都帶雙跑集 filter" full '[.include[] | select(.pg) | .filter] | all(. == "Category=Postgres&Category!=SqliteOnly&Category!=Benchmark")'
a=$(bash "$here/backend-matrix.sh" full 2>/dev/null | jq -c '[.include[] | select(.pg | not)]'); b=$(bash "$here/backend-matrix.sh" sqlite 2>/dev/null | jq -c .include)
[ -n "$a" ] && [ "$a" = "$b" ]; r $? "全套的 SQLite job 和 SQLite 全套相同"
for m in light sqlite full; do
  ok "$m：名稱不重複" "$m" '[.include[].name] | length == (unique | length)'
  [ "$(bash "$here/backend-matrix.sh" "$m" 2>/dev/null | wc -l | tr -d ' ')" = 1 ]; r $? "$m：輸出單行"
done
for bad in maybe true ""; do
  bash "$here/backend-matrix.sh" "$bad" >/dev/null 2>&1; [ $? = 2 ]; r $? "參數「$bad」exit 2"
done
exit $fail

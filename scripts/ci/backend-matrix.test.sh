#!/usr/bin/env bash
# backend-matrix.sh 的離線測試：bash scripts/ci/backend-matrix.test.sh
set -uo pipefail
here=$(cd "$(dirname "$0")" && pwd)
fail=0
ok() { # 說明 pg jq條件
  if bash "$here/backend-matrix.sh" "$2" 2>/dev/null | jq -e "$3" >/dev/null 2>&1; then echo "ok   $1"; else echo "FAIL $1"; fail=1; fi
}
ok "推分支：14 個 job" false '.include | length == 14'
ok "推分支：WebAPITests 切 8 份，1..8 各一" false '[.include[] | select(.project == "WebAPITests")] | (map(.shard) == [1,2,3,4,5,6,7,8]) and all(.shards == 8)'
ok "推分支：ApplicationTests 切 5 份，1..5 各一" false '[.include[] | select(.project == "ApplicationTests")] | (map(.shard) == [1,2,3,4,5]) and all(.shards == 5)'
ok "推分支：DomainTests 一份" false '[.include[] | select(.project == "DomainTests")] == [{name: "DomainTests", project: "DomainTests", shard: 1, shards: 1}]'
ok "推分支：沒有 PostgreSQL" false '.include | all(has("pg") | not)'
ok "名稱帶第幾份" false '[.include[].name] | index("WebAPITests 3/8") != null'
ok "含 PostgreSQL：19 個 job" true '.include | length == 19'
ok "含 PostgreSQL：5 筆的名稱與份數" true '[.include[] | select(.pg)] | (map(.name) == ["ApplicationTests PostgreSQL","WebAPITests PostgreSQL 1/4","WebAPITests PostgreSQL 2/4","WebAPITests PostgreSQL 3/4","WebAPITests PostgreSQL 4/4"]) and (map(.shards) == [1,4,4,4,4]) and (map(.shard) == [1,1,2,3,4])'
ok "含 PostgreSQL：5 筆的專案" true '[.include[] | select(.pg) | .project] == ["ApplicationTests","WebAPITests","WebAPITests","WebAPITests","WebAPITests"]'
[ "$(bash "$here/backend-matrix.sh" true | jq -c '[.include[] | select(.pg | not)]')" = "$(bash "$here/backend-matrix.sh" false | jq -c .include)" ] && echo "ok   含 PostgreSQL 時 SQLite 的 job 不變" || { echo "FAIL 含 PostgreSQL 時 SQLite 的 job 不變"; fail=1; }
ok "名稱不重複" true '[.include[].name] | length == (unique | length)'
[ "$(bash "$here/backend-matrix.sh" true 2>/dev/null | wc -l | tr -d ' ')" = 1 ] && echo "ok   輸出單行" || { echo "FAIL 輸出單行"; fail=1; }
for bad in maybe ""; do
  bash "$here/backend-matrix.sh" "$bad" >/dev/null 2>&1; got=$?
  [ "$got" = 2 ] && echo "ok   參數「$bad」exit 2" || { echo "FAIL 參數「$bad」應 exit 2，實得 $got"; fail=1; }
done
exit $fail

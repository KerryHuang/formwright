#!/usr/bin/env bash
# gate-scope.sh 的離線測試：bash scripts/ci/gate-scope.test.sh
set -uo pipefail
here=$(cd "$(dirname "$0")" && pwd)
fail=0
t() { # 說明 期望（mode backend frontend e2e opscenter） 改到的檔（空白分隔）
  local out got
  out=$(printf '%s\n' $3 | FULL="${FULL:-false}" PG="${PG:-false}" bash "$here/gate-scope.sh" 2>/dev/null)
  got=$(for k in mode backend frontend e2e opscenter; do printf '%s\n' "$out" | sed -n "s/^$k=//p"; done | paste -sd' ' -)
  [ "$got" = "$2" ] && echo "ok   $1" || { echo "FAIL $1（期望 $2、實得 $got）"; fail=1; }
}
B=backend/src/DynamicModules
all="true true true true"
t "只改文件：都不跑" "light false false false false" "docs/a.md site/index.html AGENTS.md"
t "沒有改動：都不跑" "light false false false false" ""
t "一般後端：輕量，只跑後端" "light true false false false" "$B.Application/Dynamic/FieldService/X.cs"
t "WebAPI 一般端點：輕量" "light true false false false" "$B.WebAPI/Controllers/X.cs"
t "應用程式套件：輕量" "light true false false false" "backend/apps/sales.app.json"
t "只改前端" "light false true false false" "frontend/src/pages/X.vue"
t "走查腳本的判定測試在前端" "light false true false false" "scripts/unattended/rwd-check.js"
t "前端缺鍵守衛讀的後端檔" "light true true false false" "$B.Application/Dynamic/DeleteService/DeleteResponses.cs"
t "shared：前後端都跑" "light true true false false" "shared/rule-cases.json"
t "Dockerfile：前後端都跑" "light true true false false" "Dockerfile.demo"
t "主線案例本身有改就跑主線" "light false false true false" "e2e/tests/task.spec.ts"
t "維運中心" "light false false false true" "ops-center/src/x.ts"
t "名稱相近、不在高風險目錄：輕量" "light true false false false" "$B.Application/Common/SecurityNotes.cs"
t "測試專案裡的同名目錄不算高風險" "light true false false false" "backend/tests/DynamicModules.ApplicationTests/Common/Security/X.cs"
for f in \
  "$B.Persistence/Migrations/2026_X.cs" \
  "$B.Persistence.Postgres/PgLock.cs" \
  "$B.Persistence.Postgres/Migrations/2026_X.cs" \
  "$B.Domain/Authorization/RecordScope.cs" \
  "$B.Application/Common/Security/FieldLocks.cs" \
  "$B.Application/Common/Behaviors/TransactionBehavior.cs" \
  "$B.Application/Dynamic/PermissionService/Data/X.cs" \
  "$B.Application/Dynamic/McpService/Auth/X.cs" \
  "$B.Application/Dynamic/McpService/OAuth/X.cs" \
  "$B.WebAPI/Security/AuthCookies.cs" \
  ".github/workflows/gate.yml" \
  "scripts/ci/shard-weights.tsv"; do
  t "高風險跑全套：$f" "full $all" "docs/a.md $f"
done
FULL=true PG=true t "指定 full＋pg：不看改動跑全套" "full $all" "docs/a.md"
FULL=true PG=false t "指定 full 不含 pg：全部跑、只用 SQLite" "sqlite $all" "docs/a.md"
FULL=false PG=true t "只指定 pg：跑全套" "full $all" "docs/a.md"
m() { printf '%s\n' "$1" | bash "$here/gate-scope.sh" 2>/dev/null | sed -n 's/^matrix=//p'; }
[ -n "$(m docs/a.md)" ] && [ "$(m "$B.Application/X.cs")" = "$(bash "$here/backend-matrix.sh" light)" ]; [ $? = 0 ] && echo "ok   一般改動用輕量 matrix" || { echo "FAIL 一般改動用輕量 matrix"; fail=1; }
[ -n "$(m docs/a.md)" ] && [ "$(m scripts/ci/x.sh)" = "$(bash "$here/backend-matrix.sh" full)" ]; [ $? = 0 ] && echo "ok   高風險用全套 matrix" || { echo "FAIL 高風險用全套 matrix"; fail=1; }
exit $fail

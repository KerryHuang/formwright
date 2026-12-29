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
FULL=true PG=false t "高風險優先：指定不含 pg 仍跑全套" "full $all" "$B.WebAPI/Security/X.cs"
# grep 出錯（exit 2）不可當成沒命中
tmp=$(mktemp -d); trap 'rm -rf "$tmp"' EXIT
printf '#!/bin/sh\nexit 2\n' > "$tmp/grep"; chmod +x "$tmp/grep"
echo docs/a.md | PATH="$tmp:$PATH" bash "$here/gate-scope.sh" > "$tmp/out" 2>/dev/null; code=$?
[ $code != 0 ] && [ ! -s "$tmp/out" ] && echo "ok   grep 出錯：整支失敗、不印範圍" || { echo "FAIL grep 出錯：整支失敗、不印範圍（exit $code）"; fail=1; }
# gate-files.sh：用拋棄式 repo 驗檔名不加引號、搬移列出舊路徑
g() { git -C "$tmp/r" -c user.name=t -c user.email=t@example.invalid -c commit.gpgsign=false -c core.autocrlf=false "$@"; }
s="$B.Application/Common/Security"; mkdir -p "$tmp/r/$s"; git init -q "$tmp/r"
echo 一段夠長的內容 > "$tmp/r/$s/Old.cs"; g add .; g commit -qm base; base=$(g rev-parse HEAD)
scope_of() { (cd "$tmp/r" && bash "$here/gate-files.sh" "$base" > "$tmp/files" && bash "$here/gate-scope.sh" < "$tmp/files" | sed -n 's/^mode=//p'); }
mkdir -p "$tmp/r/$B.Persistence/Migrations"; echo x > "$tmp/r/$B.Persistence/Migrations/新增欄位.cs"; g add .; g commit -qm zh
[ "$(scope_of)" = full ] && echo "ok   中文檔名的 migration 跑全套" || { echo "FAIL 中文檔名的 migration 跑全套"; fail=1; }
g reset -q --hard "$base"; mkdir -p "$tmp/r/docs"; g mv "$s/Old.cs" docs/Old.cs; g commit -qm mv
[ "$(scope_of)" = full ] && echo "ok   檔案搬出高風險目錄也跑全套" || { echo "FAIL 檔案搬出高風險目錄也跑全套"; fail=1; }
(cd "$tmp/r" && bash "$here/gate-files.sh" 不存在的基準 >/dev/null 2>&1); [ $? != 0 ] && echo "ok   基準不存在：失敗" || { echo "FAIL 基準不存在：失敗"; fail=1; }
m() { printf '%s\n' "$1" | bash "$here/gate-scope.sh" 2>/dev/null | sed -n 's/^matrix=//p'; }
[ -n "$(m docs/a.md)" ] && [ "$(m "$B.Application/X.cs")" = "$(bash "$here/backend-matrix.sh" light)" ]; [ $? = 0 ] && echo "ok   一般改動用輕量 matrix" || { echo "FAIL 一般改動用輕量 matrix"; fail=1; }
[ -n "$(m docs/a.md)" ] && [ "$(m scripts/ci/x.sh)" = "$(bash "$here/backend-matrix.sh" full)" ]; [ $? = 0 ] && echo "ok   高風險用全套 matrix" || { echo "FAIL 高風險用全套 matrix"; fail=1; }
exit $fail

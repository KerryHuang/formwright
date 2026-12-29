#!/usr/bin/env bash
# gate.yml 的範圍判斷：改到的檔案從 stdin 一行一個，印 GITHUB_OUTPUT 格式的 key=value
#   bash scripts/ci/gate-files.sh <base> | FULL=false PG=false bash scripts/ci/gate-scope.sh
# PG=true：不看改動，全套含 PostgreSQL；只有 FULL=true：不看改動全部跑，不含 PostgreSQL（碰到高風險路徑仍跑全套）。
# mode：light 輕量｜sqlite 三個測試專案全跑｜full 再加 PostgreSQL（見 backend-matrix.sh）
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
files=$(cat)
# grep 0 命中、1 沒命中；其他是出錯（例如 regex 打錯），整支失敗，不可當成沒命中
hit() {
  local c=0
  grep -qE "$1" <<< "$files" || c=$?
  [ "$c" -le 1 ] || { echo "grep 出錯（exit $c）：$1" >&2; exit 1; }
  return "$c"
}

# 高風險路徑：錯了代價最高，合併前就跑全套（設計 2026-12-29-light-gate-daily-suite）
risky='^backend/src/DynamicModules\.(Persistence/Migrations|Persistence\.Postgres|Domain/Authorization|WebAPI/Security|Application/(Common/(Security|Behaviors)|Dynamic/(PermissionService|McpService/(Auth|OAuth))))/'
risky="$risky|^\\.github/workflows/|^scripts/ci/"

be=false; fe=false; e2e=false; oc=false; mode=light
if [ "${PG:-}" = true ] || hit "$risky"; then
  be=true; fe=true; e2e=true; oc=true; mode=full
elif [ "${FULL:-}" = true ]; then
  be=true; fe=true; e2e=true; oc=true; mode=sqlite
else
  if hit '^(shared/|Dockerfile)'; then be=true; fe=true; fi
  if hit '^backend/'; then be=true; fi
  if hit '^frontend/'; then fe=true; fi
  # 走查腳本的判定測試在前端 vitest（test-utils/rwd-check.vitest.spec.ts）
  if hit '^scripts/unattended/rwd-check\.js$'; then fe=true; fi
  # 缺鍵守衛 delete-blocker-keys.vitest.spec.ts 讀這兩個後端檔：只改後端也要跑前端
  if hit '/(DeleteResponses|ModuleStatus)\.cs$'; then fe=true; fi
  # 瀏覽器主線留給每日整測；改到案例本身才在這裡跑
  if hit '^e2e/'; then e2e=true; fi
  # 維運中心（O3 設計 §19 末段：ops-center 測試同時進 gate）
  if hit '^(ops-center|shared/ops-center)/'; then oc=true; fi
fi
matrix=$(bash "$here/backend-matrix.sh" "$mode")
printf '%s\n' "mode=$mode" "backend=$be" "frontend=$fe" "e2e=$e2e" "opscenter=$oc" "matrix=$matrix"

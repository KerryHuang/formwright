#!/usr/bin/env bash
# 給 Playwright 的 webServer 啟動用：清掉上一輪資料，產生全新 Demo 資料後啟動站台（開 Demo 一鍵登入）。
# 資料產生完才開始聽埠，所以 /api/health 有回應就代表資料已備妥。
set -euo pipefail
here="$(cd "$(dirname "$0")" && pwd)"
app="$here/.build/app"
[ -f "$app/DynamicModules.WebAPI.dll" ] || { echo "找不到建置結果，先跑 bash e2e/build.sh" >&2; exit 1; }
port="${E2E_PORT:-5181}"
# 產生資料要幾分鐘：埠已被占用就先停，不要跑完才綁不上
if (exec 3<>"/dev/tcp/127.0.0.1/$port") 2>/dev/null; then echo "埠 $port 已被占用" >&2; exit 1; fi
rm -rf "$here/.data"
mkdir -p "$here/.data"
# 程式用 UseUrls 固定 127.0.0.1:5180（Server:Port、PORT 會聽所有介面）；Kestrel endpoint 設定蓋過它，只聽 loopback、不和本機 Demo 撞埠
export ConnectionStrings__Dynamic="Data Source=$here/.data/e2e.db" \
  ASPNETCORE_ENVIRONMENT=Production \
  Kestrel__Endpoints__E2e__Url="http://127.0.0.1:$port" \
  Demo__LoginEnabled=true
cd "$app"
# PATH 上的 dotnet 沒有 8.0 執行階段時（本機只把 9 放在前面），用 DOTNET=<dotnet 路徑> 指定
dotnet="${DOTNET:-dotnet}"
"$dotnet" DynamicModules.WebAPI.dll --generate-demo-data
exec "$dotnet" DynamicModules.WebAPI.dll

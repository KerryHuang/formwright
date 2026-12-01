#!/usr/bin/env bash
# 照 Dockerfile.demo 的組法建站台：前端正式建置放進後端發佈目錄的 wwwroot，由後端同埠提供。
# 用法：bash e2e/build.sh（改了前端或後端要重建）。
set -euo pipefail
cd "$(dirname "$0")/.."
(cd frontend && bun install --frozen-lockfile && bun run build)
rm -rf e2e/.build
dotnet publish backend/src/DynamicModules.WebAPI/DynamicModules.WebAPI.csproj -c Release -o e2e/.build/app
cp -r frontend/dist/spa e2e/.build/app/wwwroot

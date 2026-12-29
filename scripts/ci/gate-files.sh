#!/usr/bin/env bash
# 列出 <base> 到 HEAD 改到的檔案，一行一個，給 gate-scope.sh 用：bash scripts/ci/gate-files.sh <base>
#   -z：不讓 git 替中文檔名加引號，加了會對不上 ^backend/ 這類判斷
#   --no-renames：檔案搬出高風險目錄時，舊路徑也要列出來
set -euo pipefail
git diff --name-only --no-renames -z "${1:?base}" HEAD | tr '\0' '\n'

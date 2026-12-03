#!/usr/bin/env bash
# 把 scripts/site/share-card.html 截成官網分享預覽圖 site/assets/og-image.png（1200×630）。
# 需要本機有 Chrome 或 Edge（找 macOS／Windows 預設路徑，或用 CHROME 指定）；字型從 Google Fonts 載入，要連網。
set -euo pipefail
root="$(git rev-parse --show-toplevel)"
chrome="${CHROME:-}"
if [ -z "$chrome" ]; then
  for c in "/Applications/Google Chrome.app/Contents/MacOS/Google Chrome" \
    "/c/Program Files/Google/Chrome/Application/chrome.exe" \
    "/c/Program Files (x86)/Microsoft/Edge/Application/msedge.exe"; do
    [ -x "$c" ] && { chrome="$c"; break; }
  done
fi
[ -n "$chrome" ] || { echo "找不到 Chrome 或 Edge，請用 CHROME 指定執行檔路徑" >&2; exit 1; }
# Windows 的 root 是 D:/...，file 網址要三條斜線；macOS 的 root 以 / 開頭，去掉後同樣是三條
"$chrome" --headless=new --disable-gpu --hide-scrollbars --force-device-scale-factor=1 \
  --window-size=1200,630 --virtual-time-budget=5000 \
  --screenshot="$root/site/assets/og-image.png" "file:///${root#/}/scripts/site/share-card.html"
echo "已產生 site/assets/og-image.png"

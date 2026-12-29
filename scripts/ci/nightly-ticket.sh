#!/usr/bin/env bash
# 夜間全套失敗時開票：bash scripts/ci/nightly-ticket.sh <sha> <run 網址> <失敗清單檔> [上次通過之後的 commit 清單檔]
# 已有開著的 nightly-fail 票就留言，不開第二張。印 created #<n> 或 commented #<n>；gh 失敗 exit 1
set -euo pipefail
sha="${1:?sha}"; url="${2:?run 網址}"; list="${3:?失敗清單檔}"; commits="${4:-}"
body=$(mktemp); trap 'rm -f "$body"' EXIT
{
  echo "main 的夜間全套沒有通過，當晚 Demo 未部署。修好、合併後關票。"
  echo
  echo "- commit：$sha"
  echo "- run：$url"
  echo
  echo "失敗的 job 與測試："
  echo
  echo '```text'
  # GitHub 內文上限 65536 字元：明細太長就截斷，run 連結在前面不受影響
  if [ -s "$list" ]; then
    head -c 40000 "$list" | iconv -c -f UTF-8 -t UTF-8 || true
    [ "$(wc -c < "$list")" -le 40000 ] || printf '\n（太長已截斷，其餘看 run）\n'
  else echo "（沒有取到清單，看 run）"; fi
  echo '```'
  if [ -n "$commits" ]; then
    echo
    echo "上次通過之後進 main 的 commit（新到舊），從這裡找是哪個合併造成的："
    echo
    echo '```text'
    if [ -s "$commits" ]; then
      head -c 15000 "$commits" | iconv -c -f UTF-8 -t UTF-8 || true
      [ "$(wc -c < "$commits")" -le 15000 ] || printf '\n（太長已截斷，其餘用 git log 看）\n'
    else echo "（沒有取到 commit 清單，用 git log 看）"; fi
    echo '```'
  fi
} > "$body"
open=$(gh issue list --label nightly-fail --state open --json number --jq '.[0].number // empty') || exit 1
if [ -n "$open" ]; then
  gh issue comment "$open" --body-file "$body" >/dev/null || exit 1
  echo "commented #$open"
else
  created=$(gh issue create --title "夜間全套失敗：${sha:0:9}" --label bug,nightly-fail,stage:todo --body-file "$body") || exit 1
  echo "created #${created##*/}"
fi

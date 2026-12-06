#!/usr/bin/env bash
# 等 GitHub Actions 的 gate 跑完：bash scripts/unattended/ci-wait.sh <sha>
# 最後一行是 gate 的結論（success／failure／cancelled…）；失敗時先列出失敗的 job。
# 任一 job 一失敗就回報 failure，不等整個 run 跑完。
# exit 0 只代表 gate 通過；其他情況 exit 1。
#
# 沿用已綠的 CI（#120）：rebase 後若程式碼範圍和已綠的 commit 完全相同，就不必重跑整套 gate。
#   bash scripts/unattended/ci-wait.sh --reuse <已綠 sha> <sha>   可沿用就印「沿用」並 exit 0，否則照常等 <sha> 的 CI
#   bash scripts/unattended/ci-wait.sh --can-reuse <已綠 sha> <sha>  只比對 tree（離線），exit 0 可沿用、1 要重跑
# 程式碼範圍＝下面 CODE_PATHS；rebase 帶進的 main 新 commit 碰到這些路徑時 tree 就不同，照規則重跑。
set -u
CODE_PATHS=(backend frontend shared e2e scripts .github Dockerfile)
# 參數驗證（#247）：不認得的旗標或不是 commit 的 sha 立刻 exit 2，不進輪詢
commit_of() { git rev-parse --verify -q "$1^{commit}" || { echo "$1 不是合法的 commit" >&2; exit 2; }; }
same_code() { git diff --quiet "$1" "$2" -- "${CODE_PATHS[@]}"; }
case "${1:-}" in
  --can-reuse)
    a=$(commit_of "${2:?缺已綠 sha}") || exit 2; b=$(commit_of "${3:?缺 sha}") || exit 2
    same_code "$a" "$b"; exit ;;
  --reuse)
    green=$(commit_of "${2:?缺已綠 sha}") || exit 2; shift 2
    commit_of "${1:?缺 sha}" >/dev/null || exit 2
    if same_code "$green" "$1"; then
      run=$(gh run list --workflow gate.yml --commit "$green" --limit 1 --json databaseId,conclusion -q '.[0] | "\(.databaseId) \(.conclusion)"' 2>/dev/null)
      if [ "${run#* }" = success ]; then
        echo "沿用 $green 的 gate run ${run%% *}（程式碼範圍相同：${CODE_PATHS[*]}）"; echo success; exit 0
      fi
      echo "已綠 sha $green 的 gate 不是 success（${run:-找不到}），照常等 CI"
    else
      echo "程式碼範圍和 $green 不同，照常等 CI"
    fi ;;
  -*) echo "不認得的旗標 $1：這份 ci-wait.sh 太舊或打錯了，請用主 repo 或最新 main 的腳本跑" >&2; exit 2 ;;
esac
sha=$(commit_of "${1:?用法：ci-wait.sh [--reuse <已綠 sha>] <sha>}") || exit 2
id=""; gh_err=""; pre_err=""
errf=$(mktemp); trap 'rm -f "$errf"' EXIT
# 本地 tracking ref 含 sha 就當已推；沒有不代表沒推（單分支 clone、fetch refspec 受限），改問 GitHub：
# 404／422 才確定沒推、立刻報；其他 gh 錯誤不判未推，照常輪詢並在 timeout 訊息帶出
if [ -z "$(git branch -r --contains "$sha" 2>/dev/null)" ] && ! gh api "repos/{owner}/{repo}/commits/$sha" >/dev/null 2>"$errf"; then
  pre_err=$(cat "$errf")
  case "$pre_err" in
    *"HTTP 404"*|*"HTTP 422"*) echo "$sha 還沒推到遠端（GitHub 查不到這個 commit：${pre_err}），先 git push"; echo timeout; exit 1 ;;
  esac
fi
# 輪詢次數與間隔可用環境變數調（測試用）；gh 的 stderr 保留最後一次，timeout 時分得出「gh 出錯」與「真的沒有 run」（#210）
for _ in $(seq 1 "${CI_WAIT_TRIES:-60}"); do
  if id=$(gh run list --workflow gate.yml --commit "$sha" --limit 1 --json databaseId -q '.[0].databaseId' 2>"$errf"); then
    gh_err=""
  else
    id=""; gh_err=$(cat "$errf")
  fi
  [ -n "$id" ] && break
  sleep "${CI_WAIT_SLEEP:-10}"
done
if [ -z "$id" ]; then
  gh_err="${gh_err:-$pre_err}"
  if [ -n "$gh_err" ]; then echo "查不到 $sha 的 gate run：最後一次 gh 錯誤：$gh_err"
  else echo "找不到 $sha 的 gate run：gh 沒報錯但 run 清單是空的，workflow 還沒被觸發（可能 paths 過濾、還在排隊，或 push 剛完成）"; fi
  echo timeout; exit 1
fi
# 每 30 秒（CI_WAIT_POLL）看一次：整個 run 完成，或任一 job 已失敗（不等其他 job 跑完）就往下報
# gh 連續失敗 CI_WAIT_VIEW_FAILS 次或總等待超過 CI_WAIT_MAX_SECS 秒就放棄（#247：不無限 sleep）
fails=0; start=$SECONDS
while :; do
  if st=$(gh run view "$id" --json status,jobs -q '"\(.status) \([.jobs[] | select(.conclusion == "failure")] | length)"' 2>"$errf"); then
    fails=0
  else
    st=""; fails=$((fails + 1))
    if [ "$fails" -ge "${CI_WAIT_VIEW_FAILS:-5}" ]; then
      echo "gh run view $id 連續失敗 $fails 次，最後一次錯誤：$(cat "$errf")"; echo timeout; exit 1
    fi
  fi
  case "$st" in
    completed*) break ;;
    *" "[1-9]*) early=1; break ;;
  esac
  if [ $((SECONDS - start)) -ge "${CI_WAIT_MAX_SECS:-7200}" ]; then
    echo "等了超過 ${CI_WAIT_MAX_SECS:-7200} 秒 run $id 仍未結束"; echo timeout; exit 1
  fi
  sleep "${CI_WAIT_POLL:-30}"
done
gh run view "$id" --json jobs -q '.jobs[] | "\(.name)\t\(.conclusion)\t\(if (.startedAt|startswith("0001")) or (.completedAt|startswith("0001")) then "-" else (((.completedAt|fromdate) - (.startedAt|fromdate)) / 60 | floor | tostring) + "m" end)"'
gh run view "$id" --json jobs -q '.jobs[] | select(.conclusion == "failure") | .name' | sed 's/^/FAILED /'
# 最後查 gate 結論也有界重試：暫時失敗不要回 unknown 誤擋綠燈
for _ in $(seq 1 "${CI_WAIT_VIEW_FAILS:-5}"); do
  c=$(gh run view "$id" --json jobs -q '.jobs[] | select(.name == "gate") | .conclusion' 2>"$errf") && break
  c=""; sleep "${CI_WAIT_SLEEP:-10}"
done
[ -z "$c" ] && [ -s "$errf" ] && cat "$errf"
[ "${early:-}" = 1 ] && { echo "（run 仍在進行，首個失敗即回報；其餘 job 未等）"; echo failure; exit 1; }
echo "${c:-unknown}"
[ "$c" = success ]

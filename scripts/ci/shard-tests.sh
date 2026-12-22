#!/usr/bin/env bash
# 把一個測試專案依「測試類別」切成 N 份，只跑第 i 份：
#   bash scripts/ci/shard-tests.sh <專案名，如 ApplicationTests> <第幾份，從 1 起> <共幾份> [額外 filter]
# 額外 filter（如 PostgreSQL 雙跑集的 "Category=Postgres&Category!=SqliteOnly&Category!=Benchmark"）同時套在清單與執行，
# 所以預期數只算符合的測試；命令列 filter 會蓋掉 csproj 的 Category!=Benchmark，要自己帶。
# 切法從 dotnet test --list-tests 的實際清單算出（不寫死類別名），所以新增類別會自動歸某一份、不會漏測：
#   以類別為單位，權重取 shard-weights.tsv 的實測秒數（沒記的類別按測試數估），由大到小貪婪分配給目前最輕的一份（結果固定）。
#   分組：shard-weights.tsv 第三欄有組名的類別，同組合成一個單位分到同一份。用在吃 Demo 快照（DemoSnapshot）的類別：
#   快照每個測試行程產生一次（CI 上約 400 秒，#254 後），分散在幾份就產生幾次；分兩組（demo-a、demo-b）只產生兩次，產生量仍能分攤。
#   快照成本各算一次在組裡的錨點類別（demo-a：DemoGenerationSharedTests；demo-b：DemoGenerationShiftedTodayTests）上；
#   demo-b 是「產生快照再跑案例」的串行鏈，牆鐘不會因平行縮短；錨點權重刻意高於報表秒數，讓這份少分到別的類別（2026-12-22 實測 13～21 分、別份 5～12 分）。
#   DemoGenerationTests 自己還要在新庫完整產生一次，不放進組（和組內的快照擠同一份會多一次產生的時間），權重含它自己那份的快照。
#   測試裡才呼叫 DemoSnapshot.CreateHostAsync 的類別，報表秒數含「等快照」，權重填自身成本、不照報表覆蓋。
#   新增吃快照的 Demo 類別要加進其中一組，否則它所在的那份會多產生一次快照（不影響正確性，只是變慢）。
#   某份又明顯變慢時，從該份輸出的「最耗時的類別」更新 shard-weights.tsv 即可；PostgreSQL 分片的實測寫進 shard-weights.postgres.tsv。
#   例外：DisableParallelization 的 collection（DemoDataApiTests、DemoSeedOnStartupApiTests、ConcurrentRequestsCollection）等其他測試跑完才獨佔序列跑，
#   報表的秒數不含 fixture、也不反映「不能和別的類別重疊」；權重填「該類別牆鐘秒數 × 約 3.6（runner 上一般類別的平行倍數）」，不照報表覆蓋（#163）。
#   牆鐘含 fixture 的一次完整 Demo 產生（2026-12-06 在 CI 上約 9 分），產生變慢時這兩列要跟著調。
# 驗證：本份實際執行的 Total 必須等於清單中分給本份的測試數；各份的 expected 加總 = 清單總數（見輸出的 sum 行）。
# 本機只想看分配、不跑測試：DRY_RUN=1。
set -euo pipefail
proj="${1:?專案名}"; idx="${2:?第幾份}"; total="${3:?共幾份}"; extra="${4:-}"
# 清單標頭與 Total 行要比對英文字樣；本機中文介面會印成中文
export DOTNET_CLI_UI_LANGUAGE=en
here="$(cd "$(dirname "$0")" && pwd)"
cd "$(git rev-parse --show-toplevel)/backend"
dir="tests/DynamicModules.$proj"
out="${RUNNER_TEMP:-${TMPDIR:-/tmp}}/shard-$proj-$idx${extra:+-x}"; mkdir -p "$out"

dotnet build "$dir" --nologo -v q
dotnet test "$dir" --no-build --list-tests ${extra:+--filter "$extra"} 2>/dev/null | sed -n '/^The following Tests are available:/,$p' | tail -n +2 \
  | sed 's/^ *//' | grep -v '^$' > "$out/tests.txt"

# class<TAB>測試數<TAB>shard，由 awk 一次算完
# 權重 = shard-weights.tsv 記的實測秒數（量過的重類別），其餘類別以每筆 0.5 秒估算
# PostgreSQL 分片另讀 shard-weights.postgres.tsv 覆蓋秒數（同類別在兩種資料庫上耗時差很多）；組名只看主表
pgwf=""; [ "${FORMWRIGHT_TEST_DB:-}" = postgres ] && pgwf="$here/shard-weights.postgres.tsv"
awk -v n="$total" -v proj="$proj" -v wf="$here/shard-weights.tsv" -v pgwf="$pgwf" '
  BEGIN {
    while ((getline l < wf) > 0) { split(l, a, "\t"); sec[a[1]] = a[2]; if (a[3] != "") grp[a[1]] = a[3] }
    if (pgwf != "") while ((getline l < pgwf) > 0) { split(l, a, "\t"); sec[a[1]] = a[2] }
  }
  { name=$0; sub(/\(.*/,"",name); c=name; sub(/\.[^.]*$/,"",c); cnt[c]++; all++ }
  END {
    # 分配單位：一般類別自成一個；第三欄同組名的類別合成一個（權重、筆數相加）
    k=0
    for (c in cnt) {
      key=c; sub(/^DynamicModules\./,"",key)
      u = (key in grp) ? "@" grp[key] : c
      unit[c]=u
      if (!(u in w)) us[++k]=u
      w[u] += (key in sec) ? sec[key] : cnt[c]*0.5
      uc[u] += cnt[c]
    }
    # 權重大到小、同權重依名稱
    for (i=2;i<=k;i++){v=us[i]; j=i-1; while(j>0 && (w[us[j]]<w[v] || (w[us[j]]==w[v] && us[j]>v))){us[j+1]=us[j]; j--} us[j+1]=v}
    for (s=1;s<=n;s++) load[s]=0
    for (i=1;i<=k;i++){ b=1; for(s=2;s<=n;s++) if(load[s]<load[b]) b=s; load[b]+=w[us[i]]; sh[us[i]]=b; ld[b]+=uc[us[i]] }
    for (c in cnt) printf "%s\t%d\t%d\n", c, cnt[c], sh[unit[c]]
    for (s=1;s<=n;s++) printf "第 %d 份預估 %d 秒、%d 筆\n", s, load[s], ld[s] > "/dev/stderr"
  }' "$out/tests.txt" 2> "$out/load.txt" | sort > "$out/map.tsv"

all=$(wc -l < "$out/tests.txt" | tr -d ' ')
sum=$(awk -F'\t' '{s+=$2} END{print s+0}' "$out/map.tsv")
echo "清單總數=${all}，各類別加總=${sum}"; [ "$all" = "$sum" ] || { echo "分配加總與清單總數不符"; exit 1; }
cat "$out/load.txt"
expected=$(awk -F'\t' -v i="$idx" '$3==i{s+=$2} END{print s+0}' "$out/map.tsv")
filter=$(awk -F'\t' -v i="$idx" '$3==i{printf "%sFullyQualifiedName~%s.", (f++?"|":""), $1}' "$out/map.tsv")
[ -n "$filter" ] || { echo "第 ${idx} 份沒有任何測試"; exit 1; }
[ -z "$extra" ] || filter="($filter)&$extra"
echo "本份 ${proj} ${idx}/${total}：類別 $(awk -F'\t' -v i="$idx" '$3==i' "$out/map.tsv" | wc -l | tr -d ' ') 個，預期 ${expected} 筆"
[ "${DRY_RUN:-}" = 1 ] && exit 0

set +e
dotnet test "$dir" --no-build --filter "$filter" --logger "console;verbosity=minimal" \
  --logger "trx;LogFileName=$out/result.trx" 2>&1 | tee "$out/run.log"
code=${PIPESTATUS[0]}
set -e

# 各類別耗時前 15 名，供下次調整切法
if [ -f "$out/result.trx" ]; then
  { echo "### $proj $idx/$total 各類別耗時前 40 名（秒，更新 shard-weights.tsv 用）"
    grep -o 'testName="[^"]*" computerName="[^"]*" duration="[^"]*"' "$out/result.trx" \
      | sed -E 's/testName="([^"(]*)[^"]*" computerName="[^"]*" duration="([0-9]+):([0-9]+):([0-9.]+)"/\1 \2 \3 \4/' \
      | awk '{c=$1; sub(/\.[^.]*$/,"",c); t[c]+=$2*3600+$3*60+$4} END{for(k in t) printf "%8.1f %s\n", t[k], k}' | sort -nr | awk 'NR<=40'  # 不用 head：提早關管線會讓 sort 收到 SIGPIPE，pipefail 下整步失敗（#84）
  } | tee -a "${GITHUB_STEP_SUMMARY:-/dev/null}"
fi

got=$(grep -oE 'Total: *[0-9]+' "$out/run.log" | tail -1 | grep -oE '[0-9]+' || echo 0)
echo "實際執行 Total=${got}，預期=${expected}"
[ "$got" = "$expected" ] || { echo "實際執行數與預期不符，可能漏測或重複"; exit 1; }
exit "$code"

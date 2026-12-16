# 證據附檔

量測日 2026-12-16，只量本機 Windows。帳本放在 repo 外的 `.tmp/`，不進版控，下文用行號定位。

## 計數（grep 帳本 `.tmp/*/plan.md`）

| 項目 | 次數 | 出處 |
|---|---|---|
| 「自動壓縮」 | 11 | 20261208-autopilot 2、20261210-autopilot 9 |
| 換手時記下的 context | 324K、270K、231K、227K、202K、200K | 20261208-autopilot:55、:134；20261210-autopilot:148、:268、:418；px1c:43 |
| 「換新：略過」 | 5（4 次因 subagent 在跑） | 20261208-autopilot-px1c:29；20261210-autopilot:300、:307、:369、:374 |
| 「換新後無法續派」 | 5 | 20261210-autopilot |
| 提到 Agent subagent 的行 | 20 | 三本帳本合計（3＋8＋9） |
| 「換新：失敗」但 /clear 其實已生效 | 3 | 20261210-autopilot:46、:88、:111 |
| 接錯帳本 | 1 | 20261208-autopilot:101；之後 :135 手寫「接回認這份」補救 |

## 停擺時間

- txh 線最後一次換新在 12-08 20:42 之後（20261208-autopilot:90～94）。
- 新 context 接到 px1c 帳本。px1c:72～76 記了看門狗多次喚醒，但都判定「收工狀態」。
- 12-09 20:56 使用者問「進度？」（history.jsonl），之後記下接回錯誤（:101）。停擺約 24 小時。

## 其他來源

- history.jsonl：12-05～12-12 在 formwright 問「進度？」2 次（12-08 21:09、12-09 20:56）。
- transcript：`~/.claude/projects/D--Repos-formwright/` 只有 35 個檔，期間內沒有 `compact_boundary`；最後 3 筆都在 12-03。和帳本矛盾，不採用。
- 回饋佇列：12-05 之後歸檔 4 筆，都是雜訊；`_check_disposition` 實測「由 tickets plugin 接手」exit 1。
- plugharbor：「有多份就問使用者」條文出自 66a0ea1（2026-11-12）；issue #77（open）是相關但不同的問題（換不了 session 時不要停下等人）；fbb4b58（12-14）改過 self-rotate，是否已修好誤報未驗證。

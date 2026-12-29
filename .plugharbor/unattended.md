# 無人值守：本專案設定

有人在場時的上線流程見 `docs/ci.md` 或專案自帶的 `formwright-ship`；兩邊步驟改了要一起改。

## 授權 repo
- 本 repo（formwright）：改、commit、push、照「合併」一節合併。
- 選用 Plugharbor 且有需要處理的回饋時，才交給其工作區處理。沿用該專案的測試、審查與發版授權，回報附 commit 與版本號。未使用時不派工。
- 其他本機專案僅按既有授權範圍交辦。未提供派工工具或查不到授權時，只記錄待辦，不更動該 repo。

## 閘門
GitHub Actions（`.github/workflows/gate.yml`）：先跑外洩掃描（三項 0），再 `git push -u origin <功能分支>`，然後 `bash scripts/unattended/ci-wait.sh <sha>` 用 run_in_background 跑、等通知。腳本一律用主 repo 或最新 main 的版本（舊 worktree 的舊版不認 `--reuse`）。

- 一般分支跑輕量範圍：改到後端時跑 DomainTests、ApplicationTests（不含 Demo 產生）並編譯 WebAPITests，改到前端時跑前端三項。碰到高風險路徑（權限、migration、PostgreSQL、CI 本身）自動跑全套；只改文件不跑。清單見 `docs/ci.md`「範圍」（使用者 2026-12-29 裁決）。
- WebAPITests、Demo 產生、Playwright 主線與 PostgreSQL 平時只在每日整測跑。其他動到交易或鎖、但不在高風險清單裡的段，以及修 `nightly-fail` 票的分支，合併前加跑 `gh workflow run gate.yml --ref <分支> -f full=true -f pg=true`，等綠燈。
- 最後一行 `success` 才算通過；失敗的 job 會列 `FAILED`，用 `gh run view <id> --log-failed` 看原因。
- 審查與修正期間不推分支：必修與走查發現整批修完才推一次（使用者 2026-12-29 裁決）。
- 完整套件交給每日整測；改到 API 或 Demo 產生的段，推之前本機要跑過對應的 WebAPITests 或 Demo 測試類別。實作與修正輪的 subagent 本機只跑相關測試類別（`dotnet test --filter`、指定 vitest 檔）加 typecheck、build（使用者 2026-11-14 裁決）。
- 要在合併前做的走查，在第一次推分支之前做完；等 CI 時只做額外複驗。本機 `bash scripts/unattended/gate.sh <worktree>` 只在 GitHub 不能用時當備援。
- 背景指令不要在結尾加 `echo "exit=$?"`，那會讓背景工作永遠回 0。

## 單元流程（使用者 2026-11-17 裁決，加速）
- 設計夠細（寫到欄位、算法、測試重點）的段：不另寫實作計畫、不審計畫；整段派一個實作 subagent 讀設計、在分支上列簡短待辦後直接做到底。設計不夠細才照舊寫計畫。
- 每段只做一次程式碼審查（整段完成後讀整份 diff）、修一輪、跑一次 CI 就合併；權限或安全類的段審出 🔴 時，修完再審一次。
- 走查與修正不互等：審查必修一出來就先派修正；走查在另一個 worktree 對固定 commit 跑，發現併進同一輪修正。修正動到的畫面在最終 commit 補走查，之後才第一次推分支。
- 審查者從 diff 出發，可讀必要的上下文（呼叫端、權限守衛、既有測試），不跑測試；測試交給 CI。
- 實作與審查 prompt 都附上 `.claude/rules/review-checklist.md`（審查必修類別自查表）：實作者交回前逐類自查、在回報列出結果；審查者照它找必修（#246，2026-12-06）。
- 審查結論的必修門檻：安全、權限、資料錯誤與公開契約（API、DTO、設定鍵、migration）的問題一律列必修；其餘列建議。
- 審查 prompt 要附上該段已拍板的例外（使用者裁決過的行為），避免審查者用總原則推翻（2026-11-17 st1a 審查誤判 U13）。
- 前端改動另加跑全域守衛 spec（`src/css/themes/` 的寫死顏色、`locales` 鍵一致）——2026-11-18 kr2 漏跑，CI 才擋下。
- 效能類工作本機只驗正確性，快慢一律推分支交 CI 量；機器同時有別條線跑重測試時本機數字不可信（2026-11-18 測試加速在本機量測耗掉數小時）。
- 大量 Demo 產生的測試（Demo*、DesignCase*）不和另一條線的重測試同時跑。
- 自動駕駛期間電腦不可睡眠（接電源也會進維護睡眠，本機測試與 subagent 會整段暫停）。
- 交付線不設上限（使用者 2026-12-22 裁決，覆寫 skill 的「交付 2＋工具 1」）：主線之外，凡和進行中各線沒有共用檔（見下方「不並行的工作」）的段或票都開 worktree 並行；本機重測試照舊經 `test-lock.sh` 排隊。
- 合批優先（使用者 2026-12-22 裁決）：同 area、改同一批檔、或小型的票合成一批，一個實作者、一次審查、一次 CI；CI 不為單一小項單獨跑——修正、權重調整、文件同步累積後一起推，一個分支一次跑。
- 模型照派工等級表：權限、安全、DB 結構的段實作用 opus，其餘實作用 sonnet。

## 外洩掃描
`bash scripts/unattended/leak-scan.sh`

- 由環境變數 `LEAK_DENYLIST` 指向 repo 外的獨立私有清單。清單或比對無效就停，絕不當成零筆。

- 三項筆數（diff、log、names）都要是 0。
- 掃描指令後面不接管線（`| tail` 等）再 `&& git push`：管線的結束碼是最後一個指令的，掃描命中也會照推（2026-11-20 b2c2e7c4 因此推出 blog 網域，已 revert）。單獨跑、看結束碼與三個數字再推。
- 清單檔不進 repo；掃描只印筆數，不印字串。

## 合併
可以自己合併：

1. `git merge-base --is-ancestor origin/main HEAD` 成立就 `git push origin HEAD:main`，用 fast-forward。
2. 不成立就先 rebase 到 origin/main，用 `bash scripts/unattended/ci-wait.sh --reuse <已綠 sha> <新 sha>` 判斷要不要重跑：程式碼範圍（`backend/`、`frontend/`、`shared/`、`e2e/`、`scripts/`、`.github/`、Dockerfile）和已綠的 commit 相同就沿用，帳本記沿用的來源 commit 與 run；不同才重跑閘門（#120，與 `formwright-ship` 一致）。
   - 功能分支已推過遠端時，rebase 後推到新的分支名（例 `feature/p3b-r2`），不對原分支 force push（含 `--force-with-lease`）。2026-11-19 o2a、2026-11-20 p3b 各犯一次。

不用 merge commit、不 force push。

收尾清理：分支改動確認已完整進 main（祖先關係，或 rebase 後比對 patch 相同）才算可刪；沒進 main 的保留（使用者 2026-11-18 裁決）。遠端分支不用自己刪：推上 main 後 `.github/workflows/prune-branches.yml` 會刪掉內容已進 main 的遠端分支，連同 rebase 前的舊名字（`X`、`X-r2`…）（使用者 2026-12-12 裁決，取代 2026-11-19「列指令給使用者跑」）。push 一律不會部署（見「部署」）。

## 部署
推上 main 不會部署：`.github/workflows/demo-refresh.yml` 每天台北 02:00 對夜間全套通過的 commit 建映像，再同步部署 Render 與 Azure 備案。單元流程的「部署」與部署後的 Demo 冒煙都跳過，本機走查就是合併前的驗證；回來報告寫「夜間全套通過的話，Demo 隔天 02:00 更新」。真的要當天上，先跑 `gh workflow run nightly.yml` 等通過，再跑 `gh workflow run demo-refresh.yml`（建映像、部署，等新版 commit 上線最多 15 分鐘），再照實機驗證做冒煙。

## 實機驗證
- 時機（使用者 2026-12-29 裁決）：文字、欄位與小修正可以先合併，票上掛 `ui-check`，每天開第一個新段前對 main 一次走查；新頁面、新對話框、版面結構改動，或分不清的，在推上 main 之前先用 `bash scripts/unattended/local-demo.sh <worktree>` 在本機走查（使用者 2026-11-11 裁決）。Demo 改成每日排程部署，部署後的冒煙檢查不再是單元流程的一步。
- 登入：**只用登入頁的「Demo 帳號（點一下直接登入）」按鈕**，絕不在任何欄位輸入帳號密碼。
- 登入後整頁重新載入再看畫面，不在同一段腳本裡 pushState 換頁，否則會讀到舊 schema。
- 版型：用 `scripts/unattended/rwd-check.js` 檢查這次動到的頁面，寬度 390、820、1366、1920 四種。
  - 回傳的 `failed` 必須是 false；true 就是走查必修，原因在 `failures`。整頁與對話框（`.q-dialog *`）橫捲任何寬度都算失敗，頁面容器橫捲在 390、820 算失敗。
  - 對話框打開時第一個參數傳 `[]`（只量目前畫面，換頁會關掉對話框）；每個動到的對話框都要這樣量一次。
  - 量對話框時傳 expect `'.q-dialog'`（第三個參數）：目標不存在或沒有尺寸會記「找不到量測目標」判失敗，避免對話框沒打開也通過。
  - 刻意橫捲的容器（寬報表等）用第二個參數列 selector，回報寫理由；1366、1920 的 `innerOverflow` 逐項判斷是不是刻意的。
- 做完清掉 emulate，導回 about:blank。

## 空檔來源
掛 `stage:todo` 的票（「近期可開工」）；做完一項就從 `stage:backlog` 的票挑一項改成 `stage:todo` 補上。

## 取段
每段取段前先跑 `gh issue list -R KerryHuang/formwright --label nightly-fail --state open`（使用者 2026-12-22 裁決）：有開著的票就先照 bug 流程修，合併後關票；修好前不開新段，不相干的平行線修正可以照跑。查詢失敗不當成沒有票。

接著每天第一次取段前，查 `gh issue list -R KerryHuang/formwright --label ui-check --state all --limit 1000`：有票就先對 main 走查完再開新段，通過就拿掉標籤，沒過就開 bug 票先修。查詢失敗不當成沒有票。

自動駕駛取下一段用 `node scripts/ci/board.mjs next`（GitHub Project「Formwright 路線」的段順序），不讀 `docs/roadmap.md`（已凍結）。交付後執行 `node scripts/ci/board.mjs reconcile` 對帳。退出碼 3 就停下回報，不當成沒有下一段。

## 不並行的工作
- 獨占資源：本機 Demo 埠（9180）、瀏覽器（chrome-devtools）、本機 Demo DB；同時只給一條線用，另一條線要走查就等前一條收掉。
- 共用檔：i18n 語系檔（`shared/i18n/<code>/ui.json`）、前端路由與選單、後端 DI 註冊、DbContext 與 EF migration、`backend/apps/*.app.json`。單元計畫要列出會碰到哪幾個；兩條平行線碰到同一個就照順序做，不並行實作。
- 平行線（另一個 worktree）只能做和進行中單元沒有共用檔的工作，例如簽核 a3 進行中時做任務看板 kb；兩條線的重測試錯開，不同時跑（使用者 2026-11-14 裁決）。
- 全套 WebAPI 測試，跟另一個吃 CPU 的測試同時跑：DemoData 測試會逾時。
- 有牆鐘上限的測試（如 `CachedSystemPolicyTests`）不和其他重測試同時跑：xUnit 工作執行緒被佔滿會讓逾時後的接續等太久（2026-11-14 CI 兩次失敗）。必須同時跑前端測試時，vitest 加 `--maxWorkers=2`。

## 電源與睡眠
- 開場：用 `pmset -g batt` 看有沒有接電源。使用者離開前提醒接電源、別蓋螢幕。`caffeinate` 擋不住蓋螢幕。
- 防睡眠只開 `caffeinate -ims -t <秒>`，不帶 `-d`：螢幕照常休眠，只擋系統睡眠。Claude Code 工作時本來就會開短效的 `caffeinate -i`，這裡補的是主控閒著等背景 CI 的空檔；收工時關掉（使用者 2026-11-29 裁決）。
  - 用 `nohup caffeinate -ims -t <秒> >/dev/null 2>&1 &` 在前景呼叫裡開，不用 run_in_background：Claude 背景 shell 在跑時 pane 一直回報 working，換新 session 等不到閒置（2026-12-04 因此停擺 9 小時）。收工用 `pkill -f 'caffeinate -ims -t <秒>'`。
- 測試大量逾時：用 `pmset -g log | grep -E "Entering Sleep|DarkWake to FullWake"` 查那段時間的睡眠原因（Clamshell、Idle、電池）。是睡眠就照原樣重跑。

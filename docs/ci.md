# CI 流程

Formwright 用 GitHub Actions 跑四條主要 workflow，各管一件事：

| Workflow | 什麼時候跑 | 做什麼 |
|---|---|---|
| `gate.yml` | 推任何**非 main** 分支；或手動觸發 | 合併前檢查。一般分支跑輕量範圍；碰到高風險路徑跑全套 |
| `nightly.yml` | 每天台北 00:00；或手動觸發 | 對 main 跑全套（gate 全部範圍加 PostgreSQL 雙跑集），失敗開 `nightly-fail` 票 |
| `demo-refresh.yml` | 每天台北 02:00；或手動觸發 | 夜間全套通過才建 Demo 映像推上 GHCR，再部署 Render 與 Azure 備案 |
| `site.yml` | main 上 `site/**` 有變動；或手動觸發 | 把官網靜態檔部署到 GitHub Pages |

推上 main **不會**跑測試，也**不會**部署 Demo。功能分支的 gate 合併前必須通過；整合測試、瀏覽器主線與 PostgreSQL 平時不在 gate 裡，由每晚 00:00 的全套對 main 跑一次，通過的話 Demo 在 02:00 更新。

## 從功能分支到 main

```text
功能分支 commit（審查必修與走查發現整批修完）
  → 外洩掃描（三項筆數都要是 0）
  → git push -u origin <分支>          ← 觸發 gate
  → bash scripts/unattended/ci-wait.sh <sha>   ← 等結果
  → gate 通過
  → fast-forward 推 main（git push origin HEAD:main）
  → 00:00 nightly 對 main 跑全套（含 PostgreSQL）
  → 通過才在 02:00 由 demo-refresh 部署 Demo
```

1. **外洩掃描**：repo 是公開的，推分支前先跑 `scripts/unattended/leak-scan.sh`。字串清單放在 repo 外的本機檔，路徑用環境變數 `LEAK_DENYLIST` 指定；沒設定時腳本停下、不當作通過。掃描只印 diff、log、names 三項筆數，不印字串。**單獨跑、看結束碼**，不要接管線再 `&& git push`：管線的結束碼是最後一個指令的，掃描命中也會照推。
2. **推分支**：推上去就觸發 gate。審查與修正期間不推，只跑本機相關測試，整批修完才推一次。改到 API 的段，推之前本機跑過對應的 WebAPITests 類別；改到 Demo 產生的段，跑過對應的 Demo 測試類別，輕量 gate 不替這兩類把關。
3. **等結果**：`bash scripts/unattended/ci-wait.sh <sha>` 每 30 秒查一次。任一 job 失敗就提早回報 `failure`，不等其他 job 跑完；最後一行是 gate 的結論，只有 `success` 才算通過（exit 0）。失敗原因用 `gh run view <run id> --log-failed` 看。
4. **合併**：只用 fast-forward。`git merge-base --is-ancestor origin/main HEAD` 成立就 `git push origin HEAD:main`；不成立就先 rebase 到 origin/main。
   - rebase 後用 `bash scripts/unattended/ci-wait.sh --reuse <已綠 sha> <新 sha>` 判斷：`backend/`、`frontend/`、`shared/`、`e2e/`、`scripts/`、`.github/`、Dockerfile 和已綠的 commit 完全相同就沿用那次結果（印出沿用的 run，帳本記來源 commit），不同就照常等新的 CI（#120）。
   - 分支已經推過遠端時，rebase 後推到新分支名（例如 `feature/xxx-r2`），不對原分支 force push。
   - 不用 merge commit。

有畫面或畫面讀取的 API 改動時，另用 `bash scripts/unattended/local-demo.sh "$PWD"` 走查。新頁面、新對話框、版面結構改動在第一次推分支之前做，發現的問題併進同一批修正；文字、欄位與小修正合併後在票上掛 `ui-check`，每天開第一個新段前對 main 一次走查（見[票務操作](ai/board.md)）。分不清就當大改動。印出 `READY` 後，在本機 9180 埠以 Demo 按鈕登入，驗證 390、820、1366、1920 四種寬度，確認無非預期橫捲。驗後只對這次啟動的 `backend/data/local-e2e.pid` 送 TERM，確認 5180、9180 已釋放。合併後按[票務操作](ai/board.md)關票與對帳。專案附 `formwright-ship` 供核對步驟，無人值守設定見 `.plugharbor/unattended.md`。

## gate 細節

### 範圍：依改動決定跑什麼

第一個 job `scope` 比對分支和 `origin/main` 的分歧點，用 `scripts/ci/gate-files.sh` 列出改到的檔案、`scripts/ci/gate-scope.sh` 決定後面跑哪些（離線測試 `scripts/ci/gate-scope.test.sh`；設計見[輕量 gate＋每日整測](superpowers/specs/2026-12-29-light-gate-daily-suite-design.md)）：

| 改到的路徑 | 後端 | 前端 | e2e |
|---|---|---|---|
| 高風險路徑 | 全套，含 PostgreSQL | 跑 | 跑 |
| `shared/`、`Dockerfile*` | 輕量 | 跑 | — |
| `backend/` | 輕量 | — | — |
| `frontend/`、`scripts/unattended/rwd-check.js` | — | 跑 | — |
| `DeleteResponses.cs`、`ModuleStatus.cs`（前端缺鍵守衛讀它們） | 輕量 | 跑 | — |
| `e2e/` | — | — | 跑 |
| 只有文件（`docs/`、`site/` 等） | — | — | — |

**高風險路徑**：權限（`Domain/Authorization`、`Application/Common/Security`、`PermissionService`）、`Application/Common/Behaviors`（含交易）、登入安全（`WebAPI/Security`、`McpService` 的 `Auth`／`OAuth`）、兩個 provider 的 migration、`Persistence.Postgres`、`.github/workflows/`、`scripts/ci/`。要增減改 `gate-scope.sh`，並同步它的測試。

其他動到交易或鎖、但不在清單裡的段，合併前手動跑一次全套：`gh workflow run gate.yml --ref <分支> -f full=true -f pg=true`，用 `gh run watch <這次的 run id> --exit-status` 等綠燈再合併（`ci-wait.sh` 只認 sha，可能抓到先前已綠的推送 run）。修 `nightly-fail` 票的分支也要手動跑全套，不然輕量範圍可能沒跑到當初失敗的測試。

只改文件時，後端、前端與 e2e job 都略過，gate 照樣判通過。手動觸發預設 `full: true`、`pg: true`，不看改動、全部都跑。`full: true` 加 `pg: false` 會拿掉 PostgreSQL，但碰到高風險路徑仍跑全套；`pg: true` 一律是全套。同一分支同時只留一個 gate，手動觸發會取消還在跑的推送 run。

### 後端：輕量 5 個平行 job，全套 23 個

| Job | 輕量 | 全套 |
|---|---|---|
| DomainTests | 整個專案一次跑 | 同左 |
| ApplicationTests | 切 3 份，不含 `Dynamic.Demo`（產生 Demo 資料的測試，占這個專案權重約 75%） | 切 5 份，全部 |
| WebAPITests | 只編譯：輕量範圍沒有別的 job 參照 WebAPI 專案 | 切 8 份 |
| ApplicationTests PostgreSQL | — | 雙跑集，整個專案一次跑 |
| WebAPITests PostgreSQL | — | 雙跑集，切 8 份 |

job 清單由 `scripts/ci/backend-matrix.sh` 產生，要改份數改這支（離線測試 `scripts/ci/backend-matrix.test.sh`）。

- **切份**：`scripts/ci/shard-tests.sh` 從 `dotnet test --list-tests` 的實際清單算分配，不寫死類別名，新增的類別會自動歸到某一份。權重取 `scripts/ci/shard-weights.tsv` 記的實測秒數，沒記的類別每筆估 0.5 秒。每份跑完會核對「實際執行數＝分給這份的測試數」，不會漏測。某一份明顯變慢時，從它輸出的「最耗時的類別」更新權重檔。例外是不平行的 Demo 產生類別（`DemoDataApiTests`、`DemoSeedOnStartupApiTests`）：它們等別的測試跑完才獨佔序列跑，權重填牆鐘秒數乘約 3.6，不照報表覆蓋（理由見腳本檔頭）。PostgreSQL 的分片把雙跑集 filter 當第 4 個參數傳入，清單與預期數都只算符合的測試，權重另讀 `shard-weights.postgres.tsv` 覆蓋。權重表第三欄是組名：同組的類別分到同一份，用來讓吃 Demo 快照的類別集中成兩組（`demo-a`、`demo-b`），快照每輪只產生兩次。xUnit 同一個類別內的測試依序跑，單一類別超過約 4 分鐘就是那一份的下限，要拆成巢狀子類別：外層改 `abstract`、保留建構子與輔助方法，測試搬進 `public sealed class Part1 : 外層`，類別層級的 `[Trait]` 每個子類別都要再標一次（xUnit 不一定讀繼承來的 Trait），拆完比對拆前拆後的 `--list-tests`（含 `Category=Postgres`）筆數與名稱。
- **PostgreSQL 雙跑集**：只跑標了 `Category=Postgres` 的測試，排除 `SqliteOnly` 與 `Benchmark`。資料庫由 Testcontainers 用 runner 內建的 Docker 起 `postgres:16-alpine`。備份相關測試要真的跑 `pg_dump`／`pg_restore`，所以這幾個 job 會先確認用戶端主版本不小於 16。
- **逾時**：每個 job 30 分鐘，卡住的測試會早點失敗。目標是輕量 gate 8 分鐘內。
- 各 job 互不影響（`fail-fast: false`）：一個失敗，其他照跑完，方便一次看到全部失敗。

### 前端：3 個平行 job

`bun install --frozen-lockfile` 之後分別跑 `bun run test`、`bun run typecheck`、`bun run build`。

### e2e：瀏覽器主線

一個 job，跑 `e2e/` 的 Playwright 案例（[設計](superpowers/specs/2026-12-01-playwright-e2e-design.md)）：登入與登出、建記錄、缺必填被擋、送簽到同意、退回、任務留言。

1. `e2e/build.sh` 照 `Dockerfile.demo` 的組法建站台：前端正式建置放進後端發佈目錄的 `wwwroot`。
2. `e2e/serve.sh`（Playwright 的 `webServer` 啟動）產生全新 Demo 資料，再以單一後端行程在 `127.0.0.1:5181` 提供。整個 job 約 4 分 40 秒（2026-12-01 實測 run 46656479164：建置與安裝 83 秒、產生資料約 2 分 40 秒、案例本身不到 30 秒），目標 5 分鐘以內（#200）；和後端分片平行。安裝瀏覽器和建置平行跑，只另裝中文字型（不用 `--with-deps`：Chromium 要的函式庫 runner 映像已有，它多裝的各國字型在 apt 鏡像慢時要兩分多鐘）；runner 映像日後缺函式庫時，瀏覽器會啟動失敗，屆時在安裝步驟補上缺的套件。
3. 只用 Chromium、單一 worker、**不自動重試**（案例會改資料）。失敗時上傳 `e2e-report` artifact（HTML 報告、trace、截圖），下載後用 `bunx playwright show-trace <trace.zip>` 看。

### 結論 job `gate`

`gate` 在最後彙總：`scope` 要成功，後端、前端、e2e 與維運中心逐項對照 `scope` 的判定：該跑的要 `success`，不該跑的要 `skipped`，其他情況（失敗、取消、該跑卻被略過）gate 都失敗。看 CI 結果時只看這個 job。

### 同一分支推新 commit

同一分支的 gate 設了 `cancel-in-progress`：推新 commit 時，舊 run 會被取消。被取消的 job 讓舊 run 的 gate 顯示失敗，這不是測試出錯；以新 commit 的 run 為準。

## 夜間全套（nightly）

1. `check`：這個 commit 最近一次夜間全套（不算這次）已通過就略過。
2. `suite`：以 `full: true, pg: true` 呼叫 `gate.yml`，測試定義只有一份。整合測試、Demo 產生與瀏覽器主線平時只在這裡跑。
3. `ticket`：全套沒有成功（失敗、逾時、被取消、`check` 出錯）就跑；開票本身失敗時這個 job 會紅。`scripts/ci/nightly-failures.sh` 列出失敗的 job 與測試名，`scripts/ci/nightly-commits.sh` 列出上次通過之後進 main 的 commit，`scripts/ci/nightly-ticket.sh` 把兩份清單寫進一張 `bug`、`nightly-fail`、`stage:todo` 票；已有開著的 `nightly-fail` 票就在那張留言，不開第二張。

失敗的那個 commit 不會部署到 Demo。`nightly-fail` 票開著時，先修它再開新段；修好、合併後關票。這些腳本與 `nightly-passed.sh` 各有同名的 `.test.sh` 離線測試。

## Demo 每日部署（demo-refresh）

0. `verify` job：用 `scripts/ci/nightly-passed.sh` 查這個 commit 最近一次夜間全套（較新的失敗不會被更早的成功蓋過）。沒通過、還沒跑完、沒跑過（00:00 之後又推了 main）或查不到，都略過後面的 job，今晚不部署；workflow 本身不變紅，原因寫在 run 的 summary。
1. `image` job：用 `Dockerfile.demo` 建映像，推上 GHCR，標籤 `latest` 和 commit SHA。
2. 映像推完後，兩個部署 job 平行跑：
   - `deploy`（Render）：呼叫 deploy hook（secret `DEMO_DEPLOY_HOOK`），再輪詢 Demo 的 `/api/version`，直到 commit 等於這次的 SHA，最多等 15 分鐘。部署期間舊實例會繼續服務，所以比對版本，不只看健康檢查。
   - `deploy-azure`（Azure Container Apps 備案）：用 OIDC 登入、換映像，再輪詢 `/api/version`，最多等 10 分鐘。這個 job 刻意不放進公開的 Deployments。

沒設定對應的 secret 時，那一個部署 job 只留警告、略過，不算失敗。當天就要上線：先跑 `gh workflow run nightly.yml` 等它通過，再跑 `gh workflow run demo-refresh.yml`；緊急時加 `-f force=true` 略過檢查。部署架構與 secret 設定見 [部署與環境變數](deploy.md)。

## 官網部署（site）

main 上 `site/**` 有變動才跑：`build` 上傳 `site/` 資料夾，`deploy` 發布到 GitHub Pages。上傳和部署分成兩個 job，避免同一個 job 內 artifact 還沒就緒就部署。失敗時開新 run，不要只重跑失敗的 job。

## 本機備援

GitHub 不能用時，跑 `bash scripts/unattended/gate.sh <worktree 絕對路徑>`。它依序跑三個後端測試專案、PostgreSQL 雙跑集（要 Docker，或設 `FORMWRIGHT_TEST_PG`），再跑前端 test／typecheck／build，最後跑 Playwright 主線。跑的時候同一台機器不要跑其他測試或 build。

## 失敗怎麼看

- **gate 失敗，但失敗的 job 都是 `cancelled`**：同一分支推了新 commit，舊 run 被取消了。看新 commit 的 run。
- **只有某個分片失敗，單獨跑會過**：多半是並行或時間相依的不穩定測試。先查 backlog 有沒有對應的票，沒有就開一張。
- **只有 PostgreSQL job 失敗**（全套才會有）：常見原因是 raw SQL 識別字沒加雙引號，或並行測試沒標 `Category=Postgres`。見 [測試怎麼跑](ai/testing.md) 的「異常判讀」。
- **權限盤點類測試失敗**（例如新增了請求型別）：新的寫入請求要列進盤點測試，屬預期內的更新。
- **`pg_dump 主版本 … 小於測試容器的 16`**：runner 映像的 PostgreSQL 用戶端太舊。

本機測試怎麼跑、窄範圍與 PostgreSQL 雙跑集的指令，見 [測試怎麼跑](ai/testing.md)。

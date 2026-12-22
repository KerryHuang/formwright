# CI 推分支縮範圍＋夜間全套 Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal：** 推分支的 gate 不跑 PostgreSQL，WebAPITests 切成 8 份。每晚對 main 跑全套，失敗就擋下 Demo 部署，並開 `nightly-fail` 票。

**Architecture：**
- 後端 matrix 改由 `scripts/ci/backend-matrix.sh` 產生 JSON，gate 的 scope job 輸出，backend job 用 `fromJSON` 讀入。
- gate.yml 加 `workflow_call` 入口，夜間 workflow 以 `full: true, pg: true` 呼叫它，測試定義只有一份。
- Demo 部署前用 `scripts/ci/nightly-passed.sh` 查這個 sha 的夜間全套有沒有通過。

**Tech Stack：** GitHub Actions、bash、jq、gh CLI

**Spec：** [docs/superpowers/specs/2026-12-22-ci-push-scope-nightly-design.md](../specs/2026-12-22-ci-push-scope-nightly-design.md)

## Global Constraints

- **排程時間**：夜間全套在台北 00:00，cron 寫 `0 16 * * *`（UTC）。Demo 照舊在台北 02:00，cron `0 18 * * *`。
- **推分支的後端 matrix** 維持 14 個 job：Domain 1、Application 5、WebAPI 8，不含 PostgreSQL。
- **`pg: true` 時的後端 matrix** 是 18 個 job：上面 14 個，加 ApplicationTests PostgreSQL 1 個與 WebAPITests PostgreSQL 1/3～3/3。
- **分片**仍走 `scripts/ci/shard-tests.sh`，不改它的介面。8 份先沿用現有權重，看實測再調。
- **Demo 只部署夜間全套通過的 sha**。只有 `workflow_dispatch` 帶 `force: true` 時略過檢查。
- **公開 repo**：票面、workflow、腳本都不寫公司字串與個人路徑。推分支前照 formwright-ship 第 2 節跑外洩掃描。
- **離線測試**沿用 `scripts/unattended/ci-wait.test.sh` 的寫法：
  - 假 gh 放進 `PATH`。
  - 每個案例印一行 `ok` 或 `FAIL`。
  - 有任何 FAIL 就 exit 1。

## Review Focus

| 情境 | 期望行為 | 測試 |
|---|---|---|
| 夜間對同一個 sha 第二次執行（沒有新 commit 的晚上） | 略過，不重跑、不重複開票 | Task 4 的 `check` job，用 Task 3 的 success 案例 |
| 夜間連續兩晚失敗 | 在既有的開著的 `nightly-fail` 票留言，不開第二張 | Task 4 的 dedupe 測試 |
| gh 查詢失敗、網路錯誤 | 不能當成通過去部署：exit 3，demo-refresh 視同不通過 | Task 3 |
| 這個 sha 沒跑過夜間（00:00 之後又推了 main） | 視為不通過、不部署，不能拿上一個 sha 的結果 | Task 3 的 `no-run` 測試 |
| 分支上手動跑 `full` | 要帶到 PostgreSQL，`workflow_dispatch` 的 `pg` 預設 true | Task 2 的實跑驗證 |

---

### Task 1：後端 matrix 產生器

**Files：**
- Create: `scripts/ci/backend-matrix.sh`
- Create: `scripts/ci/backend-matrix.test.sh`

**Interfaces：**
- Produces: `bash scripts/ci/backend-matrix.sh <pg: true|false>`
  - stdout 是單行 JSON：`{"include":[{name,project,shard,shards[,pg:true]}...]}`，欄位名和現行 gate.yml 的 matrix 相同。
  - 參數不是 true 或 false 時 exit 2。

- [ ] **Step 1：寫失敗的測試** `backend-matrix.test.sh`，用 jq 斷言：
  - `false`：
    - `.include|length == 14`。
    - WebAPITests 有 8 筆，shards 都是 8，shard 是 1..8。
    - 沒有任何 `.pg`。
  - `true`：
    - `length == 18`。
    - `pg` 的有 4 筆，名稱是 `ApplicationTests PostgreSQL`、`WebAPITests PostgreSQL 1/3`～`3/3`，shards 依序是 1、3、3、3。
  - `maybe`：exit 2。
- [ ] **Step 2：** 跑 `bash scripts/ci/backend-matrix.test.sh`，預期 FAIL（腳本還不存在）。
- [ ] **Step 3：** 實作 `backend-matrix.sh`：用 bash 陣列組各筆，再用 `jq -c -n` 輸出。名稱照現行格式，例如 `WebAPITests 3/8`。
- [ ] **Step 4：** 再跑測試，全部 `ok`，exit 0。
- [ ] **Step 5：** commit `ci: 後端 matrix 改由腳本產生，WebAPI 切 8 份、PostgreSQL 可選`

### Task 2：gate.yml 接 matrix 與 workflow_call

**Files：**
- Modify: `.github/workflows/gate.yml`（`on`、`concurrency`、`scope`、`backend.strategy.matrix`、檔頭註解）
- Modify: `docs/ai/testing.md:83-85`（「合併前：gate」段）

**Interfaces：**
- Consumes: Task 1 的 `backend-matrix.sh <pg>`
- Produces: gate.yml 可被 `workflow_call` 呼叫，inputs 是 `full: boolean`、`pg: boolean`。Task 4 用 `uses: ./.github/workflows/gate.yml` 帶 `full: true, pg: true`。

- [ ] **Step 1：觸發條件**
  - `workflow_dispatch` 加 `pg` input（boolean，預設 true）。
  - 新增 `workflow_call`，inputs 是 `full` 與 `pg`（boolean，預設 false）。
  - `concurrency.group` 改成 `gate-${{ github.workflow }}-${{ github.ref }}`，讓夜間呼叫和分支 push 不會互相取消。
- [ ] **Step 2：scope job**
  - 多一個 output `matrix`，內容是 `bash scripts/ci/backend-matrix.sh "$PG"`。`PG` 取自 `inputs.pg`，push 事件沒有 inputs，視為 false。
  - `FULL` 的判斷改成 dispatch 與 call 都認。
- [ ] **Step 3：backend job**
  - `strategy.matrix` 改為 `${{ fromJSON(needs.scope.outputs.matrix) }}`，其餘 step 不動。
  - 檔頭與 timeout 註解改寫：分片數改為新值，並註明「PostgreSQL 只在夜間或手動 full 跑」。
- [ ] **Step 4：改 `docs/ai/testing.md` 的 gate 段**
  - 推分支跑 SQLite 全套，WebAPI 切 8 份。
  - PostgreSQL 雙跑改在夜間。
  - 動到 Persistence.Postgres、migration 或交易的段，合併前手動跑 `gh workflow run gate.yml --ref <分支> -f full=true -f pg=true`。
- [ ] **Step 5：推分支驗證**
  - 先跑外洩掃描再推分支，用 `bash scripts/unattended/ci-wait.sh <sha>` 等結果。
  - 預期最後一行是 `success`；後端 14 個 job，沒有 PostgreSQL；`WebAPITests 1/8`～`8/8` 都在。
  - 記下各 WebAPI 分片的分鐘數。
- [ ] **Step 6：** 跑 `gh workflow run gate.yml --ref <分支> -f full=true -f pg=true`，預期後端 18 個 job 全綠。
- [ ] **Step 7：** commit `ci: gate 推分支只跑 SQLite、WebAPI 切 8 份，可被夜間呼叫`

### Task 3：夜間結果查詢與 Demo 部署前檢查

**Files：**
- Create: `scripts/ci/nightly-passed.sh`
- Create: `scripts/ci/nightly-passed.test.sh`
- Modify: `.github/workflows/demo-refresh.yml`（新增 `verify` job；`image` 加 `needs` 與 `if`；`workflow_dispatch` 加 `force`）
- Modify: `docs/deploy.md`「Demo 每日部署」段

**Interfaces：**
- Produces: `bash scripts/ci/nightly-passed.sh <sha> [要排除的 run id]`
  - 用 `gh run list --workflow nightly.yml --commit <sha> --json databaseId,conclusion,status --limit 20` 查詢。
  - 最近一次（`databaseId` 最大的，不算排除的 run）是 `completed` 而且 `success`：exit 0。較新的失敗不會被更早的成功蓋過（審查後修正）。
  - 最近一次不是 success，或根本沒有紀錄：exit 1。
  - gh 失敗，或回傳不是 JSON：exit 3。
  - Task 4 的 `check` job 也用這支腳本。

- [ ] **Step 1：寫失敗的測試** `nightly-passed.test.sh`，用假 gh 跑以下案例：

  | 假 gh 回傳 | 期望 exit |
  |---|---|
  | success | 0 |
  | 先 failure、後 success | 0 |
  | 先 success、後 failure 或還在跑 | 1 |
  | [failure] | 1 |
  | 空陣列（no-run） | 1 |
  | 只有 in_progress | 1 |
  | gh 本身 exit 1 | 3 |
  | 非 JSON | 3 |

- [ ] **Step 2：** 跑測試，預期 FAIL。
- [ ] **Step 3：** 實作 `nightly-passed.sh`。用 jq 判斷；查詢錯誤（exit 3）和不通過（exit 1）分開。
- [ ] **Step 4：** 跑測試，全部 `ok`。
- [ ] **Step 5：改 demo-refresh.yml**
  - 新增 job `verify`，輸出 `ok`：`force` 為 true，或 `nightly-passed.sh $GITHUB_SHA` exit 0 時，才是 true。
  - 不通過時：
    - summary 寫「main <sha> 的夜間全套沒有通過（或查不到），今晚不部署；見 nightly-fail 票」。
    - job 照樣 exit 0，不讓 workflow 變紅，避免和真正的部署失敗混在一起。
  - `image` 加 `needs: verify`、`if: needs.verify.outputs.ok == 'true'`。`deploy`、`deploy-azure` 本來就 needs image，會一起略過。
- [ ] **Step 6：改 `docs/deploy.md`**
  - 每日部署只部署夜間全套通過的 sha。
  - 緊急時用 `gh workflow run demo-refresh.yml -f force=true`。
- [ ] **Step 7：** commit `ci: Demo 只部署夜間全套通過的 commit`

### Task 4：夜間全套與失敗開票

**Files：**
- Create: `.github/workflows/nightly.yml`
- Create: `scripts/ci/nightly-ticket.sh`
- Create: `scripts/ci/nightly-ticket.test.sh`

**Interfaces：**
- Consumes:
  - Task 2 的 gate.yml `workflow_call`。
  - Task 3 的 `nightly-passed.sh`。
- Produces: `bash scripts/ci/nightly-ticket.sh <sha> <run_url> <失敗 job 清單檔>`

  | 情境 | 動作 | stdout |
  |---|---|---|
  | 已有開著的 `nightly-fail` 票 | 在那張留言 | `commented #<n>` |
  | 沒有 | 開新票，labels `bug,nightly-fail,stage:todo`，標題 `夜間全套失敗：<sha 前 9 碼>` | `created #<n>` |
  | gh 失敗 | 不建票、不留言 | exit 1 |

- [ ] **Step 1：寫失敗的測試** `nightly-ticket.test.sh`。假 gh 依環境變數回應 `issue list`，並把每次呼叫記到 log。案例：
  - 沒有開著的票：
    - log 有 `issue create`，含 `--label bug,nightly-fail,stage:todo` 與標題 `夜間全套失敗：abcdef123`。
    - stdout 以 `created #` 開頭。
  - 已有 #77：log 有 `issue comment 77`、沒有 `issue create`；stdout 是 `commented #77`。
  - `issue list` 失敗：exit 1，log 沒有 create，也沒有 comment。
  - 票內文含 run 連結、sha，以及清單檔的每一行。
- [ ] **Step 2：** 跑測試，預期 FAIL。
- [ ] **Step 3：實作 `nightly-ticket.sh`**
  - 查詢用 `gh issue list --label nightly-fail --state open --json number --jq '.[0].number // empty'`。
  - 內文用 `--body-file`，寫明失敗的 job、run 連結、sha，以及「當晚 Demo 未部署；修好後關票」。
- [ ] **Step 4：** 跑測試，全部 `ok`。
- [ ] **Step 5：寫 `nightly.yml`**
  - 觸發：`schedule: '0 16 * * *'` 與 `workflow_dispatch`。
  - 權限：`permissions: {contents: read, actions: read, issues: write}`。
  - job `check`：`nightly-passed.sh "$GITHUB_SHA" "$GITHUB_RUN_ID"` exit 0 就輸出 `skip=true`；exit 1 或 3 都照跑。
  - job `suite`：
    - `if: needs.check.outputs.skip != 'true'`。
    - `uses: ./.github/workflows/gate.yml`，`with: {full: true, pg: true}`。
  - job `ticket`：
    - `needs: [check, suite]`；全套成功，或 `check` 成功且輸出 `skip=true` 才不開票，其他（失敗、取消、`check` 失敗）都開（審查後修正）。
    - 用 `gh run view ${{ github.run_id }} --json jobs` 取出 conclusion 為 failure 的 job 名稱，寫進清單檔，再跑 `nightly-ticket.sh`。
    - `GH_TOKEN` 用 `github.token`。
- [ ] **Step 6：** commit `ci: 夜間全套（含 PostgreSQL），失敗開 nightly-fail 票`

### Task 5：流程文件與自動駕駛規則

**Files：**
- Modify: `.claude/skills/formwright-ship/SKILL.md`（第 1 節，gate 綠燈的意義）
- Modify: `.plugharbor/unattended.md`（取段規則前加一條）
- 重產 `.agents/` 鏡像（`node .claude/scripts/sync-codex-mirror.mjs`），一起 commit

- [ ] **Step 1：改 formwright-ship 第 1 節**
  - gate 綠燈代表「SQLite 全套、前端、e2e 通過」。
  - 動到 `backend/src/*Persistence.Postgres*`、migration 或交易、鎖的段，合併前加跑 Task 2 Step 4 的手動 full，要綠燈。
- [ ] **Step 2：在 `.plugharbor/unattended.md` 加一條**
  - 每段取段前，先跑 `gh issue list --label nightly-fail --state open`。
  - 有開著的票就先修，照 bug 流程，合併後關票。
  - 修好前不開新段；平行線可照舊跑不相干的修正。
- [ ] **Step 3：** 跑鏡像同步，`git status --short` 確認 `.agents/` 有對應變更。
- [ ] **Step 4：** commit `docs: 上線流程與自動駕駛認得夜間全套`

### Task 6：實際觸發驗收

**Files：** 不改產品檔；暫時分支用完就刪。

- [ ] **Step 1：造一次失敗**
  - 開暫時分支 `tmp/nightly-fail-drill`，在 DomainTests 加一個必定失敗的測試，推上去。
  - 跑 `gh workflow run nightly.yml --ref tmp/nightly-fail-drill`。
  - 預期：`suite` 失敗；`ticket` 開出 `nightly-fail` 票，票內有 run 連結與失敗的 job。
- [ ] **Step 2：** 對同一個 sha 跑 `bash scripts/ci/nightly-passed.sh <sha>`，預期 exit 1。
- [ ] **Step 3：** 再觸發一次 nightly，預期在同一張票留言，沒有開第二張。
- [ ] **Step 4：驗 Demo 擋得住**
  - 跑 `gh workflow run demo-refresh.yml --ref tmp/nightly-fail-drill`。
  - 預期 `verify` 的 `ok` 是 false、`image` 是 skipped，summary 有「今晚不部署」。
- [ ] **Step 5：清理**
  - 關掉演練票，留言「演練」。
  - 刪除暫時分支（本機與遠端）。
  - 確認 GHCR 沒有該 sha 的 `:<sha>` 映像。
- [ ] **Step 6：照 formwright-ship 推上 main，之後觀察**
  - 合併後觀察兩晚：`nightly.yml` 對 main 是 success；`demo-refresh` 的 `verify` 是 true；Demo `/api/version` 等於該 sha。
  - 從 `gh run list --workflow gate.yml` 算前 10 次推分支：gate 牆鐘中位數 ≤15 分鐘，而且沒有分片逾時。

### Task 7：驗收對照與回填

- [ ] 照 lifecycle plugin 的 `skills/implement/references/after.md` 做。
  - 設計文件是上面 **Spec** 欄的路徑。
  - 票：本計畫對應的票，合併後關票，並留言 commit SHA。

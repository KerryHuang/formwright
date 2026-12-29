---
name: formwright-ship
description: Use when a Formwright feature branch or worktree is implemented and reviewed and is ready to go to main — running the gate, leak scan, local walkthrough, and fast-forward push (the Render Demo deploys on a daily schedule, not on push).
---

# Formwright 上線流程

前提：實作完成、審查過（變更超過 300 行或碰權限、資料、公開介面要跨家族審查）。每一步都看結果再往下，失敗就停在那一步。同時有多條線時，先照 `.plugharbor/unattended.md`「波次」接成一條整合分支，下面的步驟整波只做一次。

## 1. Gate（GitHub Actions）

功能分支推上 GitHub 就會跑 `.github/workflows/gate.yml`。repo 是公開的，**推分支前先跑第 2 節的外洩掃描，三項都是 0 才推**（使用者裁決）。

```bash
git push -q -u origin <功能分支>
bash scripts/unattended/ci-wait.sh <sha>
```

- `ci-wait.sh` 背景跑，最後一行 `success` 才算過；之前幾行是各 job 的結論與分鐘數，失敗的 job 另列 `FAILED`。
- 一般分支的綠燈只代表輕量範圍通過：改到後端時跑 DomainTests、ApplicationTests（不含 Demo 產生）並編譯 WebAPITests，改到前端時跑前端三項。**WebAPITests、Demo 產生、Playwright 主線與 PostgreSQL 都沒跑**，留給每晚 00:00 的整測。所以改到 API 或 Demo 產生的段，推之前本機要跑過對應的測試類別。
- 碰到高風險路徑（權限、migration、PostgreSQL、CI 本身）自動跑全套；清單見 `docs/ci.md`「範圍」。其他動到交易或鎖的段，以及修 `nightly-fail` 票的分支，合併前手動跑 `gh workflow run gate.yml --ref <分支> -f full=true -f pg=true`，用 `gh run watch <這次的 run id> --exit-status` 等綠燈（`ci-wait.sh` 只認 sha，可能抓到先前已綠的推送 run）。只改文件不跑。
- 審查與修正期間不推分支，必修與走查發現整批修完才推一次。
- 失敗先看 log（`gh run view <id> --log-failed`）：真的壞就修、推上去重跑；逾時型、單獨重跑會過的照 `docs/ai/testing.md`「異常判讀」處理，重跑用 `gh run rerun <id> --failed`。
- rebase 後先跑 `bash scripts/unattended/ci-wait.sh --reuse <已綠 sha> <新 sha>`：程式碼範圍（`backend frontend shared e2e scripts .github Dockerfile`）和已綠的 commit 相同就印「沿用」直接通過，不同就照常等新 CI。離線測試：`bash scripts/unattended/ci-wait.test.sh`。
- `ci-wait.sh` 一律用主 repo 或最新 main 的版本跑：舊 worktree 裡的舊版不認 `--reuse`（現在的版本遇到不認得的旗標或不是 commit 的 sha 會 exit 2、sha 沒推上遠端會立刻 exit 1，不再卡住輪詢）。
- 本機的 `bash scripts/unattended/gate.sh <worktree>` 只在 GitHub 不能用時當備援。

## 1.5 本機走查（有畫面的改動）

`frontend` 有變更、或後端改到畫面讀的 API 時要做；純後端、純文件跳過。新頁面、新對話框、版面結構改動，或分不清的，在合併前做。文字、欄位與小修正可以先合併：收尾時在票上掛 `ui-check`，每天開第一個新段前對 main 一次走查完（見 `docs/ai/board.md`）。

```bash
bash scripts/unattended/local-demo.sh <worktree 絕對路徑>
```

- 背景跑，等到印出 `READY`。它會用全新 Demo 資料啟動，不碰 `poc.db`；port 5180、9180 被占用時會拒絕啟動，這時不要去停別人的程序，先問。
- 用 `formwright-demo-verify` skill 在 `http://127.0.0.1:9180` 驗這次的改動與四種寬度。
- 要在合併前做的走查，在第一次推分支之前做完，發現的問題併進同一批修正；不要先推再邊等 CI 邊走查，那會多跑一輪。等 CI 時只做額外複驗。
- 驗完用 `kill -TERM "$(cat <worktree>/backend/data/local-e2e.pid)"` 停掉，再確認 5180、9180 沒人在聽。不要強制停背景工作或 `kill -9`：腳本的清理收不到，後端與前端會殘留占埠。

## 2. 外洩掃描

先確認 `LEAK_DENYLIST` 指向 repo 外的私有清單。

```bash
bash scripts/unattended/leak-scan.sh origin/main
```

三項筆數 `diff`、`log`、`names` 都要是 0。`exit 2` 代表清單、範圍或比對有誤，掃描未完成，停在推送前。清單檔不進 repo，掃描只印筆數，不印字串。

## 3. 推上 main（只用 fast-forward）

```bash
git fetch -q && git merge-base --is-ancestor origin/main HEAD && git push -q origin HEAD:main
```

- 不成立就 rebase 到 origin/main；rebase 後 `backend/`、`frontend/`、`shared/` 有變，推上分支讓 CI 重跑，只有文件衝突就不重跑。已推過遠端的分支 rebase 後推到新分支名（例 `feature/<段>-r2`），不 force push。
- 不用 merge commit、不 force push。推完 `git rev-parse origin/main` 確認等於 HEAD。
- 推進 main 的 commit 必須就是 CI 通過的那個 sha（fast-forward 保證這點）。只改文件時 CI 會略過測試（範圍見 `docs/ci.md`），外洩掃描照跑。

## 4. 部署（不等）

推上 `main` 不會部署；`.github/workflows/demo-refresh.yml` 每天台北 02:00 對夜間全套通過的 commit 建映像，再同步部署 Render 與 Azure 備案。所以推完 main 這個流程就結束，不等部署、不在 Demo 上冒煙，畫面由本機走查（1.5 節）驗證。

- 急著讓 Demo 更新：先跑 `gh workflow run nightly.yml` 等通過，再跑 `gh workflow run demo-refresh.yml`（緊急時加 `-f force=true` 略過夜間全套檢查），它會建映像、部署，並等 `/api/version` 的 commit 變成新版，最多 15 分鐘；要冒煙再用 `formwright-demo-verify` 開一次動到的頁面。
- 隔天排程失敗（健康檢查逾時）時，到 Render 看 log；查明是哪個合併造成的才 `git revert` 該 commit 再推，不 reset。

## 5. 收尾

- 進度記在票上：這次合併涵蓋的子票逐張關閉並留言 commit SHA；段票底下的子票全關了才關段票（見 `docs/ai/board.md`）。最後跑一次 `node scripts/ci/board.mjs reconcile`，退出碼 0 才算收完。
- 確認分支已是 origin/main 的祖先後，移除本機 worktree 與分支。遠端功能分支不用手動刪：推上 main 後 `.github/workflows/prune-branches.yml` 會刪掉內容已進 main 的遠端分支，連同 rebase 前的舊名字（使用者 2026-12-12 裁決）。

# Formwright 專案管理改用票務系統（遷移）

日期：2026-12-10。狀態：使用者核可並完成遷移（2026-12-10，93447a5e3；Project 為 `KerryHuang` 的 Project 5）。

遷移時的實數（取代下文寫設計當時的 141／39）：未完成功能項 135（新開 126、沿用既有票 9）、未完成段 83、⛔ 38 處；blocked-by 功能項上 47 條、提升到段上 45 條（`next` 只看段是否被擋，所以段也要掛）；同一列子段之間的依賴不建成自我擋（7 處）。封存檔是兩份 md 遷移當下的完整原文（主控判斷：整份凍結比挑段落搬更不會漏），不只已完成項。

## 意圖

Formwright 的進度散在三處：`docs/roadmap.md`（239 行、約 170 個工作段列、84 列已 ✅）、`docs/feature.md`（513 行：完成 216、未做 141、不做 26）、GitHub 票（開著 37 張）。三邊靠 `.claude/rules/docs.md` 五條使用者裁決與 `scripts/unattended/roadmap-ticket-check.mjs` 對齊。

使用者列出的痛點（2026-12-10，四項全選）：

1. 三邊同步太累：同一件事要改三處，規則多、常漏。
2. 看不出全貌：難回答「在做什麼、接下來是什麼、還剩多少」。
3. 吃 agent context：每次開工讀幾百行，貴又易讀錯。
4. 排序與依賴難調：在 markdown 表格裡調順序、標依賴、拆段很彆扭。

## 目標、非目標、反目標

- 目標：進度只有一個來源；排序可拖拉；依賴是結構化資料；agent 只撈需要的幾筆；人開一個網頁就看得到全貌。
- 非目標：把已完成的歷史搬上 GitHub；改設計文件（`docs/superpowers/specs/`）的角色——設計理由與裁決仍寫在設計文件。
- 反目標（技術上做到但算失敗）：
  - 換了來源，卻還留一份要手動同步的 md（等於三邊變兩邊）。
  - agent 開工時仍要整包拉全部票（context 沒省）。
  - 遷移後未完成項數量對不上（漏項或重複開票）。

## 已定決定

| 決定 | 來源 |
|---|---|
| 唯一來源是票務系統（formwright 用 GitHub Issues＋GitHub Project，方案 A） | 使用者 2026-12-10 |
| 全域規則 `~/.claude/rules/superpowers.md` 改成「專案有設定票務看板（`ticket.project` 或各平台對應設定）就以它為準，否則用 `docs/feature.md`」，不只覆寫 formwright | 使用者 2026-12-10 |
| 216 項已完成不開票，凍結成封存文件 | 使用者 2026-12-10 |
| 專案管理行為要跨 GitHub、GitLab、Gitea、Azure DevOps 一致：通用層放在 plugharbor 的 tickets plugin，formwright 只透過它的共用操作使用，不直接呼叫 `gh` | 使用者 2026-12-10 |
| 先定共用操作與各平台的退回做法，只實作 GitHub；formwright 隨即遷移，GitLab／Azure DevOps 等有專案要用再實作 | 使用者 2026-12-10 |

通用部分（段、領域、排序、取下一段、一致性檢查的共用操作與各平台對應）寫在 plugharbor repo 的 `docs/superpowers/specs/2026-12-10-tickets-planning-ops-design.md`（不同 repo，無法相對連結）；formwright 的遷移排在它的 GitHub 實作上線之後。本文件只管 formwright 的遷移、封存與規則改寫；下面「資料模型」寫的是在 GitHub 上的落地方式。

## 考慮過的做法

| 做法 | 取捨 | 結果 |
|---|---|---|
| A. GitHub Issues＋Project 當唯一來源 | 拖拉排序、原生 sub-issue 與 blocked-by、多種檢視都是現成的；tickets plugin 已接 GitHub 且支援看板同步。代價：約 141 項轉票、查進度要連網、相關規則與 skill 要改寫 | **採用** |
| B. repo 內 `backlog.yml`＋腳本產視圖 | 可離線、有 git 歷史；但票仍在，三邊變兩邊，排序與依賴要自己寫工具 | 不採用：解不了痛點 1、4 |
| C. 只瘦身（封存已完成、拆檔） | 改善痛點 2、3，同步與排序問題原封不動 | 不採用 |

## 資料模型

### 票的種類（label）

| 種類 | label | 來源 | 說明 |
|---|---|---|---|
| 功能項 | `enhancement` | feature.md 的一行未完成項 | 使用者看得到的產品功能 |
| 工作段 | `segment` | roadmap 的一個未完成段（如 fd2、pb1） | 標題 `段 <代號>：<摘要>`；內文放範圍、設計文件連結、排序理由 |
| 雜事、bug | 既有 `bug` 等 | 現有票 | 不掛段也可以 |
| 構想 | 加掛 `idea` | feature 的 💡 項 | 還沒排進任何段 |

主控判斷：個人帳號的 repo 沒有 GitHub issue types，所以用 label 區分。

### 關係

- **段包功能項**：用 GitHub 原生 sub-issue（段是 parent）。tickets 的 reconcile 預設就讀原生 parent 欄位。
- **依賴**：feature 的 `⛔ 等：`（目前 39 處）改成原生 blocked-by 關係，不寫在內文。
- **既有票**：feature 行尾已引用的票號（約 35 張）直接拿來當該功能項，不重開；只補 label、parent、加進看板。

### 階段（Status）

階段的權威是 tickets 的 `stage:*` label（照 `.plugharbor/lifecycle.yml`）。在 lifecycle.yml 設 `ticket.project` 後，ticket-ops 改階段時會同步看板的 Status 欄，人不手改 Status。`ticket.project` 要寫 `owner`、`number`、`field: Status`，以及 `options`（六個階段各對應到看板 Status 的選項名）；缺任何一個對照，ticket-ops 會報錯停下（`ticket_backend.py` 的 `project_option`）。看板 Status 的選項名要和 `options` 一字不差。

| feature 標記 | 階段 |
|---|---|
| 🚧 進行中 | `stage:in-progress` |
| 已掛 `stage:todo` 的既有票 | 維持 `stage:todo` |
| 📋 已規劃（其餘） | `stage:backlog` |
| 💡 構想 | `stage:backlog`＋`idea` |

主控判斷：遷移時不替使用者決定哪些是「近期」。`stage:todo` 只沿用既有票的標記，之後由使用者在看板上拖進 todo。沒有所屬段的功能項不掛 parent、不加 `idea`，在「領域」檢視照樣看得到；`idea` 只留給 💡。

### GitHub Project「Formwright 路線」

建在使用者帳號下，自訂欄位：

- **Status**：backlog／todo／in-progress／in-review／done，由 tickets 同步。
- **領域**（single select）：照 feature.md 現有的區塊標題（核心平台：模組與設計器、進銷存、會計…），一個區塊一個選項。

檢視：

| 檢視 | 內容 | 回答的問題 |
|---|---|---|
| 路線 | table，只列 `segment`，不設排序欄、用手動拖拉順序 | 接下來做哪一段 |
| 看板 | board，依 Status 分欄 | 現在在做什麼 |
| 領域 | table，依「領域」分組、含已關閉 | 各領域還剩多少 |
| 構想池 | 篩 `idea` | 想過但沒排的 |

### 排序

段的開發順序＝「路線」檢視的手動順序，取代 roadmap 表格的列序。排序理由（目前寫在 roadmap「開發順序」「插入的平台段」的裁決條目）：今後的排序裁決以留言記在被移動的段票上，寫明使用者裁決或主控判斷。

⚠️ 未驗證：GraphQL 讀 Project items 時，回傳順序是否等於手動拖拉的順序。實作的第一步先做 spike 驗證；如果不是，退路是加一個數字欄「順序」，拖拉後由腳本重排。

## agent 怎麼讀

- 取下一段：用 tickets 新增的共用操作（暫稱 `next`）列出路線順序中前 N 個未完成且沒被擋的段，附子票與 blocked-by。查詢失敗或可能截斷時不得當成「沒有下一段」。自動駕駛取段、開工前查塔台都改用它。formwright 不自寫 `scripts/pm/next.mjs`。
- 單票細節用 ticket-ops 的 `get`；全貌給人看 Project 網頁，agent 不整包拉。
- `scripts/unattended/roadmap-ticket-check.mjs` 和它的測試一起刪掉。tickets 的 `reconcile.py` 不能直接替代：它預設讀 `docs/feature.md`、`docs/todo.md` 行尾的 `#n` 去比票，md 換成說明後會比到空集合，照樣回 0。
- 一致性檢查也放進 tickets（reconcile 加「沒有清單、只比看板」的模式），檢查三件事：每張 open 票的階段和看板 Status 一致；段已關時，子票也全關；open 的功能票都在看板上。查回 0 張票或查詢可能截斷時回退出碼 3，不回 0。formwright 不自寫 `scripts/pm/check.mjs`。

## 退場與封存

| 檔案 | 處置 |
|---|---|
| `docs/feature.md` | 已完成項與「決定不做」原樣搬到 `docs/archive/feature-2026-12.md`，凍結不維護；原檔換成幾行說明，指向 Project 與封存檔 |
| `docs/roadmap.md` | ✅ 段、階段概況、開發順序與歷次裁決原樣搬到 `docs/archive/roadmap-2026-12.md`；原檔換成說明 |
| `docs/todo.md` | 「近期可開工」改由 `stage:todo` 表示；原檔換成說明 |

主控判斷：原檔留成幾行說明而不直接刪，原因有二：幾十份舊 spec 和 plan 裡的連結不會斷；agent 照習慣打開時會被導向新來源。舊文件內的連結不逐一改。

## 遷移做法

一次性腳本放 `.tmp/20261210-pm-migrate/`，不進 repo。

1. **解析（dry-run）**：讀 feature.md 與 roadmap.md，產出對照表 JSON：每個未完成項的標題、領域、階段、所屬段、依賴、既有票號。印出計數，並與 grep 實數比對（未完成 141、依賴 39、未完成段列數）；對不上就停。
2. **使用者過目**對照表裡歸不進段的項目與模糊依賴，裁決後再套用。
3. **套用**：建 label 與 Project 欄位，再開票、建 sub-issue 與 blocked-by、加進看板、設領域與順序。每張票內文帶標記 `<!-- fw-migrate:<穩定 id> -->`，重跑時跳過已建的（可冪等重跑）。
4. **驗證**（見驗收）通過後，再封存兩份 md、改規則與 skill。

## 要跟著改的地方

repo 內：

- `AGENTS.md`「工作方式」「文件落點」與票的段落。
- `.claude/rules/docs.md`：刪掉 feature、roadmap 的五條裁決，改寫成新流程。
- `.claude/skills/formwright-ship/SKILL.md`：上線後改成關票留 SHA、段票全關才關段，不再改 md。
- `.claude/rules/review-checklist.md` 和其他 `.claude/` 內提到 roadmap、feature、todo 的地方：判定基準是 `grep -rn "roadmap\.md\|feature\.md\|todo\.md" .claude AGENTS.md README*.md CONTRIBUTING.md`，除封存說明外不得殘留舊流程指示。
- 改完跑 `node .claude/scripts/sync-codex-mirror.mjs` 重產 `.agents/`。
- `.plugharbor/lifecycle.yml` 加 `ticket.project`。

repo 外：

- 全域規則 superpowers.md：本機 `~/.claude/rules/superpowers.md` 是 plugharbor `setup/home` 裡的 `rules/superpowers.md` 的安裝副本（2026-12-10 比對內容相同）。來源在 plugharbor，改那份再重裝；只改本機，下次重裝會被蓋回去。改成「有 GitHub Project 就以它為準」。
- auto-memory：`check-before-dispatch-tower`、`formwright-decisions-in-repo` 改寫成查 Project／tickets 的 `next`。
- plugharbor 裡預設 `docs/feature.md`／`docs/roadmap.md` 的地方（2026-12-10 grep）：agent-ops `unattended`（autopilot 從 roadmap 取段）、agent-ops `tower`（land-check 對 feature.md 的 🚧／`[x]` 發警告，並把這三份當共用跑道）、tickets 與 lifecycle 的 `feature-checklist`、workspace `commit` 的 pre-commit checks。這些屬於別的專案，照工作卡 `route` 交辦（全域規則也一樣：先改 plugharbor 的來源，再重裝到本機，不只改本機）：讓它們在「專案有設定票務看板」時改走票與看板。formwright 的遷移排在 tickets 的 `next` 與只比看板的一致性檢查上線之後；agent-ops 的 unattended、tower 若還沒跟上，formwright 的 AGENTS.md 先寫明覆寫（自動駕駛取段改用 tickets 的 `next`，tower 的 feature.md 警告不予理會）。

## 驗收

1. 套用前後計數一致：未完成功能項 141 → 對應票（新開＋沿用既有）141；依賴 39 → blocked-by 39；未完成段 → `segment` 票數相同。數字用腳本從 GitHub 實查，不採信遷移腳本自報。
2. tickets 的 `next` 回傳的第一段，等於遷移前 roadmap 表格中第一個未 ✅ 的段。
3. tickets 的一致性檢查（只比看板模式）退出碼 0；再故意把一張測試票的看板 Status 改錯，確認它回 1。
4. 上一節的 grep 判定基準沒有殘留舊流程指示；鏡像已重產。
5. 用無害操作實跑一次：開一張測試票 → 掛到段下 → 改階段 → 看板 Status 有跟著變 → 關票。

## 留給實作者

- 領域選項的正式名稱（以 feature.md 區塊標題為底，可微調）。
- 封存檔標頭的寫法。

## 風險

- 查進度要連網，GitHub API 有速率限制：`next` 失敗回退出碼 3，不當成「沒有工作」。
- repo 是公開的，票也公開：開票內文照公開 repo 規則（不寫公司字串、絕對路徑、內網 IP）。遷移前用外洩掃描檢查對照表。
- 一次開約百張票會洗 repo 通知：預期內，只發生一次。

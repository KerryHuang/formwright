# Formwright（表匠）— 給 AI agent 的專案規範

所有 AI 工具（Claude Code、Codex、其他）共用這一份，指示內容只寫在這裡。Claude Code 透過根目錄 `CLAUDE.md` 的一行 `@AGENTS.md` 讀到它（上層目錄有 `CLAUDE.md` 時，Claude Code 不會自動載入 `AGENTS.md`）；`CLAUDE.md` 只放那一行，不放副本。

## 宗旨（設計與實作前先對照）

Formwright 是**動態模組設計系統**：核心不變，模組要能全自主定義。客戶在設計器裡定義模組、欄位、規則、流程、報表、權限；CRM、進銷存、MES 等應用程式只是一包用這些定義組成、客戶可以自己打開來改的設定，不必找開發商。

ERP 是產品目標，也是核心的壓力測試：做不出來的地方，就是核心缺的能力，要補成通用能力，不是替那個應用程式寫特例。目標客戶是 50 人以下的小型企業，只做簡單版 ERP。

依據：`docs/superpowers/specs/2026-11-06-erp-roadmap-design.md` 的「目的」「已定決定」「鐵則」。

## 鐵則

1. **ERP 邏輯不寫死。** 程式裡只放平台機制；業務邏輯一律是資料（模組、欄位、規則、流程、報表、權限的定義）。
2. **業務政策要能設定，不寫成程式常數**（使用者裁決）：數量上限、預設值、天數與時間規則、通知對象、特定模組或應用程式代碼的特例分支、寫死的群組／角色／狀態代碼，都要由系統管理員或設計者設定。
   - 可以寫死、但要列清單讓使用者看過：資料完整性守衛（被引用的欄位不能刪或停用）、安全與權限檢查、格式與長度等技術限制。
   - 畫面呈現方式（按鈕隱藏或灰色）不屬於這條。
   - 同一個上限或預設值不准在 Domain、Application、前端各寫一份；集中成單一來源，前端從 API 取得。
3. **檢驗方式：** 同一個能力至少要有兩個不相干的應用程式用得上。
4. **空系統永遠是合法起點：** 不開任何應用程式時平台照常可用；平台任何功能都不能依賴特定應用程式存在。
5. **沿用核心反目標：** 不做執行期 DDL、權限不 fail-open、不替個別模組手寫頁面、驗證不只做在前端。
6. **以 ERP 慣例設計：** 主檔全系統一份；設計新應用程式時盤點和既有應用程式重複的主檔與單據；每份應用程式或功能設計都要有「ERP 對照」一節，以 `docs/superpowers/specs/2026-11-10-erp-data-model-design.md` 為準。

設計、計畫、審查時用 `formwright-purpose-check` skill 逐項檢查。

## 架構地圖

目錄、啟動、測試指令見 `CONTRIBUTING.md`。重點：

- 後端 `backend/src`：`Domain`（欄位型別、公式、條件，純函式）→ `Application`（MediatR handler，依功能分在 `Dynamic/<功能>Service/`；後端訊息走 `Common/Localization/IMessageCatalog`）→ `Persistence`（EF Core，SQLite 與 PostgreSQL 兩種 provider：共用的 repository、SQLite 專屬類別與 migration、種子；PostgreSQL 專屬的交易、鎖、模型調整與 migration 在 `Persistence.Postgres`，依 `Database:Provider` 二選一）→ `WebAPI`。
- 前端 `frontend/src`：`domain`（型別、規則引擎）、`application`（查詢）、`presentation`（動態表單、列表、設計器，依功能分資料夾）、`pages`、`i18n`（語系載入與設定；內建介面文字在 `shared/i18n/`）。
- 內建應用程式套件：`backend/apps/*.app.json`。
- 前後端共用的判斷案例：`shared/`（規則語意以 `rule-cases.json` 為準，兩邊測試都跑）；內建語系的介面文字與語系資訊在 `shared/i18n/<code>/{ui,locale}.json`（後端內嵌、前端只打包繁中）。
- 2026-11-16 起程式碼從 `poc/` 移到根目錄，舊計畫與設計文件中的 `poc/...` 即現在根目錄下的同名路徑。

依路徑自動載入的細則在 `.claude/rules/`（後端、前端、套件、文件各一份）；改那些目錄前先讀對應的那份。

## 工作方式

- **先說驗收方式再動手**；修 bug 先寫重現的失敗測試。
- **交回與審查前對照自查表**：`.claude/rules/review-checklist.md` 列出審查最常退回的八類必修。
- **只跑相關測試**：`dotnet test <測試專案> --filter <類名>`；全套與 gate 一次只跑一個，不和其他吃 CPU 的測試並行；例外是窄範圍 vitest 加 `--maxWorkers=2` 可以同時跑（使用者裁決）。細節見 `docs/ai/testing.md`。
- **上線流程**（gate → 本機走查 → 外洩掃描 → fast-forward 推 main；Demo 每天 02:00 排程部署，推完不等部署）用 `formwright-ship` skill；瀏覽器驗證用 `formwright-demo-verify` skill。
- **流程主從**：自動駕駛（`agent-ops:unattended`）時照它的流程——設計夠細就不另寫實作計畫、不審計畫，整段交一個實作者；業務邊界複雜的設計題先由 `lifecycle:domain-advisor` 審。使用者在場手動開工才走 `lifecycle:implement`（使用者裁決）。
- **能並行就並行、能合批就合批**（使用者 2026-12-22 裁決，求快）：彼此沒有共用檔（清單見 `.plugharbor/unattended.md`「不並行的工作」）的工作各開 worktree 同時做，交付線不設條數上限；同一 area、會改同一批檔、或規模小的票合成一批，一次實作、一次審查、一次 CI。CI 不為單一小項單獨跑：等同批或同線的修正、權重調整一起推再跑；修正輪也是累積成一個 commit 範圍再推。本機重測試照舊經測試鎖排隊。
- **有畫面的改動**合併前要在本機（`scripts/unattended/local-demo.sh`）的 390、820、1366、1920 四種寬度驗過，不得橫向捲動。
- **git**：逐檔 `git add`，不用 `-A`／`.`、不用 `--no-verify`、不 force push、不 merge commit。
- **Demo 資料**：有使用者看得到的功能或行為的段，合併前 Demo 種子要能示範成功路徑與主要失敗分支（被擋、退回、停用、個人化）；純後端、維運段在交付說明寫「無可示範」。改種子前照 `.claude/rules/backend.md` 先 grep 既有斷言（使用者裁決）。
- **票（tickets plugin 試用，2026-11-20 起）**：
  - 新發現的待辦（審查建議、CI 偶發失敗、實測 bug）用 `tickets:triage` 或 `tickets:ticket-create` 開成 backlog 票；工作段順序只認 GitHub Project「Formwright 路線」（見 `.claude/rules/docs.md`）。
  - 票隨工作改階段（升進「近期可開工」→ todo、開做 → in-progress）；合併後關票並留言 commit SHA。
  - 用 tickets 遇到問題（卡住、做法不對、文件與行為不符），在 `KerryHuang/plugharbor` 開 issue，label `from:formwright`、`plugin:tickets`，內文寫重現步驟、tickets 版本、預期與實際（照外洩規則）；擋住產線的加 `blocker`，並用 ListAgents 找 plugharbor 的 tickets 回饋 worker，SendMessage 告訴它「有 blocker #N」。開完繼續做別的。
  - 段開工前跑 `claude plugin marketplace update plugharbor && claude plugin update tickets@plugharbor --scope project`，再 `/reload-plugins`；失敗就照舊版跑，記進回來報告。
  - 在 pi 跑時的對照：pi 直接讀 plugharbor 的工作目錄，更新是 `git -C <plugharbor 目錄> pull --ff-only` 再 `/reload`；ListAgents／SendMessage 換成 `subagents_list`／`subagent_send`（在 claude-bridge 下先用 tool_search 載入，或從 codemode 呼叫）。
  - pi 的專案設定（`.pi/settings.json`、`.pi/mcp.json`）只放本機、不進 git；Claude 端專案 hooks 與 `.claude/rules` 由 `.claude/scripts/pi-hooks.ts` 接到 pi。

## 文件落點

- 進度與規劃：GitHub Project「Formwright 路線」是唯一來源（段票、功能票、階段、順序、依賴），經 `tickets:ticket-ops` 操作；取下一段用它的 `next`，細節見 `.claude/rules/docs.md`。`docs/feature.md`、`docs/roadmap.md`、`docs/todo.md` 已凍結封存（`docs/archive/`），不再更新。
- 裁決：寫回對應的設計文件；功能討論與規劃結果開成票（功能項掛到段底下、構想加 `idea`）。
- 使用者看得到的行為改變：同步 `docs/manual.md`。
- 官網內容跟著產品迭代更新（使用者 2026-11-21 裁決）：段上線時，若改到官網寫到的能力、應用程式狀態（規劃中 → 已完成）、部署方式或試用說明，同一段一起改官網；官網只寫已上線的事，規劃中的明標「規劃中」。官網原始檔在 `site/`（純靜態網頁），推上 main 改到 `site/**` 就由 `.github/workflows/site.yml` 部署到 GitHub Pages（`https://kerryhuang.github.io/formwright/`）；有畫面的改動同樣驗四種寬度與淺色、深色兩種主題。
- 不屬於產品功能的跨 session 雜事（bug 調查、開發流程、清理）：開 GitHub backlog 票；升進「近期可開工」就改成 `stage:todo`。
- 站內連結用相對路徑。

## 公開 repo

- 不得寫入公司名稱或公司相關字串（連防外洩的掃描指令也不寫出字串）、個人絕對路徑（`/Users/...`）、內網 IP。
- Demo 資料（人名、公司、地點）全部虛構。

## AI 設定的來源與副本

- 來源只有 `.claude/`（skills、rules、hooks、scripts）。
- `.agents/skills/`、`.agents/rules/` 是腳本產生的副本，給 Codex 等工具讀；**不要手改**，改 `.claude/` 後由 SessionStart hook 或 `node .claude/scripts/sync-codex-mirror.mjs` 重產並一起 commit。

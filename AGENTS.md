# Formwright（表匠）— 給 AI agent 的專案規範

Claude Code、Codex、agy 共用這一份。根目錄 `CLAUDE.md` 只放 `@AGENTS.md`。開發、取票與交付都能直接用專案命令，不要求安裝或更新 Plugharbor。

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

設計、計畫、審查時逐項檢查上述鐵則，專案自帶的 `formwright-purpose-check` 可協助核對。

## 架構地圖

目錄、啟動、測試指令見 `CONTRIBUTING.md`。重點：

- 後端 `backend/src`：`Domain`（欄位型別、公式、條件，純函式）→ `Application`（MediatR handler，依功能分在 `Dynamic/<功能>Service/`；後端訊息走 `Common/Localization/IMessageCatalog`）→ `Persistence`（EF Core，SQLite 與 PostgreSQL 兩種 provider：共用的 repository、SQLite 專屬類別與 migration、種子；PostgreSQL 專屬的交易、鎖、模型調整與 migration 在 `Persistence.Postgres`，依 `Database:Provider` 二選一）→ `WebAPI`。
- 前端 `frontend/src`：`domain`（型別、規則引擎）、`application`（查詢）、`presentation`（動態表單、列表、設計器，依功能分資料夾）、`pages`、`i18n`（語系載入與設定；內建介面文字在 `shared/i18n/`）。
- 內建應用程式套件：`backend/apps/*.app.json`。
- 前後端共用的判斷案例：`shared/`（規則語意以 `rule-cases.json` 為準，兩邊測試都跑）；內建語系的介面文字與語系資訊在 `shared/i18n/<code>/{ui,locale}.json`（後端內嵌、前端只打包繁中）。
- 2026-11-16 起程式碼從 `poc/` 移到根目錄，舊計畫與設計文件中的 `poc/...` 即現在根目錄下的同名路徑。

改檔前按路徑讀 `.claude/rules/`。後端讀 `backend.md`，前端讀 `frontend.md`，應用程式套件或 Demo 種子另讀 `app-packages.md`，文件與 README 讀 `docs.md`。宿主已載入相同內容時不重讀。

## 工作方式

- **先說驗收方式再動手**；修 bug 先寫重現的失敗測試。
- **交回與審查前對照自查表**：`.claude/rules/review-checklist.md` 列出審查最常退回的八類必修。
- **只跑相關測試**：`dotnet test <測試專案> --filter <類名>`；全套與 gate 一次只跑一個，不和其他吃 CPU 的測試並行；例外是窄範圍 vitest 加 `--maxWorkers=2` 可以同時跑（使用者裁決）。細節見 `docs/ai/testing.md`。
- **上線流程**見 [CI 與交付](docs/ci.md)，外洩掃描、gate、本機走查和 fast-forward 的要求不因工具而變。專案自帶 `formwright-ship`、`formwright-demo-verify` 可輔助執行。
- **流程主從**。手動開工先核對需求、設計及驗收方式，可選 `lifecycle:implement`。無人值守依 `.plugharbor/unattended.md`，可選 `agent-ops:unattended`。設計夠細就直接按段實作，不重跑規劃。業務邊界複雜時先審設計，可選 `lifecycle:domain-advisor`。
- **能並行就並行、能合批就合批**（使用者 2026-12-22 裁決，求快）：彼此沒有共用檔（清單見 `.plugharbor/unattended.md`「不並行的工作」）的工作各開 worktree 同時做，交付線不設條數上限；同一 area、會改同一批檔、或規模小的票合成一批，一次實作、一次審查、一次 CI。CI 不為單一小項單獨跑：審查與修正期間只跑本機相關測試，必修與走查發現整批修完才推分支（使用者 2026-12-29 裁決）。本機重測試照舊經測試鎖排隊。
- **CI 分兩級**（使用者 2026-12-29 裁決）：一般分支只跑輕量 gate，WebAPITests、Demo 產生、瀏覽器主線與 PostgreSQL 留給每日整測；碰到高風險路徑自動跑全套。清單見 [CI 流程](docs/ci.md) 的「範圍」。改到 API 或 Demo 產生的段，推之前本機要跑過對應的測試類別。
- **有畫面的改動**都要在本機（`scripts/unattended/local-demo.sh`）的 390、820、1366、1920 四種寬度驗過，不得橫向捲動。新頁面、新對話框、版面結構改動在合併前驗；文字、欄位與小修正可以先合併、票上掛 `ui-check`，每天開第一個新段前對 main 一次驗完。分不清就當大改動（使用者 2026-12-29 裁決）。
- **git**：逐檔 `git add`，不用 `-A`／`.`、不用 `--no-verify`、不 force push、不 merge commit。
- **Demo 資料**：有使用者看得到的功能或行為的段，合併前 Demo 種子要能示範成功路徑與主要失敗分支（被擋、退回、停用、個人化）；純後端、維運段在交付說明寫「無可示範」。改種子前照 `.claude/rules/backend.md` 先 grep 既有斷言（使用者裁決）。
- **票務**。新待辦開 backlog 票，開工、關票與對帳依 [票務操作](docs/ai/board.md)。可選用 tickets。若試用時發生問題，附版本、重現步驟與預期結果，按外洩規則在對應的 Plugharbor 專案回報（標記 `from:formwright`、`plugin:tickets`，阻塞另加 `blocker` 並通知負責人）。
  - pi 的專案設定（`.pi/settings.json`、`.pi/mcp.json`）只放本機、不進 git；Claude 端專案 hooks 與 `.claude/rules` 由 `.claude/scripts/pi-hooks.ts` 接到 pi。

## 文件落點

- 進度與規劃：GitHub Project「Formwright 路線」是唯一來源（段票、功能票、階段、順序、依賴），取下一段用 `node scripts/ci/board.mjs next`，細節見 `.claude/rules/docs.md`。`docs/feature.md`、`docs/roadmap.md`、`docs/todo.md` 已凍結封存（`docs/archive/`），不再更新。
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
- `.agents/skills/`、`.agents/rules/` 是給其他宿主讀的副本，不手改。改 `.claude/` 的來源後在根目錄執行 `node .claude/scripts/sync-codex-mirror.mjs`，核對差異並一起 commit。刪除或改名時逐檔確認舊副本歸屬後再移除。

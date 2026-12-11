---
paths:
  - "frontend/**"
trigger: always_on
---

# 前端（Vue 3＋Quasar＋bun）

- **畫面由模組定義動態產生**（AGENTS.md 鐵則 2、5）：前端的寫法是讀 schema 與 API 回傳的上限、預設值；不寫 `moduleKey === '...'` 分支，也不另存一份常數。
- **i18n**：內建介面文字在 `shared/i18n/{zh-TW,en-US,th,vi}/ui.json`（前端以 alias `shared/...` import），四語鍵集合必須一致，維持既有單行 JSON 格式；前端只打包繁中，其他語系執行期從 `GET i18n/ui/{code}` 載入（`src/i18n/ui-messages.ts`、`startup.ts`），元件不要 import 其他語系的 JSON，一次產生多語文字前先 `ensureLocaleMessages`；訊息含 `@`、`{`、`}`、`|` 要用 vue-i18n 字面量寫法（`locales.vitest.spec.ts` 會編譯檢查）。新增句子要給四語，不留中文當英文。
- **RWD**（四種寬度見 AGENTS.md）：可捲動容器（`scroll` 加 `max-height`）裡用 Quasar `column` 時一定加 `no-wrap`，否則內容超高會折成第二欄往右溢出。
- **無障礙**：輸入框要有可讀名稱（`label` 或 `aria-label`），只靠 placeholder 不算。
- **domain 層不依賴 UI 框架**（使用者 2026-12-02 裁決，保留將來換框架只重寫畫面的退路）：`src/domain/` 正式程式碼只 import domain 內的檔與 `shared/`，型別 import 不限；要用 `src/i18n` 等其他層的值，改由呼叫端傳入（語系清單走 `domain/dynamic/locale-source.ts`，由 `src/i18n/locale-settings` 載入時提供；翻譯收 `t` 參數）。`src/domain/framework-free.vitest.spec.ts` 守住，既有例外列在檔內名單，清掉一處就刪一行。
- **測試**：vitest；跟後端測試或 gate 同時跑時加 `--maxWorkers=2`。改完跑相關 spec 與 `bun run typecheck`。
- **畫面通則**（使用者 2026-11-20 裁決，從個案提升為規範）：
  - 清單在手機寬度（390）改用卡片呈現，不用會在表格內橫捲的表格；操作鈕放卡片下方。
  - 受政策上限限制的「新增」動作，在生效值讀回之前先停用，也不顯示「最多 N 個」提示。
  - 前端只在「送出一定會被後端擋」時先擋；其餘情況照常送出，顯示後端訊息。權限合併、可見性這類規則以後端算好的結果為準，前端不重算一份。
  - 高風險設定（例如系統權限）只在使用者真的改了那一區才送出，不在每次存檔時一起送，避免多出空的高風險稽核。
  - 「新增」對話框只放基本資料；成員、權限這類關聯設定，建好之後在「編輯」時再設定。
- **時間顯示**（使用者 2026-11-20 裁決）：系統自記的時間（稽核、維運、歷程）與日期篩選一律照「營運時區」，不用瀏覽器時區；時間旁標示時區（例 +08:00）。例外：存成牆上時間、沒記時區的欄位（歷程、列表的建立與修改時間）不標，避免改時區後標錯。由 `IBusinessTime.Now` 寫入、JSON 不帶 `Z` 的都屬這類，經 `formatLocalMinute` 原樣顯示：簽核的送出、處理、期限、動作時間，通知、事件結果、變更紀錄開關、任務留言的時間（#271，2026-12-11 查證）；帶 `Utc` 的維運欄位才走 `ops-format.ts` 的 `formatTime`。
- **停用的現值**（使用者 2026-11-20 裁決）：下拉只列啟用的選項；已存的值之後被停用時，仍列出該項並標「已停用」，只能維持、不能新選，讓人看得到現在的設定。

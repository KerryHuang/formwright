---
name: formwright-demo-verify
description: Use when checking a Formwright change in a browser — on a local Demo (http://127.0.0.1:9180, before merge) or the live Demo site (https://formwright-demo.onrender.com, after deploy) — or reproducing a reported UI problem.
---

# Formwright Demo 實機驗證

兩個場地，步驟相同：

- **本機**：`http://127.0.0.1:9180`，用 `scripts/unattended/local-demo.sh` 啟動。大的畫面改動在合併前做；小改動合併後掛 `ui-check`，每天對 main 一次驗完、通過就拿掉標籤。這是主要驗證。
- **線上**：`https://formwright-demo.onrender.com`。每天台北 02:00 排程部署夜間全套通過的 commit（推 main 不會部署）；要當天冒煙，先跑 `gh workflow run nightly.yml` 等通過，再跑 `gh workflow run demo-refresh.yml`。

## 規則

- **登入只用登入頁「Demo 帳號（點一下直接登入）」按鈕**，絕不在帳號密碼欄位輸入任何東西，不建立帳號。
- 只驗證、不存資料；需要改資料才能驗的項目，先確認 Demo 每次部署會重建再做，並在回報說明。
- 一個瀏覽器分頁做到底，不另開新分頁。

## 步驟

1. 開要驗的頁面；被導到登入頁就按對應角色的 Demo 按鈕。換頁用整頁導航，不在同一段腳本裡 pushState 換頁（會讀到舊 schema）。
2. **等畫面長出來再查**：查 DOM 前等 2–3 秒或等到指定文字出現；查不到元素先重試一次，別急著判定失敗。
3. 驗這次改動的行為：讀畫面文字、`aria-checked`、`data-testid`，必要時截圖。
4. **四種寬度**：390×844（手機）、820×1180（平板）、1366×768（筆電，矮螢幕最容易露出問題）、1920×1080（桌機）。
   - 每換一次寬度頁面會重載，要重新打開對話框或分頁再量。
   - 頁面：`document.documentElement.scrollWidth` 不得大於視窗寬。
   - 對話框與可捲動容器也要量：`scrollWidth` 不得大於 `clientWidth`（只量整頁會漏掉對話框內部溢出）。
   - 量測用 `scripts/unattended/rwd-check.js`（整個函式貼進 `evaluate_script`）：回傳的 `failed` 必須是 false，true 就算走查沒過，`failures` 逐項列原因。
     - 判失敗：整頁橫捲、對話框（`.q-dialog *`）橫捲（任何寬度）；頁面容器橫捲（390、820）。1366、1920 的 `innerOverflow` 仍逐項判斷。
     - 第一個參數是路徑清單（用 pushState 換頁，只拿來量版面，不拿來驗資料或 schema 行為）；**對話框打開時傳空陣列 `[]`**，只量目前畫面。
     - 第三個參數是量測目標 selector（預設 null）；**量對話框時傳 expect `'.q-dialog'`**（`[]`、第二個參數、`'.q-dialog'`），對話框沒打開或沒畫出來就判失敗。
     - 第二個參數列刻意橫捲的容器 selector（例：寬報表 `['.report-table-scroll']`），回報寫明列了哪些、為什麼；一般列表不得列入。
     - 有箭頭的分頁列（`q-tabs` 開了 `mobile-arrows`）腳本固定放行、列在 `allowed`，不必另外帶；走查時看得到左右箭頭即可。沒開手機箭頭的分頁列橫捲仍判失敗。
5. **收尾**：清掉 emulate、導回 `about:blank`；若切過語系，把 `formwright.locale` 改回 zh-TW。

## 回報

逐項寫：帳號、頁面、看到什麼、四種寬度結果；沒驗到的寫「未驗證」與原因（例：Demo 沒有對應資料）。

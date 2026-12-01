# 記錄歷程標示「經 AI」的寫入

票號：#81 · 狀態：已實作（2026-12-01） · 2026-12-01
> 實作前檢查：✅ 2026-12-01（內容 c4121fa3）

## 起因

AI 透過 MCP（mcp2a 的 `create_record`、`update_record` 等工具）寫入記錄時，記錄歷程記在權杖擁有者名下，畫面上和本人親手存的一模一樣。要知道是不是 AI 改的，只能到稽核頁把來源管道選「MCP」，再從呼叫參數找記錄 id；稽核預設只留 365 天（`ops.auditRetentionDays`）。

mcp2a 時使用者裁決（2026-11-21，D7）這段先不標、另開票 #81；現在使用者要求處理。`Dynamic_RecordHistory` 沒有來源欄，要標一定要加 migration（[MCP 設計](2026-11-11-mcp-server-design.md) §8.1、[mcp2a 計畫](../plans/2026-11-11-mcp-server-mcp2a.md) D7）。

## 目標

- 目標：
  - 歷程每一列記下寫入的來源管道；AI（MCP）寫入的列在歷程畫面標「經 AI」，畫面寫入的不標。
  - 讀歷程的 API（含 MCP 的 `get_record_history`）回傳來源，AI 也看得出哪些是 AI 改的。
- 非目標：
  - 不補標功能上線前的舊歷程（舊資料沒有來源，無從得知）。
  - 不加 OperationId、不把歷程串到稽核列或事件事實（MCP 設計 §8.1 的 operation id 串接另議）。
  - 不改歷程的權限、欄位遮罩、分頁、顯示的使用者（仍是權杖擁有者）。
  - 不加依來源篩選歷程。
- 反目標：
  - 另造一套「來源」列舉：會和稽核的來源管道分岔，日後新增管道要改兩處。
  - 讓前端自己猜來源（例如看使用者或時間）：來源只能由後端在寫入當下記下。

## 限制

- 權限照舊、不 fail-open：讀歷程仍走 `RecordReadGate` 與欄位可見性過濾；來源欄只是多一個值，看不到的列照樣不回。
- 舊資料：功能上線前的歷程來源為空，顯示上與畫面寫入相同（不標），列已知限制。
- 相容性：SQLite 與 PostgreSQL 各一個同名 migration；只加可空欄，不改既有資料、不加索引（沒有依來源查詢）。
- 歷程只有一個寫入點（`RecordHistoryWriter.Add`），所有寫入路徑（建立、修改、刪除、明細列、參照清空、附件、匯入、轉換）都經過它。
- MCP 寫入在同一請求內觸發的連帶寫入（規則動作、參照清空、彙總以外的連動）也在 MCP 通道內，一樣標「經 AI」：它們是那次 AI 寫入造成的。

## 做法比較

- 做法 A：歷程表加可空的 `Channel` 欄，沿用稽核的 `AuditChannel` 列舉，寫入時取 `AuditOrigin.Channel`。優點：單一來源、一個寫入點改一行；日後新管道自動有值。缺點：要一個 migration。
- 做法 B：歷程表加 `OperationId`，畫面查歷程時去稽核表找同一個 operation 的來源。優點：能串到稽核細節。缺點：稽核 365 天後清掉就斷；查歷程要多查一張表；稽核目前也沒有記錄層的 operation id，要一起改。
- 做法 C：不加欄，查歷程時用（使用者、時間）去比對稽核的 MCP 寫入列。缺點：同一秒畫面與 AI 同時寫會誤判；稽核清掉就失效。
- 選擇：做法 A。最簡單、資料自足、不受稽核保留天數影響。

## 決定

- D-01 歷程表 `Dynamic_RecordHistory` 加可空欄 `Channel`，型別沿用稽核的 `AuditChannel`（`Ui`、`Mcp`、`Job`、`OpsCenter`），存字串、長度 20；新寫入一律填值，上線前的舊列保持 null。否決：不可空＋預設 `Ui`（會把上線前的 AI 修改謊稱成畫面寫入）；另造列舉（違反單一來源）。（拍板：證據——票 #81「以既有稽核來源管道為準」、`AuditChannel` 已是稽核的來源管道）
- D-02 寫入時取 `AuditOrigin.Channel`：MCP 閘門（`McpGateMiddleware`）驗完權杖已開 `Mcp`、排程工作開 `Job`、其餘預設 `Ui`；不讀 `IRequestChannel`。否決：讀 `IRequestChannel`（只分 Ui／Mcp，排程會被記成 Ui，和稽核不一致）。（拍板：證據——`AuditLog.Build` 也取 `AuditOrigin.Channel`）
- D-03 歷程 API（`RecordHistoryResponse`）多一個 `Channel` 欄，值是小寫開頭的代碼 `ui`、`mcp`、`job`、`opsCenter`，舊列為 null；MCP 的 `get_record_history` 沿用同一個回應型別，一起帶出（AI 代權杖擁有者讀，本人在畫面上也看得到，不放寬可見範圍）。否決：只回布林 `ViaAi`（日後其他管道要再改介面）；MCP 輸出拿掉（要另做回應型別，AI 反而答不出哪些是 AI 改的）。（拍板：顧問，待使用者確認）
- D-04 畫面只在 `Channel == mcp` 時標「經 AI」，其他來源（含 null）不標。否決：所有非畫面來源都標（排程、維運中心目前不寫業務記錄，文案與測試做了也看不到）。（拍板：顧問，待使用者確認）
- D-05 標記是使用者名稱旁的小標籤「經 AI」：桌機表格放在「使用者」欄名稱後面，手機卡片放在底部「使用者・時間」那一行；標籤帶說明「透過 AI 連線（MCP），以這位使用者的權杖寫入」（滑過顯示，螢幕閱讀器讀得到）。否決：另開「來源」欄（絕大多數列都是畫面寫入，820 寬更擠）。（拍板：顧問，待使用者確認）
- D-06 上線前的舊歷程（來源 null）不標，和畫面寫入一樣；手冊寫明要查舊的 AI 修改仍到稽核頁。否決：標「來源不明」（每一筆既有歷程都會出現，使用者會誤以為有問題）。（拍板：顧問，待使用者確認）
- D-07 Demo 種子示範一筆經 AI 的修改：在既有情境挑一個修改步驟改成在 MCP 來源下執行（只換來源、不增減步驟，不影響既有筆數斷言）；稽核頁不會有對應的 MCP 呼叫列，因為 Demo 不是真的透過權杖呼叫。否決：Demo 不示範（看不到功能）；Demo 建權杖真的打 MCP（Demo 產生器沒有 HTTP 與權杖流程，成本高）。（拍板：自行決定）
- TD-01 寫入點只改 `RecordHistoryWriter.Add`；Demo 示範用 `AuditOrigin.Begin(AuditChannel.Mcp)` 包住那一步。（拍板：待實作）
- TD-02 migration 用 `scripts/db/add-migration.sh RecordHistoryChannel` 一次產兩份，`MigrationConsistencyTests` 把關。（拍板：待實作）

## 驗收

### AC-01 AI 寫入的修改在歷程標「經 AI」（D-02、D-04、D-05） [ui]
#### 前置條件
- 已建立一把勾了「新增與修改業務資料」的 AI 存取權杖，擁有者是 admin
- 已有一筆記錄，admin 看得到
#### 步驟
1. 用這把權杖呼叫 MCP 的 `update_record` 改這筆記錄的一個欄位
2. admin 在畫面上打開這筆記錄，捲到「歷程」
#### 預期
- 剛才那一列的使用者顯示 admin 的名稱，旁邊有「經 AI」標籤
- 滑過標籤顯示「透過 AI 連線（MCP），以這位使用者的權杖寫入」

### AC-02 畫面寫入不標（反例，D-04） [ui]
#### 前置條件
- 已有一筆記錄，admin 看得到
#### 步驟
1. admin 在畫面上改這筆記錄的一個欄位，按「儲存」
2. 捲到「歷程」
#### 預期
- 剛才那一列的使用者旁沒有「經 AI」標籤

### AC-03 AI 建立的記錄、連同明細列都標（D-02） [api]
#### 前置條件
- 一個有明細模組的表頭模組；一把含寫入範圍的權杖
#### 步驟
1. 用權杖呼叫 `create_record` 建立一筆含兩列明細的記錄
2. 讀這筆的歷程
#### 預期
- 表頭的「建立」列與兩列明細的「建立」列，`channel` 都是 `mcp`
- 同一筆記錄之後由畫面修改的列，`channel` 是 `ui`

### AC-04 MCP 的歷程工具也帶來源（D-03） [api]
#### 前置條件
- 一筆先由畫面建立、再由 MCP 修改的記錄
#### 步驟
1. 用權杖呼叫 `get_record_history`
#### 預期
- 建立列的 `channel` 是 `ui`，修改列的 `channel` 是 `mcp`

### AC-05 上線前的舊歷程不標（反例，D-06） [api]
#### 前置條件
- 一筆歷程列的來源是空的（模擬上線前的資料）
#### 步驟
1. 讀這筆的歷程（API 與畫面）
#### 預期
- API 的 `channel` 是 null（JSON 輸出省略這個鍵）；MCP 歷程工具的說明寫明「沒有 channel＝來源不明」
- 畫面上沒有「經 AI」標籤

### AC-06 權限照舊（反例，限制） [api]
#### 前置條件
- 一個看不到「金額」欄位的使用者 B；AI 用另一位使用者的權杖改了「金額」與「備註」
#### 步驟
1. B 讀這筆的歷程
#### 預期
- 只看到「備註」那一列（標 `mcp`），看不到「金額」那一列
- B 看不到的記錄，讀歷程照舊回「找不到」

### AC-07 手機寬度顯示（D-05） [ui]
#### 前置條件
- AC-01 的記錄
#### 步驟
1. 瀏覽器寬度 390，打開這筆記錄的歷程
#### 預期
- 每列一張卡片；AI 修改那張卡片底部「使用者・時間」那行有「經 AI」標籤
- 頁面沒有橫向捲動

`[api]` 案例由整合測試涵蓋：AC-03、AC-04 在 `McpWriteParityTests`（真的走 `/mcp`）；AC-05、AC-06 在 `RecordHistoryReadTests`（ApplicationTests）。

## 實作紀錄（2026-12-01）

- 照設計實作，未另寫計畫（設計夠細）；D-01～D-07 都照原案。
- D-03 實作細節：回應型別直接用 `AuditChannel?`，由 WebAPI 與 MCP 共用的 camelCase 列舉轉換器輸出 `ui`、`mcp`、`job`、`opsCenter`（和稽核回應同一個做法），不另寫轉換。MCP 輸出省略 null 屬性，所以舊列在 `get_record_history` 裡沒有 `channel` 鍵。
- D-07 Demo：客戶開發第 5 筆潛在客戶的「已聯繫」改在 MCP 來源下寫入（`DemoPlan.Update` 的 `viaAi`）；修改記錄本身不寫稽核，Demo 不會多出沒有權杖的 MCP 稽核列。
- 測試：`RecordHistoryChannelTests`（ApplicationTests，雙跑集）涵蓋畫面寫入、MCP 來源的建立／修改／刪除、舊列 null、隱藏欄位（AC-05、AC-06）；`McpWriteParityTests.History_Channel_MarksMcpOnly` 真的走 `/mcp` 涵蓋明細列、REST 與 MCP 歷程都帶 channel（AC-03、AC-04）；`CrmScenarioTests.OneLeadStatusChangeIsViaAi` 驗 Demo 示範；前端 `RecordHistory.vitest.spec.ts` 驗表格與卡片的標籤。

## 代為決定的事（待使用者確認）

設計題交 `lifecycle:domain-advisor` 分流，四題都由顧問決定、沒有轉交；無人值守照推薦做。

| # | 決定（推薦） | 理由 | 選錯代價 |
|---|---|---|---|
| 1 | 只有 AI（MCP）寫入標「經 AI」，其他來源不標（D-04） | 票的範圍；排程與維運中心目前不寫業務記錄 | 之後要標別的來源只改前端與文案，資料已存 |
| 2 | 標籤放在使用者名稱旁，不另開「來源」欄（D-05） | 絕大多數列是畫面寫入，另開一欄資訊密度低、820 寬更擠 | 純前端呈現，可改 |
| 3 | 上線前的舊歷程不標、也不標「來源不明」（D-06） | 每筆舊歷程都標「來源不明」會讓人誤以為有問題；目前沒有客戶，舊資料只在 Demo | 純前端呈現，可改 |
| 4 | MCP 的 `get_record_history` 也帶來源（D-03） | 同一個回應型別；AI 代權杖擁有者讀，本人畫面上也看得到，不放寬可見範圍 | 要拿掉時另做投影型別 |

## ERP 對照

以 [ERP 資料模型](2026-11-10-erp-data-model-design.md) 為準：本票不動主檔、單據鏈與數量規則，只在所有記錄共用的歷程上多記一個來源；銷售、採購、庫存、MES、設備保養的單據都受益。

外部對照 ⚠️ 依過去閱讀的理解，本輪未逐項查證：

- Odoo：chatter 的追蹤訊息記「誰」，經 XML-RPC／API 的寫入記成 API 使用者本人，畫面上看不出經由 API；要分就另開整合使用者。
- SAP：變更文件（CDHDR）記使用者與交易代碼（TCODE），經 RFC／BAPI 的寫入可從交易代碼看出不是畫面操作。
- 差異：Formwright 照 SAP 的思路在每筆變更記來源，但不要求為 AI 另開帳號——AI 用個人權杖代人寫，歷程記本人並標「經 AI」，責任歸屬清楚。

## 宗旨檢查（`formwright-purpose-check`）

1. 機制還是政策：**通過**。記來源是平台機制，沒有業務規則。
2. 寫死掃描：**不適用**（設計階段，實作審查時跑）。來源代碼沿用既有列舉，不新增寫死值。
3. 單一來源：**通過**。來源列舉只有稽核的 `AuditChannel` 一份；前端只依 API 的值顯示。
4. 兩個應用程式：**通過**。所有模組的歷程共用，銷售、採購、設備保養、自建模組都用得上。
5. 空系統：**通過**。不開任何應用程式時，自建模組的歷程照樣記來源。
6. 套件只用定義組成：**通過**。不碰積木包。
7. ERP 對照：**通過**（上一節）。
8. 權限 fail closed、驗證不只在前端、沒有執行期 DDL：**通過**。讀歷程的權限與遮罩不變；來源只由後端寫入當下決定；migration 是部署時套用，不是執行期 DDL。
9. 不限產業：**通過**。

## 已知限制

1. 功能上線前的歷程沒有來源、不會標「經 AI」；要查舊的 AI 修改，到稽核頁用來源管道「MCP」查（只在稽核保留天數內查得到，預設 365 天）。
2. 只標來源，不串到那一次 MCP 呼叫的稽核列（沒有 OperationId）。
3. Demo 的「經 AI」示範是產生器直接在 MCP 來源下寫入，稽核頁沒有對應的 MCP 呼叫列。

## 留給 builder

**影響範圍與檔案：**

- Domain：`backend/src/DynamicModules.Domain/Entities/Dynamic/RecordHistory.cs`（加 `AuditChannel? Channel`）、`Data/Configurations/RecordHistoryConfiguration.cs`（字串轉換、長度 20）。
- migration：`scripts/db/add-migration.sh RecordHistoryChannel`（SQLite＋PostgreSQL）。
- Application：`RecordService/RecordHistoryWriter.cs`（`Channel = AuditOrigin.Channel`）、`RecordService/Data/HistoryResponses.cs`（加 `string? Channel`）、`Queries/GetRecordHistory/GetRecordHistoryHandler.cs`（填值，小寫開頭：`ui`、`mcp`、`job`、`opsCenter`）。
- Demo：`DemoService` 某個情境的一個修改步驟改在 `AuditOrigin.Begin(AuditChannel.Mcp)` 下執行。
- 前端：`frontend/src/domain/dynamic/types.ts`（`RecordHistoryEntry.channel?: string | null`）、`presentation/dynamic/history/RecordHistory.vue`（標籤）、`shared/i18n/{zh-TW,en-US,th,vi}/ui.json`（`dynamic.history.viaAi`、`dynamic.history.viaAiHint`）。
- 文件：`docs/manual.md` §7.3 加一點、§24.7「要查 AI 改了什麼」改寫；MCP 設計 §8.1／D7 與 mcp2a 計畫的「歷程不標」註記本票；`docs/feature.md` 第 132 行。

**測試切法：**

- ApplicationTests `RecordHistoryWriteTests`：預設寫入 `Ui`；在 `AuditOrigin.Begin(Mcp)` 下建立（含明細列）、修改、刪除都記 `Mcp`（AC-03 單元版）。
- ApplicationTests `RecordHistoryReadTests`：回應帶 `channel`；來源 null 的舊列回 null（AC-05）；看不到的欄位整列不回（AC-06，沿用既有案例加斷言）。加 `Category=Postgres`。
- WebAPITests `McpWriteParityTests`：MCP 建立與修改的歷程 `Channel == Mcp`、畫面的 `Ui`（AC-03）；`get_record_history` 帶 `channel`（AC-04）。
- `MigrationConsistencyTests`。
- 前端 vitest `RecordHistory.vitest.spec.ts`：`channel: 'mcp'` 有標籤、`'ui'` 與 null 沒有（表格與卡片兩種版面）。
- 端到端（`formwright-demo-verify`，390、820、1366、1920）：AC-01（用 Demo 示範那筆）、AC-02、AC-07。

**預估規模：** 實作約 60 行、測試約 120 行、migration 產生檔、i18n 與文件約 40 行。

**待澄清：** 無。

# 轉換超轉容許比例設計

票號：#184 · 狀態：草稿 · 2026-11-30
> 實作前檢查：✅ 2026-11-30（內容 78a73ea0）

## 起因

[pb1 轉換核心](2026-11-29-pb1-conversion-core-design.md)（以下簡稱 pb1）寫死兩條數量守衛：

1. 轉換量（按「轉換」或之後改目標明細）超過來源剩餘量就擋（pb1 D-06、D-08）。
2. 來源明細減量不得低於已轉出量（pb1 D-02）。

使用者 2026-11-30 裁決（寫在 pb1「待使用者確認」最後一段）：這兩條屬業務政策（AGENTS.md 鐵則 2），要改成可設定。實務上供應商常多送幾件、客戶也接受多交一點（超收、超交），寫死 0% 會讓倉管只能先改採購單才能收貨。

票的要求：每個轉換可設「允許超轉比例」，預設 0%（行為同現在）；來源減量由設計者設定是否放寬（可與同一比例共用，設計時定）；上限單一來源、前端從 API 取；後端照設定驗證、不 fail-open；至少兩個不相干用途：採購轉進貨（超收）、訂單轉出貨（超交）。

## 現況盤點（2026-11-30，main `f77c2bff`）

| 位置 | 現況 |
|---|---|
| `backend/src/DynamicModules.Domain/Entities/Dynamic/Conversion.cs:40-42` | `ConversionLines(SourceModuleKey, TargetModuleKey, SourceLineFieldId, Quantity, Copy, Where)`，存在轉換的 `Definition` JSON |
| `backend/src/DynamicModules.Application/Dynamic/ConversionService/ConversionQuantityStage.cs:156-158` | 寫入後重驗：`afterQty <= qtyAfter` 或「沒變糟」才放行；來源數量變少回 `BelowConverted`，否則 `OverSource`（看不到來源時 `OverSourceHidden`） |
| `ConversionService/Commands/ConvertRecord/ConvertRecordHandler.cs:192-197` | 轉換時 `available = 來源數量 − 已轉 − 本次已取`，超過回欄位錯誤 `OverRemaining`「轉換數量超過剩餘量」（`:33`，不在 `MessageText`，不翻譯） |
| `ConversionService/Queries/GetRecordConversions/GetRecordConversions.cs:94` | 每列回 `Quantity`、`Converted`、`Remaining = Quantity − Converted`（`Data/ConversionModels.cs:22`） |
| `ConversionService/ConversionValidator.cs:88-128` | 設計器存檔驗證明細設定（追溯、數量、帶值、條件） |
| `backend/src/DynamicModules.Application/Common/MessageText.cs:430-437` | `ConversionBelowConverted`、`ConversionOverSource`、`ConversionOverSourceHidden` 四語 |
| `frontend/src/domain/dynamic/conversion.ts:7-30` | `defaultQuantities` 預填 `max(0, remaining)`；`quantityError` 超過 `max(0, remaining)` 為 `exceeds` |
| `frontend/src/presentation/dynamic/conversions/ConvertDialog.vue:182-186` | 剩餘欄負數標紅；輸入 `:max="Math.max(0, l.remaining)"`，`remaining <= 0` 時停用 |
| `frontend/src/presentation/dynamic/conversions/ConversionEditorDialog.vue:203-259` | 設計器「轉換明細」段：明細模組、追溯、數量、帶值、明細條件 |
| `backend/src/DynamicModules.Application/Dynamic/AppService/Data/AppPackageData.cs:35,151-155` | `CurrentFormatVersion = 13`；`AppConversionLines` 有 `Where` |
| `AppService/AppFlowInstaller.cs:399-402`、`AppService/AppExporter.cs:595-615` | 套件 → 定義、定義 → 套件的明細轉換對應 |
| `AppService/Integrations/IntegrationReconciler.cs:416,419-422,499-501` | 整合轉換調和：`ConversionConflictsAsync` 整份序列化比對 `Definition`（只排除名稱、開關），不同就 `itemConflict` 讓整合 `Blocked`；重新啟用時以宣告的定義 `UpdateConversionRequest` 覆寫 |
| `AppService/Upgrade/UpgradeItems.cs:229`、`Upgrade/AppFlowUpgrader.cs:124-130` | 套件升級把轉換當一個項目、頂層屬性三方比對（`lines` 是一個屬性）；勾選的修改以合併後的套件轉換 `UpdateConversionRequest` 覆寫 |
| `backend/apps/inventory.app.json` | 兩個用途都是庫存積木包的整合轉換：`inv-po-to-receipt`（採購 → 進貨）、`inv-order-to-shipment`（訂單 → 出貨）；四個明細數量欄位都是小數 |

## 目標

- 目標：
  1. 每個明細轉換可設「允許超轉比例」（%），預設 0；設計器可編輯，套件可宣告。
  2. 兩條守衛合成一個不變式：**佔量的已轉量 ≤ 來源數量 ×（1＋比例）**，轉換、目標改量、目標離開取消類、來源減量都照它驗（後端）。
  3. 轉換對話框的每列上限由後端算好放進 API，前端不另算公式。
  4. 客戶設的比例不被整合調和判成衝突、不被整合恢復或套件升級洗掉。
- 非目標：
  - 依群組或使用者給不同比例、依品項給比例。
  - 不足量結案（少收、少交視同完成）。
  - 履約計數（s2e 的 `deliveredQty`）、依出貨量開票（s3c）在超交時怎麼算：留給 s2e、s3c 設計。
  - 表頭轉換：沒有數量，不適用。
- 反目標：
  - 不提供「無限制」：等於拿掉資料模型 §3.4 原則 2 的上界。
  - 前端不自己套比例公式（同一個上限只能有一份）。
  - 比例只做在前端、或讀不到設定時放寬（fail open）。

## 限制

- 權限：比例和轉換定義同一個編輯權限（設計器權限），不另開權限項。
- 相容：比例 0（或沒設）時，所有訊息、狀態碼、API 數字與現在完全相同；既有 PB1-03～08、PB1-24、PB1-29 不改預期。
- 改嚴不溯及既有（`.claude/rules/backend.md` 上限與政策通則）：調低比例後，已超過新上限的資料照常能讀、能存不相干的欄位，只在這次寫入讓情況變糟時擋（沿用 pb1 D-06）。
- 不需 migration：新屬性在既有 `Definition` JSON。
- 套件格式升到 14；13 以下帶 `tolerancePercent` 整份拒絕。
- 看不到來源的讀者，超量訊息不帶來源數量與上限（上限 ＝ 來源數量 × 係數，帶上限等於洩漏數量；pb1 D-08）。

## 做法比較

- 做法 A：比例放在轉換定義 `lines.tolerancePercent`，每個轉換一個值；設計器轉換對話框編輯、套件可宣告；守衛照轉換自己的值算。優點：符合裁決「每個轉換可設」，同一個來源（訂單）轉不同目標（出貨、發票）可以各自不同；不需新資料表。缺點：整合轉換的調和與套件升級都會整份比對定義，要另外排除這個鍵。
- 做法 B：放進政策登記，做成依目標模組覆寫的政策（`conversion.tolerancePercent`）。優點：沿用政策頁。缺點：粒度是模組不是轉換，同一個目標模組被兩個轉換寫入時無法區分；轉換設定被拆到兩個畫面。
- 做法 C：A 再加一個獨立布林「允許來源減量低於已轉出」。缺點：開了之後剩餘量可以無限變負，回到 pb1 D-02 否決的現況。
- 選擇：A（D-01、D-02）。

## 決定

- D-01 **比例放在轉換定義**：`ConversionLines.TolerancePercent`（可空小數，沒設或 0 都是 0%），套件鍵 `lines.tolerancePercent`。只有明細轉換有這個鍵；設計器在沒有明細的轉換不顯示這個欄位。否決：政策登記依模組覆寫（粒度不符，見做法 B）。（拍板：顧問，待使用者確認；依使用者裁決「每個轉換可設」）
- D-02 **兩條守衛共用同一比例**：上限 ＝ 來源數量 ×（1＋比例／100），不變式「佔量的已轉量 ≤ 上限」。比例 0 時與現在兩條守衛完全相同。例：採購 100、已收 100、比例 5%：採購改成 96 可以（上限 100.8），改成 95 被擋（上限 99.75）。否決：另一個布林開關（剩餘量可以無限變負，違反資料模型 §3.4 原則 2）。（拍板：顧問，待使用者確認）
- D-03 **範圍 0～100、小數最多兩位**；不提供「無限制」。設計器存檔與套件驗證超出範圍回 400「允許超轉比例必須介於 0 到 100，小數最多兩位」。100 是格式上限，寫死並列進下方「可寫死清單」。否決：不設上限、提供「無限制」（SAP 有「無限制」、Odoo 預設不限超收；本設計刻意比兩者嚴，保住上界）。（拍板：顧問，待使用者確認）
- D-04 **上限不捨入**：用精確小數比較，數量 10、比例 5% 的上限是 10.5。否決：依數量欄位小數位捨入（捨入方向是另一個政策，先不引入）。（拍板：顧問，待使用者確認）
- D-05 **轉換對話框**：每列 API 多回 `maxQuantity`（＝ max(0, 上限 − 已轉)），轉換層多回 `tolerancePercent`（沒設是 0）。預填仍是剩餘量（不含容許，剩餘為負時 0）；輸入上限、超量提示、停用都改看 `maxQuantity`；剩餘欄維持「數量 − 已轉」（超收後顯示負數、標紅）。比例 > 0 時表格下方多一行「這個轉換允許超轉 {p}%：每列最多可轉到來源數量加 {p}%。」，超量提示改「超過上限 {max}（含允許超轉 {p}%）」。否決：預填含容許的上限（使用者沒注意就多收）。（拍板：顧問，待使用者確認）
- D-06 **改比例即時生效、不溯及既有**：已轉量本來就即時算，改了比例，之後每次轉換與寫入都照新比例；調低後已超標的資料只在寫入讓情況變糟時擋（pb1 D-06 的「變糟」條件不變，只把「寫入後已轉量 > 來源數量」改成「> 上限」）。否決：調低比例時掃描既有資料擋下存檔（違反 backend 規則「政策調嚴不溯及既有」）。（拍板：證據，pb1 D-06、`.claude/rules/backend.md`）
- D-07 **訊息**：比例 0 沿用現有句子。比例 > 0 時：
  - 目標改量超量（讀者看得到來源）：「超過來源明細的數量：{來源標題} 第 {列次} 列共 {來源數量}（允許超轉 {p}%，上限 {上限}），轉出合計會是 {已轉量}」。
  - 看不到來源：照舊「超過來源明細的數量（你無權檢視該單據）」，不帶比例、數量、上限。
  - 來源減量：「已轉出 {已轉量}，數量改成 {新數量} 會超過允許超轉 {p}% 的上限」（只帶本列自己的數字，同 pb1 D-08）。
  - 按「轉換」時的欄位錯誤：「轉換數量超過剩餘量加允許超轉的上限」。
  - 新句子都進 `MessageText` 四語。否決：一律用同一句不帶比例（違反 backend 規則「超過上限的訊息要帶出上限數字」）。（拍板：顧問，待使用者確認）
- D-08 **比例屬於客戶**：套件宣告的比例只在建立轉換時套用。之後：
  - 整合調和比對定義時不比 `tolerancePercent`，客戶改了比例不算 `itemConflict`。
  - 整合恢復（重新啟用整合停用的轉換）時保留現值，不用宣告值覆寫。
  - 套件升級的三方比對不比 `tolerancePercent`；套用修改時保留現值。
  - 否決：比例跟著套件走、升級覆寫（客戶調好的比例會被洗回 0）；照現況整份比對（客戶一設比例，兩個用途的整合就 `Blocked`）。（拍板：顧問，待使用者確認；先例 pb1 D-14「客戶自己停用的整合轉換，恢復時不被打開」）
- D-09 **取消類與容許疊加**：上限只算佔量（未取消）的目標；取消的目標轉回非取消時照比例重驗。取消一張超收的進貨單，採購列的容許空間就回來。否決：無（兩件事獨立）。（拍板：證據，pb1 D-06、D-07）
- D-10 **內建積木包不帶比例**：`inv-po-to-receipt`、`inv-order-to-shipment` 維持沒有鍵（0%）；積木包只升格式不升內容。Demo 種子把採購轉進貨設成 5%，示範容許內超收成功與超過被擋。否決：積木包出廠帶 5%（使用者裁決預設 0%）。（拍板：顧問，待使用者確認）
- D-11 **匯出**：比例 > 0 才寫出 `tolerancePercent`；0 或沒設不寫，舊套件匯出結果不多出鍵。否決：一律寫出（既有積木包與匯出比對測試全部多一個鍵，沒有資訊量）。（拍板：自行決定）
- TD-01 **不變式集中在 Domain**：上限算法與範圍檢查只寫一次（Domain 純函式），轉換 handler、數量階段、列狀態查詢、設計器驗證、套件驗證都呼叫它。陷阱：數量階段的「變糟」判斷仍要比寫入前後的已轉量與來源數量，不能拿上限替換掉 `qtyAfter >= qtyBefore` 那一半。（拍板：待實作）
- TD-02 **排除比對的寫法**：整合調和（`ConversionConflictsAsync`）與升級項目（`UpgradeItems` 的轉換）比對前把兩邊的比例清掉；整合恢復與升級套用前把輸入的比例換成資料庫現值。陷阱：升級把整個 `lines` 當一個屬性，只要比對時清掉，套用時一定要補回現值，否則勾了別的明細修改會把比例洗成 0。（拍板：待實作）
- TD-03 **格式 14**：`AppPackageData.CurrentFormatVersion` 升 14，`app.schema.json` 的轉換明細（一般與整合）加 `tolerancePercent`（number，0～100）；13 以下帶了整份拒絕「formatVersion 14 才支援 lines.tolerancePercent」。既有寫死 `Be(13, "匯出寫目前格式…")` 的測試改成 14。（拍板：待實作）

### 可寫死清單（新增，列給使用者看）

- 允許超轉比例的範圍 0～100、小數最多兩位（格式上限，D-03）。
- 不變式「已轉量 ≤ 上限」本身（資料完整性守衛，比例為設定值）。

## 驗收

共同前置（每案的前置條件已各自寫出）：庫存、採購、銷售積木包都已開啟，整合 Active；採購轉進貨（`inv-po-to-receipt`）、訂單轉出貨（`inv-order-to-shipment`）啟用；操作者是系統管理員，除非另寫。

### TOL-01 設計器設定允許超轉比例（D-01） [ui]
#### 前置條件
- 採購轉進貨的允許超轉比例是 0
#### 步驟
1. 到「單據轉換」，編輯「採購單轉進貨單」
2. 「允許超轉比例（%）」填 5，按「儲存」
3. 重新開啟「採購單轉進貨單」
#### 預期
- 顯示「轉換已儲存」
- 「允許超轉比例（%）」顯示 5
- 編輯一個沒有勾「轉換明細」的轉換（例如「潛在客戶轉商機」），看不到「允許超轉比例（%）」

### TOL-02 比例超出範圍被擋（反例，D-03） [api]
#### 前置條件
- 同 TOL-01
#### 步驟
1. 呼叫更新轉換 API，把採購轉進貨的 `definition.lines.tolerancePercent` 設成 101
2. 改設成 2.555
3. 改設成 -1
#### 預期
- 三次都回 400，欄位 `definition.lines.tolerancePercent` 的訊息是「允許超轉比例必須介於 0 到 100，小數最多兩位」
- 轉換的比例仍是原值

### TOL-03 容許內超收可以轉（正例，D-02、D-05） [ui]
#### 前置條件
- 採購轉進貨比例 5%
- 採購單 PO-T03 已確認，第 1 列數量 100，沒有轉出過
#### 步驟
1. 開啟 PO-T03，按「轉成進貨單」
2. 第 1 列「本次轉換」填 105，按「轉換」
#### 預期
- 轉換對話框第 1 列預填 100，表格下方顯示「這個轉換允許超轉 5%：每列最多可轉到來源數量加 5%。」
- 建立新的進貨單，第 1 列數量 105
- 回到 PO-T03 按「轉成進貨單」：第 1 列已轉 105、剩餘 -5（紅字），「本次轉換」停用

### TOL-04 超過容許不能轉（反例，D-02、D-05、D-07） [ui]
#### 前置條件
- 同 TOL-03 的設定，採購單 PO-T04 已確認，第 1 列數量 100，沒有轉出過
#### 步驟
1. 開啟 PO-T04，按「轉成進貨單」，第 1 列「本次轉換」填 106
#### 預期
- 第 1 列顯示「超過上限 105（含允許超轉 5%）」，「轉換」按鈕停用

### TOL-05 直接送 API 超過容許被擋（反例，D-07） [api]
#### 前置條件
- 同 TOL-04 的 PO-T04
#### 步驟
1. 呼叫轉換 API，第 1 列數量 106
#### 預期
- 回 400，`lines[0].quantity` 的訊息是「轉換數量超過剩餘量加允許超轉的上限」；沒有新的進貨單
- 改送 105 回 201

### TOL-06 已收齊的列仍可在容許內補收（D-05） [ui]
#### 前置條件
- 採購轉進貨比例 5%；採購單 PO-T06 已確認，第 1 列數量 100；由它轉出的進貨單 RC-T06 第 1 列數量 100（草稿）
#### 步驟
1. 開啟 PO-T06，按「轉成進貨單」
2. 第 1 列「本次轉換」填 5，按「轉換」
#### 預期
- 第 1 列剩餘 0、「本次轉換」可輸入、預填 0
- 建立新的進貨單，第 1 列數量 5

### TOL-07 進貨草稿改量在容許內可以存、超過被擋（D-02、D-07） [ui]
#### 前置條件
- 採購轉進貨比例 5%；採購單 PO-T07 已確認，第 1 列數量 100；由它轉出的進貨單 RC-T07 第 1 列數量 100（草稿）
#### 步驟
1. 開啟 RC-T07，第 1 列數量改成 105，按「儲存」
2. 再改成 106，按「儲存」
#### 預期
- 步驟 1 存檔完成，第 1 列顯示 105
- 步驟 2 顯示「超過來源明細的數量：PO-T07 第 1 列共 100（允許超轉 5%，上限 105），轉出合計會是 106」；重新開啟 RC-T07 第 1 列仍是 105

### TOL-08 看不到來源時訊息不帶數字（D-07） [api]
#### 前置條件
- 同 TOL-07 步驟 1 之後（RC-T07 第 1 列 105）
- 使用者 U-WH 能讀寫進貨單，對採購單沒有 Read
#### 步驟
1. 以 U-WH 呼叫 API 把 RC-T07 第 1 列數量改成 106
#### 預期
- 回 409，訊息是「超過來源明細的數量（你無權檢視該單據）」，不含「PO-T07」「100」「105」「5%」

### TOL-09 採購減量共用比例（D-02、D-07） [ui]
#### 前置條件
- 採購轉進貨比例 5%；採購單 PO-T09 已確認，第 1 列數量 100；由它轉出的進貨單 RC-T09 已過帳，第 1 列數量 100
#### 步驟
1. 開啟 PO-T09，第 1 列數量改成 95，按「儲存」
2. 改成 96，按「儲存」
#### 預期
- 步驟 1 顯示「已轉出 100，數量改成 95 會超過允許超轉 5% 的上限」，第 1 列仍是 100
- 步驟 2 存檔完成，第 1 列顯示 96

### TOL-10 比例 0 行為與現在相同（D-01、D-07） [api]
#### 前置條件
- 採購轉進貨比例 0；採購單 PO-T10 已確認，第 1 列數量 10；進貨單 RC-T10 第 1 列 8（草稿）
#### 步驟
1. 呼叫轉換 API 轉 PO-T10 第 1 列 3
2. 呼叫 API 把 RC-T10 第 1 列改成 11
3. 把 RC-T10 改回 8 後過帳，呼叫 API 把 PO-T10 第 1 列改成 5
4. 讀 PO-T10 的可轉清單
#### 預期
- 步驟 1 回 400，`lines[0].quantity` 是「轉換數量超過剩餘量」
- 步驟 2 回 409「超過來源明細的數量：PO-T10 第 1 列共 10，轉出合計會是 11」
- 步驟 3 回 409「數量不能小於已轉出的 8」
- 步驟 4 第 1 列 `maxQuantity` 是 2，轉換層 `tolerancePercent` 是 0

### TOL-11 訂單轉出貨超交（第二個用途，D-02） [api]
#### 前置條件
- 訂單轉出貨比例 5%；訂單 SO-T11 已確認，第 1 列數量 20，沒有轉出過
#### 步驟
1. 呼叫轉換 API 轉 SO-T11 第 1 列 22
2. 改轉 21
3. 呼叫 API 把 SO-T11 第 1 列數量改成 19
#### 預期
- 步驟 1 回 400「轉換數量超過剩餘量加允許超轉的上限」
- 步驟 2 回 201，出貨單第 1 列 21
- 步驟 3 回 409「已轉出 21，數量改成 19 會超過允許超轉 5% 的上限」（19 × 1.05 = 19.95）

### TOL-12 調低比例不溯及既有（D-06） [api]
#### 前置條件
- 採購轉進貨比例 5%；採購單 PO-T12 第 1 列 100；進貨單 RC-T12 第 1 列 105（草稿）
- 把比例改成 0
#### 步驟
1. 呼叫 API 改 RC-T12 的備註（不動數量）
2. 把 RC-T12 第 1 列改成 104
3. 改成 106
#### 預期
- 步驟 1、2 回 200
- 步驟 3 回 409「超過來源明細的數量：PO-T12 第 1 列共 100，轉出合計會是 106」

### TOL-13 取消超收的進貨單，容許空間回來（D-09） [api]
#### 前置條件
- 測試套件的明細轉換比例 5%（比照 PB1-29）：來源列數量 100；目標 A 第 1 列 105 已取消；目標 B 第 1 列 100 未取消
- 目標的狀態機有「取消類 → 草稿」的轉移
#### 步驟
1. 把目標 B 第 1 列改成 105
2. 把目標 A 轉回草稿
#### 預期
- 步驟 1 回 200（A 已取消，不佔量）
- 步驟 2 回 409，訊息以「超過來源明細的數量」開頭，目標 A 仍在取消類

### TOL-14 客戶改比例後整合仍運作、恢復不洗掉（D-08） [api]
#### 前置條件
- 採購轉進貨比例 0，庫存對採購的整合 Active
#### 步驟
1. 以設計器 API 把採購轉進貨比例設成 5
2. 觸發整合調和：呼叫庫存積木包對採購那個整合的重試（`POST apps/inventory/integrations/{code}/retry`）
3. 關閉採購積木包（整合暫停），再開啟（整合恢復）
#### 預期
- 步驟 2 後整合仍是 Active，採購轉進貨比例 5
- 步驟 3 後整合 Active、採購轉進貨啟用、比例仍是 5

### TOL-15 套件升級保留客戶的比例（D-08） [api]
#### 前置條件
- 測試套件 1.0.0 有一個明細轉換（不帶比例），已開啟；客戶把它的比例設成 5
- 測試套件 1.1.0 改了這個轉換的明細帶值
#### 步驟
1. 升級預覽
2. 勾選這個轉換的修改並升級
#### 預期
- 預覽裡這個轉換是一般修改，不是「你和新版都改過」的衝突
- 升級後帶值是 1.1.0 的、比例仍是 5

### TOL-16 套件格式與匯出（TD-03、D-11） [api]
#### 步驟
1. 匯入 formatVersion 13、轉換明細帶 `"tolerancePercent": 5` 的套件
2. 匯入同一份但 formatVersion 14
3. 匯出步驟 2 的應用程式；再把比例改成 0 後匯出一次
#### 預期
- 步驟 1 回 400，含「formatVersion 14 才支援 lines.tolerancePercent」
- 步驟 2 成功，轉換比例 5
- 步驟 3 第一次匯出 `formatVersion` 14、轉換明細 `tolerancePercent` 5；第二次沒有 `tolerancePercent` 鍵
- 整合轉換（`integrations[].conversions[].lines`）帶 `tolerancePercent` 的同一組結果相同

### TOL-17 Demo 示範超收（D-10） [ui]
#### 前置條件
- Demo 重建完成
#### 步驟
1. 到「單據轉換」，開啟「採購單轉進貨單」
2. 開啟 Demo 種子裡示範超收的採購單（交付說明寫明單號），按「轉成進貨單」
#### 預期
- 比例顯示 5
- 對話框顯示「這個轉換允許超轉 5%：每列最多可轉到來源數量加 5%。」
- 庫存對採購的整合是 Active

## ERP 對照

以 [ERP 資料模型](2026-11-10-erp-data-model-design.md) 為準：

- **上限在每次寫入時驗證**（§3.4 原則 2）：上限從「來源數量」放寬成「來源數量 ×（1＋比例）」，驗證時機不變（轉換、目標改量、目標離開取消類、來源減量）。仍然有上界。
- **取消的下游不佔已轉量**（§3.3 規則 2）：上限只算佔量的目標（D-09）。
- **單據鏈接點是轉換**（§3.1）：比例設在轉換上，採購轉進貨（超收）、訂單轉出貨（超交）各自一個值。

外部對照 ⚠️ 依過去閱讀 SAP、Odoo 的理解，本輪未逐項查證：

- SAP MM：採購項目有 over-delivery tolerance（%），另有「unlimited」勾選；收貨超過容許時擋下。本設計對應「每個轉換一個比例」，不提供 unlimited（D-03）。
- SAP SD：交貨的超交容許同樣是百分比，可依客戶物料設定；本設計不做依品項或客戶（非目標）。
- Odoo：預設允許多收（多出的量照收、帳單依政策控制），採購明細把訂購量改到低於已收量時擋下。本設計比它嚴：超收要有比例，減量照比例擋（D-02）。
- 差異：主流 ERP 的容許可以掛在品項或客戶上；小型企業先做「每個轉換一個值」，夠用再擴充。

## 宗旨檢查（`formwright-purpose-check`）

1. 機制還是政策：**通過**。比例是政策，存在轉換定義，設計者在設計器可改、積木包可宣告；程式只放不變式與算法。
2. 寫死掃描：**不適用**（設計階段，實作審查時跑）。預定可寫死項：範圍 0～100、兩位小數（格式上限）；不變式本身（完整性守衛）。已列「可寫死清單」。
3. 單一來源：**通過**。上限算法只在 Domain 一處（TD-01）；前端讀 API 的 `maxQuantity`、`tolerancePercent`，不另算。
4. 兩個應用程式：**通過**。採購轉進貨（採購＋庫存）、訂單轉出貨（銷售＋庫存）；報價轉訂單（銷售自己）也可用。
5. 空系統：**通過**。沒有轉換時沒有影響；比例沒設等於 0。
6. 套件只用定義組成：**通過**。積木包只宣告鍵，程式沒有積木包代碼分支。
7. ERP 對照：**通過**（上一節）。
8. 權限 fail closed、驗證不只在前端、沒有執行期 DDL：**通過**。後端驗證照比例；看不到來源的訊息不帶數字；比例解析不到（沒設）當 0，是最嚴的值，不會放寬；不建表。

## 已知限制

1. 比例是每個轉換一個值，不能依品項、供應商或客戶給不同比例。
2. 不提供「無限制」超收或超交（D-03）。
3. 比例掛在擁有者（庫存）的整合轉換上，卻管夥伴（採購、銷售）的明細減量：採購單能減到多少，看「採購單轉進貨單」的比例（手冊寫明）。
4. 超交後的履約計數與開票（s2e、s3c）還沒有，那時要再決定「全交」與開票上限怎麼看比例。
5. 套件升級不會更新已開啟客戶的比例（D-08）；積木包新版想改預設比例，只影響新開啟的客戶。

## 待使用者確認（主控裁決待確認）

由 `lifecycle:domain-advisor`（triage）判定 decided、照推薦定案，使用者確認或推翻後改拍板：

1. D-01：比例放在每個轉換上（不是政策頁依模組設）。
2. D-02：來源減量與超轉共用同一比例（不另設開關）。
3. D-03：範圍 0～100、兩位小數，不提供「無限制」（比 SAP、Odoo 嚴）；100 列進可寫死清單。
4. D-04：上限不捨入。
5. D-05：轉換對話框預填剩餘量（不含容許）、多一行提示。
6. D-07：比例 > 0 時的四句訊息。
7. D-08：比例屬於客戶，整合調和、恢復、套件升級都不比也不覆寫。
8. D-10：內建積木包不帶比例，Demo 設採購轉進貨 5%。

## 留給 builder

**影響範圍與檔案：**

- Domain：`Entities/Dynamic/Conversion.cs`（`ConversionLines.TolerancePercent`；上限與範圍檢查的純函式，TD-01）。
- Application：
  - `ConversionService/ConversionQuantityStage.cs`（上限、D-07 訊息）、`ConversionMessages.cs`、`Commands/ConvertRecord/ConvertRecordHandler.cs`（可轉量、欄位錯誤）、`Queries/GetRecordConversions/GetRecordConversions.cs` 與 `Data/ConversionModels.cs`（`MaxQuantity`、`TolerancePercent`）、`ConversionValidator.cs`（範圍）。
  - `Common/MessageText.cs`：新句子四語（含欄位錯誤的繁中原文，才會依請求語系翻譯）。
  - `AppService/Data/AppPackageData.cs`（格式 14、`AppConversionLines.TolerancePercent`）、新的 `AppPackageValidator.V14.cs`（一般與整合轉換的格式門檻與範圍）、`AppFlowInstaller.cs`（套件 → 定義）、`AppExporter.cs`（D-11）、`Integrations/IntegrationReconciler.cs`（TD-02）、`Upgrade/UpgradeItems.cs`、`Upgrade/AppFlowUpgrader.cs`（TD-02）。
- 套件：`backend/apps/app.schema.json`（一般與整合轉換明細加 `tolerancePercent`）；內建積木包不改（D-10）。
- Demo 種子：`DemoService/Scenarios/InventoryScenario.cs`（或採購情境）把採購轉進貨設 5% 並放一張示範超收的採購單；改前 grep `Pb1DemoSeedTests` 等既有斷言。
- 前端：`domain/dynamic/types.ts`（`ConversionLines.tolerancePercent`、`ConversionLineStatus.maxQuantity`、`RecordConversion.tolerancePercent`）、`domain/dynamic/conversion.ts`（`quantityError` 看 `maxQuantity`、草稿與 `buildConversion` 帶比例）、`ConvertDialog.vue`（停用、上限、提示）、`ConversionEditorDialog.vue`（比例輸入，只在「轉換明細」開啟時顯示）、四語 `shared/i18n/<code>/ui.json`。
- 手冊 `docs/manual.md`：允許超轉比例、超收與超交、採購減量看比例。
- 不需 migration。

**測試切法：**

- Domain 單元：上限算法（100×5%=105、10×5%=10.5、0% 等於來源數量）、範圍檢查（0、100、2.55 通過；101、2.555、-1 不過）。
- 整合（WebAPITests，對應既有 `ConversionQuantityStageTests`、`IntegrationConversionTests`、`OrderToShipmentTests`、套件格式測試）：TOL-02、05、08、10、11、12、13、14、15、16；TOL-03、04、06、07、09 的後端部分（轉換與寫入的狀態碼、訊息）也要有整合測試。
- 前端 vitest（窄範圍 `--maxWorkers=2`）：`conversion.ts` 的 `quantityError` 用 `maxQuantity`；`ConvertDialog` 停用與提示（TOL-03、04、06）；`ConversionEditorDialog` 比例欄位顯示與送出（TOL-01）。
- 端到端（`formwright-demo-verify`，390、820、1366、1920）：TOL-01、03、04、07、09、17。
- 標 `[api]` 的案例由上面的整合測試涵蓋，qa-verify 不執行。

**待澄清：** 無；「待使用者確認」八項不阻擋實作。

# pb1 轉換核心設計

票號：無（roadmap 段 pb1；#147 另由 `fix/147-conversion-empty-query` 處理，見「目標」） · 狀態：草稿 · 2026-11-29
> 實作前檢查：✅ 2026-11-29（內容 21f64c9e）

## 起因

[積木包邊界重劃](2026-11-29-package-boundary-design.md)（以下簡稱「邊界重劃」）把報價、訂單、採購、庫存、生產拆成各自的積木包，跨積木包的單據鏈只經整合串接（§5）。其中三條鏈要靠「轉換」：商機轉報價、訂單轉出貨、採購轉進貨。現在的整合只能帶欄位、事件、檢查，**不能帶轉換**（[應用程式整合](2026-11-09-app-integration-design.md) §11 項目 3；邊界重劃 §2）。

轉換本身也有幾個 s2e-a 早就列出、但一直沒做的缺口（[ERP 資料模型](2026-11-10-erp-data-model-design.md) §3.3、§3.4、§6.2 缺口 7、10；[訂單到出貨](2026-11-11-order-workorder-shipment-design.md) §4.3、§4.5）：

- 取消的目標單據仍佔來源的已轉量：採購 10 件轉進貨 10 件、過帳後取消，採購單剩餘量仍是 0，不能沿原鏈重轉。
- 已轉量只在按「轉換」那一刻檢查：轉成進貨草稿之後把明細從 8 改成 20，沒有人擋。
- 目標明細追溯來源明細列用的是一個唯讀整數欄位，畫面上只看到一串沒有意義的數字。
- 轉換明細不會依條件略過：pb0 讓品項分實物與服務後，採購轉進貨勾到服務列會被進貨明細的品項守衛整筆擋下，服務列的未轉量也歸不了零（[共用主檔](2026-11-10-shared-master-design.md) §5.3「已知缺口」、§18 第 16 點）。

2026-11-29 roadmap 整合把這些和「整合帶轉換」併成 pb1，因為改的是同一支轉換程式。

## 現況盤點（2026-11-29，main `cf40ee6a`）

| 位置 | 現況 |
|---|---|
| `backend/src/DynamicModules.Domain/Entities/Dynamic/Conversion.cs:9-40` | 轉換存在 `Dynamic_Conversion`，與套件、整合無關聯。`ConversionLines.SourceLineFieldId` 是目標明細上存來源列 Id 的欄位 |
| `backend/src/DynamicModules.Application/Dynamic/ConversionService/ConversionLedger.cs:13-35` | 已轉量 ＝ 未刪除目標表頭 → 未刪除目標明細 → 追溯值等於來源列的 `qty` 加總；**不看目標狀態** |
| `ConversionService/Commands/ConvertRecord/ConvertRecordHandler.cs:36-106` | 執行轉換：讀權限、來源與目標要可寫（`ModuleGate`）、來源狀態、目標 Add、重驗定義、搶來源 `RowVersion`、算剩餘量（:171-177）、走 `CreateRecordHandler` 建目標、`VerifyStoredAsync` 驗存下的追溯值 |
| `ConvertRecordHandler.cs:92-95` | 表頭轉換（沒有明細）只要有任何未刪除目標就回「這張單據已經轉換過了」 |
| `ConversionService/ConversionValidator.cs:105-110` | 明細追溯欄位必須是**唯讀整數**欄位 |
| `ConversionService/Queries/GetRecordConversions/GetRecordConversions.cs:32-91` | 列出可做的轉換（只列 `Active`）、每列已轉與剩餘量（剩餘量可能為負，`ConversionModels.cs:20`） |
| `ConversionService/Commands/SaveConversion/SaveConversionHandlers.cs:47-49` | 設計器不編輯固定值 `header.set`，沒帶時保留原值 |
| `backend/src/DynamicModules.Domain/Entities/Dynamic/Workflow.cs:46` | `WorkflowState(OptionId, ReadOnly, Editable)`，沒有取消類旗標 |
| `backend/src/DynamicModules.Domain/Entities/Dynamic/ReferenceRelation.cs:8` | 參照關係只有 `Lookup`、`Detail` |
| `Dynamic/FieldService/Data/FieldRules.cs:123-130` | 參照目標不能是明細模組 |
| `Dynamic/AppService/Data/AppPackageData.cs:34` | `CurrentFormatVersion = 12`；`:258-266` `AppIntegrationDecl` 只有 `fields`、`events`、`checks` |
| `Dynamic/AppService/AppPackageValidator.V5.cs:22-25` | 整合欄位的 config 只收 11 個鍵，沒有 `relation` |
| `Dynamic/AppService/Integrations/IntegrationReconciler.cs:234-334` | 安裝整合時依序建欄位、事件、檢查，登記進 `ItemsJson`；`:150-201` 暫停時記下原本啟用的項目再全部停用，恢復時只還原那些 |
| `Dynamic/AppService/Integrations/IntegrationModels.cs:30-47` | `IntegrationItems` 有 `Fields`、`Events`、`Checks`、`SuspendedActive` |
| `Dynamic/AppService/AppExporter.cs:89-94` | 整合建出的欄位、事件、檢查不進一般 section |
| `Dynamic/DeleteService/DeletePlanner.cs:299-314` | 轉換引用的模組與欄位被刪時列為阻擋 |
| `Common/WriteJournal.cs:9-30`、`Dynamic/CheckService/CheckStage.cs:25` | 寫入日誌帶寫入前、後的值；寫入後階段依 `Order` 排（整合守衛 7、事件 8、事實後盾 9、檢查 10） |
| `backend/apps/inventory.app.json` | `inv-po-to-receipt`：`receipt-line.sourceLine` 整數；採購、進貨、出貨、調整單都有唯讀的 `cancelled` 狀態 |
| `backend/apps/crm-sales.app.json` | `crm-quote-to-order`：`order-line.fromLine` 整數；`crm-opportunity-to-quote` 是表頭轉換；訂單 `cancelled` 唯讀 |
| `backend/apps/mes.app.json` | `mes-quote-to-order`：`line.sourceLine` 整數；訂單 `cancel`、工令 `cancelled`、出貨單 `cancelled` 唯讀 |
| `frontend/src/presentation/dynamic/workflow/WorkflowTab.vue:209-272` | 狀態表有「唯讀」「可編輯」兩欄勾選 |
| `frontend/src/presentation/dynamic/conversions/` | `ConversionEditorDialog.vue`（設計器）、`ConvertDialog.vue`、`RecordConversions.vue`（記錄頁） |

所有明細模組都有 `seq` 自動編號欄位（`quote-line`、`order-line`、`po-line`、`receipt-line`、`shipment-line`、MES `line`），可以當列次。

## 目標

- 目標：
  1. **整合帶轉換**：整合可以宣告轉換，來源是夥伴的模組、目標是擁有者自己的模組；夥伴沒開就看不到轉換，已建的追溯保留。
  2. **取消類狀態**：狀態可標 `cancelled`；目標表頭處於取消類狀態時不計入已轉量，表頭轉換也可以重轉。
  3. **數量上限重驗**：目標明細改量、目標表頭離開取消類狀態，以及來源明細減量時，都重驗剩餘量，超過就整筆 409。
  4. **追溯到來源明細列**：新的參照關係 `lineTrace`（唯讀、只由轉換寫入），目標明細顯示「來源表頭 #列次 · 列標題」，讀者看不到來源時隱藏。
  5. **轉換明細依條件過濾**：轉換可以宣告明細條件，不符合的列不出現在勾選清單，也不計未轉量；設計器可以編輯。
  6. 既有積木包改用新能力（取消類旗標、`lineTrace`、採購轉進貨只轉實物列），pb2、pb3 直接套用。
- 非目標：
  - 銷售積木包成立、商機轉報價實際接成整合轉換、改名、代號改新前綴（pb2）；採購拆出、訂單轉出貨（pb3）。pb1 只交付能力，用測試專用套件驗整合轉換。
  - 明細列挑選器（`line-options` 端點）與追溯槽（`traceSlots`）：移到 s2e-a，跟工令一起做（D-01）。
  - 追溯守衛（有下游時擋上游取消與刪除）、上游唯讀守衛 `locksDownstream`、履約欄位、`fulfills`、共用計數：留在 s2e-a、s2e-b、s3c。
  - 反方向的整合轉換（來源是自己的模組、目標是夥伴的模組）：D-03。
  - #147（轉換編輯對話框沒選來源模組時送出空代碼）：塔台登記 `20261129-0549-1358` 已在 `fix/147-conversion-empty-query` 處理，本設計不重做。
- 反目標：
  - 整合為了轉換替夥伴或擁有者的群組加權限（違反 s2c §7「整合不改任何群組的權限」）。
  - 已轉量改存成計數器：現在由事實即時加總，改量、刪除、取消都會自動反映，不能退回存值。
  - 夥伴關閉時刪掉追溯欄位或追溯值。

## 限制

- **權限**：轉換一律以操作者自己的權限執行：來源表頭與明細要有 Read（含數量欄位可見），目標表頭與明細要有 Add。整合轉換不代授權限；倉管要轉別的積木包的採購單，要由管理員給他那個積木包的 Read（pb3 處理群組）。
- **fail closed**：整合不是 `Active`、轉換定義失效、條件判斷不到時，都當成不能轉或不符合，不放行。
- **事實優先**（資料模型 §3.4 原則 1）：重驗與已轉量一律看所有未刪除的目標記錄，不看轉換、整合、應用程式目前開不開。整合暫停時目標明細照樣受剩餘量約束。
- **併發**：剩餘量檢查與寫入在同一個交易內。SQLite 由既有 `WriteGate`（`BEGIN IMMEDIATE`）序列化；PostgreSQL 的做法見 TD-04。
- **相容**：格式 12 以下的檔案照舊讀（整數追溯欄位仍是合法的追溯欄位）；新鍵出現在舊格式檔案裡整份拒絕。
- **效能**：重驗只對本次寫入影響到的來源列計算，單筆來源列的下游通常是個位數。
- **風險**：寫入管線多一個階段，所有寫入都會經過它。緩解：本次寫入沒有碰到任何轉換的目標明細模組、目標表頭模組、來源明細模組時，只多一次轉換清單查詢就結束（同 `CheckStage` 的作法）。

## 做法比較

**整合帶轉換的落點：**

- 做法 A：轉換照舊存在 `Dynamic_Conversion`，整合在 `integrations[].conversions[]` 宣告，安裝時由 `IntegrationReconciler` 建立、登記進 `ItemsJson.Conversions`，暫停時把 `Conversion.Active` 關掉、恢復時打開。追溯欄位用整合自己新增的欄位。和事件、檢查完全同一套生命週期，執行轉換不必知道它來自整合。
- 做法 B：轉換表加「所屬整合」欄位，執行時即時查整合狀態決定能不能轉。好處是不必切 `Active` 旗標；壞處是要改資料表、重寫查詢，而且和事件、檢查的做法不一致，升級與匯出要另寫一套。
- 選擇：A。沿用已經驗過的整合生命週期（安裝、暫停、恢復、`Blocked`、升級、匯出），執行時另加一道整合狀態檢查補 fail closed（TD-02）。

**已轉量排除取消類：**

- 做法 A：狀態加 `cancelled` 旗標，`ConversionLedger` 讀目標表頭時依目標模組的狀態機排除。
- 做法 B：轉換定義自己列「不計入的目標狀態」。每個轉換各寫一份，同一張單據被兩個轉換指到時可能不一致，s2e 的履約來源也要同一個分類。
- 選擇：A，資料模型 §6.2 缺口 7 與訂單到出貨 §5.1 都已定為狀態旗標。

**明細追溯：**

- 做法 A：新增參照關係 `lineTrace`，指向明細模組，唯讀、只由轉換系統寫入。顯示、隱藏、索引、刪除保護都沿用參照欄位既有機制。
- 做法 B：維持整數欄位，只在前端把數字解析成標題。前端要另打 API 查每一列，讀者權限得另外判斷，容易 fail open。
- 選擇：A。s2e（工令追溯訂單列）、s3c（發票追溯出貨列）都會用同一個關係。

## 決定

- D-01 **pb1 只做 `lineTrace` 唯讀參照**：轉換明細的追溯欄位可以是 `lineTrace` 參照（也繼續接受唯讀整數欄位），由轉換系統寫入、使用者不能改。明細列挑選器（`line-options`）與追溯槽移到 s2e-a。否決：全做（挑選器與追溯槽在 pb1 沒有使用者，違反鐵則 3；新邊界已拿掉互斥追溯欄位，追溯槽的前提要在 s2e-a 重新確認）；都不做只加索引（使用者仍看不到對應哪一列）。（拍板：顧問，待使用者確認） **依 s2e 修訂（2026-12-01）：** s2e-a 判定追溯槽在新邊界不需要，挑選器改成 `lineTrace` 欄位上的 `linePick`、`derive`（[訂單到出貨](2026-11-11-order-workorder-shipment-design.md) §4.3、§10.3 T-1）。
- D-02 **來源明細減量不得低於已轉量**：來源明細列的數量改小，使已轉量（未取消的目標）大於新數量時，整筆 409「數量不能小於已轉出的 {n}」，要先取消或改小下游。否決：允許並顯示負的剩餘量（現況，違反資料模型 §3.4 原則 2）。這是原則 2 的延伸，s2e-a §4.5 原本只寫目標改量。（拍板：顧問，待使用者確認）
- D-03 **整合轉換只支援「來源是夥伴、目標是擁有者」**：追溯欄位必須在目標上，而整合只能在擁有者的模組加欄位（`AppPackageValidator.V5.cs:80`）；邊界重劃 §5 的三個用途（商機轉報價寫在銷售、訂單轉出貨與採購轉進貨寫在庫存）都是這個方向。邊界重劃 §6.2、roadmap pb1 寫的「或反過來」不做。否決：允許目標在夥伴（要讓整合在夥伴模組加欄位，破壞「欄位只加在擁有者」）。（拍板：證據）
- D-04 **取消類狀態的規則**：`cancelled: true` 的狀態必須同時 `readOnly: true`，而且不能是起始狀態。違反時套件驗證與設計器存檔都回 400「取消類狀態必須同時是唯讀狀態」「起始狀態不能是取消類狀態」。轉出取消類狀態的轉移照常允許（設計者自己決定），轉出時照 D-06 重驗。否決：不要求唯讀（取消後還能改量，已轉量分類就不穩定）。（拍板：證據，資料模型 §6.2 缺口 7、訂單到出貨 §5.1）
- D-05 **狀態已有記錄時不能改取消類旗標**：模組裡有未刪除記錄處於該狀態時，設計器存檔與套件升級都不能改這個狀態的 `cancelled`，回 400「這個狀態已有記錄，不能變更取消類設定；請先把記錄移出這個狀態」；升級預覽把這項歸「會影響既有資料」、不能勾（比照 `unlocksRecords`）。沒有記錄時可以改。否決：只擋關掉的方向（規則多一個方向，較難說明）；都允許（可能超轉而無從擋下，fail open）。（拍板：顧問，待使用者確認）
- D-06 **重驗的時機與範圍**：寫入後新增「轉換數量」階段，對本次寫入影響到的每一個來源明細列，算寫入後的已轉量與來源數量。受影響包括：目標明細新增、刪除、還原、改數量、改追溯值；目標表頭進入或離開取消類狀態、刪除、還原（展開它的所有明細）；來源明細改數量。只有在「寫入後已轉量 > 來源數量」而且這次寫入讓情況變糟（已轉量變多或來源數量變少）時才擋，舊資料原本就超量、這次沒碰到的不擋。看所有轉換（含停用的、整合暫停的），不看開關。否決：只在轉換時檢查（現況）；過帳時才檢查（草稿期間就可能超轉，s2e 的過帳重驗是另一層）。（拍板：證據，資料模型 §3.4 原則 2、訂單到出貨 §4.5 第 1、2 點）
- D-07 **表頭轉換的重轉**：沒有明細的轉換只計不在取消類狀態的目標；目標都取消了就可以再轉。取消的目標轉回非取消狀態時，若同一張來源已有另一張非取消的目標，回 409「這張單據已經轉換過了」。否決：取消後永遠不能重轉（現況，跟明細轉換的釋放規則不一致）。（拍板：證據，訂單到出貨 §4.5 第 1 點）
- D-08 **超量訊息依讀者權限組成**：目標改量超量時，讀者能讀來源表頭（Read 與資料範圍）就回「超過來源明細的數量：{來源標題} 第 {列次} 列共 {來源數量}，轉出合計會是 {寫入後已轉量}」，看不到就回「超過來源明細的數量（你無權檢視該單據）」，不帶標題與數量。來源減量（D-02）的訊息只帶本列自己的數字，不需過濾。否決：一律帶標題（洩漏看不到的單據）。（拍板：證據，訂單到出貨 §4.4「違反時整筆 409」的訊息規則）「能讀來源」另要求對來源明細有 Read、看得到來源數量欄位，三者都成立才帶標題與數量（主控暫定 2026-11-29，計畫審查發現：數量欄位被欄位權限隱藏時不能從訊息洩漏數量，fail closed）；來源表頭的標題欄位對讀者隱藏時同樣用無權版本（主控暫定 2026-11-29，實作審查發現）。只有容許比例看不到時，用帶比例的句子、比例與上限寫「…」，不看實際比例；讀者一律是原操作者，事件的系統身分不放寬；來源減量也依讀者判斷（[vg1 設計](2026-12-29-vg1-visibility-gate-design.md) §7.1，實作排 #536）。
- D-09 **明細條件 `lines.where`**：格式是 `{ "via": <來源明細的參照欄位，可省略>, "field": <下拉欄位>, "in": [<選項代號>] }`。省略 `via` 時 `field` 是來源明細自己的下拉欄位；有 `via` 時 `field` 是它指向的模組（只讀一層，可以是主檔符號，例如 `item/item.itemType`）的下拉欄位。值在 `in` 裡才算符合。只收一個條件（不收且／或組合）；一個條件就夠服務品項這兩個用途，需求出現再擴充。否決：通用規則條件（多欄位、運算子）（pb1 沒有用途，驗證與設計器表單都大很多）。（拍板：證據，形狀比照 `RefGuardConfig(FieldId, OptionIds)`，`FieldConfig.cs:63`）
- D-10 **判斷不到當不符合**：`via` 空白、指向的記錄已刪除、`field` 沒有值，都算不符合：不出現在勾選清單、不計未轉量；直接送 API 轉這一列回 400「這一列不符合轉換條件」。否決：當作符合（勾了才在存檔時被目標的品項守衛整筆擋下，就是現在的缺口）。（拍板：顧問，待使用者確認）
- D-11 **讀者看不到條件依賴的欄位或記錄時，不回轉換清單、轉換 403**（#525，2026-12-21；主控代決，使用者 2026-12-24 確認維持從嚴：缺權限由管理員補群組讀取權）：轉換對讀者回應的三處（記錄的轉換狀況、`inputs`、執行轉換）先確認讀者看得到條件依賴的每個欄位——明細自己的條件欄位、`via` 欄位、`via` 指向的模組有 Read 而且看得到條件欄位。任一看不到：轉換狀況顯示不可轉、原因「沒有明細條件欄位的檢視權限」、不列明細；`inputs` 不逐組評估（同數量欄位看不到）；執行轉換 403。逐列再看 `via` 指向的記錄，優先順序：**不在讀者資料範圍（含範圍外且已刪除）→ 那一列不列、不評估，直接送 API 轉它 403**，不論值符不符合、也不看 `onEmpty`；範圍內但已刪除 → 判斷不到，照 `onEmpty`（預設不符合，400）；`via` 空白 → 照 `onEmpty`。範圍判斷與取值是同一次查詢，條件只用那次讀到的值判斷，不另外不帶範圍再讀（#525 修正第一輪）。事件 `eachWhere` 的執行仍用系統讀取（下方原決定），只遮回應訊息。手選明細（`linePick`）的條件改成同一套讀者視角：看不到條件就不給清單、直接送 API 回 403（使用者決定 V3）；履約來源的寫入判斷用系統讀取，給讀者的「能不能手填」看不到條件時一律當不能（[vg1 設計](2026-12-29-vg1-visibility-gate-design.md) §7.3、§7.4，實作排 #536，上線前手選與履約仍是系統讀取）。理由：系統讀取會讓「哪幾列出現、能不能轉」透露讀者看不到的條件值，改成和分組欄位（s4p K-01）同一套語意。內建積木包的庫存、採購、銷售、會計群組都經主檔貢獻取得品項 Read、範圍全部，不受影響。
  - 原決定（2026-11-29，已由上方取代，保留作歷史）：**條件由系統判斷，不看讀者權限**：判斷 `via` 指向的記錄用系統讀取（同 `refGuard`），讀者對品項主檔沒有 Read 也能正確過濾。過濾只會讓可轉的列變少，不放寬權限。否決：用讀者權限讀（讀者看不到品項時全部判成不符合，轉換整個失效）。（拍板：證據，`refGuard` 先例）
- D-12 **設計器可以編輯明細條件**：轉換編輯對話框加一段「只轉符合條件的明細（選填）」：選「明細本身」或來源明細的一個參照欄位、該模組的一個下拉欄位、勾選選項。設計器也能清除條件。可選的欄位與選項由設計器權限的 `GET modules/{來源明細模組}/conversion-where-options` 提供，不放進轉換對話框用的 `GetConversionInputs`（一般使用者不該看到主檔的欄位結構）；`via` 只收一般參照、目標不能是明細模組（主控暫定 2026-11-29，實作時定）。否決：照 `header.set` 前例只能由套件設定（客戶要改「服務不轉進貨」這種業務政策得匯出改檔，違反鐵則 2）。（拍板：顧問，待使用者確認）
- D-13 **已轉過的列後來不符合條件**：品項從實物改成服務後，原本已轉出的目標照算進已轉量（事實優先），這一列不再出現在勾選清單；重驗（D-06）照常用數量上限，不再看條件。否決：條件改變就重算或擋下修改品項（條件是轉換的篩選，不是品項的守衛）。（拍板：證據，資料模型 §3.4 原則 1）
- D-14 **整合轉換的生命週期**：照做法 A。整合 `Active` 時轉換啟用；`Suspended`、`Held`、`Disabled`、`Blocked`、`Waiting` 時轉換停用，記錄頁看不到按鈕，`POST` 轉換回 404「轉換定義不存在或已停用」。追溯欄位是整合欄位，暫停時不刪，已轉出的目標保留追溯值。客戶在設計器自己停用的整合轉換，恢復時不被打開（同事件的 `suspendedActive`），整合照常 `Active`、不因此判 `Blocked`（主控暫定 2026-11-29：停用轉換只少一條可走的路，不會讓資料錯，尊重客戶設定；事件在同樣情況判 `Blocked`，兩者刻意不同）。設計器改了整合轉換的定義，下次調和判為 `itemConflict`、整合 `Blocked`，要管理員還原後重試（同事件）。否決：暫停時刪除轉換（升級與恢復要重建，已轉出目標的 `Conversion` 參照斷掉）。（拍板：證據，`IntegrationReconciler.cs:150-334`）
- D-15 **整合轉換的符號與限制**：`source`、`lines.sourceModule` 是夥伴符號（`<夥伴 id>/<模組代號>`），模組要列在 `with[].modules`；`target`、`lines.targetModule` 是擁有者自己的模組；`header.sourceField` 與 `lines.sourceLineField` 必須是**本整合新增的欄位**（不能用擁有者的基本欄位指向夥伴，否則就是硬依賴）；`copy` 的 `from` 是夥伴欄位、`to` 是擁有者欄位或本整合新增的欄位；`sourceStates` 是夥伴來源模組狀態欄位的選項代號；`header.set` 照格式 6 規則（目標的下拉）。轉換代碼與套件內、其他整合內的轉換代碼一起檢查重複。否決：追溯欄位可以用擁有者基本欄位（擁有者單開時欄位指向不存在的模組）。（拍板：證據，`AppPackageValidator.V5.cs:39-147`）
- D-16 **整合欄位可以宣告 `relation: "lineTrace"`**：`IntegrationConfigKeys` 加 `relation`，整合欄位只收 `lineTrace` 這個值（不收 `detail`）；目標必須是夥伴的明細模組。否決：另開專用的整合追溯宣告（多一套格式）。（拍板：證據）
- D-17 **`lineTrace` 欄位的規則**：只有參照欄位能設；目標必須是明細模組（一般參照仍不能指向明細模組，只有 `lineTrace` 例外）；必須唯讀；只能由套件或整合宣告，設計器可檢視、不能新增或改目標（同一判斷：訂單到出貨 §4.3「建欄」）；只有系統鍵寫得進去（轉換），使用者送來的值照既有唯讀規則丟掉。顯示文字是「來源表頭標題 #列次 · 列標題」，列次取明細模組依表頭編號的自動編號欄位，沒有自動編號時用列 Id；讀者對來源表頭模組沒有 Read 或不在資料範圍時照既有參照隱藏規則處理。否決：pb1 就開放使用者手選（D-01）。（拍板：證據，訂單到出貨 §4.3） **依 s2e 修訂（2026-12-01）：** 宣告了 `linePick` 的 `lineTrace` 可以不唯讀、由使用者挑選（仍只能由套件或整合宣告，仍不收 `fill`、`refGuard` 等設定），見 [訂單到出貨](2026-11-11-order-workorder-shipment-design.md) §4.3。
- D-18 **既有積木包怎麼改**：
  - 取消類旗標：CRM 訂單 `cancelled`；進銷存採購單、進貨單、出貨單、調整單 `cancelled`；MES 訂單 `cancel`、工令 `cancelled`、出貨單 `cancelled`；設計案 `cancelled`。潛在客戶、商機的 `lost` 不是唯讀，不標。
  - `lineTrace`：`crm-sales` 的 `order-line.fromLine`、`inventory` 的 `receipt-line.sourceLine` 改成 `lineTrace`（指向 `quote-line`、`po-line`），並 `showInList`、標籤「來源明細」。MES 的 `line.sourceLine` 不改（MES 報價與訂單在 pb2 刪除，改了是白工）。
  - 條件：`inv-po-to-receipt` 加 `lines.where: { "via": "po-line.item", "field": "item/item.itemType", "in": ["goods"] }`（品項主檔與 `itemType` 由 pb0 提供）。
  - 三個套件升到 pb1 的格式版本（TD-01）。
  否決：pb1 就把 `inv-po-to-receipt` 搬成整合（採購還沒拆出，pb3 做）。（拍板：證據）
- D-19 **Demo**：Demo 種子要示範成功路徑與主要失敗分支：採購單含實物與服務各一列，轉進貨只列實物列；進貨單取消後採購單剩餘量回來；進貨明細改超過剩餘量被擋；進貨明細看得到「來源明細」。整合轉換在 pb1 沒有內建用途，Demo 不示範，pb3 接上時補。否決：Demo 也做測試套件的整合轉換（Demo 只放內建積木包）。（拍板：證據，AGENTS.md「Demo 資料」）
- TD-01 **格式版本**：新鍵 `workflows[].states[].cancelled`、參照 `config.relation: "lineTrace"`、`conversions[].lines.where`、`integrations[].conversions[]`、整合欄位的 `config.relation` 歸同一個新版本，預設 13；pb0 若先升到 13，pb1 順延為 pb0 之後的下一號。新鍵出現在舊版本檔案裡整份拒絕；`AppJson.StrictOptions` 本來就拒絕未知成員。`UpgradeItems` 的狀態項目要比 `cancelled`（覆蓋率測試會擋沒比的屬性），轉換項目要比 `where`，整合項目要比 `conversions`。（拍板：待實作）
- TD-02 **執行時的整合檢查**：`ConvertRecordHandler`、`GetRecordConversions`、`GetConversionInputs` 對「登記在某個整合 `ItemsJson.Conversions` 裡、且屬於該整合（`ConversionIds` 的 id 相符，或登記沒有該代號的 id；#196）」的轉換，除了 `Conversion.Active`，還要確認該整合目前推導為 `Active`（不信任儲存的狀態，比照 `IntegrationGuardStage`）；不是就當不存在。陷阱：調和還沒跑（例如剛關掉夥伴）時 `Active` 旗標還是開的。（拍板：待實作）
- TD-03 **轉換數量階段**：新的 `IWriteStage`，排在事件（8）之後、檢查（10）之前或同層，讀 `IWriteJournal` 的寫入前後值。受影響的來源列照 D-06 收集；目標表頭的狀態變化要展開它的所有明細（日誌只有表頭）。已轉量照 `ConversionLedger` 的路徑算，但要能拿到寫入前與寫入後兩份（判斷「變糟」）。陷阱：同一筆請求裡多張目標指到同一來源列要合併計算；轉換本身（`ConvertRecordHandler`）也會經過這個階段，結果要和 handler 內的剩餘量檢查一致，不能雙重扣量。（拍板：待實作）
- TD-04 **PostgreSQL 併發**：SQLite 由 `WriteGate` 序列化。PostgreSQL provider 下，兩個人同時改兩張不同進貨單、指向同一採購列，可能各自通過重驗而超轉。實作者先查 `Persistence.Postgres` 現有的寫入序列化（交易隔離、鎖），不夠就對受影響的來源表頭取鎖（例如沿用 `ConvertRecordHandler` 的 `RowVersion` 條件更新）；並寫一個 PG 的併發測試。（拍板：待實作）
- TD-05 **`ConversionLedger` 的查法**：`lineTrace` 是參照欄位、有索引，可以直接以追溯欄位等於來源列 Id 查目標明細，再過濾表頭未刪除且不在取消類狀態；整數欄位維持現有路徑。兩種追溯欄位都存數字，`NumberOf` 照用。（拍板：待實作）
- TD-06 **匯出、刪除、升級**：整合建立的轉換不進一般 `conversions[]`（比照 `AppExporter.cs:89-94`），以整合宣告匯出（「整合建立的」判準同 TD-02：依轉換 id，舊登記照代號；#198）。代號被任一整合宣告用掉、但不屬於整合的轉換（客戶自建）仍不進 `conversions[]`（匯入驗證不收重複代號），落在匯出範圍時列匯出警告；宣告的允許超轉比例只取屬於整合的轉換現值；`DeletePlanner` 的轉換阻擋要含 `where` 引用的欄位與選項；`UpgradeInstalledAsync`、`ConflictAsync`、`CheckIntegrityAsync` 都加轉換項。（拍板：待實作）

## 驗收

共同前置（每案前置條件已各自寫明）：本機 Demo（`scripts/unattended/local-demo.sh`）已開啟進銷存與 CRM 與銷售；品項 A-100「六角螺絲」類型實物、S-1「安裝服務」類型服務（pb0 提供）。整合轉換的案例用測試專用套件 `test-owner`（擁有目標模組 `t-doc`、`t-doc-line`）與 `test-partner`（擁有來源模組 `p-doc`、`p-doc-line`，狀態 `open`、`void`，`void` 為取消類），只在測試專案。

### PB1-01 取消進貨單後採購單剩餘量回來（D-18 取消類） [ui]
#### 前置條件
- 採購單 PO-0101 已確認，第 1 列 A-100 數量 10
- 由 PO-0101 轉出的進貨單 RC-0101，第 1 列 A-100 數量 10，已過帳
#### 步驟
1. 開啟 RC-0101，把狀態改成「已取消」
2. 開啟 PO-0101，按「轉成進貨單」
#### 預期
- 轉換清單第 1 列顯示已轉 0、剩餘 10

### PB1-02 未取消的進貨草稿照樣佔量（反例，D-18 取消類） [ui]
#### 前置條件
- 採購單 PO-0102 已確認，第 1 列 A-100 數量 10
- 由 PO-0102 轉出的進貨單 RC-0102 是草稿，第 1 列數量 8
#### 步驟
1. 開啟 PO-0102，按「轉成進貨單」
2. 第 1 列「本次轉換」填 3，按「轉換」
#### 預期
- 清單第 1 列顯示已轉 8、剩餘 2
- 第 1 列顯示「超過剩餘數量」，沒有新的進貨單

### PB1-03 進貨明細改超過剩餘量被擋（D-06、D-08） [ui]
#### 前置條件
- 採購單 PO-0103 已確認，第 1 列 A-100 數量 10
- 由 PO-0103 轉出的進貨單 RC-0103 是草稿，第 1 列數量 8
- 操作者能讀採購單
#### 步驟
1. 開啟 RC-0103，把第 1 列數量改成 11，按「儲存」
#### 預期
- 顯示「超過來源明細的數量：PO-0103 第 1 列共 10，轉出合計會是 11」
- 重新開啟 RC-0103，第 1 列數量仍是 8

### PB1-04 進貨明細改在剩餘量以內可以存（正例，D-06） [ui]
#### 前置條件
- 同 PB1-03 的 PO-0103 與 RC-0103（第 1 列數量 8）
#### 步驟
1. 開啟 RC-0103，把第 1 列數量改成 10，按「儲存」
#### 預期
- 存檔完成，第 1 列數量顯示 10
- 開啟 PO-0103，按「轉成進貨單」，第 1 列剩餘 0

### PB1-05 看不到來源時超量訊息不帶單據（D-08） [api]
#### 前置條件
- 同 PB1-03 的 PO-0103 與 RC-0103（第 1 列數量 8）
- 使用者 U-WH 能讀寫進貨單，對採購單沒有 Read
#### 步驟
1. 以 U-WH 呼叫 API 把 RC-0103 第 1 列數量改成 11
#### 預期
- 回 409，訊息是「超過來源明細的數量（你無權檢視該單據）」，不含「PO-0103」與「10」

### PB1-06 採購明細減到低於已轉量被擋（D-02） [api]
#### 前置條件
- （2026-11-30 依 pb1 實作回寫：內建採購單確認後經簽核鎖定，畫面上做不到減量，改用自建、無簽核的採購類模組以 API 驗；見手冊 §7.7）
- 採購單 PO-0104 已確認，第 1 列 A-100 數量 10
- 由 PO-0104 轉出的進貨單 RC-0104 已過帳，第 1 列數量 8
#### 步驟
1. 開啟 PO-0104，把第 1 列數量改成 5，按「儲存」
#### 預期
- 顯示「數量不能小於已轉出的 8」
- 重新開啟 PO-0104，第 1 列數量仍是 10

### PB1-07 採購明細減到不低於已轉量可以存（正例，D-02） [api]
#### 前置條件
- 同 PB1-06 的 PO-0104 與 RC-0104
#### 步驟
1. 開啟 PO-0104，把第 1 列數量改成 8，按「儲存」
#### 預期
- 存檔完成，第 1 列數量顯示 8
- 按「轉成進貨單」，清單第 1 列剩餘 0

### PB1-08 取消的進貨單不擋採購減量（D-02、取消類） [api]
#### 前置條件
- 採購單 PO-0105 已確認，第 1 列數量 10；進貨單 RC-0105 第 1 列數量 8，已取消
#### 步驟
1. 呼叫 API 把 PO-0105 第 1 列數量改成 5
#### 預期
- 回 200，第 1 列數量是 5

### PB1-09 服務列不出現在轉換清單（D-09、D-18） [ui]
#### 前置條件
- 採購單 PO-0106 已確認：第 1 列 A-100 數量 5、第 2 列 S-1 數量 1
#### 步驟
1. 開啟 PO-0106，按「轉成進貨單」
#### 預期
- 清單只有一列：A-100，剩餘 5
- 清單沒有 S-1

### PB1-10 直接送 API 轉服務列被擋（反例，D-10） [api]
#### 前置條件
- 同 PB1-09 的 PO-0106
#### 步驟
1. 呼叫轉換 API，`lines` 只帶 PO-0106 第 2 列（S-1）數量 1
#### 預期
- 回 400，`lines[0].sourceLineId` 的訊息是「這一列不符合轉換條件」
- 進貨單筆數不變

### PB1-11 品項空白的列當不符合（D-10） [api]
#### 前置條件
- 測試資料：一張已確認的採購單，第 1 列 A-100 數量 2，第 2 列的品項以資料庫夾具清空、數量 3
#### 步驟
1. 讀該採購單的可用轉換
#### 預期
- `inv-po-to-receipt` 的 `lines` 只有第 1 列

### PB1-12 進貨明細顯示來源明細（D-17） [ui]
#### 前置條件
- 採購單 PO-0107 已確認，第 1 列 A-100「六角螺絲」數量 4（列次 1）
#### 步驟
1. 開啟 PO-0107，按「轉成進貨單」，第 1 列「本次轉換」填 4，按「轉換」
2. 開啟轉出的進貨單
#### 預期
- 明細第 1 列「來源明細」顯示「PO-0107 #1 · 六角螺絲」
- 「來源明細」欄位不能編輯

### PB1-13 沒有來源讀取權時隱藏來源明細（D-17） [api]
#### 前置條件
- 同 PB1-12 轉出的進貨單
- 使用者 U-WH 能讀進貨單，對採購單沒有 Read
#### 步驟
1. 以 U-WH 讀那張進貨單
#### 預期
- 明細第 1 列「來源明細」的顯示文字照參照隱藏規則處理，不含「PO-0107」「六角螺絲」

### PB1-14 報價轉訂單的訂單明細也顯示來源（D-18，第二個用途） [ui]
#### 前置條件
- CRM 報價單 Q-0101 已核准，第 1 列產品「年度維護方案」數量 2
#### 步驟
1. 開啟 Q-0101，按「轉成訂單」，第 1 列「本次轉換」填 2，按「轉換」
2. 開啟轉出的訂單
#### 預期
- 明細第 1 列「來源明細」顯示「Q-0101 #1 · 年度維護方案」

### PB1-15 取消類狀態必須唯讀（D-04） [ui]
#### 前置條件
- 設計器開啟一個自訂模組的狀態機，有狀態「作廢」，「唯讀」未勾
#### 步驟
1. 嘗試勾「取消類」
#### 預期
- 「取消類」在「唯讀」未勾時不能勾，旁邊顯示「取消類狀態必須同時是唯讀狀態」

### PB1-16 套件把非唯讀狀態標取消類被拒（反例，D-04） [api]
#### 前置條件
- 一份格式 13 的測試套件，某狀態 `cancelled: true`、`readOnly` 未設
#### 步驟
1. 上傳並開啟該套件
#### 預期
- 回 400，訊息含「取消類狀態必須同時是唯讀狀態」

### PB1-17 舊格式檔案帶新鍵被拒（TD-01） [api]
#### 前置條件
- 一份 `formatVersion: 12` 的測試套件，某狀態帶 `cancelled: true`
#### 步驟
1. 上傳該套件
#### 預期
- 回 400，整份拒絕

### PB1-18 狀態已有記錄時不能改取消類（D-05） [api]
#### 前置條件
- 進貨單狀態機的 `cancelled` 狀態已有 1 筆記錄
#### 步驟
1. 以設計者呼叫狀態機存檔，把 `cancelled` 狀態的取消類取消勾選
#### 預期
- 回 400，訊息是「這個狀態已有記錄，不能變更取消類設定；請先把記錄移出這個狀態」

### PB1-19 狀態沒有記錄時可以改取消類（正例，D-05） [api]
#### 前置條件
- 一個自訂模組的狀態機，狀態「作廢」唯讀、沒有任何記錄
#### 步驟
1. 存檔時把「作廢」標成取消類
#### 預期
- 回 200，重新讀狀態機，「作廢」是取消類

### PB1-20 設計器編輯明細條件（D-12） [ui]
#### 前置條件
- 系統管理員開啟「單據轉換」，編輯「採購單轉進貨單」
#### 步驟
1. 在「只轉符合條件的明細」把條件改成「品項 → 品項類型」是「實物」「服務」兩個都勾，儲存
2. 開啟 PB1-09 的 PO-0106，按「轉成進貨單」
#### 預期
- 儲存後顯示「轉換已儲存」
- 轉換清單出現 A-100 與 S-1 兩列

### PB1-21 整合轉換在夥伴開著時能轉（D-14、D-15） [api]
#### 前置條件
- 已開啟 `test-partner` 與 `test-owner`，整合 `t-from-partner`（宣告轉換 `t-p-to-doc`）為 `Active`
- 來源 P-001 狀態 `open`，第 1 列數量 6
- 使用者 U-1 對 `p-doc`、`p-doc-line` 有 Read，對 `t-doc`、`t-doc-line` 有 Add
#### 步驟
1. 以 U-1 讀 P-001 的可用轉換
2. 以 U-1 轉第 1 列 4
#### 預期
- 可用轉換有 `t-p-to-doc`，第 1 列剩餘 6
- 轉換成功，新 `t-doc` 的表頭追溯指向 P-001，明細追溯指向第 1 列；再讀可用轉換，剩餘 2

### PB1-22 夥伴關閉時轉換消失、追溯保留（D-14） [api]
#### 前置條件
- 接 PB1-21 的狀態（已轉出 4）
#### 步驟
1. 關閉 `test-partner`
2. 讀 PB1-21 轉出的 `t-doc`
3. 呼叫轉換 API 轉 P-001 第 1 列 1
#### 預期
- 整合狀態是 `Suspended`
- `t-doc` 的表頭與明細追溯值仍在
- 轉換 API 回 404（夥伴模組已關閉或轉換已停用）

### PB1-23 夥伴重開後轉換回來、已轉量延續（D-14） [api]
#### 前置條件
- 接 PB1-22 的狀態
#### 步驟
1. 重新開啟 `test-partner`
2. 讀 P-001 的可用轉換
#### 預期
- 整合回到 `Active`；可用轉換有 `t-p-to-doc`，第 1 列已轉 4、剩餘 2

### PB1-24 整合暫停時目標改量照樣受剩餘量約束（D-06 事實優先） [api]
#### 前置條件
- 接 PB1-22 的狀態（`test-partner` 關閉，`t-doc` 第 1 列數量 4、來源數量 6）
#### 步驟
1. 把 `t-doc` 第 1 列數量改成 7
#### 預期
- 回 409，訊息以「超過來源明細的數量」開頭

### PB1-25 整合轉換不代授權限（限制、D-14） [api]
#### 前置條件
- 同 PB1-21 的開啟狀態
- 使用者 U-2 對 `t-doc` 有 Add，對 `p-doc` 沒有 Read
#### 步驟
1. 以 U-2 呼叫 P-001 的轉換 API
#### 預期
- 回 404，`t-doc` 筆數不變

### PB1-26 整合轉換的目標不是擁有者模組被拒（D-03、D-15） [api]
#### 前置條件
- 一份測試套件的整合轉換 `target` 寫成夥伴符號 `test-partner/p-doc`
#### 步驟
1. 上傳該套件
#### 預期
- 回 400，錯誤指向 `integrations[0].conversions[…].target`

### PB1-27 整合轉換的追溯欄位不是整合欄位被拒（D-15） [api]
#### 前置條件
- 一份測試套件的整合轉換 `header.sourceField` 指向擁有者模組的基本欄位
#### 步驟
1. 上傳該套件
#### 預期
- 回 400，錯誤指向 `header.sourceField`

### PB1-28 表頭轉換取消後可以重轉（D-07） [api]
#### 前置條件
- 測試套件的表頭轉換（沒有明細）`t-head`：來源 H-001 已轉出目標 T-001
#### 步驟
1. 把 T-001 轉到取消類狀態
2. 再轉 H-001 一次
3. 把 T-001 轉回非取消狀態
#### 預期
- 步驟 2 成功，產生 T-002
- 步驟 3 回 409「這張單據已經轉換過了」，T-001 仍在取消類狀態

### PB1-29 目標離開取消類時重驗剩餘量（D-06） [api]
#### 前置條件
- 測試套件的明細轉換：來源列數量 10；目標 A 數量 10 已取消；目標 B 數量 10 未取消
- 目標的狀態機有「取消類 → 草稿」的轉移
#### 步驟
1. 把目標 A 轉回草稿
#### 預期
- 回 409，訊息以「超過來源明細的數量」開頭；目標 A 仍是取消類

## ERP 對照

以 [ERP 資料模型](2026-11-10-erp-data-model-design.md) 為準：

- **單據鏈接點是轉換**（§3.1、§3.2）：採購 → 進貨、訂單 → 出貨、商機 → 報價。pb1 只提供能力，邊界重劃 §5 決定由哪個積木包擁有。
- **取消的下游不佔已轉量**（§3.3 規則 2）：本設計的取消類狀態與已轉量排除。
- **上限在每次寫入時驗證**（§3.4 原則 2）：目標改量、目標離開取消類、來源減量都重驗。
- **追溯到明細列**（§3.4 原則 6）：`lineTrace`。
- **只沿實際追溯扣量**（§3.4 原則 7）：手動建立、沒有追溯值的目標明細不扣任何來源（沿用現況）。
- **主檔全系統一份**：條件引用品項主檔的 `itemType`，不在各單據複製一份類型。

Odoo（17／18）的做法 ⚠️ 依過去閱讀 Odoo 原始碼的理解，本輪未逐行查證：

- 跨模組串接用橋接模組（`purchase_stock`、`sale_stock`，`auto_install`，依賴兩邊）；本設計的整合轉換對應這種橋接。
- 進貨、出貨由採購、訂單確認時建立的 `stock.move` 承接，`purchase_line_id`、`sale_line_id` 追溯到來源明細列；已收量、已出量只算 `state = done` 的移動，取消的不算。對應 `lineTrace` 與取消類狀態。
- 只有庫存類品項（`type` 為 `product`／`consu`）會產生 `stock.move`，服務列不入庫、不出貨。對應 `lines.where`。
- 採購明細把訂購量改到低於已收量時擋下（提示先做退貨）；銷售明細則只警告。本設計兩邊一律擋下（D-02），比較簡單也一致。
- 差異：Odoo 由確認自動產生進出貨，本設計由使用者勾選轉換（部分轉換、分批收貨），自動建立留給 s2e。

## 宗旨檢查（`formwright-purpose-check`）

1. 機制還是政策：**通過**。取消類旗標、追溯、重驗、整合轉換都是平台機制；「服務不轉進貨」是政策，寫在轉換定義的 `lines.where`，系統管理員在設計器可改（D-12），預設由套件提供。
2. 寫死掃描：**不適用**（設計階段，實作審查時跑）。預定的可寫死項目：取消類必須唯讀、不能是起始狀態（資料完整性）；超量 409（完整性守衛）；`lineTrace` 唯讀、只由系統寫入（完整性）；明細條件只收一個條件（技術限制）。
3. 單一來源：**通過**。剩餘量只由 `ConversionLedger` 算，轉換與重驗共用；前端不另算。
4. 兩個應用程式：**通過**。整合轉換三個用途（商機轉報價、訂單轉出貨、採購轉進貨）；取消類釋放與重驗：採購轉進貨、報價轉訂單；`lineTrace`：進貨明細、訂單明細（之後出貨、工令、發票）；明細條件：採購轉進貨、訂單轉出貨（pb3）。
5. 空系統：**通過**。沒有轉換時新階段只多一次查詢；沒有整合時調和沒有轉換可建。
6. 套件只用定義組成：**通過**。積木包只宣告旗標、欄位、轉換、條件，程式沒有特定積木包代碼。
7. ERP 對照：**通過**（上一節）。
8. 權限 fail closed、驗證不只在前端、沒有執行期 DDL：**通過**。整合不是 `Active` 就當轉換不存在（TD-02）、不代授權限；重驗、條件、旗標規則都在後端；不建表、不改結構（`Cancelled` 存在狀態機既有 JSON，追溯與條件存在既有欄位 `Config` 與轉換 `Definition`）。
9. 不限產業：**通過**。服務品項不入庫在貿易商（安裝服務）、服務業（顧問時數）、工廠（委外加工費）都成立；取消與部分轉換是所有單據鏈的通則。

## 各開關組合下的行為

擁有者 O（目標模組所在、宣告整合的積木包）、夥伴 P（來源模組所在）。pb3 的實例：O＝庫存、P＝採購或銷售；pb2 的實例：O＝銷售、P＝客戶開發。

| O | P | 整合狀態 | 轉換按鈕 | 已建的目標與追溯 | 目標改量重驗 |
|---|---|---|---|---|---|
| 開 | 開 | `Active` | 有（操作者要有兩邊權限） | 正常 | 有 |
| 開 | 關 | `Suspended`（`onPartnerClosed: skip`）或 `Held`（`block`） | 沒有 | 保留，追溯值顯示照參照規則（P 的資料唯讀保留） | 有 |
| 關 | 開 | `Suspended` | 沒有（目標模組關閉） | O 的資料唯讀 | 不適用（O 唯讀） |
| 開 | 沒裝 | `Waiting` | 沒有 | 沒有 | 不適用 |
| 開 | 開，但管理員停用整合 | `Disabled` | 沒有 | 保留 | 有 |
| 開 | 開，但整合項目被改 | `Blocked` | 沒有 | 保留 | 有 |

刪除 P 時，O 的整合轉換與整合欄位指向 P 的模組，由既有 `DeletePlanner` 的轉換與參照阻擋處理，跟現在整合欄位指向夥伴時一樣（已知限制 3）；O 開啟中時另有 `appDependent`。

啟停只動整合自己的轉換（#194）：暫停、擱置、停用、判 `Blocked` 與升級取消登記時，比對整合登記的 `items.conversionIds`（和調和認領同一個判準）。客戶刪掉整合轉換後用同代號自建的，開關不動、不記進 `suspendedActive`，升級預覽的停用清單也不列；沒有 `conversionIds` 的舊登記照舊依代號啟停。

執行時閘門（TD-02）用同一個判準（#196）：只有屬於整合的轉換（id 相符，或登記沒有該代號的 id）受整合狀態閘控；客戶同代號、不同 id 的轉換照一般轉換規則可用。升級預覽的唯讀衝突比對（`ConflictAsync`）也不比對它的定義。

刪除 O（擁有者）時，它的整合宣告的轉換（整合項目 `items.conversions`）跟著刪除，掛在 P 的來源模組上也不構成 `conversion` 阻擋（#179，主控暫定 2026-12-01，待使用者確認）：`AppDeleteScope.OwnedConversionIds` 讓 `DeletePlanner` 把它們視為刪除集合內；碰到 O 成員模組的由 `ModuleRemover` 移除，其餘由 `DeleteAppHandler` 補刪。所有權以轉換 id 認（整合登記 `items.conversionIds`，安裝與升級時寫入，比照整合欄位的 `fieldId`），不只看代號：客戶刪掉整合轉換後用同代號自建的，不豁免也不刪；沒有 `conversionIds` 的舊登記一律不認，照一般轉換擋（審查必修 1）。刪除 P 時不另加新阻擋，照上一段既有規則。

## 格式改動

格式 13（TD-01；pb0 先升版則順延）。

| 位置 | 新鍵 | 用途 |
|---|---|---|
| `workflows[].states[]` | `cancelled: true` | 取消類狀態（D-04） |
| 參照欄位 `config` | `relation: "lineTrace"` | 明細追溯（D-17） |
| `conversions[].lines` | `where: { via?, field, in[] }` | 明細條件（D-09） |
| `integrations[]` | `conversions[]` | 整合轉換，元素格式同 `conversions[]`，符號規則見 D-15 |
| 整合欄位 `config` | `relation`（只收 `lineTrace`） | 整合新增的明細追溯欄位（D-16） |

整合轉換範例（pb3 搬遷採購轉進貨時的樣子，pb1 只用測試套件驗）：

```json
"integrations": [{
  "code": "from-purchase",
  "with": [{ "id": "purchase", "modules": ["po", "po-line"] }],
  "fields": [
    { "module": "receipt", "block": "main", "code": "fromPo", "type": "reference",
      "label": { "zh-TW": "來源採購單" },
      "config": { "readOnly": true, "showInList": true, "refTarget": { "kind": "module", "app": "purchase", "key": "po" } } },
    { "module": "receipt-line", "block": "main", "code": "sourceLine", "type": "reference",
      "label": { "zh-TW": "來源明細" },
      "config": { "readOnly": true, "showInList": true, "relation": "lineTrace", "refTarget": { "kind": "module", "app": "purchase", "key": "po-line" } } }
  ],
  "conversions": [{
    "code": "inv-po-to-receipt", "name": { "zh-TW": "採購單轉進貨單" }, "active": true,
    "source": "purchase/po", "target": "receipt", "sourceStates": ["confirmed"],
    "header": { "sourceField": "receipt.fromPo", "copy": [{ "from": "purchase/po.supplier", "to": "receipt.supplier" }] },
    "lines": {
      "sourceModule": "purchase/po-line", "targetModule": "receipt-line", "sourceLineField": "receipt-line.sourceLine",
      "quantity": { "from": "purchase/po-line.qty", "to": "receipt-line.qty" },
      "copy": [{ "from": "purchase/po-line.item", "to": "receipt-line.item" }],
      "where": { "via": "purchase/po-line.item", "field": "item/item.itemType", "in": ["goods"] }
    }
  }]
}]
```

## 驗證規則

套件驗證（`AppPackageValidator`）與設計器存檔共用同一套判斷：

- 狀態：`cancelled` 要 `readOnly`；起始狀態不能是取消類；已有記錄時不能改（D-04、D-05）。
- `lineTrace`：參照欄位、目標是明細模組、唯讀；設計器不能新增或改目標（D-17）。
- 轉換明細的追溯欄位：唯讀整數，或指向來源明細模組的 `lineTrace`（`ConversionValidator` 放寬）。
- `lines.where`：`via` 是來源明細啟用中的參照欄位；`field` 是來源明細或 `via` 目標模組上啟用中的下拉欄位；`in` 至少一個、都是該欄位啟用中的選項（D-09）。執行前重驗定義時一併檢查，失效就顯示「轉換定義已失效，請聯絡管理者檢查設定」。
- 整合轉換：D-15 的符號規則；代碼全站唯一（套件轉換與所有整合轉換一起比）。

## 權限

- 轉換照操作者自己的權限（限制「權限」）；整合不加任何群組權限。
- 整合轉換（屬於該整合的，見 TD-02）只有在整合推導為 `Active` 時存在，否則 404，與「不存在」相同（#15 的不洩漏規則）。
- 超量訊息依讀者權限組成（D-08）；`lineTrace` 的顯示照參照隱藏規則（D-17）。
- 讀者看不到條件依賴的欄位或記錄時不回轉換清單、轉換 403；事件等不對讀者回應的用途仍用系統讀取（D-11）。

## 已知限制

1. 整合轉換只支援「夥伴 → 擁有者」方向（D-03）。
2. 明細條件只收一個下拉條件、只讀一層參照（D-09）。
3. 刪除夥伴時被擁有者的整合轉換與整合欄位阻擋，要先處理擁有者；跟現有整合欄位指向夥伴時相同，pb3 若造成實際困擾再設計「成對卸除」。
4. 已轉過、後來不符合條件的列，已轉量照算但不再出現在清單（D-13）；要再轉得先改回條件。
5. 使用者還不能自己挑來源明細列（挑選器在 s2e-a，D-01）；自建轉換在設計器只能選唯讀整數欄位當追溯，`lineTrace` 只能由套件或整合宣告。
6. 已存在的超量資料（pb1 之前就超轉的）不會被追溯擋下，只在下次碰到那一列且讓情況更糟時才擋（D-06）。

## 待使用者確認（主控裁決待確認）

由 `lifecycle:domain-advisor`（triage）判定 decided、照推薦定案，使用者確認或推翻後改拍板：

1. D-01：pb1 只做 `lineTrace` 唯讀追溯，挑選器與追溯槽移到 s2e-a。
2. D-02：來源明細減量不得低於已轉量（使用者看得到：採購減量前要先處理進貨單）。
3. D-05：狀態已有記錄時不能改取消類旗標。
4. D-10：條件判斷不到時當不符合。
5. D-12：設計器可以編輯明細條件。

**使用者 2026-11-30 裁決**：新增的資料完整性守衛清單中，「轉換量超過來源剩餘量回 409」與 D-02「來源明細減量不得低於已轉量」屬業務政策，要改成可設定（允許超轉比例，預設 0%，行為同現在）；另開 #184 實作，本段上線版本仍為寫死。其餘守衛（取消類必唯讀且非起始、`lineTrace` 限制、明細條件只收一個下拉欄位一層參照）確認可寫死。

另有一項偏離上游文件、由證據定案（D-03）：邊界重劃 §6.2 與 roadmap pb1 寫的「或反過來」不做。

## 留給 builder

**影響範圍與檔案：**

- Domain：`Workflow.cs`（`WorkflowState` 加 `Cancelled`、`IsCancelledState`）、`ReferenceRelation.cs`（加 `LineTrace`）、`Conversion.cs`（`ConversionLines` 加 `Where`）。
- Application：`ConversionService/`（`ConversionLedger` 排除取消類、走 `lineTrace` 索引；`ConversionValidator` 接受 `lineTrace` 與 `where`；`ConvertRecordHandler`、`GetRecordConversions`、`GetConversionInputs` 套用條件與整合檢查）、新的轉換數量階段（`IWriteStage`，DI 註冊在 `DependencyInjection.cs` 寫入階段那一段）、`FieldService/Data/FieldRules.cs`（`lineTrace` 例外）、`References/ReferenceResolver.cs`（列顯示文字）、`WorkflowService/WorkflowSaveValidator.cs`（D-04、D-05）、`AppService/`（`AppPackageData.cs` 格式、`AppPackageValidator`（V5 整合轉換、狀態、`where`）、`AppFlowInstaller.ConversionInputOf`、`Integrations/IntegrationReconciler.cs`、`IntegrationModels.cs`（`IntegrationItems.Conversions`、`SuspendedActive.Conversions`）、`AppExporter.cs`、`Upgrade/UpgradeItems.cs`、`Upgrade/UpgradeFlowGuards.cs`）、`DeleteService/DeletePlanner.cs`。
- 訊息：新訊息走 `Common/Localization/IMessageCatalog`，四語。
- 前端：`presentation/dynamic/workflow/WorkflowTab.vue`（「取消類」欄，未勾唯讀時停用並顯示原因）、`presentation/dynamic/conversions/ConversionEditorDialog.vue`（明細條件段）、明細表格顯示 `lineTrace` 參照文字；四語 `shared/i18n/<code>/ui.json`。
- 套件：`backend/apps/crm-sales.app.json`、`inventory.app.json`、`mes.app.json`（D-18）；`app.schema.json` 同步新鍵。
- Demo 種子（D-19）：改種子前照 `.claude/rules/backend.md` 先 grep 既有斷言。
- 手冊 `docs/manual.md`：取消後剩餘量釋放、改量超過被擋、服務列不轉進貨、來源明細欄、設計器的取消類與明細條件。
- 不需 migration：新屬性都在既有 JSON 欄位。

**測試切法：**

- 單元：`Workflow.IsCancelledState`；`where` 判斷（空白、刪除、無值、不在選項）；超量訊息組成（D-08）→ PB1-05、PB1-10、PB1-11。
- 整合（`dotnet test` 對應類別）：`ConversionLedger` 取消類排除、表頭轉換重轉 → PB1-01、02、28；轉換數量階段 → PB1-03、04、06、07、08、24、29；套件驗證與格式 → PB1-16、17、26、27；狀態機存檔 → PB1-18、19；整合轉換生命週期（測試專用套件 `test-owner`、`test-partner`，比照訂單到出貨 §5.5）→ PB1-21～25；`lineTrace` 顯示與隱藏 → PB1-12、13、14；PostgreSQL 併發（TD-04）。
- 前端 vitest（窄範圍 `--maxWorkers=2`）：`WorkflowTab` 取消類欄位、`ConversionEditorDialog` 條件段。
- 端到端（`formwright-demo-verify`，390、820、1366、1920 四種寬度）：PB1-01、03、06、09、12、14、15、20。
- 標 `[api]` 的案例由上面的整合測試涵蓋，qa-verify 不執行。

**pb2、pb3 怎麼接：**

- pb2：銷售積木包成立時，`crm-opportunity-to-quote` 改寫成銷售積木包的整合轉換（`with: crm`，表頭轉換，`quote.fromOpportunity` 改為整合欄位）；報價轉訂單留在銷售套件內，`order-line.fromLine` 沿用 `lineTrace`。
- pb3：`inv-po-to-receipt` 搬成庫存積木包對採購的整合轉換（範例見「格式改動」）；新增訂單轉出貨（庫存對銷售，`shipment-line.sourceLine` 為 `lineTrace`，`where` 只轉實物）；倉管群組對採購單、訂單的 Read 由 pb3 設計。

**待澄清：** 無；「待使用者確認」五項不阻擋實作。

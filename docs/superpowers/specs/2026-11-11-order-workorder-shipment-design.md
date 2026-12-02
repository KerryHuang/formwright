# s2e 設計：訂單到出貨——履約量、追溯守衛與訂單建工令（銷售、生產、庫存）

> 起草 2026-11-11｜五輪審查與使用者裁決修訂｜**2026-12-01 依積木包邊界改寫**（見下方說明，修訂紀錄 §12.6）＋改寫後審查修正（§12.7）｜路線階段 2 的訂單到出貨段，分兩個依序交付的工作單元 **s2e-a**（§9.2，本次改寫的重點）、**s2e-b**（§9.3）｜前置：[ERP 資料模型](2026-11-10-erp-data-model-design.md)（下稱「資料模型」）、[積木包邊界重劃](2026-11-29-package-boundary-design.md)（下稱「邊界重劃」）、[pb1 轉換核心](2026-11-29-pb1-conversion-core-design.md)、[超轉容許](2026-11-30-conversion-tolerance-design.md)、[pb2 銷售](2026-11-29-pb2-sales-package-design.md)、[pb3 採購與庫存](2026-11-29-pb3-purchase-inventory-design.md)、[pb4 設備保養與品質](2026-11-29-pb4-maintenance-quality-design.md)、[應用程式整合層（s2c）](2026-11-09-app-integration-design.md)、[事件、檢查、分錄](2026-11-08-events-ledger-design.md)
> 本文件**只寫設計，不改程式**。現況以 main `f98dee72` 的 `backend/apps/*.app.json` 與程式為準。
> 標「（主控判斷，待確認）」的是使用者看得到的取捨，彙整在 §10.2；技術判斷在 §10.3。文中「情境 N」指資料模型 §11 的驗收情境；T-A、T-S、T-B 是 §9 的測試編號。

**2026-12-01 依積木包邊界改寫。** 原設計寫於 2026-11-11，當時的積木包是 CRM、MES、進銷存，兩邊都開時用「擁有者換手」與「組合覆蓋」收掉重複的報價、訂單、出貨單。2026-11-29 起邊界重劃改成一種單據只歸一個積木包：客戶開發（`crm`）、銷售（`sales`：報價、訂單）、採購（`purchase`）、庫存（`inventory`：進貨、出貨、盤點、庫存異動）、生產（`production`：工令、製程、報工、工序）、設備保養、品質管理。改寫前的全文在 `git show f98dee72:docs/superpowers/specs/2026-11-11-order-workorder-shipment-design.md`。

已由 pb1～pb4 做掉、本文件不再設計的：

| 原 s2e 項目 | 做在哪裡 |
|---|---|
| 取消類狀態 `cancelled`（必須唯讀、不能是起始）、已轉量排除取消、表頭轉換可重轉 | pb1 D-04、D-05、D-07 |
| 目標改量、目標離開取消類、來源減量時重驗剩餘量（原 §4.5 第 1、2 點） | pb1 D-02、D-06；超轉容許 D-02 加上允許超轉比例 |
| 明細追溯參照 `relation: "lineTrace"`（唯讀、只由轉換寫入、顯示「單號 #列次 · 品名」） | pb1 D-16、D-17 |
| 整合帶轉換（原缺口 2）：商機轉報價、採購轉進貨、訂單轉出貨 | pb1 D-14、D-15；pb2 D-06；pb3 D-05、D-06 |
| 數量鏈改小數 3 位（原 §5.7） | pb2 D-13、pb3 D-13 |
| 銷售訂單草稿起始、草稿只有主管能取消、表頭與明細交期 | pb2 D-04、pb2 D-03（明細交期） |
| 品質異常參照訂單與工令改成整合欄位（原第 22 項） | pb2 D-07、pb4 |
| MES 報價、訂單、出貨單刪除，`stockOut` 移除，機制測試搬到測試專用套件（原 §5.5） | pb2、pb3 D-08、TD-02 |

新邊界不做（理由見 §3「不再需要的機制」）：擁有者換手、組合覆蓋（`overrides`）、工令兩個互斥追溯欄位（`crmLine`、`salesLine`）與追溯槽（`traceSlots`、`sourceKind`）、單開 MES 時的 MES 訂單與出貨路線、MES 出貨單的 `salesLine`／`crmLine` 複製（`fillFrom`、`lock` 複製 `lineTrace`）。

留在 **s2e-a**（本次寫到可直接實作）：

1. **手選來源明細列**：工令以新的整合欄位「來源訂單明細」挑選銷售訂單的某一列，表頭與品項由明細推得並鎖住（§4.3）。追溯槽依新邊界判定不需要，改成 `lineTrace` 欄位自己的 `linePick`、`derive` 設定。
2. **履約量核心**：訂單明細的已完工量 `producedQty`、已出貨量 `deliveredQty` 由事實推算；來源由來源積木包的整合宣告、目標擁有者以白名單同意；人工基準量、上下限、快照重算、fail closed、目標擁有者關閉時只檢查不寫回（§4.4）；轉換剩餘量扣基準量（`fulfills`，原排在 s2e-b，§4.5）。
3. **追溯守衛**：有下游時擋上游取消與刪除；上游處於鎖定狀態（`locksDownstream`）時擋下游取消、刪除、沖銷與改掛（§4.7）。

留在 **s2e-b**（§9.3，開工前另行細化）：訂單確認建工令、完工入庫（含不限單一末道）、報工沖銷沖銷入庫（`ofRecord`）、訂單狀態依履約量自動轉移、補連動、整合卸除、列層級事實鎖例外、服務品項履約。s2e-a 的格式與核心不能把它們堵死（每項的銜接點寫在 §9.3）。

## 1. 現況盤點（2026-12-01，main `f98dee72`）

| 項目 | 現況 | 位置 |
|---|---|---|
| 銷售訂單狀態機 | `draft → confirmed`（業務、主管）、`confirmed → shipped`（所有人）、`shipped → completed`（所有人）、`shipped → confirmed`（主管，pb3 D-07 的退回）、`draft`／`confirmed → cancelled`（主管）；`completed` 唯讀、`cancelled` 唯讀且取消類；沒有從 `completed` 重開的轉移 | `backend/apps/sales.app.json` workflows `order` |
| 訂單明細 | 有 `seq`（項次）、`item`（選填）、`qty`（3 位）、`dueDate`、`fromLine`（`lineTrace` 指向報價明細）；**沒有**已完工量、已出貨量 | 同上，模組 `order-line` |
| 工令追溯訂單 | 生產的整合 `fromSales`（`with: sales/order`）加整合欄位 `workorder.order`「來源訂單」：一般參照、使用者可選、只到表頭 | `backend/apps/production.app.json` `integrations[0]` |
| 工令品項 | `item` 必填，`refGuard` 限品項類型實物，選了帶品號、品名、單位 | 模組 `workorder` |
| 工令完工量 | `completedQty` 彙總報工 `finalGood`（3 位）；`shippedQty`、`liveShipments` 已在 pb3 刪除 | 同上 |
| 出貨追溯訂單 | 庫存的整合 `fromSales`：`shipment.fromOrder`（表頭追溯）、`shipment-line.sourceLine`（`lineTrace` 指向 `sales/order-line`）；整合轉換 `inv-order-to-shipment` 只從 `confirmed` 轉、只轉實物列 | `backend/apps/inventory.app.json` `integrations[1]` |
| 進貨追溯採購 | 庫存的整合 `fromPurchase`：`receipt.fromPo`、`receipt-line.sourceLine`（`lineTrace`）；轉換 `inv-po-to-receipt` | 同上 `integrations[0]` |
| `lineTrace` 規則 | 必須唯讀，不收 `defaultValue`、`fill`、`refGuard`、`parentFilter`；只有轉換的系統鍵寫得進去；合法＝列存在且表頭未刪除 | `FieldRules.CheckLineTrace`、`FieldRules.LineTraceValueSettings`、`ReferenceValidator.LineTraceKeysAsync` |
| 明細列挑選 | 沒有挑選端點；`records/light` 對明細模組回 404，上限 50 筆 | `GetLightRecordsHandler`（`MaxSize = 50`） |
| 寫入後階段 | 整合守衛 7、事件 8、事實後盾 9、簽核後盾 9、分錄後盾 9、轉換數量 9、檢查 10、任務 11、12 | 各 `*Stage.cs` 的 `Order` |
| 轉換數量階段 | 寫入後重驗「佔量的已轉量 ≤ 上限（來源數量 ×（1＋允許超轉比例））」，只在變糟時擋；看所有轉換，不看開關 | `ConversionService/ConversionQuantityStage.cs`、`ConversionLedger.cs` |
| 取消、刪除上游 | 不檢查下游：有未取消出貨單的訂單照樣能取消；有進貨單的採購單照樣能取消；刪除明細列直接軟刪 | `DetailWriter.ApplyAsync`、狀態轉移與刪除 handler |
| 事實後盾 | 有事實的記錄除狀態欄位與彙總外不能改 | `EventService/FactBackstopStage.cs` |
| 套件格式版號 | `CurrentFormatVersion = 14`（14 是允許超轉比例 `lines.tolerancePercent`）；內建業務積木包目前都是格式 13 | `AppService/Data/AppPackageData.cs:36` |

## 2. 目標、不做、延後

**目標：**

1. 工令能追溯到銷售訂單的某一列：生管手動選列（s2e-a），訂單確認時自動逐列建立（s2e-b）。
2. 訂單明細有已完工量 `producedQty`、已出貨量 `deliveredQty`，由事實推算，任何積木包開關都不歸零（資料模型 §3.4 原則 1）；沒有自動來源時可人工記基準量。
3. 數量上限在每次寫入時驗證：已出貨量不超過訂購量（含允許超轉比例），已完工量減少時不低於已出貨量；轉換剩餘量扣掉人工基準量。
4. 有下游時擋下上游取消與刪除；上游結案（鎖定狀態）時擋下游取消、刪除、沖銷與改掛。
5. 每個積木包仍能獨立開關；七種組合（§8.2）與中途開關都有明確行為。

**交付方式：** 兩個依序交付的工作單元（使用者裁決，§10.1 第 2 項）。s2e-a 交付追溯、履約核心與守衛，用的是 pb1～pb3 已有的整合欄位與整合轉換；s2e-b 交付需要新整合能力（事件逐列、經參照讀值、沖銷對象、補連動）與自動轉移的部分。

**不做：** MRP、排程、預留、訂單專屬庫存、出貨單自動產生、訂單變更單（確認後改明細，路線 s2f）、多單位換算、存貨計價、`skip` 期間事件的自動回補（s2e-b 只做人工補連動）、使用者在設計器自建履約欄位或來源。

**延後：**

| 項目 | 延到 | 理由 |
|---|---|---|
| 銷項發票、`invoicedQty`、開票政策與共用計數 | s3c | 沒有發票就沒有第二條開票路徑；s2e 已把追溯建到列 |
| 「已開票的出貨不能取消」（情境 11） | s3c | 依出貨開票的發票明細追溯到出貨明細時，由 §4.7 的下游檢查擋下；依訂單開票交 s3c 的共用計數 |
| 採購明細已進貨量 `receivedQty`、已開票量 `billedQty` | s3c | s2e-a 的履約核心可直接套用（庫存對採購的整合宣告來源），但進項目前沒有消費它的功能 |
| 採購單 `closed` 的重開路徑與鎖定旗標 | s3c | 採購單 `closed` 沒有重開轉移，不能標 `locksDownstream`（§4.7 規則 1） |
| 期初完工量的受控初始化 | 不排 | 沒有需求；`producedQty` 只由來源推算 |
| 超交容許量依品項或往來對象設定 | s2f | 功能清單已排；s2e 的上限只吃轉換的允許超轉比例（§4.4） |
| 已開啟資料庫的套件升級 | 第一個客戶上線前 | 同 s2d §11；目前沒有客戶，Demo 重建 |

## 3. 選定的方案與為什麼

**一句話：** 核心補三個通用能力——可手選的明細追溯（`linePick`＋`derive`）、宣告式的履約欄位（`traceTotal`，來源由夥伴整合宣告、目標擁有者白名單同意）、追溯守衛（含鎖定狀態旗標 `locksDownstream`）——再由銷售、生產、庫存三份積木包各加幾行宣告接起來。

**銜接方式：**

- 銷售擁有訂單明細，宣告 `producedQty`、`deliveredQty` 兩個履約欄位，並列出接受哪些整合當來源（`accepts`）。
- 生產的整合 `fromSales` 已在工令上加「來源訂單」；s2e-a 再加「來源訂單明細」（可手選的 `lineTrace`），並宣告「工令 `completedQty` 經這個欄位計入訂單明細 `producedQty`」。
- 庫存的整合 `fromSales` 已在出貨明細上有 `sourceLine`（轉換寫入的 `lineTrace`）；s2e-a 宣告「已出貨的出貨明細 `qty` 經 `sourceLine` 計入 `deliveredQty`」，並讓轉換 `inv-order-to-shipment` 的剩餘量扣掉人工基準量（`fulfills`）。

**考慮過、不採用：**

| 做法 | 不採用的理由 |
|---|---|
| 履約量用事件效果回寫 | 彙總重算是靜默寫入、不觸發事件，報工沖銷改變工令 `completedQty` 這類間接變化抓不到；每個來源要配建立、取消、沖銷三組事件 |
| 履約量用彙總欄位 | 彙總不能跨積木包加總、不能彙總彙總（資料模型 §3.1 已排除） |
| 目標擁有者（銷售）自己宣告來源 | 追溯欄位是生產、庫存整合新增的欄位，s2c 規定整合不能引用其他整合的欄位；要開這條路就得做「成對整合」，比白名單大得多 |
| 夥伴整合直接宣告、目標擁有者不必同意 | 違反資料模型 §3.4 原則 4「擁有者指定可寫入的整合」：任何積木包都能往銷售的欄位灌數字 |
| 保留追溯槽（`traceSlots`、`sourceKind`） | 見下方「不再需要的機制」 |
| 下游存在守衛用既有跨記錄驗證 | 檢查只加總被寫入的模組；取消寫的是訂單，要數的是工令與出貨單（資料模型 §6.2 缺口 11） |
| 已出貨量的上限一律等於訂購量 | 會和已上線的允許超轉比例打架：轉換允許出 10.5，過帳卻被 10 擋下（§10.2 B-5） |

**不再需要的機制（新邊界）：**

- **擁有者換手、組合覆蓋：** 一種單據只有一個擁有者，不會再有兩套報價、訂單、出貨單，也就沒有「兩邊都開時收掉其中一套」的需求（邊界重劃 §5）。
- **互斥追溯欄位與追溯槽：** 原本工令同時有 `salesLine`（MES 訂單）與 `crmLine`（CRM 訂單）兩個來源，才需要「槽內互斥、恰好一個、豁免條件、專表」。新邊界只剩一個來源（銷售訂單明細），槽退化成單一欄位。原本槽裡仍有用的兩件事——「由追溯列推得並鎖住表頭與品項」「有下游後不能改來源」——改成 `lineTrace` 欄位自己的設定（§4.3），不需要 `Dynamic_TraceSlot` 表，也不需要 `sourceKind`：沒選來源明細就是備庫。
- **單開 MES 的訂單與出貨路線：** 生產沒有訂單也沒有出貨（邊界重劃 §4.1），只開生產時工令都是備庫。
- **MES 出貨單帶訂單列（`fillFrom`、`lock` 複製 `lineTrace`）：** MES 出貨單已刪除；出貨明細的 `sourceLine` 由轉換直接寫入。
- **成對整合（`pair`）：** s2e-a 的三條銜接都只用一邊的整合加上目標擁有者白名單，不需要兩半一起安裝。s2e-b 的「訂單確認建工令」觸發在銷售、目標在生產，是否仍需要成對，s2e-b 開工時判斷（§9.3）。

## 4. 單據流程與數量鏈

### 4.1 流程

```
報價 ─轉換→ 銷售訂單 draft ─確認→ confirmed ─→ shipped ─→ completed（唯讀、鎖定下游）
                          │                                   ↑ 重開 completed → confirmed（主管，s2e-a 新增）
                          ├─（生產 fromSales）工令選「來源訂單明細」── 報工 ── completedQty
                          │      s2e-a 生管手動選列；s2e-b 確認時自動逐列建立
                          └─（庫存 fromSales）轉換 inv-order-to-shipment → 出貨單 draft ─過帳→ shipped
訂單明細 producedQty ＝ Σ 追溯到本列、未取消工令的 completedQty
訂單明細 deliveredQty ＝ 基準量 ＋ Σ 追溯到本列、已過帳（shipped）出貨明細的 qty
```

採購單 → 進貨單（庫存 `fromPurchase`）在 s2e-a 只受追溯守衛管，不加履約欄位（§2 延後）。

### 4.2 每個數量欄位的來源、守衛、取消

| 欄位 | 值的來源 | 守衛 | 取消／沖銷 |
|---|---|---|---|
| 訂單明細 `qty` | 使用者輸入；報價轉訂單 | 減少時不得低於已轉量（pb1 D-02，含允許超轉）；`qty ×（1＋p／100）` 不得低於 `deliveredQty`（max 的上限欄位減少，p 見 §4.4） | — |
| 訂單明細 `producedQty` | Σ 工令 `completedQty`（`orderLine` 等於本列、工令未刪除、不在取消類） | 從不低於 `deliveredQty` 變成低於時擋（min，越界才擋） | 工令取消、報工沖銷 → 重算減少 |
| 訂單明細 `deliveredQty` | 基準量 ＋ Σ 出貨明細 `qty`（`sourceLine` 等於本列、出貨單 `shipped`） | 增加或上限欄位減少時不得超過 `qty ×（1＋允許超轉比例）`（max） | 出貨單取消 → 重算減少 |
| 工令 `qty` | 使用者輸入 | 既有 `mes-report-within-wo-qty` | — |
| 工令 `completedQty` | 彙總報工 `finalGood`（含沖銷負值） | — | 沖銷報工即減少 |
| 出貨明細 `qty` | 轉換或手動 | 轉換剩餘量（pb1 D-06）；`fulfills` 時再扣基準量（§4.5）；不得負庫存 | 取消 → 既有事件沖銷庫存，並釋放已轉量 |

### 4.3 可手選的明細追溯（s2e-a）

pb1 的 `lineTrace` 只能唯讀、只由轉換寫入。s2e-a 讓套件或整合宣告的 `lineTrace` 欄位可以由使用者挑選，並由選到的列推得其他欄位。這取代原本的追溯槽（§3）。

**宣告（格式 15，欄位 `config`）：**

```json
{ "module": "workorder", "block": "main", "code": "orderLine", "type": "reference",
  "label": { "zh-TW": "來源訂單明細", "en-US": "Source order line", "th": "…", "vi": "…" },
  "config": {
    "relation": "lineTrace", "showInList": true, "isFilterable": true,
    "refTarget": { "kind": "module", "app": "sales", "key": "order-line" },
    "linePick": {
      "headerGuard": { "field": "sales/order.status", "in": ["confirmed"] },
      "where": { "via": "sales/order-line.item", "field": "item/item.itemType", "in": ["goods"] },
      "pickerFields": ["qty", "dueDate"] },
    "derive": [
      { "from": "sales/order-line.order", "to": "workorder.order" },
      { "from": "sales/order-line.item",  "to": "workorder.item" } ] } }
```

**規則：**

- **`linePick`（有它才可手選）：** 宣告了 `linePick` 的 `lineTrace` 欄位**不可**設 `readOnly`；沒有 `linePick` 的照 pb1 D-17 必須唯讀。`headerGuard` 選填，形狀同 `refGuard`（下拉欄位＋選項代號），但欄位在**追溯列的表頭模組**；`where` 選填，格式與判斷完全沿用 pb1 D-09、D-10、D-11 的轉換明細條件（判斷不到當不符合、由系統讀取判斷）；`pickerFields` 選填，是追溯列模組的欄位代號，挑選清單多顯示這些欄。`lineTrace` 原本不收的 `defaultValue`、`fill`、`refGuard`、`parentFilter` 仍然不收。
- **只能由套件或整合宣告：** 設計器可檢視 `linePick`、`derive`，不能新增、修改或移除（同 pb1 D-17「設計器不能新增或改目標」）。設計器保存（`UpdateFieldHandler`）照 `refGuard` 的既有做法：請求**沒帶** `linePick`／`derive` 時保留原值（改標籤不會清掉設定）；**帶了且與保存值不同**（含新增、修改、送空值移除）回 400 `FieldLinePickDesignerLocked`「可手選的來源明細與帶入設定由積木包定義，不能在設計器修改」；帶了且相同照常保存。把有 `linePick` 的欄位設成唯讀也回同一個 400。既有的 `FieldLineTraceDesignerLocked`（設計器不能新增或改成明細追溯）、`FieldLineTraceReadOnly` 仍管沒有 `linePick` 的 `lineTrace`，文字不改。
- **挑選端點：** `GET /api/v3/dynamic/fields/{fieldId}/line-options?keyword=&page=&size=`，只接受宣告了 `linePick` 的 Active 欄位，其他欄位 404；欄位屬於整合而整合不是 `Active` 時也 404（比照 pb1 D-14「整合轉換停用時 404」）。呼叫者要對欄位所在模組有 Add 或 Edit，且欄位對他可編輯，否則 403。候選列＝追溯列模組中未刪除、表頭未刪除、呼叫者對表頭模組有 Read、明細模組通過 `AuthorizeDetailAsync`（Read）、表頭在呼叫者的資料範圍內（`OwnerUserIds` 看表頭）、**表頭與明細的標題對呼叫者都可見**（`TitleVisibleTo`，同 `ReferenceResolver.ResolveLineTraceAsync` 的判斷；任一看不到就排除整列，不退成只顯示列次）、符合 `headerGuard` 與 `where` 的列。
  - 回應照 `LightPage` 的外層形狀：`{ items, total }`，`total` 是候選總筆數。`size` 預設 20、上限 50（同 `records/light` 的 `MaxSize`，超過就以 50 計），`page` 從 1 起。
  - `items` 每筆 `{ id, label, headerId, fields }`：`label` 是「表頭標題 #列次 · 列標題」（同 pb1 D-17 的顯示，例「SO-0012 #2 · 齒輪箱」）；`fields` 是物件，鍵是 `pickerFields` 中呼叫者看得到的欄位代號（依追溯列模組的欄位可見性逐欄決定，看不到的鍵不出現），值是**顯示文字**（與記錄列表的顯示值同一套格式化：數字依位數、日期依使用者語系、下拉顯示選項名稱、參照顯示對方標題且照參照隱藏規則）。前端只顯示、不拿來運算。
  - `keyword` 比對表頭標題與列標題。排序：表頭標題、列次遞增（明寫 NULL 的位置，`.claude/rules/backend.md`）。`records/light` 對明細模組仍 404，不變。
- **寫入驗證：** 使用者寫入或改變這個欄位時，伺服器用與挑選端點**同一個判斷**（列存在、表頭未刪除、表頭與明細可讀、在範圍內、標題可見、符合 `headerGuard` 與 `where`），不符回 400 `LineTraceNotSelectable`。值沒變時不重驗（同既有參照驗證），所以訂單之後轉成已出貨，工令照常能改其他欄位。系統身分寫入（s2e-b 的建工令事件；s2e-a 的測試直接呼叫寫入服務並帶系統鍵，見 T-A3）不看讀取權、資料範圍與標題可見性，但仍驗 `headerGuard` 與 `where`（fail closed）。分錄沖銷的鏡像新增（`CreateRecordRequest.Mirrors: true`）照抄原分錄的追溯值與推得值，不重驗挑選條件、不重跑推得（同「值沒變不重驗」：原分錄的上游事後改了狀態也要沖得掉）；前端的「複製一筆」是一般新增，照常驗。
- **推得（`derive`）：** `from` 是追溯列模組的欄位，`to` 是本模組的欄位（模組所屬積木包的基本欄位，或同一個整合新增的欄位），兩邊型別相同；參照欄位的目標模組要相同（明細參照 `order-line.order` 的目標是 `sales/order`，等於 `workorder.order` 的目標）。不符時套件驗證 400。執行規則：
  1. 本次寫入讓追溯欄位**有值且改變**（含新增、改選、系統寫入）時，核心以系統讀取取追溯列的 `from` 值，用系統鍵寫入每個 `to`；**請求裡送來的 `to` 值一律被推得值覆蓋，不比對、不報錯**（新增時使用者先選了品項再挑列、改選列時前端還帶著舊列的品項，都照推得值存）。這一步排在帶值（`ReferenceFill`）之前，所以推得的 `item` 仍會觸發 `item` 自己的預設帶值（品號、品名、單位）；推得的值照一般參照驗證（記錄存在、`refGuard`），不以操作者的 Read 判斷（同轉換複製）。推得的品項不是實物時，`item` 的 `refGuard` 照樣 400（`where` 已先排除，這是後盾）。
  2. 追溯欄位**有值且本次沒變**時，`to` 欄位鎖住：使用者把它改成與保存值不同的值回 400 `LineTraceDerivedLocked`（不靜默覆蓋）；送回原值或沒送的不檢查，所以上游之後改了品項，下游其他欄位照常能存（上游改品項見 §11）。
  3. 追溯欄位**被清空**時，`to` 中唯讀的欄位（`workorder.order`）由系統清空；可編輯的欄位（`workorder.item`）保留目前值，之後照一般欄位權限改。
  4. 追溯欄位**為空**時，唯讀的 `to` 欄位只能是空值（使用者送的值照既有唯讀規則丟掉）；可編輯的照一般欄位權限填。
  5. **依賴失效（fail closed）：** `from` 欄位不是 Active（停用或刪除）、讀不到時，第 1 點的寫入回 400 `LineTraceDeriveBroken`「{0}的帶入設定已失效（{1}），請聯絡管理者」，不改成只寫追溯欄位；`to` 欄位受依賴保護不能停用、刪除（`DeleteBlockerKind.LineTraceDerive`，T-A9）。`headerGuard`、`where` 引用的欄位停用或刪除時，照「判斷不到當不符合」：挑選清單排除、寫入 400 `LineTraceNotSelectable`。`pickerFields` 的欄位停用時，該鍵不出現在 `fields`，挑選照常。
- **改來源的凍結：** 記錄有事件事實，或有其他模組的未刪除記錄以一般參照或 `lineTrace` 指向它（明細關係不算）之後，追溯欄位不能再改，包括從空改成有值、改選、清空，回 409 `LineTraceFrozen`。工令有報工、或被品質異常掛上之後，來源訂單明細就固定了（§10.2 B-3）。上游處於鎖定狀態時的「改掛」另由 §4.7 擋。
- **前端鎖欄：** 模組結構（schema）回應照常帶欄位 `config`，前端讀 `derive`：追溯欄位有值時把 `to` 欄位顯示為唯讀，欄位下方提示「由來源訂單明細帶入」；伺服器的第 2 點才是真正的守衛。
- **顯示與欄位權限：** 照 pb1 D-17：記錄回應帶「表頭標題 #列次 · 列標題」，讀者對表頭模組沒有 Read 或不在資料範圍時照既有參照隱藏規則處理。
- **索引：** `lineTrace` 是參照欄位，挑選、守衛、履約重算都走既有參照索引（`ListByRefAsync`）。

**套用到工令（生產 `fromSales`）：** 新增 `orderLine`（如上）；既有的 `workorder.order` 改為唯讀，只由 `orderLine` 推得。三種建立方式：

| 情況 | 誰設定 | `orderLine` | `order`、`item` |
|---|---|---|---|
| 依訂單生產 | 生管在工令表單挑選 | 選到的訂單明細 | 由明細推得並鎖住 |
| 備庫 | 生管 | 空 | `order` 為空；`item` 自選（`refGuard` 限實物） |
| 訂單確認建立（s2e-b） | 建工令事件以系統身分寫入 | 事件的目前列 | 由明細推得（同第 1 種） |

只開生產（沒開銷售）時整合 `Waiting`，兩個欄位都不存在，工令一律是備庫。

### 4.4 履約欄位（s2e-a）

**用語：** 本節的**目標擁有者**是擁有履約欄位的積木包（銷售，擁有訂單明細）；**來源積木包**是宣告 `traceTotals` 的整合所屬的積木包（生產、庫存）。s2c 的「整合擁有者」在本節一律寫成來源積木包，避免兩個「擁有者」混用。

**宣告在目標擁有者（格式 15，欄位 `config.traceTotal`）：**

```json
{ "code": "deliveredQty", "type": "decimal", "label": { "zh-TW": "已出貨量", "…": "…" },
  "config": { "scale": 3, "readOnly": true, "showInList": true,
    "traceTotal": { "manual": "baseline", "max": { "field": "qty" },
                    "accepts": [ { "app": "inventory", "integration": "fromSales" } ] } } }
```

- `manual`：`baseline`（沒有適用的 `Active` 來源時可人工記基準量）或 `none`（只由來源推算，預設）。
- `max`、`min`：同一個明細模組的數字欄位（可以是另一個履約欄位），選填。
- `accepts`：接受哪些積木包的哪個整合當來源，至少一項；只列名字，不構成依賴（對方沒開就沒有來源）。
- 只能宣告在**明細模組**的小數欄位上，欄位必須唯讀，所在模組不能是分錄模組（`ledgers`）。
- 設計器可檢視、不能新增、修改或移除。設計器保存照 §4.3 同一套語意：請求沒帶 `traceTotal` 保留原值；帶了且不同回 400 `TraceTotalDesignerLocked`；把履約欄位取消唯讀也回同一個 400。

**來源宣告在來源積木包的整合（格式 15，`integrations[].traceTotals[]`）：**

```json
"traceTotals": [ { "target": "sales/order-line.deliveredQty", "module": "shipment-line",
                   "trace": "shipment-line.sourceLine", "sum": "shipment-line.qty", "states": ["shipped"] } ]
```

- `target` 是夥伴（列在 `with[].modules` 的模組，即目標擁有者）宣告了 `traceTotal` 的欄位；`module` 是來源積木包自己的模組；`trace` 必須是**本整合新增的** `lineTrace` 欄位，目標是 `target` 所在的明細模組；`sum` 是 `module` 的數字欄位（可以是彙總或公式）。
- `states` 選填：列出的狀態才計入；省略時是「所有非取消類狀態」。狀態看 `module` 自己的狀態機；`module` 是明細模組時看它表頭的狀態機。
- **安裝時驗證夥伴同意：** 整合安裝（調和）時，`target` 欄位必須存在、宣告了 `traceTotal`，而且 `accepts` 含（本積木包 id、本整合代號）；不符時整合 `Blocked`，原因 `IntegrationTraceTotalNotAccepted`「{0} 沒有接受這個整合當來源」（{0} 是欄位名稱）。通過後寫入來源表 `Dynamic_TraceTotalSource`（§5.4），登記在 `ItemsJson.traceTotals`；整合暫停、恢復、停用都不刪來源列（見下方「計入所有已安裝的來源」），只在下方「來源列的增刪」列出的情況刪除。`accepts` 不符時整個整合 `Blocked`（連同它的整合欄位與轉換一起停），不只略過這一個來源（fail closed；代價見 §11）。
- 套件驗證（400）：`target` 不是夥伴模組的欄位、`trace` 不是本整合的 `lineTrace` 或目標模組不符、`sum` 不是數字欄位、`states` 不是狀態選項、同一個 `target` 被同一個整合宣告兩次。

**值的定義：** `F = 基準量 ＋ Σ 來源合計`，來源合計＝來源模組中 `trace` 等於本列 Id、未刪除、狀態符合的記錄的 `sum` 合計。

- **計入所有已安裝的來源，不看整合目前的狀態：** 整合 `Suspended`、`Disabled`、夥伴關閉時，來源資料照算（資料唯讀保留，不是消失）。這是原則 1「換手不歸零」。
- **基準量**（只有 `manual: baseline`）存在核心旁表 `Dynamic_TraceTotalBaseline`，不是套件欄位。這一列沒有**適用的 `Active` 來源**（來源列所屬整合目前推導為 `Active`）時，使用者可以改 `F`：系統把基準量設為「輸入值 − 交易後的來源合計」，結果小於 0 回 400 `TraceTotalBelowSources`。有 `Active` 來源時改 `F` 回 400 `TraceTotalLocked`；`manual: none` 的欄位改值回 400 `TraceTotalNotManual`。之後來源再次不 `Active`（例如關掉庫存）又開放人工改。「只開銷售手記 6 → 開庫存再出 4」得到 10（情境 10）。
- **人工輸入的寫入路徑（給實作者）：**
  1. **攔截點：** `RecordValueProcessor`（主表）與 `DetailWriter`（明細列）決定可寫欄位時，履約欄位的 `Config.ReadOnly` 不讓輸入被丟掉，改由處理器把輸入記進請求範圍的服務 `TraceTotalInputs`（每筆：記錄 Id、欄位 Id、輸入值），欄位值本身照唯讀保留舊值，不經一般正規化與寫入。**只豁免 `Config.ReadOnly` 這一項**：權限不可寫、欄位不可編輯、規則唯讀照既有規則忽略輸入，不記進 `TraceTotalInputs`、不報錯（同其他唯讀欄位）；表頭在狀態機唯讀狀態（例：訂單 `completed`）或被規則整單唯讀（`ReadOnlyAll`）時，既有守衛整個請求不收明細（400 `WorkflowLockedDetails`／`RecordReadOnly`，2026-12-02 依實作改寫，§12.8），履約輸入同樣不記、基準量不變；目標擁有者關閉時整筆寫入照既有的關閉資料守衛回錯。
  2. **沒改不算輸入：** 送來的值與**保存值**相等（同位數比較）、或沒送，都不記進 `TraceTotalInputs`。前端每次存檔整列送回時，有 `Active` 來源的列不會因原值而回 `TraceTotalLocked`。
  3. **判斷與寫入：** `TraceTotalStage` 讀 `TraceTotalInputs`，依上一點的規則決定 `TraceTotalNotManual`、`TraceTotalLocked`、`TraceTotalBelowSources`，算出新基準量。
  4. **前後值共用：** 基準量不在寫入日誌裡（旁表不是 `Record`），所以每個受影響列的「基準量前值（資料庫現值）、基準量後值（依輸入算出，沒輸入就等於前值）、來源合計前值與後值」放在同一個請求範圍服務 `TraceTotalSnapshot`：第一次被呼叫時依寫入日誌與 `TraceTotalInputs` 計算並快取，之後同一請求內再呼叫都回同一份。`TraceTotalStage` 與 `ConversionQuantityStage`（`fulfills`，§4.5）都向它取值，不讀對方寫出的結果。
  5. **順序：** 兩個階段都在 Order 9，`RecordEffectsBehavior` 只依 Order 排序；因為都向 `TraceTotalSnapshot` 取值，兩者誰先跑結果相同，不靠 DI 註冊順序。`TraceTotalStage` 最後才把基準量寫進旁表、把 `F` 寫回明細列（靜默），這兩項寫入都不改變任何來源合計（履約欄位不能當 `sum`），所以快取不會過期。`ConversionQuantityStage` 的類別註解改成「只讀；`fulfills` 的佔量向 `TraceTotalSnapshot` 取，不依賴同層其他階段的執行順序」。
- 原本的 `applies`（`always`／`traced`）拿掉：它只為「CRM＋MES 時自製品的出貨量來自工令」存在；新邊界出貨量只有庫存一個來源，完工量不能人工記，用不到（§10.3 T-4）。

**上下限（都比較寫入後的值）：**

- **`max`：** 寫入後 `F ≤ 上限`，上限＝ `max.field` 的值 ×（1＋p／100）。p 取宣告 `fulfills` 指向本欄位的轉換（含停用、整合暫停的）的允許超轉比例；有多條轉換都宣告時取其中最大值；沒有宣告 `fulfills` 的轉換不算，就算它也轉到同一種目標（例：客戶自建第二條「訂單轉出貨單」但沒宣告 `fulfills`，它的比例不放寬上限）；一條都沒有時 p ＝ 0（§4.5、§10.2 B-5）。在 `F` 增加（含基準量增加）或上限減少時檢查。例：只開銷售，訂購 10、人工已出貨 6，把訂購量改成 5 → 409。
- **`min`（越界才擋，§10.3 T-19）：** 只在「`F` 減少（寫入後 `F` < 寫入前 `F`），而且寫入前 `F` ≥ 寫入前下限、寫入後 `F` < 寫入後下限」時擋（2026-12-02 依實作與審查改寫：少了「`F` 減少」，下面「下限欄位增加放行」的例子會被擋）。寫入前已經低於下限的列，再減少也放行；下限欄位增加讓它低於下限也放行（先從庫存出貨、工令後完工時，已出貨量大於已完工量是合法的中間狀態）。這和 pb1 D-06「變糟才擋」同一個精神：不讓合法的中間狀態永遠沖不掉。例：工令完工 10、出貨 10 後沖銷報工 → `producedQty` 10 → 0，寫入前 10 ≥ 10、寫入後 0 < 10 → 409（情境 3）。例：先從庫存出貨 10，該列工令只完工 3，沖銷一筆打錯的報工 1 → `producedQty` 3 → 2，寫入前已低於下限 → 放行。
- 上下限欄位本身是另一個履約欄位時，它的前後值同樣由快照算。
- **訊息依讀者權限組成：** 讀者能讀該訂單（表頭 Read、資料範圍）時，回 `TraceTotalOverMax`「超過上限：{0} 第 {1} 列的{2}會是 {3}，上限 {4}」或 `TraceTotalBelowMin`「低於下限：{0} 第 {1} 列的{2}會是 {3}，不能低於{4} {5}」；單據標題、欄位名稱、數字各自依讀者的欄位可見性決定，任一項看不到就改用 `TraceTotalBoundHidden`「超過來源單據明細的上下限（你無權檢視該單據）」，不帶標題與數量（同 pb1 D-08 的 fail closed 做法）。

**判斷用的快照（沿用原設計，第二輪必修 2、4）：** 增減方向與上下限一律用由來源事實重建的值，**不讀保存的履約值**。

- **交易前快照：** 本次寫入日誌中每筆記錄第一次寫入前的值（含彙總的靜默寫入、刪除、狀態轉移）；日誌以外的記錄用資料庫現值。**交易後快照：** 日誌中每筆記錄的最終值。
- **受影響的列：** 先找受影響的來源記錄，再取它們在兩份快照中 `trace` 指向的列的聯集。受影響的來源記錄包括：日誌中屬於來源模組的記錄（改掛、刪除、取消、改 `sum`、狀態改變）；日誌中某筆記錄是明細來源模組的**表頭**、而且狀態改變、被刪除或還原時，展開它的所有明細列（出貨單過帳、取消只改表頭，追溯卻在出貨明細）；明細換表頭時新舊表頭各自套用；履約欄位所在的列自己被寫入（改 `qty`、改基準量）時，該列本身。資格（狀態是否計入）用各自快照裡的狀態。
- 對每個受影響的列，用兩份快照各算一次同列所有履約欄位與上下限；保存值只用來決定要不要寫回，不參與判斷。

**重算步驟：** 新的寫入階段 `TraceTotalStage`（Order 9，同轉換數量階段，兩者的關係見上方「人工輸入的寫入路徑」第 5 點）：向 `TraceTotalSnapshot` 取兩份快照與受影響的列、處理人工輸入、檢查上下限，再以系統身分寫回基準量與 `F`（值相同不寫）。寫回標成靜默寫入，不觸發事件。`FactBackstopStage`、`ApprovalBackstopStage` 的豁免欄位加上履約欄位（同彙總），所以寫回不會被誤擋；檢查（Order 10）看得到寫回後的值。重算只讀一層追溯，在 C# 以 `decimal` 加總；本次寫入沒有碰到任何來源模組、來源的表頭模組或履約欄位所在模組時，只多一次來源表查詢就結束。

**來源失效時 fail closed（沿用原設計第 32、43 項）：** 一個履約欄位的依賴是：目標欄位、上下限欄位、每個來源的模組、`trace`、`sum`、明細來源的表頭參照，以及決定哪些記錄計入的狀態定義（`explicit`：列出的狀態；`nonCancelled`：狀態判斷所在模組的整個狀態機、狀態欄位與每個狀態的取消旗標）。

- **欄位：** 被任何來源引用的欄位，不論整合狀態，都不能停用、刪除、改型別、改位數、改彙總或公式設定，`SetFieldStatusHandler`、`UpdateFieldHandler` 回 400 `FieldUsedByTraceTotal`；`DeletePlanner` 新增阻擋種類 `TraceTotalSource`。
- **狀態定義：** 會改變計入集合的變更一律 400 `WorkflowUsedByTraceTotal`，不做受控重算：刪除狀態機（`DeleteWorkflowHandler`）、更換狀態欄位、刪除狀態；`nonCancelled` 時改任何狀態的取消旗標，`explicit` 時改列出狀態的取消旗標；來源模組原本沒有狀態機時不能新增狀態機。新增狀態照常允許。
- **執行期：** 重算時任一依賴不可用（欄位不是 Active、型別不符、模組或狀態不存在），**本次會重算到這個欄位的寫入**回 409 `TraceTotalDependencyBroken`「履約計算的設定已失效（{0}），請聯絡管理者」；沒有影響到的寫入照常。

**目標擁有者關閉時（原 s2e-b 的規則提前，§10.3 T-9）：** 例如銷售關閉、庫存照常過帳一張先前轉好的出貨草稿。重算照樣用快照計算並檢查上下限，但不寫回（目標唯讀）。

- **重開的接點：** 整批重算接在 `ReopenAppHandler`（重新開啟已關閉的積木包），排在 `integrations.ReconcileAsync` 之後、同一個交易內（`ReopenAppRequest` 是交易請求）：對重開的積木包所有含履約欄位的模組的**每一列**重算一次並寫回差異（關閉期間來源全被取消到零的列也會歸位）；碰到失效的依賴時整個重開回 409 並說明原因，積木包維持關閉。`OpenAppHandler`（從目錄安裝）是新積木包，沒有既有列可算；它安裝後由調和寫入的來源列照下一點處理。
- **連帶關閉後重開：** `CloseAppRequest(Cascade)` 連帶關閉的積木包不會自動重開，每個積木包各自發 `ReopenAppRequest`。重算只在目標擁有者重開的那一次做，而且來源資料不看來源積木包開關（計入所有已安裝的來源），所以來源積木包先開、後開或還關著，算出的值都相同；之後來源積木包重開時，調和若改變了來源列，照下一點重算。

**來源列的增刪（安裝、升級、刪除積木包）：**

- **新增或移除來源列時同一交易整批重算：** 調和（`IntegrationReconciler`）寫入或刪除 `Dynamic_TraceTotalSource` 列、套件升級改變來源宣告、刪除來源積木包連帶刪除它的來源列時，在同一個交易內對受影響 `target` 欄位所在模組的每一列重算並寫回。這種重算只寫回、不檢查上下限（安裝與刪除是結構變更，不因既有資料超過上限而失敗；之後變糟的寫入照常擋）。目標擁有者關閉中時不寫回，由它重開時的整批重算處理。
- **目標欄位或模組被移除時：** 刪除目標擁有者（例：先關庫存、刪銷售、再開庫存——`AppDependencyChecker.DependentsOfAsync` 只算開著的積木包，所以做得到），或目標欄位、所在模組被刪除時，同一交易刪掉指向它的來源列與基準量列。否則留下指向已刪除欄位的來源列，之後每次出貨過帳都會回 `TraceTotalDependencyBroken`。之後再開銷售時，來源積木包的整合重新調和、重新寫來源列（上一點）。
- **基準量的清除：** 基準量列隨它的欄位或所在模組刪除（含積木包刪除）一併清除；明細列軟刪時保留不清（列已不參與任何計算；程式沒有記錄還原功能，不為還原設計）。

**其他：**

- 履約欄位不能當其他履約欄位的來源 `sum`、不能被事件 `from` 讀取，定義時擋下（避免連鎖重算與事實漂移）。
- 記錄的單筆讀取回應中，每一列明細多帶 `manualTraceFields`：這一列目前可人工改的履約欄位代號（`manual: baseline`、沒有 `Active` 來源、讀者對該欄位可編輯、表頭不在唯讀狀態也沒有被規則唯讀，同「人工輸入的寫入路徑」第 1 點）。前端只開放這些格子。
- 列層級的事實鎖例外（有事實的表頭，其明細的可人工履約欄位仍可改）移到 s2e-b：s2e-a 的銷售訂單沒有任何事件事實，內建沒有情境（§10.3 T-10）。

### 4.5 轉換剩餘量扣基準量（`fulfills`，s2e-a）

原排在 s2e-b（原第 37 項）；整合轉換已在 pb3 上線，情境 10 在 s2e-a 就會發生，所以提前（§10.3 T-5）。

- 轉換明細可宣告 `"fulfills": "<來源明細上的履約欄位>"`（一般轉換與整合轉換都可以；整合轉換寫夥伴符號）。`inv-order-to-shipment` 宣告 `"fulfills": "sales/order-line.deliveredQty"`。
- 宣告後，每個來源列的佔量＝本轉換未取消目標的數量 ＋ 該履約欄位的基準量 ＋ 該欄位其他來源的合計（不是經本轉換的目標明細模組與追溯欄位的來源）；上限照超轉容許 D-02 ＝來源數量 ×（1＋比例／100）。剩餘量、`maxQuantity`、轉換數量階段的「變糟才擋」都改用這個佔量；基準量與其他來源合計的前後值向 `TraceTotalSnapshot` 取（§4.4）。轉換數量階段的觸發多兩種：該列的基準量增加、該欄位其他來源的合計增加（例：另一個積木包的來源記錄計入同一列）。

以下 D-F1～D-F5 比照超轉容許 D-01、D-08、D-11 的寫法定案（§10.3 T-20）：

- **D-F1 套件驗證（400，驗證器內的中文字串，pb2 D-17）：** 只能在有明細的轉換（同 `tolerancePercent`）；一般轉換寫本積木包的 `<模組代號>.<欄位代號>`，整合轉換寫夥伴符號 `<積木包 id>/<模組代號>.<欄位代號>`，模組必須等於這條轉換的 `lines.sourceModule`；一般轉換的欄位必須存在且宣告了 `traceTotal`。同一個整合裡有 `traceTotals` 指向同一個欄位時，其中必須恰好一條的 `module`、`trace` 等於這條轉換的 `lines.targetModule`、`lines.sourceLineField`（那一條就是「經本轉換的來源」，算佔量時排除，避免同一筆目標算兩次）；一條都對不上或對上兩條 → 400。
- **D-F2 調和（整合轉換）：** 夥伴欄位在調和時才看得到，不存在或沒有宣告 `traceTotal` → 整合 `Blocked`，原因 `IntegrationFulfillsInvalid`「{0} 不是可扣量的履約欄位」（{0} 是符號）。`fulfills` 只讀基準量、不寫入目標，不需要列在 `accepts`。
- **D-F3 設計器：** `ConversionEditorDialog` 只顯示、不可編輯；`ConversionValidator` 照 §4.3 的保存語意：請求沒帶 `fulfills` 保留原值，帶了且不同（含清除）回 400 `TraceTotalDesignerLocked`。理由：清掉 `fulfills` 會讓同一份基準量被出貨單再扣一次（資料完整性，可寫死，§6）。整合轉換的 `fulfills` 列入調和的定義比對（與 `tolerancePercent` 不同，pb1 D-14 的一般規則）：被改動時判 `itemConflict`、整合 `Blocked`。
- **D-F4 匯出：** 有值才寫出 `fulfills`；整合轉換照 pb1 TD-06 以整合宣告匯出。升級三方比對比 `fulfills`（`UpgradeItems` 的轉換項目，§5.1）。
- **D-F5 依賴：** `fulfills` 指向的欄位受依賴保護（停用、刪除、拿掉 `traceTotal` 都 400 `FieldUsedByTraceTotal`），執行期讀不到時同 §4.4「執行期」回 409 `TraceTotalDependencyBroken`。
- 例：只開銷售時記已出貨 6，開庫存後轉出貨：剩餘量顯示 4、預填 4；轉 5 件回 409（既有 `ConversionOverSource`）。草稿 10 件還沒過帳時，關掉庫存再記基準量 6 → 409（佔量 16 > 10）。
- 沒有 `fulfills` 的轉換行為不變。

### 4.6 沖銷依沖銷對象查事實（s2e-b）

`reverse` 效果加 `ofRecord`、整合入口守衛依原記錄查事實（原缺口 6）。只有完工入庫的沖銷用得到，留在 s2e-b，細節不變（`git show f98dee72` 的 §4.6）。s2e-a 的上游唯讀守衛已涵蓋分錄的 `reverses`（§4.7），之後加 `ofRecord` 時同一處擴充。

### 4.7 追溯守衛（s2e-a）

使用者裁決全面生效：所有有追溯的單據，都要先取消下游才能取消上游（§10.1 第 1 項）；上游處於鎖定狀態時擋下游（§10.1 第 5 項）。

**「下游」的定義：** 以下列欄位指向上游記錄或其明細列的未刪除記錄：

1. 轉換的表頭追溯（`header.sourceField`，例：`order.fromQuote`、`quote.fromOpportunity`、`shipment.fromOrder`、`receipt.fromPo`、`opportunity.fromLead`、往來對象 `fromLead`）。
2. 轉換的明細追溯（`lines.sourceLineField`；`lineTrace` 走參照索引，客戶自建的整數追溯走 `ConversionLedger` 既有的表頭 → 明細路徑）。
3. 任何 `lineTrace` 欄位，含可手選的（`workorder.orderLine`）。

履約來源的 `trace` 一定是 `lineTrace`（§4.4），已含在第 3 種。一般參照（例：`workorder.order`、品質異常的 `order`、`workOrder`）不是追溯，不算下游。

**下游擋上游：**

- **取消：** 上游表頭轉到取消類狀態時，它或它的明細列有任何未刪除、不在取消類狀態的下游 → 409 `TraceDownstreamExists`「還有下游單據，請先取消：{0}」。
- **刪除：** 刪除上游記錄或它的明細列時，有任何未刪除的下游（**含已取消的**）→ 409 `TraceDownstreamExistsDelete`「還有下游單據（含已取消的），不能刪除：{0}」（使用者已確認，原第 35 項）。

**上游擋下游（上游唯讀守衛）：** 上游表頭處於標了 `locksDownstream` 的狀態時，下列下游操作 409 `TraceUpstreamLocked`「上游單據已結案：{0}。請先將上游重開（退出唯讀狀態），再取消、刪除或改掛這筆」：

1. 下游表頭轉到取消類狀態。
2. 刪除下游記錄或明細列。
3. 沖銷：建立分錄記錄，`reverses` 指向的原記錄 R1 追溯到鎖定的上游（s2e-b 的 `ofRecord` 同理）。
4. **改掛**（新邊界新增）：下游的追溯欄位從指向鎖定上游的列改成別的值或清空。改成指向鎖定上游不擋（只會讓履約量增加，原第 67 項「不擴大守衛」）。

下游已在取消類狀態時，取消、刪除都不再改變任何履約量，放行；下游是草稿也一樣擋（原第 54 項）。只看直接上游，不沿鏈往上（原第 55 項）。一筆下游追溯到多張上游時，任何一張處於鎖定狀態就擋。

**鎖定狀態旗標 `locksDownstream`（格式 15，狀態上的明確旗標；原第 58～60 項，規則不變）：**

1. **能標在哪：** 只能標在 `readOnly`、非取消類的狀態，而且這個狀態至少有一條**有效重開轉移**：目的狀態非取消、非唯讀、沒有旗標。違反 → 400 `StateLockInvalid`「鎖定下游的狀態必須是唯讀、不是取消類，且至少有一條轉到可編輯狀態的重開轉移」。
2. **排除結構性死鎖：** 表頭模組有任何同時引用狀態欄位與「由下游推得的欄位」（彙總、履約欄位、依賴它們的公式）的規則或檢查時，它的轉移都不算有效重開（保守的靜態判定，原第 59 項）。
3. **受保護時不能拆：** 有記錄處於該狀態、且它或它的明細列有未刪除、非取消類的下游時，下列變更 400 `StateLockProtected`「這個狀態有記錄還有下游單據，不能{0}」：刪除最後一條有效重開轉移或把它的目的改成唯讀、取消類、有旗標；清除旗標；把狀態改成取消類；刪除狀態；刪除狀態機；更換狀態欄位；新增會讓重開失效的規則或檢查。沒有受保護資料時照規則 1、2 驗證後允許。
4. **同步：** 套件驗證、匯出（輸出在狀態上）、匯入、設計器保存（`WorkflowSaveValidator`）、套件升級都用同一組規則；`UpgradeItems` 的狀態項目要比 `locksDownstream`，有受保護資料時改旗標歸「會影響既有資料」、不能勾。設計器可以新增或清除旗標，受規則 1～3 約束。

**內建套件：** 銷售訂單 `completed` 標旗標，並新增重開轉移 `completed → confirmed`（銷售主管）。`confirmed` 非唯讀、無旗標；銷售訂單模組的規則只有交期驗證與取消原因（只引用狀態，沒有引用彙總或履約欄位），所以是有效重開。庫存的過帳狀態（進貨 `posted`、出貨 `shipped`、調整 `posted`）不標：它們之後是 s3c 發票的上游，標了會和「已開票的出貨不能取消」互相卡死（原第 53 項的理由）。採購單 `closed` 沒有重開轉移，不標（§2 延後）。工令 `done` 沒有追溯它的下游，不標。

**判斷與訊息分開（原第 45 項，規則不變）：**

- 判斷一律看全部下游（或上游），不看操作者權限。
- 訊息 `{0}` 只列操作者**可讀**的記錄：模組名稱、單據標題、目前狀態，最多 20 筆，超過附 `TraceListMore`「…共 {0} 筆」。可讀＝同時符合該模組的 Read 與資料範圍；標題、狀態各自依操作者的欄位可見性決定，看不到的不輸出，也不用佔位文字暗示。不可讀的合計成 `TraceDownstreamHidden`「另有 {0} 筆你無權檢視的下游單據」或 `TraceUpstreamHidden`「另有 {0} 筆你無權檢視的上游單據」。上游訊息的處置提示不列轉移名稱或目標狀態。
- 不為了顯示訊息自動加任何權限。

**位置：** 新的寫入階段 `TraceGuardStage`（Order 7，同整合入口守衛，事件之前）。它讀寫入日誌中使用者這次的寫入（`MarkInputEnd` 之前的項目）：狀態轉到取消類的表頭、被刪除的記錄與明細列、追溯欄位改變的記錄、新增的分錄沖銷記錄。被擋時整筆回 409，事件與履約都沒有動。事件效果造成的取消與刪除不經過這個守衛（同整合入口守衛的既有範圍）。

**例：**

- 銷售＋生產：訂單確認後生管開了一張草稿工令（`orderLine` 指向第 1 列），`producedQty` 是 0，主管取消訂單 → 409，列出工令（情境 7）。取消工令後可以取消訂單。
- 銷售＋庫存：訂單已轉出一張出貨草稿；刪除訂單第 1 列 → 409，列出出貨單。
- 只開採購＋庫存：採購單底下有未取消的進貨單，取消採購單 → 409，訊息列出那幾張進貨單。
- 訂單已完成：倉管取消它的出貨單 → 409「上游單據已結案：訂單 SO-0012（已完成）……」；銷售主管把訂單重開到已確認後，取消出貨單成功、`deliveredQty` 減少。
- 倉管沒有銷售的 Read：取消同一張出貨單得到「上游單據已結案：另有 1 筆你無權檢視的上游單據……」。

**s3c 要記得：** 依出貨開票的發票明細必須追溯到出貨明細，「已開票的出貨不能取消」才會由本節的下游檢查擋下；依訂單開票交給 s3c 的共用計數。作廢發票時，若發票追溯到的訂單處於鎖定狀態，要先重開訂單；出貨單的過帳狀態不是鎖定狀態。

### 4.8 對照資料模型 §3.4 七原則

| 原則 | 落地方式 | 本文件 | 測試（§9） |
|---|---|---|---|
| 1 履約量由事實推算、不看開關 | 計入所有已安裝來源；人工量轉基準量；目標關閉後重開整批重算；來源列增刪時重算 | §4.4 | T-A7、T-A10、T-A14、T-S4、T-S10 |
| 2 上限在每次寫入與過帳時驗證 | max 在履約增加或上限降低時都驗；轉換剩餘量扣基準量 | §4.4、§4.5 | T-A8、T-A11、T-S2 |
| 3 沖銷依沖銷對象查事實；工令重開看已出貨量 | min 由快照判斷；`ofRecord` 在 s2e-b | §4.4、§4.6 | T-A8、T-S3 |
| 4 受控寫入 | 目標擁有者以 `accepts` 指定可寫入的整合；系統身分寫回 | §4.4 | T-A6、T-S5 |
| 5 取消上游前檢查下游存在 | 追溯守衛，不看回寫量；涵蓋刪除與刪列；鎖定狀態反方向擋 | §4.7 | T-A12、T-A13、T-S7 |
| 6 追溯到明細列 | 工令 `orderLine`、出貨明細 `sourceLine`、進貨明細 `sourceLine` | §4.3 | T-A1～T-A4、T-S8 |
| 7 只沿實際追溯扣量 | 來源只算 `trace` 等於本列的；手動出貨不扣任何列 | §4.4 | T-S9 |

### 4.9 依履約量自動轉移狀態（s2e-b，已定的語意）

使用者裁決（§10.1 第 3 項）：訂單狀態的出貨段跟著履約量走。核心通用能力「自動轉移」：狀態機的一條轉移宣告條件，條件引用明細上的履約欄位；履約重算後同一交易判斷，成立就推進、不再成立就退回。新邊界下只套用在銷售訂單：`confirmed ⇄ shipped`，條件「每一列 `deliveredQty` ≥ `qty`」；`shipped → completed` 仍由人執行；短交結案 `confirmed → completed` 限銷售主管（原第 62、65 項）；手動 `confirmed → shipped` 與 pb3 D-07 的手動 `shipped → confirmed` 移除。原設計中自動轉移的宣告格式、驗證、觸發點、冪等、權限、歷程欄位（`Cause`、`OperationId`、`TriggerRecordId`）與依賴保護（`git show f98dee72` 的 §4.9）在 s2e-b 開工時依新邊界細化；MES 訂單 `shipping` 的那一半刪除。s2e-a 不能堵死的點：自動轉移排在 `TraceTotalStage` 之後、用交易後快照（§4.4 已提供）；`locksDownstream` 的狀態（`completed`）不能是自動轉移的兩端。

## 5. 核心、格式與套件的改動

### 5.1 格式 14 → 15（s2e-a）→ 16（s2e-b）

s2e-a 把 `CurrentFormatVersion` 從 14 提高到 **15**；s2e-b 再提高到 **16**。新鍵出現在較舊格式的檔案裡一律整份拒絕（fail closed）；`AppJson.StrictOptions` 本來就拒絕未知成員。下表的每個新鍵都要同步寫進格式定義檔 `backend/apps/app.schema.json`（`.claude/rules/app-packages.md`），含型別、列舉值與「格式 15 起」的說明。

| 位置 | 新鍵 | 用途 | 版本 |
|---|---|---|---|
| `workflows[].states[]` | `locksDownstream: true` | 上游唯讀守衛的鎖定狀態（§4.7） | 15 |
| 參照欄位 `config`（`relation: "lineTrace"`） | `linePick: { headerGuard?, where?, pickerFields? }` | 可手選的明細追溯（§4.3）；只收在整合新增的欄位（`integrations[].fields[].config`），積木包模組自己的欄位不收（s2e-a 實作範圍，審查建議 8 回寫） | 15 |
| 參照欄位 `config`（有 `linePick`） | `derive: [{ from, to }]` | 由追溯列推得並鎖住（§4.3）；收的位置同 `linePick` | 15 |
| 欄位 `config` | `traceTotal: { manual?, max?, min?, accepts[] }` | 履約欄位（§4.4） | 15 |
| `integrations[]` | `traceTotals[]: { target, module, trace, sum, states? }` | 整合宣告履約來源（§4.4） | 15 |
| `conversions[].lines`、`integrations[].conversions[].lines` | `fulfills` | 剩餘量扣基準量與其他來源（§4.5） | 15 |
| 整合欄位 `config` | 允許的鍵加 `linePick`、`derive`（`AppPackageValidator.V5` 的白名單） | 整合新增可手選的 `lineTrace` | 15 |

s2e-b 預定的鍵（版本 16，開工時定案）：事件 `eachWhere`、`set[].from.field = "$row"`、`set[].from.via`；`reverse` 的 `ofRecord`；事件 `catchUp`；`workflows[].transitions[].auto`。原本的 `pair`、`overrides`、`fillFrom`、`traceSlots`、`traceSlot`、`cancelled`（已由 pb1 用掉）不再出現。

**升級與匯出：** `UpgradeItems` 的狀態項目比 `locksDownstream`、欄位項目比 `linePick`、`derive`、`traceTotal`、整合項目比 `traceTotals`、轉換項目比 `fulfills`（覆蓋率測試會擋沒比的屬性）。`AppExporter` 照原樣輸出這些鍵（整合建立的欄位與來源照 pb1 TD-06 以整合宣告匯出）。

### 5.2 s2e-b 的整合擴充（摘要）

留在 s2e-b、開工前另寫：事件 `each` 提供目前列與篩選、經一層參照讀值（建工令要讀品項 `supplyType`，完工入庫要讀工令的品項與入庫倉）；`ofRecord`；補連動（逐筆、人工觸發，只補 `create` 類整合事件，權限等於觸發操作本身）；整合卸除；自動轉移。原設計的格式與規則（`git show f98dee72` 的 §5.2）可沿用，但要依新邊界重判兩件事：建工令事件觸發在銷售、目標在生產，誰宣告（是否仍需要成對）；完工入庫不限單一末道（mg1）。補連動的「沖抵盤點調整」是否仍要做，依 pb3 D-08「完工入庫上線前成品要用盤點調整入庫」的實際使用情形決定。

### 5.3 套件逐檔改動（s2e-a）

**銷售 `sales.app.json`（格式 15，`manifest.version` 1.3.0 → 1.4.0）：**

- 訂單明細 `order-line` 加 `producedQty`「已完工量」：小數 3 位、唯讀、列表顯示，`traceTotal: { manual: "none", min: { field: "deliveredQty" }, accepts: [{ app: "production", integration: "fromSales" }] }`。
- 訂單明細加 `deliveredQty`「已出貨量」：小數 3 位、唯讀、列表顯示，`traceTotal: { manual: "baseline", max: { field: "qty" }, accepts: [{ app: "inventory", integration: "fromSales" }] }`。
- 訂單狀態機：`completed` 加 `locksDownstream: true`；新增轉移 `completed → confirmed`，`groups: ["manager"]`。
- 四語標籤：已完工量 Produced qty／ปริมาณที่ผลิตเสร็จ／Số lượng đã sản xuất；已出貨量 Delivered qty／ปริมาณที่จัดส่งแล้ว／Số lượng đã giao（泰文、越南文照既有慣例待母語者校對）。

**生產 `production.app.json`（格式 15，2.2.0 → 2.3.0）：**

- 整合 `fromSales`：`with` 改成 `[{ id: "sales", modules: ["order", "order-line"] }]`；新增整合欄位 `orderLine`「來源訂單明細」（§4.3 的完整宣告）；既有的 `order`「來源訂單」加 `readOnly: true`（保留 `isFilterable`、`showInList`，報表與列印沿用）；新增 `traceTotals: [{ target: "sales/order-line.producedQty", module: "workorder", trace: "workorder.orderLine", sum: "workorder.completedQty" }]`（省略 `states`：未取消的工令都算）。
- 其他不改：`item` 仍必填、`refGuard` 限實物；`shortClose` 與完工規則不動。

**庫存 `inventory.app.json`（格式 15，2.0.0 → 2.1.0）：**

- 整合 `fromSales`：新增 `traceTotals: [{ target: "sales/order-line.deliveredQty", module: "shipment-line", trace: "shipment-line.sourceLine", sum: "shipment-line.qty", states: ["shipped"] }]`；轉換 `inv-order-to-shipment` 的 `lines` 加 `fulfills: "sales/order-line.deliveredQty"`。
- 狀態旗標不改（過帳狀態不標 `locksDownstream`）。

**採購、客戶開發、品質管理：** 不改檔。追溯守衛照它們既有的轉換追溯生效（採購轉進貨、商機轉報價、潛在客戶轉商機與轉客戶）。

**格式版號：** 只有上面三份升到 15；其他內建套件維持原格式（照 `.claude/rules/app-packages.md` 的版號規則，實作前再讀一次）。

### 5.4 資料模型（migration）

一個 migration `TraceTotals`（SQLite 與 PostgreSQL 各一份，用 `scripts/db/add-migration.sh TraceTotals` 一次產生）：

| 異動 | 內容 |
|---|---|
| 新表 `Dynamic_TraceTotalSource` | `Id`、`TargetFieldId`、`AppId`（宣告來源的積木包）、`IntegrationCode`、`SourceModuleId`、`TraceFieldId`、`SumFieldId`、`StatesMode`（`explicit`／`nonCancelled`）、`StatesJson`、`StateModuleId`（狀態判斷所在模組：來源模組或其表頭模組）、稽核欄位；索引 `TargetFieldId`、`SourceModuleId`、`TraceFieldId`、`SumFieldId`、`StateModuleId`（依賴檢查與重算定位用）。整合安裝時寫入；隨宣告它的積木包刪除，或目標欄位、目標模組、目標擁有者刪除時同一交易刪除（§4.4「來源列的增刪」） |
| 新表 `Dynamic_TraceTotalBaseline` | `RecordId`、`FieldId`、`Qty`（decimal）、`UpdatedTimeUtc`、`UpdatedBy`；主鍵（`RecordId`, `FieldId`），索引 `FieldId`（隨欄位刪除清除用）。只在人工改時寫；隨欄位或所在模組刪除一併清除；明細列軟刪時保留不清 |
| `WorkflowState` | 加 `LocksDownstream`；狀態存在狀態機的 JSON 欄位，不需要結構異動（pb1 加 `Cancelled` 時已驗） |
| 欄位設定 | `linePick`、`derive`、`traceTotal` 在既有欄位 `Config` JSON；轉換 `fulfills` 在既有轉換定義 JSON；整合 `traceTotals` 在既有 `IntegrationsJson`、`ItemsJson` |

沒有 `Dynamic_TraceSlot`（追溯槽不做）。s2e-b 的歷程欄位（`Cause`、`OperationId`、`TriggerRecordId`）留給 s2e-b 自己的 migration。核心程式不得出現業務名詞（`NoBusinessWordsTests`）：用 trace total、baseline、line trace、line pick、derive、downstream lock，不用 delivered、shipment、order。

### 5.5 錯誤碼與訊息鍵

全部進 `Common/MessageText.cs` 的四語表（繁中如下，英文、泰文、越南文照既有慣例，泰越待校對），呼叫端集中在各功能的 `*Messages.cs`，經 `IMessageCatalog` 解析。套件驗證錯誤照既有慣例是驗證器內的中文字串（pb2 D-17），不進表。

| 鍵 | HTTP | 繁中 |
|---|---|---|
| `LineTraceNotSelectable` | 400 | 這一列不能選為{0}（不存在、看不到，或不符合挑選條件） |
| `LineTraceDerivedLocked` | 400 | {0}由{1}帶入，不能修改 |
| `LineTraceDeriveBroken` | 400 | {0}的帶入設定已失效（{1}），請聯絡管理者 |
| `LineTraceFrozen` | 409 | 這筆記錄已有其他單據參照，不能再改{0} |
| `FieldLinePickDesignerLocked` | 400 | 可手選的來源明細與帶入設定由積木包定義，不能在設計器修改 |
| `TraceTotalNotManual` | 400 | {0}由系統依下游單據計算，不能手動修改 |
| `TraceTotalLocked` | 400 | {0}目前由其他積木包的單據自動計算，不能手動修改 |
| `TraceTotalBelowSources` | 400 | {0}不能小於下游單據已記的 {1} |
| `TraceTotalOverMax` | 409 | 超過上限：{0} 第 {1} 列的{2}會是 {3}，上限 {4} |
| `TraceTotalBelowMin` | 409 | 低於下限：{0} 第 {1} 列的{2}會是 {3}，不能低於{4} {5} |
| `TraceTotalBoundHidden` | 409 | 超過來源單據明細的上下限（你無權檢視該單據） |
| `TraceTotalDependencyBroken` | 409 | 履約計算的設定已失效（{0}），請聯絡管理者；{0} 是 `TraceTotalBrokenField`「欄位「{名稱}」」、`TraceTotalBrokenStates`「「{模組}」的狀態」或 `TraceTotalBrokenMissing`「已刪除的模組或欄位」，不寫內部 Id（審查建議 7） |
| `TraceTotalDesignerLocked` | 400 | 履約計算由積木包定義，不能在設計器修改 |
| `FieldUsedByTraceTotal` | 400 | 此欄位被履約計算引用，不能停用、刪除或變更型別、位數與計算設定 |
| `WorkflowUsedByTraceTotal` | 400 | 這個狀態流程被履約計算引用，不能做會改變計入範圍的變更 |
| `TraceDownstreamExists` | 409 | 還有下游單據，請先取消：{0} |
| `TraceDownstreamExistsDelete` | 409 | 還有下游單據（含已取消的），不能刪除：{0} |
| `TraceDownstreamHidden` | — | 另有 {0} 筆你無權檢視的下游單據 |
| `TraceUpstreamLocked` | 409 | 上游單據已結案：{0}。請先將上游重開（退出唯讀狀態），再取消、刪除或改掛這筆 |
| `TraceUpstreamHidden` | — | 另有 {0} 筆你無權檢視的上游單據 |
| `TraceListMore` | — | …共 {0} 筆 |
| `StateLockInvalid` | 400 | 鎖定下游的狀態必須是唯讀、不是取消類，且至少有一條轉到可編輯狀態的重開轉移 |
| `StateLockProtected` | 400 | 這個狀態有記錄還有下游單據，不能{0} |
| `IntegrationTraceTotalNotAccepted` | （整合原因） | {0} 沒有接受這個整合當來源 |
| `IntegrationFulfillsInvalid` | （整合原因） | {0} 不是可扣量的履約欄位 |

**訊息參數也是訊息鍵（四語，泰越待校對）：** `TraceDownstreamExists`、`TraceDownstreamExistsDelete`、`TraceUpstreamLocked` 的 {0} 是逐筆組字再串接；`StateLockProtected` 的 {0} 是動作用語。這些片段不在程式裡拼中文，一律是下表的鍵。

| 鍵 | 用途 | 繁中 | 英文 | 泰文 | 越南文 |
|---|---|---|---|---|---|
| `TraceListItem` | 一筆（模組、標題、狀態都可見） | {0} {1}（{2}） | {0} {1} ({2}) | {0} {1} ({2}) | {0} {1} ({2}) |
| `TraceListItemNoState` | 狀態看不到 | {0} {1} | {0} {1} | {0} {1} | {0} {1} |
| `TraceListItemNoTitle` | 標題看不到 | {0}（{2}） | {0} ({2}) | {0} ({2}) | {0} ({2}) |
| `StateLockActionDeleteReopen` | 刪最後一條有效重開轉移 | 刪除最後一條重開轉移 | delete the last reopen transition | ลบการเปลี่ยนสถานะเปิดใหม่รายการสุดท้าย | xóa chuyển trạng thái mở lại cuối cùng |
| `StateLockActionRetargetReopen` | 重開轉移的目的改成唯讀、取消類或有旗標 | 把重開轉移改到唯讀、取消類或鎖定下游的狀態 | point the reopen transition to a read-only, cancelled or locking state | เปลี่ยนปลายทางของการเปิดใหม่ไปยังสถานะอ่านอย่างเดียว ยกเลิก หรือล็อกเอกสารปลายทาง | chuyển đích mở lại sang trạng thái chỉ đọc, hủy hoặc khóa chứng từ sau |
| `StateLockActionClearFlag` | 清除旗標 | 取消「鎖定下游」 | turn off "Lock downstream" | ปิด "ล็อกเอกสารปลายทาง" | tắt "Khóa chứng từ sau" |
| `StateLockActionMakeCancelled` | 改成取消類 | 把這個狀態改成取消類 | make this state a cancelled state | ตั้งสถานะนี้เป็นสถานะยกเลิก | đặt trạng thái này là trạng thái hủy |
| `StateLockActionDeleteState` | 刪狀態 | 刪除這個狀態 | delete this state | ลบสถานะนี้ | xóa trạng thái này |
| `StateLockActionDeleteWorkflow` | 刪狀態機 | 刪除狀態流程 | delete the workflow | ลบเวิร์กโฟลว์ | xóa quy trình trạng thái |
| `StateLockActionChangeStateField` | 換狀態欄位 | 更換狀態欄位 | change the status field | เปลี่ยนฟิลด์สถานะ | đổi trường trạng thái |
| `StateLockActionAddRule` | 新增規則 2 的規則或檢查 | 新增會讓重開失效的規則或檢查 | add a rule or check that blocks reopening | เพิ่มกฎหรือการตรวจสอบที่ทำให้เปิดใหม่ไม่ได้ | thêm quy tắc hoặc kiểm tra khiến không mở lại được |

{0} 模組名稱、{1} 單據標題、{2} 目前狀態名稱。模組名稱一定輸出（操作者已通過模組 Read 才會列出）；標題與狀態都看不到時只輸出模組名稱。超過 20 筆時最後接 `TraceListMore`，不可讀的另接 `TraceDownstreamHidden`／`TraceUpstreamHidden`，片段之間用既有的 `ListSeparator`（內容相同，不另加鍵；審查建議 9 回寫）。

`DeleteBlockerKind` 新增 `TraceTotalSource`（欄位或模組被履約來源引用）、`LineTraceDerive`（欄位被 `derive` 引用）；前端刪除阻擋清單補兩種的顯示文字（`shared/i18n/<code>/ui.json`）。

### 5.6 共用檔與程式落點（給實作者）

- Domain：`WorkflowState` 加 `LocksDownstream`；`FieldConfig` 加 `LinePick`、`Derive`、`TraceTotal`（含 JSON 讀寫與相等比較）；`ConversionLines` 加 `FulfillsFieldId`；新實體 `TraceTotalSource`、`TraceTotalBaseline` 與 repository 介面。
- Persistence：`DbContext` 加兩個 `DbSet` 與設定（SQLite、PostgreSQL 共用）；repository 實作；migration `TraceTotals`；新 repository 的測試加進 PostgreSQL 雙跑集（`Category=Postgres`）。
- Application：`FieldService/Data/FieldRules.cs`（`linePick` 例外、`derive`、`traceTotal` 驗證）；`References/ReferenceValidator.cs`（可手選 `lineTrace` 的合法鍵）；新的推得步驟（放在記錄寫入流程、`ReferenceFill` 之前）；新查詢 `GetLineOptions`（`RecordService/Queries/`）；新寫入階段 `TraceGuardStage`（Order 7）、`TraceTotalStage`（Order 9），DI 註冊在 `DependencyInjection.cs` 寫入階段那一段；請求範圍服務 `TraceTotalInputs`、`TraceTotalSnapshot`（scoped 註冊，§4.4「人工輸入的寫入路徑」）；`RecordService/RecordValueProcessor.cs`、`DetailWriter.cs`（履約欄位輸入攔截）；`ConversionService/ConversionValidator`（`fulfills` 保存語意，D-F3）；`AppService/Commands/CloseReopenApp.cs` 的 `ReopenAppHandler`（重開整批重算）；`FactBackstopStage`、`ApprovalBackstopStage` 豁免履約欄位；`ConversionService/ConversionLedger.cs`、`ConversionQuantityStage.cs`、`GetRecordConversions`（`fulfills`）；`WorkflowService/WorkflowSaveValidator.cs`、`DeleteWorkflowHandler`（旗標與依賴保護）；`FieldService` 的停用、修改 handler；`DeleteService/DeletePlanner.cs`；`AppService/`（`AppPackageData.cs` 格式 15、`AppPackageValidator`、`Integrations/IntegrationReconciler.cs` 與 `IntegrationModels.cs`（`ItemsJson.traceTotals`、來源列增刪時的整批重算、`fulfills` 調和與 `itemConflict`）、`AppExporter.cs`、`Upgrade/UpgradeItems.cs`、`AppFlowInstaller`、積木包與模組、欄位刪除流程（刪來源列與基準量，§4.4））；記錄回應 `DynamicRecordResponse` 的明細列加 `ManualTraceFields`；`Common/MessageText.cs`。
- WebAPI：`GET /api/v3/dynamic/fields/{fieldId}/line-options` 只轉接。
- 前端：可手選 `lineTrace` 的挑選元件（下拉搜尋，顯示 label 與 `pickerFields`，空狀態寫「沒有可選的明細列：只列已確認訂單的實物明細」）；`derive` 目標欄位的唯讀顯示與提示；明細表格依 `manualTraceFields` 開放格子；`presentation/dynamic/workflow/WorkflowTab.vue` 加「鎖定下游」欄（未勾唯讀或勾了取消類時停用並顯示原因）；刪除阻擋的兩種新類別；四語 `shared/i18n/<code>/ui.json`。
- 前端另有：轉換編輯對話框 `ConversionEditorDialog` 把 `fulfills` 顯示為唯讀（D-F3）。
- 套件：`backend/apps/sales.app.json`、`production.app.json`、`inventory.app.json`（§5.3）；格式定義檔 `backend/apps/app.schema.json`（§5.1 的新鍵）；套件內建目錄自檢若檢查整合代號或來源對帳，補 `traceTotals` 與 `accepts` 的對帳（每個 `accepts` 指到的積木包與整合存在、每個 `traceTotals` 的 `target` 有對應的 `accepts`）。

## 6. 權限與 fail closed

- **整合不替任何群組授權**（s2c §7 不變）。系統身分只用在推得（`derive`）與履約寫回。
- **挑選與寫入可手選的追溯：** 欄位所在模組 Add 或 Edit、欄位可編輯、追溯列表頭模組 Read、明細模組授權、表頭在資料範圍內、表頭與明細的標題可見；前兩項不符 403（挑選端點），後四項不符的列不列出、寫入 400（§4.3）。整合不是 `Active` 時挑選端點 404。生管要挑訂單明細，要對應銷售的 `viewer`（銷售查詢，含看價，pb3 TD-04），Demo 的生管帳號要加進去（§7）。
- **履約量變動的權限就是操作本身的權限：** 誰能過帳出貨單，誰就能讓 `deliveredQty` 變動；誰能新增報工，誰就能讓 `producedQty` 變動。觸發者不需要也不取得銷售的權限。
- **基準量的人工修改：** 訂單模組的 Edit 加上該欄位可編輯（一般欄位權限），不另設權限。
- **重開已完成的訂單：** 只有銷售主管（`manager`）。
- **守衛判斷不看權限、訊息依權限過濾**（§4.7）；上下限訊息同（§4.4）。
- **fail closed 清單：** 讀不到權限輸入當沒權限；`where`、`headerGuard` 判斷不到（含引用的欄位停用）當不符合；`derive` 的 `from` 讀不到時寫入 400；`accepts` 不符、`fulfills` 指向的夥伴欄位不合格時整合 `Blocked`；履約依賴失效時擋下會重算到它的寫入；旗標保護在變更狀態機時即時查，不存推得資料。

**可寫死的完整性守衛（列給使用者看過，鐵則 2）：** 有下游時不能取消或刪除上游、鎖定狀態擋下游；履約欄位的上下限比較（上限值本身來自訂購量與轉換的允許超轉比例，都是資料）；`min` 越界才擋；`lineTrace`、`linePick`、`derive`、`traceTotal`、`fulfills` 只能由積木包宣告（`linePick` 的 `headerGuard`、`where` 是業務政策，s2e-a 不開放設計器修改，待使用者確認，§10.2 B-8）；被引用的欄位與狀態不能停用、刪除；挑選清單每頁最多 50 筆（沿用既有上限）；訊息最多列 20 筆。

## 7. 既有資料、Demo、手冊

- **不寫舊資料庫的資料遷移：** 目前沒有客戶（邊界重劃 §3 第 11 點），Demo 每次部署重建。EF migration 只負責 §5.4 的結構。
- **s2e-a 合併後使用者看得到的變化：** 工令多一個「來源訂單明細」，選了之後來源訂單與品項自動帶入、不能改；「來源訂單」不能再單獨選；訂單明細多「已完工量」「已出貨量」兩欄；只開銷售（或庫存關閉）時可以手記已出貨量；有下游時取消、刪除訂單、採購單、報價單、商機、潛在客戶或刪明細列會被擋並列出下游；訂單「已完成」後取消、刪除它的出貨單與工令、改工令的來源明細會被擋，要由銷售主管重開；轉換清單的剩餘量扣掉手記的已出貨量；設計器狀態流程多「鎖定下游」欄。
- **Demo（s2e-a）：** 改種子前先 grep 既有斷言（`.claude/rules/backend.md`）。
  - 生管帳號對應銷售的 `viewer`（查詢）群組。
  - `MesProductionScenario`：有來源訂單的工令改成選訂單明細（`orderLine`），品項與數量取自所選的列（數量不超過該列訂購量），建立時間排在來源訂單**實際確認步驟之後、轉成已出貨之前**（挑選條件只收已確認），不由日期推論；另留一兩張備庫工令（不選來源明細、自選品項）。
  - 結案時序：訂單結案（`completed`）的步驟排在它所有下游的取消、刪除步驟之後（`ShipmentScenario` 的「出貨取消（沖回庫存）」、工令取消都要排在結案前），否則會被上游唯讀守衛擋下。在 a5 實際跑 Demo 驗證，不以推論代替。
  - 失敗分支各一筆（以 Demo 步驟呈現成功路徑，失敗分支用整合測試斷言、手冊寫明）：有工令的已確認訂單取消被擋；已完成訂單的出貨單取消被擋、重開後成功；出貨草稿超量被擋（pb1 已有）。
  - 已知差異：Demo 中由 `OrderScenario` 手動標成已出貨、已完成、但沒有出貨單的訂單，已出貨量是 0（Demo 全開庫存，基準量鎖住）。s2e-b 加自動轉移時要讓每張這類訂單都有實際出貨（原第 64 項），s2e-a 不補。
  - 交付說明要寫明：**s2e-b 前，服務品項列的已出貨量一律是 0**（庫存開著時不能手記，出貨轉換只轉實物，§10.2 B-6），走查時看到「安裝服務」這類列已出貨 0 屬於預期。
- **手冊（`docs/manual.md`）要改的段落：**
  - §7.7「單據轉換的數量與來源明細」：剩餘量扣手記的已出貨量（§4.5 的例子）；「來源明細欄」補一句工令的「來源訂單明細」可以手選。
  - §7.8「內建積木包」的銷售段：訂單狀態加「已完成 → 已確認（銷售主管重開）」；明細的已完工量、已出貨量怎麼來、什麼時候能手記；生產段：工令選來源訂單明細、帶入規則、備庫、報工後不能改來源。
  - §6.4「刪除被擋時」：有下游時不能刪（含已取消的下游），訊息長相與「你無權檢視」的版本。
  - 新增一小節（放在 §7.7 之後）「有下游時不能取消上游；已完成的訂單鎖住下游」：取消、刪除、改掛的例子與重開的做法。
  - §2.6.1「刪除模組、欄位、區塊」：被履約計算引用的欄位不能停用、刪除。
  - §21.9 狀態流程分頁：「鎖定下游」欄的規則與錯誤訊息。
  - 文案以畫面實際文字為準，實作完成後核對。
- **官網（`site/`）：** 如果寫到訂單、工令、出貨的能力，補「訂單明細看得到已完工、已出貨量」「工令可追溯到訂單明細」；只寫已上線的事（AGENTS.md「官網內容跟著產品迭代」）。

## 8. ERP 對照與開關組合

### 8.1 Odoo 與 SAP 的做法

- **Odoo：** 製造單（`mrp.production`）由 `sale_mrp` 依訂單需求產生，記來源訂單；訂單明細的 `qty_delivered` 由出貨的庫存移動（`state = done`）計算，取消的不算；`stock.move.sale_line_id` 追溯到訂單明細。取消已有完成出貨的訂單要先處理出貨。允許超交時已交量可以超過訂購量。
- **SAP S/4HANA：** 生產訂單可帶銷售訂單項目（依訂單生產）；交貨單參照訂單項目，發貨過帳更新交貨狀態；單據流（VBFA）記到項目層級，有後續單據時不能刪項目；交貨容差（under／over delivery tolerance）在訂單項目上。

| 面向 | Odoo | SAP | Formwright |
|---|---|---|---|
| 工單追溯 | 製造單記來源訂單 | 生產訂單帶銷售項目 | 工令選訂單明細（s2e-a 手選、s2e-b 自動） |
| 追溯層級 | 明細（`sale_line_id`） | 項目（單據流） | 明細列 |
| 備庫生產 | 補貨規則，無銷售來源 | 計畫訂單，無銷售項目 | 工令不選來源明細 |
| 已交貨量 | 由完成的庫存移動計算 | 單據流與交貨狀態 | 由已過帳出貨明細計算，任何開關都不歸零 |
| 有下游時取消訂單 | 要先處理出貨與製造單 | 有後續單據時不能刪項目 | 追溯守衛擋下並列出下游 |
| 超交 | 可設 | 交貨容差 | 轉換的允許超轉比例，已出貨量上限跟著放寬 |
| 結案後改下游 | 已完成的訂單鎖定 | 項目完成後不能再改 | 已完成的訂單鎖住下游，主管重開 |

相同的是單據擁有者（銷售擁有訂單、生產擁有工令、庫存擁有出貨）與明細層級的追溯；簡化的是不經 MRP、不自動產生出貨單、不做預留。

### 8.2 開關組合行為

S＝銷售、P＝生產、I＝庫存。

| 組合 | 工令來源 | `producedQty` | `deliveredQty` | 追溯守衛 |
|---|---|---|---|---|
| 只開 S | — | 0（不能人工改） | 人工基準量 | 報價 → 訂單 |
| 只開 P | 一律備庫 | — | — | 無（沒有追溯） |
| 只開 I | — | — | — | 手動單據沒有追溯 |
| S＋P | 手選訂單明細或備庫 | Σ 工令完工量 | 人工基準量 | 訂單 ← 工令 |
| S＋I | — | 0 | Σ 已過帳出貨，基準量鎖住 | 訂單 ← 出貨單 |
| P＋I | 一律備庫 | — | — | 無 |
| S＋P＋I | 手選訂單明細或備庫 | Σ 工令完工量 | Σ 已過帳出貨，基準量鎖住 | 訂單 ← 工令、出貨單 |

加上採購：採購＋庫存時採購單 ← 進貨單受追溯守衛；客戶開發＋銷售時商機 ← 報價受追溯守衛。

**中途改變組合（新庫內）：**

| 變化 | 既有資料的處理 |
|---|---|
| 只開銷售手記已出貨 6 後開庫存 | 6 成為基準量並鎖住；轉出貨只能轉剩餘 4（§4.5） |
| 銷售＋庫存，關掉庫存 | 已過帳出貨仍計入；出貨單唯讀不能取消；基準量重新開放，總量仍受 max |
| 銷售＋生產，關掉生產 | 工令唯讀保留，`producedQty` 照算；生產的整合暫停 |
| 銷售＋生產或庫存，關掉銷售 | 生產、庫存的整合暫停；「來源訂單明細」欄位保留、已存值唯讀可查；之後的報工沖銷、出貨過帳照樣用快照檢查上下限但不寫回；銷售重開時整批重算 |

### 8.3 會計影響

s2e 不產生傳票：完工入庫、出貨都是庫存異動（資料模型 §3.5）。s3c 需要的前提由 s2e 備好：出貨明細、工令都追溯到訂單明細；取消類、上限重驗（pb1）、追溯守衛與履約核心已存在，s3c 只需加 `invoicedQty` 的來源、開票政策上限與共用計數；採購明細的 `receivedQty` 可直接用本設計的履約核心（庫存對採購的整合宣告來源）。

### 8.4 重複概念盤點與設計檢核（資料模型 §7）

| 重複 | 處置 |
|---|---|
| 報價、訂單、出貨單各兩套 | 邊界重劃已消除（pb2、pb3） |
| 工令的「來源訂單」與「來源訂單明細」 | 表頭由明細推得並鎖住，只為報表與列印沿用（§4.3） |
| 「已出貨」：訂單狀態 `shipped` 與明細 `deliveredQty` | 以 `deliveredQty` 為準；s2e-a 狀態仍人工改，s2e-b 自動轉移 |
| 工令 `completedQty` 與訂單明細 `producedQty` | 前者是工令自己的彙總，後者是追溯到本列的工令合計，不重複記帳 |
| 客戶、品項 | 共用主檔（s2d、pb0） |

| 檢核題 | 回答 |
|---|---|
| 1 重複概念 | 上表 |
| 2 主檔欄位歸屬 | 只引用品項的 `itemType`；不新增貢獻欄位 |
| 3 單據擁有者 | 不新增單據；擁有者照邊界重劃 §4 |
| 4 上下游與產生方式 | §4.1 |
| 5 數量與計數 | §4.2～§4.5 |
| 6 開關組合 | §8.2 |
| 7 會計影響 | §8.3 |
| 8 對照一般 ERP | §8.1 |
| 9 核心能力 | §8.5 |

### 8.5 宗旨檢查（鐵則 1～6，`formwright-purpose-check`）

1. **ERP 邏輯不寫死：** 通過。核心只有 line pick、derive、trace total、downstream lock 這類機制；「工令選訂單明細」「出貨量計入訂單」都是三份積木包的宣告。
2. **業務政策可設定：** 通過，附可寫死清單（§6）。上限來自訂購量欄位與轉換的允許超轉比例（客戶可改）；挑選條件（`headerGuard`、`where`）、狀態旗標都是資料。⚠️ 限制：`linePick`、`derive`、`traceTotal`、`fulfills` 不能在設計器改（同 pb1 D-17、原第 23 項），客戶要改得匯出改檔再匯入；其中 `headerGuard`（只收已確認）、`where`（只收實物）是業務政策，這個限制交使用者確認（§10.2 B-8）。查過設計器：`refGuard` 也沒有編輯介面（前端只有升級頁的測試提到它），沒有可照抄的樣板。`locksDownstream` 設計器可改。
3. **兩個不相干的應用程式：** 履約欄位：訂單明細的已完工量與已出貨量（生產、庫存兩個不相干的來源），之後採購明細的已進貨量、s3c 的已開票量；追溯守衛：訂單、採購單、報價、商機。⚠️ 可手選明細追溯（`linePick`、`derive`、挑選端點）與鎖定旗標（`locksDownstream`）在 s2e-a 內建各只有一個用途（工令選訂單明細；銷售訂單已完成），第二個在 s3c（發票明細選出貨列或訂單列；採購單結案、發票）。查過 s2e-a 內能不能找到第二個：品質異常改選訂單明細是自然的 ERP 用法，但會連帶讓品質異常變成訂單的下游（品質異常沒有狀態機、不能取消，有異常的訂單就取消不了；已完成訂單的異常不能刪、不能改掛），不是小改。交使用者確認（§10.2 B-7）。
4. **空系統是合法起點：** 通過。沒有開任何積木包時，三個能力都沒有宣告、零成本；只開任一個積木包時，跨積木包的欄位與來源不存在。
5. **核心反目標：** 通過。不做執行期 DDL（兩張新表走 migration）；權限不 fail-open（§6）；不替個別模組手寫頁面（挑選元件依欄位設定通用）；驗證在後端（守衛、推得、上下限都在寫入管線）。
6. **ERP 慣例：** 通過，見 §8.1、§8.4；主檔沒有新增重複。

## 9. 工作單元、測試與實作順序

### 9.1 切分總覽

| 單元 | 一句話 | 依賴 |
|---|---|---|
| s2e-a | 可手選明細追溯、履約核心（含 `fulfills`）、追溯守衛與鎖定旗標 | pb4 合併（已完成） |
| s2e-b | 訂單確認建工令、完工入庫、沖銷入庫、自動轉移、補連動、卸除、列層級事實鎖例外、服務品項履約 | s2e-a 合併 |

兩個單元都動 `backend/apps/*.app.json`，同一位實作者依序做，不能與其他改這些檔的工作並行（`.claude/rules/app-packages.md`）。內部步驟各自一個 commit、各自全綠，單元結束才合併；**每個步驟自帶它造成的 Demo 與回歸修改**。先寫失敗測試確認可行性；標「停」的不成立時停下回報主控，不自行改用備案。**任何備案都不得放寬權限、不得讓應該鎖住的欄位變可寫。**

### 9.2 s2e-a

**範圍：** 格式 15；可手選明細追溯（`linePick`、`derive`、挑選端點、凍結）；履約核心（`traceTotal`、整合 `traceTotals`、`accepts`、基準量、上下限含允許超轉、快照、`TraceTotalStage`、依賴保護、目標關閉與重開整批重算）；`fulfills`；追溯守衛與 `locksDownstream`；三份套件（§5.3）；Demo、前端、手冊（§7）。**不含：** §9.3 的任何項目。

**內部步驟：**

| 步驟 | 內容 | 同步改的 Demo 與回歸 |
|---|---|---|
| a1 可行性門檻 | V1～V5 的失敗測試；V1 不成立就停 | 無 |
| a2 追溯守衛 | 格式 15 的 `locksDownstream`；`TraceGuardStage`（取消、刪除、刪列、鎖定、改掛、沖銷）；旗標驗證與保護（套件、設計器、匯入、升級）；銷售訂單旗標與重開轉移；設計器「鎖定下游」欄 | Demo 中取消、刪除上游的步驟改成先處理下游；訂單結案排在下游取消之後；既有測試中直接取消有下游的上游者改順序 |
| a3 可手選明細追溯 | `linePick`、`derive`、凍結、挑選端點、寫入驗證；生產 `orderLine`、`order` 改唯讀；前端挑選元件與鎖欄 | `MesProductionScenario` 改選訂單明細、時序與備庫；生管加銷售查詢群組 |
| a4 履約核心 | migration `TraceTotals`；`traceTotal`、整合 `traceTotals`、`accepts`、安裝與 `Blocked`；`TraceTotalInputs`、`TraceTotalSnapshot`、`TraceTotalStage`；基準量與 `manualTraceFields`；依賴保護；目標關閉與重開重算；來源列增刪的重算與清除（T-A14）；銷售、庫存、生產的宣告 | 前端明細表格兩欄與可編輯格子；Demo 訂單明細出現已出貨量 |
| a5 `fulfills` 與收尾 | 轉換剩餘量扣基準量與其他來源；轉換對話框的剩餘與上限；手冊、官網；完整 Demo 驗收 | 全部 Demo 情境重跑；四種寬度實機 |

**可行性驗證：**

| # | 假設 | 不成立時 |
|---|---|---|
| V1（門檻） | `TraceTotalStage` 在 Order 9 看得到寫入日誌中彙總的靜默寫入（工令 `completedQty`），取得每筆記錄第一次寫入前的值與最終值，且最終值已是彙總終值 | **停**：回報主控重新設計來源格式，不自行改成「直接加總報工」 |
| V2 | 系統身分寫回另一個積木包的明細列（工令報工 → 銷售訂單明細），不被事實後盾、簽核後盾、`ClosedDataGuard` 誤擋；寫回已完成（唯讀）訂單的明細列不被唯讀狀態鎖擋（同彙總靜默寫入唯讀記錄的既有行為）；目標擁有者關閉時能略過寫回只做檢查 | 後盾對履約欄位放行；仍擋不住就停 |
| V3 | 推得步驟能排在 `ReferenceFill` 之前，推得的 `item` 會觸發 `item` 的預設帶值 | 推得步驟一併寫入品號、品名、單位（取自品項主檔，系統讀取） |
| V4 | `TraceGuardStage` 能在 Order 7 從日誌分辨使用者這次的取消、刪除、刪列、改掛（`MarkInputEnd` 之前的項目），含 `DetailWriter` 的軟刪列 | 在 `DetailWriter`、狀態轉移、刪除 handler 各自呼叫同一個守衛服務；漏一條路徑就停 |
| V5 | 挑選端點能一次查詢完成「列 → 表頭可讀、在範圍內、符合 `headerGuard` 與 `where`」並分頁 | 先查可讀表頭 Id 再查列（兩次查詢）；沒有「只顯示品名」的退讓 |

**驗收案例（核心，用測試專用套件；`test-owner`、`test-partner` 這類與業務無關的 id，放在測試專案）：** 每條寫輸入、操作、預期。下列案例的「擁有者」指目標擁有者（測試套件 `test-owner`，宣告履約欄位）、「夥伴」指來源積木包（`test-partner`，宣告 `traceTotals`），用語同 §4.4。

- **T-A1 格式與宣告驗證：** (1) 格式 14 檔案帶 `linePick`、`derive`、`traceTotal`、`traceTotals`、`fulfills`、`locksDownstream` 任一鍵 → 匯入 400、整份拒絕。(2) `linePick` 欄位同時 `readOnly: true` → 400；沒有 `linePick` 的 `lineTrace` 不唯讀 → 400（pb1 既有）。(3) `derive` 的 `from` 不在追溯列模組、`to` 不在本模組、兩邊型別不同、參照目標不同 → 各 400。(4) `traceTotal` 宣告在非明細模組、非小數欄位、非唯讀欄位、分錄模組、`accepts` 為空 → 各 400。(5) 設計器保存：帶了不同的 `linePick` 或 `derive`（含送空值移除）→ 400 `FieldLinePickDesignerLocked`；帶了不同的 `traceTotal` → 400 `TraceTotalDesignerLocked`；把 `linePick` 欄位設成唯讀、把履約欄位取消唯讀 → 各 400；請求**沒帶**這三個鍵、只改標籤 → 成功，保存後三個設定原樣保留；帶了相同值 → 成功。(6) `fulfills`（D-F1）：寫在沒有明細的轉換、模組不是 `lines.sourceModule`、一般轉換指向沒有 `traceTotal` 的欄位、整合轉換寫成非夥伴符號、同整合的 `traceTotals` 沒有一條對上 `lines.targetModule`／`lines.sourceLineField`、對上兩條 → 各 400；整合轉換指向夥伴上不存在或沒有 `traceTotal` 的欄位 → 調和 `Blocked`，原因 `IntegrationFulfillsInvalid`。設計器改或清除 `fulfills` → 400 `TraceTotalDesignerLocked`，沒帶 → 保留；直接改資料庫的整合轉換 `fulfills` → 下次調和 `itemConflict`。(7) 匯出再匯入空庫，六種鍵原樣保留；沒有 `fulfills` 的轉換匯出不多出鍵；升級預覽列出 `fulfills` 的變更。
- **T-A2 挑選端點：** 前置：夥伴表頭 H1（已確認，操作者可讀）、H2（已確認，不在操作者資料範圍）、H3（草稿）、H4（已確認，操作者模組沒有 Read）各兩列，其中 H1 第 2 列品項是服務。操作：呼叫 `line-options`。預期：只回 H1 第 1 列；回應外層是 `{ items, total }`、`total` 1；label 為「H1 標題 #1 · 列標題」；`pickerFields` 的單價對看不到單價的操作者不出現，數量、日期、下拉、參照以顯示文字回傳；`keyword` 比對表頭與列標題；60 筆候選時 `size=50` 第 51 筆在第 2 頁、`size=80` 以 50 計、不帶 `size` 每頁 20；對沒有 `linePick` 的欄位 404；欄位所屬整合 `Suspended` 時 404；操作者對工令模組沒有 Add 也沒有 Edit → 403；`records/light` 對明細模組仍 404。標題欄位不可見：操作者對表頭模組的標題欄位、明細模組的標題欄位各設成不可見一次 → H1 第 1 列都不出現（不退成只顯示列次），直接寫入該列 → 400 `LineTraceNotSelectable`。
- **T-A3 寫入驗證：** 直接 API 寫入 T-A2 中 H2、H3、H4 的列、服務列、已刪除的列、表頭已刪除的列 → 各 400 `LineTraceNotSelectable`；寫入 H1 第 1 列成功；之後 H1 轉成已出貨，改工令的其他欄位照常成功（值沒變不重驗）。系統身分寫入（s2e-a 沒有正式的系統寫入路徑，測試直接呼叫記錄寫入服務並帶系統鍵，同轉換複製的呼叫方式）：寫入 H2 的列成功（不看範圍），寫入 H3 的列失敗（`headerGuard`）。分錄沖銷：測試套件的分錄模組帶可手選追溯指向 H1 第 1 列，H1 轉成已出貨後建立鏡像沖銷（`Mirrors: true`）→ 成功，追溯值照抄、不回 `LineTraceNotSelectable`。
- **T-A4 推得與凍結：** (1) 選 H1 第 1 列存檔 → `order` = H1、`item` = 列的品項，品號、品名照品項帶值。(2) 已存檔、來源明細不變時送不同的 `item` → 400 `LineTraceDerivedLocked`；整列原值送回、只改備註 → 成功。(3) 改選 H1 另一列（尚無報工）→ `order`、`item` 重新推得。(4) 清空來源明細 → `order` 清空、`item` 保留，之後可改 `item`。(5) 備庫（來源明細空）送 `order` → 值被丟掉、存檔成功、`order` 仍空。(6) 新增一筆報工指向工令後，改來源明細、清空、從空改成有值 → 各 409 `LineTraceFrozen`；有事件事實的記錄同樣 409。(7) 新增時先帶一個別的 `item` 再挑 H1 第 1 列一起送出 → 成功，`item` 是列的品項（推得覆蓋送來的值）。(8) 改選 H1 另一列時，請求還帶著舊列的 `item` → 成功，`item` 是新列的品項。(9) 依賴失效：夾具把追溯列模組的 `from` 欄位停用後挑選 → 400 `LineTraceDeriveBroken`，工令不變；`where` 引用的欄位停用後 → 挑選清單排除、寫入 400 `LineTraceNotSelectable`；`pickerFields` 的欄位停用後 → 該鍵不出現、挑選照常。
- **T-A5 來源宣告與安裝：** (1) 夥伴的 `accepts` 不含本整合 → 本整合 `Blocked`，原因 `IntegrationTraceTotalNotAccepted`，同一整合的整合欄位與轉換一起停（轉換 `POST` 404）；改成含之後重試 → `Active`，來源表有一列。(2) `target` 不存在、`trace` 不是本整合的 `lineTrace` → 套件驗證 400。(3) 兩種開啟順序（先擁有者、先夥伴）結果相同。(4) 整合 `Suspended`、`Disabled` 時來源列仍在、仍計入。
- **T-A6 重算與快照：** 前置：表頭＋明細來源（明細帶 `trace`、`sum`，`states: ["posted"]`）。(1) 只把來源表頭轉 `posted`（明細不動）→ 被追溯列 `F` 增加；只轉取消類 → 減少；刪除表頭 → 減少（程式沒有記錄還原功能，不測還原）。(2) 同一請求內改掛、改 `sum`、取消並存，前後值正確。(3) 明細換表頭時新舊表頭狀態各自套用。(4) 彙總來源（工令 `completedQty` 型）：新增報工 → `F` 增加（V1）。(5) 夾具先把保存的 `F` 改錯，判斷仍正確、寫回後被修正。(6) 重送同一請求（同 Idempotency-Key）不重複計算。(7) 寫回不觸發事件、不被事實後盾擋（目標表頭有事實時也一樣）。
- **T-A7 基準量與人工政策：** (1) `manual: none` 改值 → 400 `TraceTotalNotManual`。(2) 沒有 `Active` 來源時改 `F` 為 6 → 基準量 6；來源已有 2 時改成 1 → 400 `TraceTotalBelowSources`。(3) 有 `Active` 來源時改 → 400 `TraceTotalLocked`；把來源的整合停用後重新開放。(4) 讀取回應的 `manualTraceFields` 依上述狀態與欄位可編輯性變化。(5) 有 `Active` 來源時，把整張記錄（含 `F` 的保存值）原樣送回、只改表頭備註 → 成功，不回 `TraceTotalLocked`；送回的 `F` 與保存值位數不同但數值相等（`6` 與 `6.000`）同樣成功。(6) 表頭在唯讀狀態（測試套件的 `closed`，同訂單 `completed`）時送不同的 `F` → 既有 400 `WorkflowLockedDetails`（明細整個不能送）、基準量不變，`manualTraceFields` 為空；欄位對操作者不可編輯時照唯讀規則忽略、不報錯、基準量不變。(7) 同一請求改基準量並觸發 `fulfills` 的轉換數量檢查（T-A11）：兩個 Order 9 階段讀到同一份基準量前後值，對調兩者的 DI 註冊順序結果相同。
- **T-A8 上下限：** (1) max：來源 10 時 `F` 增加到 11 → 409；上限欄位從 10 改成 5（`F` = 6）→ 409。(2) 允許超轉：`fulfills` 本欄位的轉換比例 5%，`F` 10.5 放行、10.6 → 409；沒有 `fulfills` 的轉換時比例視為 0。(3) min（越界才擋）：`F` 從 ≥ 下限減少到低於下限 → 409；下限欄位增加到超過 `F` → 放行；已低於下限時再減少 → 放行（下限 10、`F` 3，沖銷 1 讓 `F` 變 2）；已低於下限時增加但仍低於 → 放行。(4) 訊息：可讀者看到標題、列次、欄位名、數字；表頭不可讀、標題不可見、數量欄位不可見各一 → `TraceTotalBoundHidden`，不帶標題與數量。
- **T-A9 依賴保護：** (1) 停用、刪除、改型別、改位數被引用的 `sum`、`trace`、上下限欄位 → 各 400，`DeletePlanner` 列 `TraceTotalSource`；停用 `derive` 的 `to` 欄位 → 400，列 `LineTraceDerive`。(2) `nonCancelled` 來源：取消一筆有量的來源後，改任一狀態的取消旗標、刪除狀態、刪除狀態機、換狀態欄位 → 各 400，被追溯列的值不變；新增狀態放行；來源模組原本沒有狀態機時新增 → 400。(3) `explicit` 來源：改列出狀態的取消旗標 → 400，改其他狀態放行。(4) 夾具直接寫壞來源定義 → 會重算到它的寫入 409 `TraceTotalDependencyBroken`，其他寫入照常。
- **T-A10 目標擁有者關閉：** 擁有者關閉期間，夥伴過帳讓 `F` 從 0 到 10 → 寫入成功、擁有者保存值仍 0；過帳讓 `F` 超過上限 → 409。夥伴把某列的來源全部取消到 0；擁有者經 `ReopenAppRequest` 重開 → 同一交易內所有列寫回正確值（含歸零的列）。夾具讓依賴失效時重開 → 409 並說明原因、擁有者仍關閉。連帶關閉（`CloseAppRequest(Cascade)`）擁有者與夥伴後，先重開擁有者、再重開夥伴，與反過來的順序，最後的值相同。
- **T-A11 `fulfills`：** 來源列 10、基準量 6 → 轉換清單剩餘 4、`maxQuantity` 4；轉 5 → 409 `ConversionOverSource`；轉 4 → 成功。目標草稿 10 存在時把基準量改成 6 → 409（佔量 16）。比例 5% 時剩餘 4、上限 4.5。沒有 `fulfills` 的轉換剩餘量不扣基準量。目標草稿 10 存在時，另一個來源（不經本轉換的第二個 `traceTotals`）讓同一列的來源合計從 0 增加到 1 → 409（佔量 11 > 10，觸發條件「其他來源合計增加」）。兩條轉換都宣告 `fulfills` 指向本欄位、比例 5% 與 10% → max 用 10%；只有 5% 那條宣告 → max 用 5%。
- **T-A12 下游擋上游：** 三種追溯（表頭追溯、整數明細追溯、`lineTrace`）各一組。(1) 有未取消下游時取消上游 → 409 `TraceDownstreamExists`，下游全部取消後放行。(2) 刪上游記錄、刪上游明細列：有已取消的下游 → 409 `TraceDownstreamExistsDelete`；下游全部刪除後放行。(3) 訊息：可讀下游列模組、標題、狀態；超過 20 筆附「…共 N 筆」；下游模組沒有 Read、記錄不在範圍各一 → 只有「另有 N 筆你無權檢視的下游單據」；標題不可見、狀態不可見各一 → 該欄不輸出；可讀與不可讀混合時分開列；判斷不因權限放行。(4) 事件效果造成的取消不經守衛。
- **T-A13 鎖定狀態：** (1) 上游在鎖定狀態時：取消下游、刪下游記錄與明細列、建立 `reverses` 指向追溯到鎖定上游的分錄沖銷、把下游追溯欄位改成別的列或清空 → 各 409 `TraceUpstreamLocked`，整筆回滾、履約不變；把追溯改成指向鎖定上游 → 放行。(2) 重開上游後上述操作都放行，取消後 `F` 減少。(3) 下游已取消時刪除放行；一筆下游追溯到兩張上游、只有一張鎖定 → 409；下游是草稿 → 409。(4) 旗標驗證（套件、設計器、匯入各跑一次，各 400 `StateLockInvalid`）：標在非唯讀、取消類、沒有重開轉移、唯一出口通往另一個唯讀狀態、唯一出口通往取消類或有旗標的狀態、模組有「引用狀態欄位與彙總」的規則。(5) 受保護資料時：刪唯一重開轉移、把重開目的改成唯讀、清旗標、改成取消類、刪狀態、刪狀態機、換狀態欄位、新增規則 2 的規則 → 各 400 `StateLockProtected`，被拒後守衛仍有效；下游全取消後同樣變更依規則 1、2 放行。(6) 升級預覽把有受保護資料時的旗標變更歸「會影響既有資料」、不能勾。(7) 訊息權限同 T-A12，上游版本不列轉移名稱；訊息片段用 `TraceListItem` 系列鍵組成，四語各跑一次。
- **T-A14 來源列與基準量的增刪：** (1) 先關夥伴、刪除擁有者（擁有者有基準量列）、再開夥伴 → 刪除的同一交易裡來源列與基準量列都刪掉；之後夥伴過帳照常成功，不回 `TraceTotalDependencyBroken`。(2) 只刪除擁有者的目標欄位所在的明細模組（測試套件），同 (1)。(3) 擁有者開著、刪除夥伴積木包 → 來源列刪除，同一交易內被追溯列的 `F` 重算成只剩基準量。(4) 夥伴安裝在擁有者之後、整合調和寫入來源列 → 同一交易內既有列的 `F` 重算（夾具預先放好追溯到它的來源記錄）；重算結果超過上限也照實寫回、安裝不失敗。(5) 擁有者關閉中刪除夥伴 → 不寫回；擁有者重開時整批重算歸位。(6) 明細列軟刪後基準量列仍在、不參與計算。

**驗收案例（內建套件，資料模型 §11 情境；s2e-a 部分）：**

| # | 前置 | 操作 | 預期 |
|---|---|---|---|
| T-S2 | 銷售＋庫存，訂單 1 列 10 | 轉出貨草稿 10，改成 20 存檔；被拒後草稿仍是 10，直接過帳這張；另一張再轉 1 | 改 20 → 409（pb1）；過帳後 `deliveredQty` 10、剩餘 0；再轉 1 → 409 `ConversionOverSource` |
| T-S3 | 銷售＋生產＋庫存，訂單 1 列 10；品項期初庫存 10 | 工令選該列，報工完工 10（`producedQty` 10）；出貨 10 過帳（`deliveredQty` 10）；工令重開後沖銷報工 | 409 `TraceTotalBelowMin`（`producedQty` 會是 0，不能低於已出貨量 10）；庫存餘額足夠也不放行 |
| T-S4 | 銷售＋庫存，某列已出貨 10 | 關閉庫存 | `deliveredQty` 仍 10；訂單明細可手記，但改成 11 → 409（max） |
| T-S5 | 銷售＋庫存 | 出貨 10 過帳；使用者改 `deliveredQty` | 訂單明細 `deliveredQty` = 10；改值 → 400 `TraceTotalLocked` |
| T-S6 | 銷售＋生產、沒開庫存，訂單含實物、服務各一列 | 業務手記兩列已出貨量；改 `producedQty` | 兩列都能手記（沒有 `Active` 的出貨來源）；改 `producedQty` → 400（新邊界改寫：原「外購品可記、自製品不可記」不再成立） |
| T-S7 | 銷售＋生產，訂單已確認 | 生管開草稿工令選第 1 列；主管取消訂單 | 409 列出工令；取消工令後可取消訂單 |
| T-S8 | 銷售＋生產＋庫存，訂單兩列同品項、單價不同 | 各開工令選各自的列並報工完工；各轉出貨過帳 | 挑選文字以列次區分（「#1」「#2」）；兩列的 `producedQty`、`deliveredQty` 各自正確 |
| T-S9 | 銷售＋庫存 | 手動開沒有來源訂單的出貨單並過帳 | 不改任何訂單明細 |
| T-S10 | 只開銷售手記某列 6；之後開庫存 | 開轉換對話框；轉 4 過帳 | 剩餘量 4；過帳後 `deliveredQty` 10、剩餘 0；轉 5 → 400「轉換數量超過剩餘量」（轉換入口預檢 PB1-02；409 `ConversionOverSource` 是改草稿列數量的路徑；2026-12-02 依實作回寫） |
| T-S11 | 銷售＋生產＋庫存，訂單已完成，有已過帳出貨單、一張暫停（`hold`）工令，另有兩張未報工的草稿工令 B、C，都選了這張訂單的列 | 倉管取消出貨單；生管取消暫停中的工令；生管刪除草稿工令 B；生管把草稿工令 C 的來源明細改成另一張已確認訂單的列；主管重開訂單後再取消出貨單 | 前四項各 409 `TraceUpstreamLocked`（工令只有 `draft`、`released`、`hold` 能轉到取消，`done` 不能，所以用暫停的測取消；刪除用沒有報工、沒有事實的草稿，避免先被刪除前的事實鎖擋下；草稿工令沒有報工，改掛不是凍結擋下）；重開（只有主管，業務被拒）後取消成功、`deliveredQty` 減少 |
| T-S12 | 採購＋庫存 | 採購單有未取消的進貨單時取消採購單；取消進貨單後再取消 | 409 列出進貨單；之後成功、剩餘量回來 |
| T-S13 | 客戶開發＋銷售 | 刪除已轉出報價的商機；刪除已轉出訂單的報價 | 商機 409 列出報價，報價刪除後放行；報價一定是已核准（唯讀、沒有出口），既有的唯讀刪除守衛先回 409「此狀態的單據不可刪除」，訂單刪除後仍不能刪（§12.8） |
| T-S14 | 只開生產 | 開工令 | 沒有「來源訂單」「來源訂單明細」欄位，工令照常存檔（備庫） |

**其他：** `NoBusinessWordsTests` 涵蓋新的核心檔案；目錄自檢涵蓋 `accepts` 與 `traceTotals` 的對帳；既有轉換、超轉容許、pb3 的測試全綠。

**合併點驗收（全部要過才合併）：**

1. 後端全部測試綠（含 PostgreSQL 雙跑集），前端單元測試與 build 通過（照 `formwright-ship` 的 gate）。
2. 重建資料庫跑完整 Demo 部署流程，所有情境無錯誤；`DemoStructure` 結構檢查通過。
3. 既有 Demo 行為逐項比對，只容許 §7「s2e-a 合併後使用者看得到的變化」與「已知差異」；訂單、工令狀態分布的既有斷言不放寬。
4. Demo 帳號逐一登入：生管看得到挑選清單、倉管與業務的選單不變。
5. 前端與 RWD：挑選元件、帶入欄位的唯讀提示、訂單明細兩欄與可編輯格子、追溯守衛與上下限的 409 訊息、狀態流程的「鎖定下游」欄，390、820、1366、1920 四種寬度（淺色、深色）實機走一遍，不得橫向捲動。

**估計規模：** 後端約 3,400～4,500 行（含測試約一半；§12.7 修正多了請求範圍的輸入與快照服務、來源列增刪的重算與清除、`fulfills` 的驗證與調和、T-A14，約多 400～500 行），前端約 600～900 行，套件與 Demo 約 300 行；仍是五個步驟。

### 9.3 s2e-b（開工前另行細化）

**範圍：** 訂單確認時對自製品明細逐列建工令（`supplyType` 是空值的品項 fail closed）；完工入庫（不限單一末道，mg1）；報工沖銷沖銷入庫（`ofRecord`、入口守衛依原記錄查事實，情境 1）；銷售訂單 `confirmed ⇄ shipped` 自動轉移與歷程；補連動；整合卸除；列層級事實鎖例外（建工令事件讓訂單有事實後，沒開庫存時仍可手記已出貨量）；服務品項的訂單履約（功能清單「服務品項的訂單履約」）；Demo 每張已出貨、已完成訂單都有實際履約來源。

**與 s2e-a 的銜接點（s2e-a 不能堵死的）：**

- 建工令事件寫 `workorder.orderLine` 走系統鍵，推得與 `headerGuard`、`where` 照 §4.3 套用；事件在訂單轉 `confirmed` 時觸發，表頭符合 `headerGuard`。
- 完工入庫產生的庫存異動不追溯到訂單，不影響 `deliveredQty`；它的沖銷由 `ofRecord` 接，上游唯讀守衛在 §4.7 第 3 點擴充。
- 自動轉移讀 `TraceTotalStage` 的交易後快照；`completed`（有 `locksDownstream`）不能是自動轉移的兩端；pb3 D-07 的手動 `shipped → confirmed` 由自動轉移取代。
- 服務品項：可能的做法是來源宣告加「適用條件」（沿用 `where` 格式），讓服務列沒有適用來源、開放手記；s2e-a 的 `traceTotal` 與來源表留得下這個欄位（格式 16 加鍵）。

## 10. 使用者裁決與代為決定的事

### 10.1 使用者裁決（沿用，依新邊界標註）

1. **追溯守衛全面生效**（2026-11-09）：所有有追溯的單據都要先取消下游才能取消上游，含只開採購＋庫存時的採購 → 進貨；訊息列出要先取消的下游（§4.7）。新邊界照舊生效，涵蓋範圍改成新積木包的轉換與 `lineTrace`。
2. **拆成兩個依序交付的工作單元**（2026-11-09）。新邊界照舊；s2e-a、s2e-b 的內容依本次改寫重分（§9）。
3. **s2e-b 做依履約量自動轉移**（2026-11-09，推翻原第 21 項）。新邊界只剩銷售訂單（§4.9）。
4. **「訂單確認後不能改明細」接受為第一版限制**，後續 s2f 訂單變更單。新邊界照舊（s2e-b 有事實之後才會發生）。
5. **上游唯讀時擋下游取消、沖銷、刪除**（2026-11-09 第四輪）。新邊界照舊，旗標只標在銷售訂單「已完成」；本次多擋「改掛」（§10.2 B-3 的一部分）。
6. **2026-11-09 確認維持的判斷**：原第 6（上限＝訂購量，**本次由 B-5 提議放寬到允許超轉比例**）、12（整合用 `skip`）、13（覆蓋對管理員也生效，**新邊界不做覆蓋，作廢**）、16（表頭交期，**pb2 已改成表頭與明細都有交期，作廢**）、17（入庫倉在工令，s2e-b 照舊）、20（`viewer` 群組，**pb2、pb3 已建銷售查詢、採購查詢，作廢**）、33（補連動，s2e-b 照舊）、35（刪除上游時已取消的下游也擋，照舊）、43（狀態定義變更一律拒絕，照舊）、45（訊息只列可讀記錄，照舊）項。
7. **邊界重劃**（2026-11-29）：一種單據只歸一個積木包；生產不依賴銷售；沒有客戶，直接改寫、不做搬遷（邊界重劃 §3）。本次改寫的依據。

### 10.2 使用者行為類（主控判斷，待確認）

答案反過來時，使用者的操作、畫面或誰能做什麼會變。每條附例子，不看設計也能答。

2026-12-01 審查後 domain-advisor 分流：B-1～B-6 都判「不必問使用者」，照推薦寫進設計（三條附帶的備忘已落地：B-1 → §11、B-5 → §4.4「`max`」、B-6 → §7 與 §11）。B-7、B-8 是審查後新增，同日分流：B-7 判「不必問」（鐵則 3 的「用得上」指已具名的第二個用途，先例見共用主檔設計；發票明細手動開立選訂單或出貨列），照推薦接受；B-8 轉交使用者，使用者 2026-12-02 裁決照推薦（先不開放，列已知限制，追蹤票 #202）。

- **B-1 工令的來源只能經訂單明細指定，「來源訂單」改成自動帶出、不能單獨選。** 推薦：是。例：生管開工令時，現在可以只選「SO-0012」；改寫後要在「來源訂單明細」選「SO-0012 #2 · 齒輪箱」，來源訂單與品項自動帶出、不能改。理由：只選表頭時，這張工令的完工量不知道該算進哪一列，訂單明細的已完工量會漏算；SAP、Odoo 都記到項目層級。選錯代價：若改成可以只選表頭，會有「掛了訂單、已完工量卻沒算進去」的工令，使用者要自己對帳；若維持推薦，習慣只選表頭的生管要多選一列。
- **B-2 挑選清單只列「已確認」訂單的「實物」明細。** 推薦：是。例：業務已手動改成「已出貨」的 SO-0015 不出現；SO-0012 的「安裝服務」列不出現；草稿訂單不出現。理由：與「訂單轉出貨單只從已確認轉」（pb3 D-07）一致；服務不生產，工令品項本來就限實物。選錯代價：若加上已出貨，訂單出完貨後還能再開工令（例如補做不良品），但會讓「已出貨」的意思更模糊；若維持推薦，補做要先由主管把訂單退回已確認，或開備庫工令。
- **B-3 工令一旦有報工（或被品質異常掛上），來源訂單明細就不能改，也不能從備庫改掛到訂單；訂單已完成時也不能把工令改掛出去。** 推薦：是。例：工令 WO-0031 選了 SO-0012 #1、已報工 3 次，生管發現選錯成 #2 → 存檔被擋「這筆記錄已有其他單據參照，不能再改來源訂單明細」，要另開一張工令；備庫工令 WO-0040 做了一半，業務接到訂單想把它掛上去 → 同樣被擋。理由：報工是依那張工令的品項做的，改來源會讓已完工量從一列搬到另一列、品項也跟著變；凍結最好懂。選錯代價：若允許改，已完工量會在兩張訂單之間移動（系統會檢查上下限，但使用者不容易看懂）；若維持推薦，選錯時要取消重開工令（有報工的要先沖銷）。
- **B-4 重開已完成的訂單只有銷售主管能做。** 推薦：是。例：訂單 SO-0012 已完成，倉管要取消它的一張出貨單 → 被擋，要請銷售主管把訂單從「已完成」改回「已確認」，倉管再取消。理由：「已完成」是業務結案的判斷，重開會讓已鎖的訂單再變動，與已確認訂單的取消（主管）一致。選錯代價：若開放給業務，業務能自己重開結案的訂單，靠歷程追查；若維持推薦，倉管要找主管。
- **B-5 「訂單轉出貨單」設了允許超轉比例時，已出貨量可以超過訂購量，上限跟著放寬。** 推薦：是。例：訂單 10 件，管理員把「訂單轉出貨單」設成允許超轉 5%，倉管出 10.5 件並過帳 → 成功，訂單明細已出貨量 10.5；沒設比例時出 10.5 件，轉換就擋下。理由：超轉容許已上線，若已出貨量仍以 10 為上限，轉換允許、過帳卻被擋，設定形同虛設；SAP 的交貨容差、Odoo 的超交也是讓已交量超過。選錯代價：若維持上限＝訂購量，超轉比例只能用在進貨，訂單出貨等於不能超交（要先改訂單數量）；若採推薦，已出貨量可能大於訂購量，報表看到「已出貨 > 訂購」是正常的。
- **B-6 庫存開著時，訂單明細的已出貨量一律不能手記，包括服務品項的列（服務列的已出貨量會一直是 0，到 s2e-b 處理服務履約）。** 推薦：是（s2e-a 先接受）。例：SO-0012 的「安裝服務」列，庫存開著時已出貨量顯示 0、不能改；只開銷售時可以手記。理由：手記與出貨單並存會重複計算，s2e-a 沒有「這一列不適用出貨來源」的判斷；s2e-b 已排服務品項履約。選錯代價：若 s2e-a 就要能手記服務列，要提前做「來源適用條件」（§9.3），s2e-a 範圍變大；若採推薦，s2e-b 上線前服務列看起來永遠沒交付（s2e-a 沒有自動轉移，不影響訂單狀態）。
- **B-7（分流：不必問，照推薦）接受「可手選的來源明細」與「已完成鎖住下游」在 s2e-a 各只有一個內建用途，第二個用途等 s3c 發票。** 推薦：是（接受）。例：s2e-a 只有工令能選「SO-0012 #2 · 齒輪箱」，品質異常照舊只能選整張訂單 SO-0012；只有銷售訂單「已完成」會鎖住下游。理由：這兩個能力是工令追溯到訂單明細必需的，不能像 pb1 D-01 那樣延後；設計上沒有任何銷售或生產的特例（挑選條件、帶入欄位都是宣告），第二個用途（s3c 發票明細選出貨列、採購單結案）用同一組設定就接得上。s2e-a 裡最自然的第二個用途是品質異常改選訂單明細（客訴追到哪一列、自動帶品項），但品質異常沒有狀態流程、不能取消，一掛上訂單明細，有異常的訂單就取消不了（要先刪異常或清掉來源明細），已完成訂單的異常也不能刪、不能改掛——這會改變品管與業務的操作，不是順手的小改。選錯代價：若改成 s2e-a 就做品質異常選訂單明細，範圍多一份積木包（品質管理升格式 15）、Demo 與手冊各一段，還要先決定「品質異常算不算訂單的下游」；若採推薦，鐵則 3 的第二個用途在 s3c 前只停在設計上，這段期間若發現機制有銷售專用的假設，要到 s3c 才會暴露。
- **B-8（使用者裁決 2026-12-02：照推薦，追蹤票 #202）s2e-a 先不開放在設計器修改挑選條件（只收「已確認」訂單、只收「實物」列），值由積木包定義；客戶要改時匯出積木包、改檔後再匯入。** 推薦：是。例：某客戶想讓生管在訂單「已出貨」後還能開補做工令，要把挑選條件改成「已確認或已出貨」；s2e-a 裡設計器看得到這兩個條件、改不了，要請管理員匯出生產積木包，改 `headerGuard` 後匯入。理由：設計器目前也沒有編輯參照篩選條件（`refGuard`）的介面，沒有可照抄的樣板；新做一個條件編輯器（選表頭欄位、選選項、驗證型別）是一個完整的前端功能，會讓 s2e-a 變大；條件改錯（例如拿掉只收實物）會讓服務列也能開工令。選錯代價：若 s2e-a 就開放，前端多一個條件編輯器、後端多一套保存驗證與升級比對，工期約多 1～2 個步驟；若採推薦，這兩個業務政策暫時只有懂套件檔的管理員改得了（鐵則 2 的已知限制，§8.5），之後與 `refGuard` 的編輯介面一起做。

### 10.3 技術類（主控裁決）

1. **T-1 追溯槽不做，改成 `lineTrace` 欄位上的 `linePick`＋`derive`；`sourceKind` 不做，沒選來源明細就是備庫。** 新邊界只有一個來源欄位，互斥、恰好一個、豁免條件都用不到；專表 `Dynamic_TraceSlot` 也省掉。取代原第 19、29、40、41 項。
2. **T-2 履約來源由持有追溯欄位的夥伴整合宣告，目標擁有者以 `accepts` 白名單同意。** 取代原「目標擁有者自己宣告來源」與成對整合（原第 9、10 項在 s2e-a 不需要）。理由見 §3。
3. **T-3 只收整合宣告的來源，套件內來源不做。** 新邊界沒有同一積木包內的履約來源（每個積木包只有自己的單據，下游都在別的積木包）；需要時再加（格式加鍵即可）。
4. **T-4 拿掉 `applies`（`always`／`traced`）。** 基準量是否開放只看這一列的欄位有沒有 `Active` 的來源（取代原第 4 項）。
5. **T-5 `fulfills` 提前到 s2e-a，上限與已出貨量的 max 共用轉換的允許超轉比例。** 整合轉換已上線，情境 10 在 s2e-a 就會發生（取代原第 7、37 項）。
6. **T-6 格式 15（s2e-a）、16（s2e-b）。** 現行 14；兩個合併點各自 fail closed（取代原第 36 項的 7、8）。
7. **T-7 一個 migration `TraceTotals`（兩張表），沒有追溯槽表。**
8. **T-8 階段位置：** `TraceGuardStage` Order 7（入口，事件之前）；`TraceTotalStage` Order 9（事件之後、檢查之前），寫回標靜默；事實後盾、簽核後盾豁免履約欄位；履約欄位不能在分錄模組（分錄後盾不必改）。Order 9 有多個階段：`TraceTotalStage` 與後盾互不依賴（後盾已豁免）；與轉換數量階段共用請求範圍的 `TraceTotalSnapshot`，不靠執行順序（見 T-21）。
9. **T-9 目標擁有者關閉時只檢查不寫回、重開整批重算，從 s2e-b 提前到 s2e-a。** 整合來源在 s2e-a 就存在，關閉銷售的情形在 s2e-a 就會發生（取代原第 31 項的時點）。
10. **T-10 列層級事實鎖例外移到 s2e-b。** s2e-a 的銷售訂單沒有事件事實，內建沒有情境；s2e-b 的建工令事件才讓訂單有事實。
11. **T-11 上游唯讀守衛加「改掛」。** 原設計靠追溯槽的凍結擋住改掛；可手選追溯在報工前可以改，所以守衛要自己擋「從鎖定上游改走」。
12. **T-12 `workorder.order` 改唯讀、由明細推得；`derive` 的唯讀目標隨追溯清空，可編輯目標在有追溯時鎖住。** 取代原 `derivedOnly`。
13. **T-13 凍結條件：** 記錄有事件事實，或有其他模組的未刪除記錄以一般參照或 `lineTrace` 指向它（明細關係不算）。工令的製程明細不算，報工、品質異常算。
14. **T-14 整數明細追溯（客戶自建轉換）走 `ConversionLedger` 既有路徑。** 內建都是 `lineTrace`，不另建索引（取代原第 V11 的索引備案）。
15. **T-15 新邊界不做的機制：** 擁有者換手、組合覆蓋（原第 13 項與原 §6.1）、互斥追溯、MES 出貨單追溯複製（原第 42、61 項）、單開 MES 的履約（原第 38 項）、成對整合在 s2e-a 不需要（s2e-b 再判斷）。
16. **T-16 挑選端點的權限：** 欄位所在模組 Add 或 Edit、欄位可編輯、表頭 Read、資料範圍；不給「只看品名」的降級。
17. **T-17 `pickerFields` 內建選 `qty`、`dueDate`。** 生管挑列時最需要數量與交期；單價不放（生管通常不需要看價）。
18. **T-18 銷售訂單草稿只有主管能取消（對齊 pb2 D-04），原第 26 項作廢。**

以下是 2026-12-01 改寫後審查（§12.7）的技術裁決：

19. **T-19 `min` 越界才擋**：`F` 減少，而且寫入前 ≥ 下限、寫入後 < 下限才 409（下限欄位增加不擋）；已低於下限的列再減少放行。和 pb1 D-06「變糟才擋」同一個精神。理由：先出貨後完工是合法的中間狀態，照原寫法「減少且寫入後低於下限就擋」，一筆打錯的報工會永遠沖不掉（§4.4）。否決：維持原寫法；列給使用者決定（不是使用者感覺得到的取捨，只有「沖得掉」與「沖不掉」，後者是錯誤）。
20. **T-20 `fulfills` 的契約（D-F1～D-F5）**：套件驗證要求恰好一條同整合的來源對上這條轉換的目標模組與追溯欄位；夥伴欄位在調和時驗證、不符 `Blocked`；設計器不可設定或清除（清掉會重複扣量，屬資料完整性）；整合轉換的 `fulfills` 進調和比對（與 `tolerancePercent` 不同：比例屬於客戶，`fulfills` 不是）；有值才匯出（§4.5）。
21. **T-21 基準量的寫入路徑與階段關係**：處理器只豁免履約欄位的 `Config.ReadOnly`，把輸入記進請求範圍的 `TraceTotalInputs`；與保存值相等不算輸入；基準量與來源合計的前後值集中在請求範圍的 `TraceTotalSnapshot`，兩個 Order 9 階段都向它取值。否決：把 `TraceTotalStage` 改成 Order 8.5 之類的新層（`Order` 是整數，要重編全部階段）；靠 DI 註冊順序（脆弱、測試抓不到）（§4.4）。
22. **T-22 來源列的增刪**：目標欄位、模組或目標擁有者刪除時同一交易刪來源列與基準量；來源列增刪時同一交易整批重算，只寫回不擋上下限；基準量明細列軟刪時保留（§4.4）。
23. **T-23 設計器保存語意**：`linePick`、`derive`、`traceTotal`、`fulfills` 照 `refGuard` 的既有做法「沒帶保留、帶了不同 400」；切換唯讀也擋；`linePick`／`derive` 用新鍵 `FieldLinePickDesignerLocked`，不沿用 `FieldLineTraceDesignerLocked`（原文的意思是「不能改成明細追溯」，套在挑選設定上不對）（§4.3、§4.4）。
24. **T-24 `derive` 在追溯改變時覆蓋送來的 `to` 值**，不比對；規則 2 的鎖只在追溯沒變時適用。`from` 讀不到 400，挑選條件引用的欄位停用照「判斷不到當不符合」（§4.3）。
25. **T-25 挑選端點與寫入驗證同一個判斷**，含標題可見性與明細模組授權（同 `ResolveLineTraceAsync`）；整合不是 `Active` 時 404；分錄沖銷的鏡像新增不重驗挑選條件（§4.3）。
26. **T-26 `accepts` 不符時整個整合 `Blocked`**（維持 fail closed，不改成只略過該來源）。理由：只略過會讓同一個整合的轉換照常產生下游，履約量卻少算，使用者看不出來；`Blocked` 有明確原因、管理員修正後重試即可。代價見 §11。

**舊判斷的去留（原 §10.2、§10.3 第 1～68 項）：**

| 原項 | 去留 |
|---|---|
| 1、2、3、5、32、43、45 | 保留（履約宣告式、計入所有已安裝來源、基準量旁表、上下限比較方式、依賴保護、訊息規則）；第 2 項的「整合」改指夥伴整合 |
| 4 | 由 T-4 取代 |
| 6 | 由 B-5 提議放寬（待確認） |
| 7、37 | 由 T-5 取代 |
| 8、21 | 原本就已移到 §10.1 |
| 9、10、34 | s2e-a 不需要成對整合；卸除留 s2e-b 重判 |
| 11、25 | 已由 pb3、pb0 做掉 |
| 12、15、17、33、44 | 留 s2e-b |
| 13、20、22、26、38、42、61 | 作廢（新邊界：覆蓋、`viewer`、`quality.order`、草稿取消權限、MES 訂單明細、MES 出貨單複製） |
| 14 | 留 s2e-b（`via`） |
| 16 | 作廢（pb2 已有明細交期） |
| 18、19、29、40、41 | 由 T-1、T-12 取代（`shippedQty`、`liveShipments` 已在 pb3 刪除） |
| 23、27、28、30、35、46 | 保留（`linePick`、`traceTotal` 不能在設計器改；用語；`lineTrace` 不放寬一般參照；下限增加不檢查；刪除擋已取消下游；列次） |
| 24、36 | 由 T-6 取代 |
| 31 | 保留規則，時點由 T-9 提前 |
| 39 | 保留（期初完工量不排） |
| 47～52、62～66 | 留 s2e-b（自動轉移、短交結案、歷程、註記列），MES 的部分刪除 |
| 53、57 | 原本已由第 58 項取代 |
| 54、55、56、58、59、60、67、68 | 保留（守衛範圍、只看直接上游、重開轉移只剩銷售訂單、旗標規則、死鎖判定、設計器可改旗標、不擴大守衛）；第 56 項的 MES 部分刪除 |

## 11. 風險與已知限制

- **新增的核心能力仍多**（可手選追溯、推得、履約、`fulfills`、兩個寫入階段、鎖定旗標）。V1 不成立時 s2e-a 停在 a1；V4 不成立時守衛要分散到各 handler，風險是漏路徑。
- **上游改品項：** 訂單明細被工令追溯後仍可改品項（已確認訂單本來就可改明細）；工令保留選列當時推得的品項，不自動更新。要擋或連動，留給 s2f 訂單變更單。
- **改來源要重開工令：** 工令有報工後不能改來源明細（B-3）；選錯要取消重開。
- **為訂單做的半成品、零件工令掛不上訂單：** 選了訂單明細後品項由明細推得，所以工令品項一定等於訂單列的品項。替某張訂單先做的半成品或零件（品項不同）只能開成備庫工令，系統裡看不出它是為哪張訂單做的。多層 BOM 排在 s4p，屆時補「為某訂單生產」的追溯（B-1 的附帶限制）。
- **`accepts` 不符時整個整合停擺：** 例如管理員匯入改過的銷售積木包、不小心把庫存從已出貨量的 `accepts` 拿掉，庫存的「參照銷售訂單」整合整個 `Blocked`：出貨明細的來源訂單明細欄位、「訂單轉出貨單」都停，不只是已出貨量不再累計（§10.3 T-26）。整合頁會顯示原因 `IntegrationTraceTotalNotAccepted`，改回後重試即恢復。
- **服務品項：** 庫存開著時服務列的已出貨量是 0、不能手記，到 s2e-b（B-6）；s2e-a 的 Demo 交付說明照寫（§7）。
- **Demo 的已出貨訂單：** 手動標成已出貨、已完成但沒有出貨單的訂單，已出貨量是 0，到 s2e-b 補齊（§7）。
- **生管要有銷售的讀取權：** 挑選訂單明細要銷售的 Read（查詢群組），否則挑選清單是空的、寫入 400；由管理員對應群組，不代授。
- **上游唯讀守衛的邊界：** 只看直接上游：報工沖銷（追溯到工令，不直接追溯到訂單）會改變已完成訂單的 `producedQty`，不被擋，`producedQty` 不驅動任何狀態。結案後新增、過帳下游讓履約量增加，照常允許（原第 67 項）。採購單 `closed` 沒有重開轉移、不標旗標（§2 延後）。有受保護資料時標了旗標的狀態機幾乎不能調整。
- **重算量：** 履約重算是同步的，一次寫入影響的列數與下游筆數成正比；目標擁有者重開時的整批重算與列數成正比，大量資料時要量測。
- **刪除比以前嚴：** 已取消的下游也擋刪上游；明細列被追溯後不能刪；商機、報價、潛在客戶被轉換後也不能刪。
- **設計器不能改履約與挑選設定：** 客戶要調整得匯出改檔再匯入（同 pb1 D-17）；其中挑選條件屬業務政策，使用者 2026-12-02 裁決先列已知限制（B-8），與 `refGuard` 的編輯介面一起做（#202）。
- **鐵則 3 的第二個用途在 s3c：** 可手選明細追溯與鎖定旗標在 s2e-a 各只有一個內建用途（B-7）。
- **舊資料庫不升級：** 重建才套用 s2e。

## 12. 修訂紀錄

### 12.1～12.5 改寫前的審查與裁決（2026-11-09～11-11）

第一輪（必修 9、建議 1）、第二輪（必修 6、建議 2）、第三輪（必修 4）、第四輪（使用者裁決自動轉移與上游唯讀守衛）、第五輪（必修 5、建議 1、判斷題 1，主控裁決第 65～68 項）的逐項處置表，段號都指改寫前的版本，保留在 `git show f98dee72:docs/superpowers/specs/2026-11-11-order-workorder-shipment-design.md` 的 §12。仍然有效的結論已併進本文件（§10.3「舊判斷的去留」）。

### 12.6 依積木包邊界改寫（2026-12-01，自動駕駛背景 worker）

| 項 | 怎麼改 | 位置 |
|---|---|---|
| 開頭說明 | 列出 pb1～pb4 已做掉的項目（附設計段號）、新邊界不做的機制、s2e-a 與 s2e-b 的範圍 | 開頭 |
| 現況與目標 | 依 main `f98dee72` 重寫現況表；目標改成銷售、生產、庫存 | §1、§2 |
| 方案 | 履約來源改為夥伴整合宣告＋目標擁有者 `accepts`；追溯槽改為 `linePick`＋`derive`；列出不再需要的機制 | §3、§4.3、§4.4 |
| 範圍調整 | `fulfills`、目標關閉與重開重算提前到 s2e-a；列層級事實鎖例外移到 s2e-b；上游唯讀守衛加改掛 | §4.4、§4.5、§4.7、§10.3 |
| 格式 | 15（s2e-a）、16（s2e-b） | §5.1 |
| 實作者資訊 | 套件逐檔改動、migration、訊息鍵、共用檔落點、權限、Demo、手冊段落 | §5.3～§7 |
| ERP 對照與宗旨 | 依新邊界重寫，加鐵則 1～6 逐項檢查 | §8 |
| 驗收 | T-A1～T-A13、T-S2～T-S14 依新邊界重寫；原 T-A1、T-A2（取消類、改量重驗）已由 pb1 驗收 | §9.2 |
| 裁決 | 使用者裁決依新邊界標註；行為類待確認 B-1～B-6；技術裁決 T-1～T-18；舊判斷去留表 | §10 |
| 同步修訂 | 上游設計加「依 s2e 修訂」註記：pb1 D-17、資料模型 §3.4 原則 4 與 §6.2、邊界重劃 §6.1.2、pb2 D-07、超轉容許的已知限制 | 各該文件 |

### 12.7 改寫後審查修正（2026-12-01，自動駕駛背景 worker）

審查報告必修 M1～M9、建議 12 條；domain-advisor 分流 B-1～B-6 不必問。逐項處置：

| 項 | 怎麼改 | 位置 |
|---|---|---|
| M1 基準量寫入路徑 | 處理器只豁免 `Config.ReadOnly`、輸入記進 `TraceTotalInputs`；與保存值相等不算輸入；前後值集中在 `TraceTotalSnapshot`，兩個 Order 9 階段共用；唯讀狀態照舊忽略；改轉換數量階段註解 | §4.4、§5.6、§10.3 T-21；T-A7(5)～(7) |
| M2 `derive` 同請求語意 | 追溯改變時覆蓋送來的 `to`；規則 2 只在追溯沒變時 | §4.3、T-24；T-A4(7)(8) |
| M3 挑選端點權限 | 加明細授權、標題可見；整合非 `Active` 404；寫入同一判斷 | §4.3、§6、T-25；T-A2 |
| M4 `min` | 越界才擋 | §4.2、§4.4、T-19；T-A8(3) |
| M5 刪除後的來源列 | 目標移除時刪來源列與基準量；來源列增刪同一交易重算 | §4.4、§5.4、T-22；T-A14（新增） |
| M6 `fulfills` 契約 | D-F1～D-F5；觸發加「其他來源合計增加」 | §4.5、T-20；T-A1(6)、T-A11 |
| M7 設計器保存語意 | 沒帶保留、帶了不同 400；切換唯讀擋；新鍵 `FieldLinePickDesignerLocked` | §4.3、§4.4、§5.5、T-23；T-A1(5) |
| M8 跑不過的案例 | T-S2 改成被拒後過帳原草稿；T-S11 改用暫停與草稿工令；刪掉「還原」 | §9.2、§5.4、§4.4 |
| M9 鐵則 3 | 查過品質異常選訂單明細：會讓品質異常成為訂單下游，不是小改 → 列待確認 | §8.5、§10.2 B-7 |
| 建議：用語 | 「目標擁有者」「來源積木包」 | §4.4 等 |
| 建議：格式定義檔 | 列入 `app.schema.json` | §5.1、§5.6 |
| 建議：`qty` 守衛 | `qty ×（1＋p／100）` 不得低於 `deliveredQty` | §4.2 |
| 建議：重開接點 | 接 `ReopenAppHandler`、調和之後；連帶關閉後順序無關 | §4.4；T-A10 |
| 建議：鏡像沖銷 | 不重驗挑選條件；前端複製照常驗 | §4.3、T-25；T-A3 |
| 建議：端點回應 | `{ items, total }`、`size`、`fields` 是顯示文字 | §4.3；T-A2 |
| 建議：依賴停用 | `from` 讀不到 400；挑選條件判斷不到當不符合 | §4.3；T-A4(9) |
| 建議：`accepts` 不符 | 維持整合 `Blocked`，寫代價 | §4.4、§11、T-26；T-A5(1) |
| 建議：挑選條件不能在設計器改 | 列待確認；設計器沒有 `refGuard` 編輯介面可當樣板 | §8.5、§10.2 B-8 |
| 建議：訊息參數 | 組字片段與動作用語定義成訊息鍵，四語 | §5.5；T-A13(7) |
| 建議：系統寫入入口 | 測試直接呼叫寫入服務帶系統鍵 | §4.3；T-A3 |
| 建議：基準量清除 | 併入 M5 | §4.4、§5.4 |
| 分流備忘 | B-1 半成品工令 → §11；B-5 多條轉換的比例 → §4.4；B-6 服務列 0 → §7、§11 | 各該段 |

### 12.8 實作收尾修正（2026-12-02，自動駕駛背景 worker）

| 項目 | 處置 | 改到 |
|---|---|---|
| T-A7(6) 表頭唯讀時的履約輸入 | 原寫「忽略、不報錯」。表頭唯讀時既有守衛在攔截點之前就整個拒收明細（`WorkflowLockedDetails`），要照原文得替履約輸入另開例外、改動一般明細的守衛順序；改成照既有行為回 400，基準量同樣不變。前端在唯讀狀態不送明細，使用者看不到差別。待使用者確認 | §4.4 人工輸入第 1 點；T-A7(6) |
| `fulfills` 的「其他來源合計增加」 | 只寫了另一個積木包的來源記錄（轉換的來源、目標模組都沒碰到）時，轉換數量階段原本整個跳過；改成快照顯示該履約欄位變大時也檢查 | §4.5；T-A11 |
| T-S13 報價刪除 | 能轉出訂單的報價只有已核准（唯讀狀態、沒有轉出），刪除時既有唯讀守衛比追溯守衛先擋，「下游刪除後放行」走不到；驗收改成照實際行為。要讓已核准報價可刪，得改銷售積木包的狀態流程，不在 s2e-a 範圍。待使用者確認 | §9.2 T-S13 |

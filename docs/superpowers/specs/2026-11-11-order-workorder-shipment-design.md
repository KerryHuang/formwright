# s2e 設計：訂單到出貨——履約量、追溯守衛與訂單建工令（銷售、生產、庫存）

> 起草 2026-11-11｜五輪審查與使用者裁決修訂｜**2026-12-01 依積木包邊界改寫**（見下方說明，修訂紀錄 §12.6）＋改寫後審查修正（§12.7）｜**2026-12-02 s2e-b 細化**（§12.9）＋審查修正（§12.10）＋跨家族複審修正（§12.11）｜路線階段 2 的訂單到出貨段，分兩個依序交付的工作單元 **s2e-a**（§9.2，已上線）、**s2e-b**（§9.3，建議再拆成 s2e-b1、s2e-b2）｜前置：[ERP 資料模型](2026-11-10-erp-data-model-design.md)（下稱「資料模型」）、[積木包邊界重劃](2026-11-29-package-boundary-design.md)（下稱「邊界重劃」）、[pb1 轉換核心](2026-11-29-pb1-conversion-core-design.md)、[超轉容許](2026-11-30-conversion-tolerance-design.md)、[pb2 銷售](2026-11-29-pb2-sales-package-design.md)、[pb3 採購與庫存](2026-11-29-pb3-purchase-inventory-design.md)、[pb4 設備保養與品質](2026-11-29-pb4-maintenance-quality-design.md)、[應用程式整合層（s2c）](2026-11-09-app-integration-design.md)、[事件、檢查、分錄](2026-11-08-events-ledger-design.md)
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

留在 **s2e-b**（§9.3，2026-12-02 細化到可直接實作）：訂單確認建工令（§4.10）、完工入庫（含不限單一末道，§4.11）、報工沖銷沖銷入庫（`ofRecord`，§4.6）、訂單狀態依履約量自動轉移（§4.9）、服務品項與來源適用條件（§4.12）、列層級事實鎖例外（§4.13）、補連動（§4.14）、整合卸除（§4.15）。建議拆成 **s2e-b1**（自動轉移、服務品項、歷程欄位，格式 16）與 **s2e-b2**（建工令、完工入庫、沖銷入庫、布林 `IF`、事實鎖例外、補連動、卸除，格式 17），依序上線（b1 → b2，b1 可單獨上線；§9.3、§10.5 T-41）。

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
| 採購明細已進貨量 `receivedQty`、已開票量 `billedQty` | `receivedQty` 提前到 s2g2（採購退回回寫，見 [進銷存補強設計](2026-12-03-inventory-enhancement-design.md) §7.4）；`billedQty` 仍在 s3c | s2e-a 的履約核心直接套用（庫存對採購的整合宣告進貨與採退兩個來源）；開票量在進項目前沒有消費它的功能 |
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
- **成對整合（`pair`）：** s2e-a 的三條銜接都只用一邊的整合加上目標擁有者白名單，不需要兩半一起安裝。s2e-b 的「訂單確認建工令」觸發在銷售、目標在生產，2026-12-02 判定不需要成對：改用生產整合宣告的夥伴觸發事件（§4.10、§10.5 T-27）。

## 4. 單據流程與數量鏈

### 4.1 流程

```
報價 ─轉換→ 銷售訂單 draft ─確認→ confirmed ⇄ shipped ─→ completed（唯讀、鎖定下游）
                          │                 │  ↑ s2e-b1 起由已出貨量自動切換（§4.9）
                          │                 └─ 短交結案 confirmed → completed（主管，s2e-b1）
                          │                                   ↑ 重開 completed → confirmed（主管，s2e-a 新增）
                          ├─（生產 fromSales）工令選「來源訂單明細」── 報工 ── completedQty
                          │      s2e-a 生管手動選列；s2e-b2 確認時對自製品列自動建立（§4.10）
                          │      報工 ─（生產 toInventory，s2e-b2）→ 完工入庫（庫存異動 in，§4.11）
                          └─（庫存 fromSales）轉換 inv-order-to-shipment → 出貨單 draft ─過帳→ shipped
訂單明細 producedQty ＝ Σ 追溯到本列、未取消工令的 completedQty
訂單明細 deliveredQty ＝ 基準量 ＋ Σ 追溯到本列、已過帳（shipped）出貨明細的 qty
                        （s2e-b1 起，服務列與沒有品項的列不適用出貨來源，可手記，§4.12）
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

- **`linePick`（有它才可手選）：** 宣告了 `linePick` 的 `lineTrace` 欄位**不可**設 `readOnly`；沒有 `linePick` 的照 pb1 D-17 必須唯讀。`headerGuard` 選填，形狀同 `refGuard`（下拉欄位＋選項代號），但欄位在**追溯列的表頭模組**；`where` 選填，格式與判斷完全沿用 pb1 D-09、D-10、D-11 的轉換明細條件（判斷不到當不符合）；操作者看不到 `headerGuard` 或 `where` 依賴的欄位時不給清單並說明原因、直接送 API 回 403，系統寫入照真實值判斷（使用者決定 V3，[vg1 設計](2026-12-29-vg1-visibility-gate-design.md) §7.3，實作排 #536，上線前仍由系統讀取判斷）；`pickerFields` 選填，是追溯列模組的欄位代號，挑選清單多顯示這些欄。`lineTrace` 原本不收的 `defaultValue`、`fill`、`refGuard`、`parentFilter` 仍然不收。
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
  3. **判斷與寫入：** `TraceTotalStage` 讀 `TraceTotalInputs`，依上一點的規則決定 `TraceTotalNotManual`、`TraceTotalLocked`、`TraceTotalBelowSources`，算出新基準量。讀者看不到來源適用條件時，人工輸入一律擋下、不說原因；系統寫入不受影響（[vg1 設計](2026-12-29-vg1-visibility-gate-design.md) §7.4，實作排 #536）。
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

- **欄位：** 被任何來源引用的欄位，不論整合狀態，都不能停用、刪除、改型別、改位數、改彙總或公式設定，`SetFieldStatusHandler`、`UpdateFieldHandler` 回 400 `FieldUsedByTraceTotal`；`DeletePlanner` 新增阻擋種類 `TraceTotalSource`。例外（ac2r 設計 §18）：積木包升級套用應用程式自己的欄位時可以只改公式（型別、位數、結果型別不變），改完整批重算。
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
- 列層級的事實鎖例外（有事實的表頭，其明細的可人工履約欄位仍可改）移到 s2e-b：s2e-a 的銷售訂單沒有任何事件事實，內建沒有情境（§10.3 T-10）。規格見 §4.13（s2e-b2）；來源適用條件（服務列可手記）見 §4.12（s2e-b1）。

### 4.5 轉換剩餘量扣基準量（`fulfills`，s2e-a）

原排在 s2e-b（原第 37 項）；整合轉換已在 pb3 上線，情境 10 在 s2e-a 就會發生，所以提前（§10.3 T-5）。

- 轉換明細可宣告 `"fulfills": "<來源明細上的履約欄位>"`（一般轉換與整合轉換都可以；整合轉換寫夥伴符號）。`inv-order-to-shipment` 宣告 `"fulfills": "sales/order-line.deliveredQty"`。
- 宣告後，每個來源列的佔量＝本轉換未取消目標的數量 ＋ 該履約欄位的基準量 ＋ 該欄位其他來源的合計（不是經本轉換的目標明細模組與追溯欄位的來源）；上限照超轉容許 D-02 ＝來源數量 ×（1＋比例／100）。剩餘量、`maxQuantity`、轉換數量階段的「變糟才擋」都改用這個佔量；基準量與其他來源合計的前後值向 `TraceTotalSnapshot` 取（§4.4）。轉換數量階段的觸發多兩種：該列的基準量增加、該欄位其他來源的合計增加（例：另一個積木包的來源記錄計入同一列）。

以下 D-F1～D-F5 比照超轉容許 D-01、D-08、D-11 的寫法定案（§10.3 T-20）：

- **D-F1 套件驗證（400，驗證器內的中文字串，pb2 D-17）：** 只能在有明細的轉換（同 `tolerancePercent`）；一般轉換寫本積木包的 `<模組代號>.<欄位代號>`，整合轉換寫夥伴符號 `<積木包 id>/<模組代號>.<欄位代號>`，模組必須等於這條轉換的 `lines.sourceModule`；一般轉換的欄位必須存在且宣告了 `traceTotal`。同一個整合裡有 `traceTotals` 指向同一個欄位時，其中必須恰好一條的 `module`、`trace` 等於這條轉換的 `lines.targetModule`、`lines.sourceLineField`（那一條就是「經本轉換的來源」，算佔量時排除，避免同一筆目標算兩次）；一條都對不上或對上兩條 → 400。
- **D-F2 調和（整合轉換）：** 夥伴欄位在調和時才看得到，不存在或沒有宣告 `traceTotal` → 整合 `Blocked`，原因 `IntegrationFulfillsInvalid`「{0} 不是可扣量的履約欄位」（{0} 是符號）。`fulfills` 只讀基準量、不寫入目標，不需要列在 `accepts`。
- **D-F3 設計器：** `ConversionEditorDialog` 只顯示、不可編輯；`ConversionValidator` 照 §4.3 的保存語意：請求沒帶 `fulfills` 保留原值，帶了且不同（含清除）回 400 `TraceTotalDesignerLocked`；把原本有 `fulfills` 的轉換改成只轉表頭（`lines` 為 null，#205）也算清除、同樣回 400；保留轉換而移除 `fulfills` 設定，只能走積木包升級或移除應用程式。在設計器刪除整個轉換（#240，2026-12-04 使用者裁決）：宣告它的積木包還開著時同樣回 400；擁有者已關閉、或轉換不屬於任何積木包或整合時照常可刪（#179「關閉庫存後刪掉整合轉換、再用同代號自建」照舊）。擁有者的認定：整合登記的轉換（`ConversionIds` 含它的 id、代號仍在 `Conversions`）看整合所屬積木包；沒有登記的看目標表頭模組所屬的積木包；「開著」是積木包狀態 `Open`（不看整合狀態）。理由：清掉 `fulfills` 會讓同一份基準量被出貨單再扣一次（資料完整性，可寫死，§6）。整合轉換的 `fulfills` 列入調和的定義比對（與 `tolerancePercent` 不同，pb1 D-14 的一般規則）：被改動時判 `itemConflict`、整合 `Blocked`。
- **D-F4 匯出：** 有值才寫出 `fulfills`；整合轉換照 pb1 TD-06 以整合宣告匯出。升級三方比對比 `fulfills`（`UpgradeItems` 的轉換項目，§5.1）。
- **D-F5 依賴：** `fulfills` 指向的欄位受依賴保護（停用、刪除、拿掉 `traceTotal` 都 400 `FieldUsedByTraceTotal`），執行期讀不到時同 §4.4「執行期」回 409 `TraceTotalDependencyBroken`。
- 例：只開銷售時記已出貨 6，開庫存後轉出貨：剩餘量顯示 4、預填 4；轉 5 件回 400「轉換數量超過剩餘量」（轉換入口預檢；409 `ConversionOverSource` 是寫入後重驗的路徑，見 T-S10 與庫存強化設計 D-35）。草稿 10 件還沒過帳時，關掉庫存再記基準量 6 → 409（佔量 16 > 10）。
- 沒有 `fulfills` 的轉換行為不變。

### 4.6 沖銷依沖銷對象查事實（`ofRecord`，s2e-b2）

原缺口 6、資料模型 §11 情境 1。報工 R1 觸發完工入庫；之後沖銷 R1 是**新增**一筆沖銷報工 R2（分錄的鏡像新增，`reverses` = R1），R2 自己沒有事實，現行 `reverse` 效果只查「這筆來源記錄」的事實，找不到 R1 建的入庫。

**格式（`reverse` 效果的新鍵）：** `"ofRecord": "<來源模組上的參照欄位>"`，例 `report.reverses`。

- **套件驗證（400，驗證器內的中文字串）：** 只能在 `kind: "reverse"` 的效果；欄位必須是來源模組的參照欄位、目標是來源模組自己（指向同模組的原記錄）、Active；`ofEvent` 必須是同一個來源模組上的事件（同一份套件或同一個整合）。
- **執行：** 有 `ofRecord` 時，`EffectApplier.ReverseAsync` 讀寫入後來源值的這個欄位得到 R1 的 Id，改查（`ofEvent`、`ofEffect`、R1）的事實，逐筆沖銷其目標；新事實記在 R2（`SourceRecordId` = R2，`ItemKey` = 被沖的原目標 Id），冪等照舊（同一個原目標已沖過就略過）。欄位為空或 R1 不存在時不沖、不報錯（同現行「沒有事實就不沖」）。沒有 `ofRecord` 時行為不變。
- **入口守衛（`IntegrationGuardStage.TriggeredAsync`）：** 判斷「反向項目會不會觸發」時，事件的 `reverse` 效果有 `ofRecord`，就查 R1（取寫入後值）的事實，不查這筆記錄自己。結果照 s2c §5.8 的表：整合 `Suspended`／`Disabled` 而 R1 已連動 → 409，R2 不成立；整合恢復後再沖銷，`reverse` 依 R1 找到入庫並沖掉。R1 沒連動過（例如庫存關閉期間報的工）→ 不算反向項目，R2 照常建立，兩邊都沒有入庫，一致。
- **R2 不會再入庫：** 完工入庫事件的 `when` 是 `finalGood > 0`，R2 的 `finalGood` 為負，不觸發（§4.11）。
- **上游唯讀守衛不需擴充：** §4.7 第 3 點看的是「使用者新增的分錄沖銷記錄的 `reverses` 指向的原記錄是否追溯到鎖定上游」；報工只以一般參照指向工令（不是追溯），`ofRecord` 沖的是事件效果建出的庫存異動（事件效果不經守衛，§4.7「位置」），所以這兩條路徑都不碰鎖定上游。原文「加 `ofRecord` 時同一處擴充」作廢（2026-12-02 依現況重判，§10.5 T-33）。
- **補連動的前提 (d)：** 已被沖銷的來源記錄（有未刪除記錄以 `ofRecord` 欄位指向它）不能補連動（§4.14）。

例：生產＋庫存，報工 R1 完工 10 → 入庫 10；停用整合 `toInventory` 後沖銷 R1 → 409「整合「完工入庫」目前沒有運作，這筆記錄已經連動過……」；恢復整合後沖銷 → 建 R2、沖掉那筆入庫，庫存回原值（T-S1；核心版 T-B5）。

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
3. 沖銷：建立分錄記錄，`reverses` 指向的原記錄 R1 追溯到鎖定的上游（s2e-b 的 `ofRecord` 經重判不需擴充，§4.6）。
4. **改掛**（新邊界新增）：下游的追溯欄位從指向鎖定上游的列改成別的值或清空。改成指向鎖定上游不擋（只會讓履約量增加，原第 67 項「不擴大守衛」）。
5. **減少履約量**（s2g2 新增，U-01，見 [進銷存補強設計](2026-12-03-inventory-enhancement-design.md) §7.3）：一筆寫入讓鎖定上游明細的履約欄位合計變小（負數 `sum` 的履約來源，例如銷貨退回單過帳讓訂單已出貨量減少）→ 409 `TraceUpstreamLocked`，訊息「上游單據已結案：{0}。這筆會減少它的{1}，請先將上游重開（退出唯讀狀態）」（`{1}` 是履約欄位名稱）。增加或不變不擋。

下游已在取消類狀態時，取消、刪除都不再改變任何履約量，放行；下游是草稿也一樣擋（原第 54 項）。只看直接上游，不沿鏈往上（原第 55 項）。一筆下游追溯到多張上游時，任何一張處於鎖定狀態就擋。

**鎖定狀態旗標 `locksDownstream`（格式 15，狀態上的明確旗標；原第 58～60 項，規則不變）：**

1. **能標在哪：** 只能標在 `readOnly`、非取消類的狀態，而且這個狀態至少有一條**有效重開轉移**：目的狀態非取消、非唯讀、沒有旗標。違反 → 400 `StateLockInvalid`「鎖定下游的狀態必須是唯讀、不是取消類，且至少有一條轉到可編輯狀態的重開轉移」。
2. **排除結構性死鎖：** 表頭模組有任何同時引用狀態欄位與「由下游推得的欄位」（彙總、履約欄位、依賴它們的公式）的規則或檢查時，它的轉移都不算有效重開（保守的靜態判定，原第 59 項）。
3. **受保護時不能拆：** 有記錄處於該狀態、且它或它的明細列有未刪除、非取消類的下游時，下列變更 400 `StateLockProtected`「這個狀態有記錄還有下游單據，不能{0}」：刪除最後一條有效重開轉移或把它的目的改成唯讀、取消類、有旗標；清除旗標；把狀態改成取消類；刪除狀態；刪除狀態機；更換狀態欄位；新增會讓重開失效的規則或檢查。沒有受保護資料時照規則 1、2 驗證後允許。
4. **同步：** 套件驗證、匯出（輸出在狀態上）、匯入、設計器保存（`WorkflowSaveValidator`）、套件升級都用同一組規則；`UpgradeItems` 的狀態項目要比 `locksDownstream`，有受保護資料時改旗標歸「會影響既有資料」、不能勾。設計器可以新增或清除旗標，受規則 1～3 約束。

**內建套件：** 銷售訂單 `completed` 標旗標，並新增重開轉移 `completed → confirmed`（銷售主管）。`confirmed` 非唯讀、無旗標；銷售訂單模組的規則只有交期驗證與取消原因（只引用狀態，沒有引用彙總或履約欄位），所以是有效重開。庫存的過帳狀態（進貨 `posted`、出貨 `shipped`、調整 `posted`）不標：它們之後是 s3c 發票的上游，標了會和「已開票的出貨不能取消」互相卡死（原第 53 項的理由）。採購單 `closed` 沒有重開轉移，不標（§2 延後）。工令 `done` 沒有追溯它的下游，不標。

**判斷與訊息分開（原第 45 項，規則不變）：**

- 判斷一律看全部下游（或上游），不看操作者權限。
- 訊息 `{0}` 只列操作者**可讀**的記錄：模組名稱、單據標題、目前狀態，最多 20 筆，超過附 `TraceListMore`「…共 {0} 筆」。可讀＝同時符合該模組的 Read 與資料範圍；標題、狀態各自依操作者的欄位可見性決定，看不到的不輸出，也不用佔位文字暗示。不可讀的合計成 `TraceDownstreamHidden`「另有 {0} 筆你無權檢視的下游單據」或 `TraceUpstreamHidden`「另有 {0} 筆你無權檢視的上游單據」。**上游的部分改為**：記錄或狀態看不到的上游完全不提、不寫筆數；一筆都不能列時回通用的「此記錄目前不可修改」，不帶 `TraceUpstreamLocked` 代碼（[vg1 設計](2026-12-29-vg1-visibility-gate-design.md) §7.6，實作排 #554）。上游訊息的處置提示不列轉移名稱或目標狀態。
- 不為了顯示訊息自動加任何權限。

**位置：** 新的寫入階段 `TraceGuardStage`（Order 7，同整合入口守衛，事件之前）。它讀寫入日誌中使用者這次的寫入（`MarkInputEnd` 之前的項目）：狀態轉到取消類的表頭、被刪除的記錄與明細列、追溯欄位改變的記錄、新增的分錄沖銷記錄。被擋時整筆回 409，事件與履約都沒有動。事件效果造成的取消與刪除不經過這個守衛（同整合入口守衛的既有範圍）。

**例：**

- 銷售＋生產：訂單確認後生管開了一張草稿工令（`orderLine` 指向第 1 列），`producedQty` 是 0，主管取消訂單 → 409，列出工令（情境 7）。取消工令後可以取消訂單。
- 銷售＋庫存：訂單已轉出一張出貨草稿；刪除訂單第 1 列 → 409，列出出貨單。
- 只開採購＋庫存：採購單底下有未取消的進貨單，取消採購單 → 409，訊息列出那幾張進貨單。
- 訂單已完成：倉管取消它的出貨單 → 409「上游單據已結案：訂單 SO-0012（已完成）……」；銷售主管把訂單重開到已確認後，取消出貨單成功、`deliveredQty` 減少。
- 倉管沒有銷售的 Read：取消同一張出貨單得到「上游單據已結案：另有 1 筆你無權檢視的上游單據……」；#554 上線後改為「此記錄目前不可修改」。

**s3c 要記得：** 依出貨開票的發票明細必須追溯到出貨明細，「已開票的出貨不能取消」才會由本節的下游檢查擋下；依訂單開票交給 s3c 的共用計數。作廢發票時，若發票追溯到的訂單處於鎖定狀態，要先重開訂單；出貨單的過帳狀態不是鎖定狀態。

### 4.8 對照資料模型 §3.4 七原則

| 原則 | 落地方式 | 本文件 | 測試（§9） |
|---|---|---|---|
| 1 履約量由事實推算、不看開關 | 計入所有已安裝來源；人工量轉基準量；目標關閉後重開整批重算；來源列增刪時重算 | §4.4 | T-A7、T-A10、T-A14、T-S4、T-S10 |
| 2 上限在每次寫入與過帳時驗證 | max 在履約增加或上限降低時都驗；轉換剩餘量扣基準量 | §4.4、§4.5 | T-A8、T-A11、T-S2 |
| 3 沖銷依沖銷對象查事實；工令重開看已出貨量 | min 由快照判斷；`ofRecord` 在 s2e-b2 | §4.4、§4.6 | T-A8、T-S3；s2e-b：T-B5、T-S1 |
| 4 受控寫入 | 目標擁有者以 `accepts` 指定可寫入的整合；系統身分寫回 | §4.4 | T-A6、T-S5 |
| 5 取消上游前檢查下游存在 | 追溯守衛，不看回寫量；涵蓋刪除與刪列；鎖定狀態反方向擋 | §4.7 | T-A12、T-A13、T-S7 |
| 6 追溯到明細列 | 工令 `orderLine`、出貨明細 `sourceLine`、進貨明細 `sourceLine` | §4.3 | T-A1～T-A4、T-S8 |
| 7 只沿實際追溯扣量 | 來源只算 `trace` 等於本列的；手動出貨不扣任何列 | §4.4 | T-S9 |

### 4.9 依履約量自動轉移狀態（s2e-b1）

使用者裁決（§10.1 第 3 項）：訂單狀態的出貨段跟著履約量走。做成核心通用能力**自動轉移**（auto transition）：狀態機的一條轉移宣告條件，條件引用明細上的履約欄位；履約重算後同一交易判斷，成立就推進、不再成立就退回。核心程式只用 auto transition、trace total、line 這類詞（`NoBusinessWordsTests`）。原設計（`git show f98dee72` 的 §4.9）的格式與規則沿用，MES 訂單 `shipping` 那一半刪除，依新邊界重判的地方逐條標出。

**宣告（`workflows[].transitions[].auto`，格式 16）：**

```json
"transitions": [
  { "from": "confirmed", "to": "shipped",
    "auto": { "lines": "order-line", "match": "all",
              "field": "order-line.deliveredQty", "op": "gte", "compareTo": { "field": "order-line.qty" } } },
  { "from": "confirmed", "to": "completed", "groups": ["manager"] },
  { "from": "shipped", "to": "completed", "groups": [] } ]
```

- `lines` 是本模組的明細模組；`field` 必須是該明細上宣告了 `traceTotal` 的欄位；`op` 為 `gte` 或 `gt`；`compareTo` 是同一明細的數字欄位（`{ "field" }`）或常數（`{ "value" }`），二擇一。
- `match`：`all` 每一列都成立，`any` 至少一列成立。表頭沒有未刪除的明細列時兩種都算不成立（空訂單不會被推進）。
- 語意是一對互逆的轉移：表頭在 `from` 且條件成立 → 轉到 `to`；表頭在 `to` 且條件不成立 → 退回 `from`；其他狀態一律不動。每個自動轉移只有一個 `from`，退回目標固定，不必記「從哪裡來」。
- 有 `auto` 的轉移不收 `groups`（或只能是空陣列）、不收簽核設定。
- 只能由擁有者套件宣告（模組的 `workflows`）；整合不能宣告。設計器可檢視、不能新增、修改或移除：`WorkflowSaveValidator` 照 §4.3 的保存語意，請求沒帶 `auto` 保留原值，帶了且不同（含移除）回 400 `WorkflowAutoDesignerLocked`。匯出時輸出在原轉移上，匯入照開啟流程寫入；`UpgradeItems` 的轉移項目比 `auto`。
- 持久化：`WorkflowTransition` 加可空的 `Auto`（狀態機既有的 JSON 欄位，同 `LocksDownstream`，不需要結構異動）。

**套件驗證（400，驗證器內的中文字串；設計器、匯入、升級共用同一組規則）：**

1. `from`、`to` 是同一狀態機的不同狀態，都不是唯讀、取消類、`locksDownstream`，`to` 不是起始狀態。
2. 每個狀態最多出現在一個自動轉移裡；沒有其他以 `to` 為目標的手動轉移，也沒有 `to → from` 的手動轉移。
3. 本模組不能是任何履約來源的狀態判斷模組（`Dynamic_TraceTotalSource.StateModuleId`），避免改狀態又改到履約值；調和寫入來源列時也檢查，不符的整合 `Blocked`，原因 `IntegrationAutoTransitionConflict`。
4. 沒有任何事件（套件或整合宣告的，含 §4.10 的夥伴觸發事件）的 `transition` 觸發會被這一對的任一方向觸發：`trigger.to` 等於 `to` 而 `from` 為空或含 `from`，或 `trigger.to` 等於 `from` 而 `from` 為空或含 `to`。自動轉移排在事件之後（Order 10），那種事件永遠不會執行。整合安裝時也跑，不符的整合 `Blocked`，原因 `IntegrationAutoTransitionConflict`；設計器新增或修改事件時 `EventValidator` 也跑（400「這個觸發條件是自動轉移，系統依數量切換時不會觸發事件」），不讓設計器建出永遠不會觸發、又沒有任何提示的事件（審查建議 2）。

**觸發點與執行（新寫入階段 `AutoTransitionStage`，Order 10）：**

- **階段位置：** 現行 Order 9 有事實後盾、簽核後盾、分錄後盾、轉換數量、`TraceTotalStage`；Order 10 是檢查。自動轉移要在履約寫回之後、檢查之前，所以 `AutoTransitionStage` 用 Order 10，**檢查改 11、任務 12、任務規則 13**（`CheckStage`、`TaskRecordStage`、`TaskRuleStage` 的 `Order` 與 `RecordEffectsBehavior` 的註解一起改；§10.5 T-34）。檢查看得到自動轉移後的狀態。
- **評估哪些表頭：** `TraceTotalSnapshot` 本次受影響的列所屬的表頭（只取宣告了自動轉移的表頭模組），加上本次寫入日誌中宣告了自動轉移的模組的記錄（手動 `draft → confirmed`、重開 `completed → confirmed`、增刪明細列、改 `qty`，明細列換算成它的表頭）。
- **取值：** 條件裡的履約欄位一律用交易後快照（由來源事實重算），同一張表頭裡本次沒受影響的列也重算，不讀保存值（同 §4.4）；`TraceTotalSnapshot` 加一個「對指定列算交易後值」的方法給它用。`compareTo` 欄位用交易後的值（寫入日誌的最終值，日誌外用資料庫現值）。
- **寫入（共用執行器，複審 R2）：** 狀態要改時由內部的**自動轉移執行器**（`AutoTransitionExecutor`）以系統身分只寫狀態欄位（同 `EffectWriter.UpdateAsync` 的 `system.Enter(null)` 路徑）；`AutoTransitionStage` 與管線外的整批重算（重開、升級、刪除積木包、卸除）都呼叫同一個執行器，不各寫一份。執行器每次寫入前設定請求範圍的**授權**（記錄 Id＋方向 `from → to` 或 `to → from`），只包住這一筆狀態寫入，離開（成功或例外）即還原；`HistoryCause` 用同一個範圍設定與還原，不污染之後的一般歷程。`WorkflowEnforcer.CheckAsync` 只對「授權裡那筆記錄、那個方向」放行（見「權限與操作者」）；授權範圍外的事件、外掛、一般系統寫入，即使發生在重算之後，也沒有自動轉移授權。寫入進寫入日誌（不標靜默，檢查看得到）；稽核欄位與歷程的 `ChangedUserId` 記觸發的使用者（`SystemIdentity` 只換記錄擁有者，`ICurrentUser` 不變）。不觸發事件（事件在 Order 8 已跑完；驗證第 4 條保證沒有事件以這一對為觸發）。V-B1 已由審查讀程式確認成立（§9.3）。
- **只評估一次、不連鎖：** 狀態不是條件的輸入，本模組又不能是履約來源的狀態判斷模組（驗證第 3 條），改狀態不會回頭改變任何履約值。
- **冪等：** 結果只由交易結束時的事實決定；狀態已相符就不寫、不記歷程。重送同一請求（Idempotency-Key）、目標重開時整批重算，都不會多一筆轉移；取消再重轉，每次實際改變各記一筆。
- **簽核中的表頭：** 表頭有進行中的簽核實例時，狀態要改就整筆回 409 `AutoTransitionApprovalPending`「{0}正在簽核，系統不能依數量改狀態；請先完成或撤回簽核」（{0} 依讀者權限組成單據標題，看不到時用「上游單據」）。簽核後盾在 Order 9 看不到這筆寫入，所以由本階段自己擋（fail closed）。內建銷售訂單沒有簽核，不會發生。看不到上游狀態的人改收到不帶原因與代碼的通用訊息（[vg1 設計](2026-12-29-vg1-visibility-gate-design.md) §7.6，實作排 #554）。
- **目標唯讀時：** 表頭模組不可寫（目標擁有者關閉）時照 §4.4 只檢查、不寫回，自動轉移也不寫。目標擁有者重開時整批重算（§4.4「重開的接點」）之後、同一交易內對每一張表頭評估一次，狀態隨數量歸位；歷程記為重開造成（見下方「歷程」）。
- **管線外的整批重算（審查建議 1）：** 評估掛在 `TraceTotalRecompute.RecomputeModulesAsync` 的結尾，不只掛在 `ReopenAppHandler`：管線外改到履約值的路徑除了重開（`ReopenApp` 也經過它），還有套件升級改來源的 `states`／`sum`（`IntegrationReconciler.SyncTraceSourcesAsync`）、`DeleteApp` 的來源列刪除重算、b2 的整合卸除（§4.15）。每次重算後對被重算列所屬、宣告了自動轉移的表頭評估一次，經共用執行器在同一交易寫入。不這樣做時，升級後會留下「已出貨但數量不足」的訂單。
- **管線外的失敗傳遞（複審 R2）：** `RecomputeModulesAsync` 現在回 `MessageRef?`，`SyncTraceSourcesAsync` 對它只寫 log、`DeleteAppHandler` 降成警告；調和的 `EnsureInSavepointAsync` 捕捉一般例外後回滾該整合、標 `Blocked`、外層繼續。兩類失敗分開傳遞：
  - **履約依賴失效**（既有）：照現行回 `MessageRef?`，各入口照舊處理（log、警告、`Blocked`）。
  - **自動轉移失敗**（新增：狀態寫入失敗、表頭簽核中、寫入後的檢查違規）：執行器丟專用例外（`AutoTransitionFailedException`，帶錯誤碼與訊息）；`EnsureInSavepointAsync` 不攔它、讓它穿過，`ReopenAppHandler`、升級、`DeleteAppHandler` 的外層也不轉成 log、警告或 `Blocked`，最後整筆 409、交易回滾（來源列、套件狀態與版號、履約值、歷程全部不變）。不以 `system.Active` 或放寬授權讓它通過。
- **管線外的狀態後檢查（複審 R2）：** 管線內由 `CheckStage`（Order 11）檢查自動轉移後的狀態；管線外沒有 `CheckStage`，由管線外的協調者（整批重算的呼叫端，不是單筆執行器）在**本次重算的全部狀態寫入完成並 flush 之後**統一跑一次檢查，語意與 `CheckStage` 相同（複審 2 R2-a、R2-b）：保留本批每筆變更的轉移前與轉移後值，前後任一邊符合檢查 `where` 就取它的組（不只看寫後所在的組；離開 `where` 或改變組鍵時，原組也要驗），同組去重、同組採最新上限，只評估這些組、不擴掃無關的舊違規組；評估器準備或評估回 Failure 也算失敗，不只處理 Violation。違規或失敗算自動轉移失敗、整筆 409，訊息是該檢查自己的訊息。單筆執行器只負責寫入、授權與來由的還原，不自己跑檢查；管線內仍由 Order 11 的 `CheckStage` 檢查，一般違規回 400（T-52）。
- **失敗時 fail closed：** 狀態寫入失敗（記錄不存在以外的任何錯誤）時整筆回 409，觸發它的過帳或取消也不成立；管線外的入口同樣整筆 409 回滾（上一點）。

**與其他守衛的互動：**

- **追溯守衛**只管轉到取消類狀態；自動轉移兩端都不是取消類（驗證第 1 條），守衛不受影響。取消出貨單造成的退回與取消同一交易；退回 `confirmed` 後，轉換（來源狀態只收 `confirmed`）又能再轉。
- **上游唯讀守衛（§4.7）：** `completed` 是鎖定狀態，訂單在那裡時取消出貨先回 409，所以「結案後取消出貨使狀態與數量不一致」不會發生；要取消得先重開（`completed → confirmed`），重開後同一交易評估，條件仍成立就直接回到 `shipped`，這時取消出貨單才會自動退回。
- **事實鎖**本來就放行狀態欄位；兩端都不是唯讀，不碰唯讀鎖。s2e-b2 起訂單確認建工令後有事件事實，照樣能自動轉移。

**權限與操作者：**

- **不代授權限**（s2c §7）：自動轉移不屬於任何群組；不改任何群組的權限列。
- **攔截點（審查 M1、複審 R1，主控裁決）：** 系統沒有獨立的轉移端點，改既有記錄的狀態都走 `UpdateRecordHandler`（手動 API、MCP；事件的 `update` 效果與外掛經 `IEffectWriter.UpdateAsync` 走同一個 handler 並開系統身分）→ `WorkflowEnforcer.CheckAsync`。攔截放在 `CheckAsync`，而且**排在一般的 `wf.Find(before, to)` 與「找不到轉移」分支之前**：先用狀態機上的 `auto` 定義辨識這次變更是不是某個自動轉移的正向（`from → to`）或反向（`to → from`）。反向不是存下來的轉移（§5.7 刪除了顯式的 `shipped → confirmed`），`wf.Find` 只找正向相等，不先辨識的話，自動退回會先撞到一般 400，手動退回也拿不到 409。辨識到之後：
  - 沒有內部授權（見「寫入」：記錄 Id 與方向都要對上）→ 409 `AutoTransitionManual`，**手動與系統身分都擋**（現行 `system.Active` 會放行群組檢查，這條不看 `system.Active`）。所以事件的 `update` 效果把訂單設成 `shipped`，會在 Order 8 被擋、觸發它的寫入整筆不成立，不會留下一筆繞過的轉移。
  - 有授權 → 只允許這一對（含轉移表裡沒有的反向），之後照常做唯讀等其他檢查，不略過整個狀態驗證。
  - 不是自動轉移的變更照舊走 `wf.Find`；其他未定義的轉移即使發生在授權範圍內（同一請求、同一記錄）也照舊 400，授權不是「略過狀態驗證」的旗標。
- **匯入（複審 R3）：** 匯入只新增記錄，經 `ImportPlanner` → `RecordCreator.ValidateAsync` → `CheckAsync(previous: null)`，受起始狀態限制（`to` 不是起始狀態，帶 `to` 新增照既有規則 400、整批零新增）；有啟用事件的來源模組照既有規則整批拒絕匯入。匯入沒有「更新既有記錄」的功能，**不為自動轉移新增**，所以匯入不是手動改狀態的入口。（im1 起改變：有啟用事件的來源模組可以匯入；狀態欄可填起始狀態的下一個狀態，由匯入送一次一般的修改請求，帶 `auto` 的轉移仍不能填，見[記錄匯入擴充設計](2026-12-05-import-sample-data-design.md) §5.4。）
- **錯誤碼：** 409 `AutoTransitionManual`「「{0}」由系統依明細的{1}自動切換，不能手動執行」（{0} 是轉移名稱「已確認 → 已出貨」，{1} 是 `field` 的欄位名稱），系統管理員也一樣。`CheckAsync` 現在回的是以狀態欄位為鍵的錯誤字典（400）；這一條改成 Conflict、走錯誤碼（同其他 409 的回應形狀），其他轉移錯誤照舊 400。
- **可執行清單：** `GroupIds.Count == 0` 在現行語意是「所有有 Edit 權限的人都能做」，`PermittedTransitionsAsync` 會把自動轉移列進去；改成在伺服器端排除帶 `auto` 的轉移，前端不必自己過濾。
- **觸發權限就是觸發操作本身的權限**（過帳或取消出貨單、記基準量、確認訂單）：觸發者不需要表頭模組的轉移權限或 Read，也不因此取得。

**歷程（migration `FulfillmentFlow`，§5.8）：**

- 自動轉移的歷程就是狀態欄位的一筆 `Update` 歷程列（`FieldId` 為狀態欄位、前後值為狀態選項），`Dynamic_RecordHistory` 加三個可空欄位標明來由：`Cause`（字串，空值是一般寫入）、`OperationId`（長度 64，同事件事實）、`TriggerRecordId`（long）。`ChangedUserId` 記觸發的使用者。
- **寫入管道：** 這三欄現在沒有寫入管道（V-B1 審查讀出），加一個請求範圍的「歷程來由」狀態（`HistoryCause`：來由、操作識別、觸發記錄），自動轉移執行器（Stage 與整批重算共用）、補連動在寫入前設定，`RecordHistoryWriter` 寫歷程列時讀它；設定只包住那一次寫入，離開即還原（同執行器的授權範圍，複審 R2）；沒設定時三欄為空（一般寫入不變）。
  - 一般觸發：`Cause = autoTransition`；`TriggerRecordId` 是本次寫入日誌中造成受影響列的第一筆來源記錄（明細來源記它的表頭，例：出貨單）；記基準量時是表頭自己；手動進入 `from`（確認、重開）時是表頭自己。
  - 目標擁有者重開的整批重算：`Cause = appReopen`，`OperationId` 是重開請求的操作識別，`ChangedUserId` 是執行重開的人，`TriggerRecordId` 為空。
  - 其他管線外的整批重算（套件升級、刪除積木包、整合卸除）：`Cause = recompute`，`OperationId` 是那次請求的操作識別，`ChangedUserId` 是執行者，`TriggerRecordId` 為空。
- **歷程 API：** `RecordHistoryResponse` 加 `cause`（`autoTransition`、`appReopen`、`recompute`、`catchUp` 或 null）、`operationId`、`trigger`。`trigger` 為 null 表示沒有觸發記錄；讀者能讀觸發記錄（模組 Read、資料範圍）時是 `{ moduleKey, moduleName, recordId, title }`，`title` 依讀者對標題欄位的可見性決定，看不到時為空字串；讀不到時是 `{ readable: false }`，不帶模組、Id 與標題，前端顯示「另一張你無權檢視的單據」。整列照既有規則依狀態欄位的可見性過濾（看不到狀態欄位就整列不回）。一般寫入三欄都是 null，回應與現在相同。
- **前端：** 記錄頁的歷程分頁，自動轉移列顯示「系統依數量自動轉移」與觸發單據（可讀時是連結）；重開造成的顯示「重新開啟積木包時依數量重算」；其他整批重算顯示「系統重算數量後自動轉移」。

**與手動轉移的衝突：**

- **手動推進、退回都不行**（見上方權限）。`to` 不能是起始狀態、也沒有其他手動轉移以它為目標，所以只會經自動轉移進入。狀態選單用 `PermittedTransitionsAsync` 的結果，伺服器已排除這一對；工作流程結構回應的轉移帶 `auto: true`，只給狀態流程分頁顯示用。
- **離開 `to` 的其他手動轉移照常**（`shipped → completed`）；離開後不再自動退回。
- **手動進入 `from` 後同一交易評估一次**：草稿時已記足量基準量的訂單，確認後直接轉 `shipped`；已完成的訂單重開後數量仍足的，直接回 `shipped`。
- **短交結案：** `to` 要求全交，「訂購 10、實交 6、雙方同意不再交」的訂單停在 `confirmed`。套件保留由人執行的結案入口 `confirmed → completed`，限銷售主管（與已確認訂單的取消一致，原第 62、65 項）。這條轉移不經過 `shipped`、不改任何履約量，不屬於自動轉移的那一對。結案後是鎖定狀態：取消出貨單 409，要先重開；重開回 `confirmed` 後同一交易評估，仍不足量就停在 `confirmed`。
- **pb3 D-07 的手動「已出貨 → 已確認」移除**（pb3 已知限制 6 解除）：它是為了「業務提早手動改已出貨」而補的退路，手動推進拿掉後就不會再提早改錯；出貨單取消時由自動轉移退回。
- **考慮過、不採用：**「允許手動推進，只自動退回由系統推進的」要為每筆記錄保存是誰推進的標記，而手動推進的記錄又回到狀態與數量不一致，正是裁決要消除的（原第 47 項）。用事件推進狀態也不採用：彙總與履約寫回是靜默寫入、不觸發事件，取消出貨這類間接變化抓不到（同 §3「履約量用事件效果回寫」）。

**依賴保護：** 自動轉移本身就是依賴的登記（在狀態機的轉移定義裡），依賴檢查從被引用欄位所在的明細模組找到表頭模組的狀態機即可查到，不需要新表。下列變更 400：刪除狀態機、更換狀態欄位、刪除 `from` 或 `to` 狀態、把它們標成唯讀、取消類或 `locksDownstream`（`WorkflowUsedByAutoTransition`）；停用、改型別、改位數、刪除 `field` 或 `compareTo` 欄位（`FieldUsedByAutoTransition`）；刪除明細模組或它的表頭參照（`DeletePlanner` 新增阻擋種類 `AutoTransition`）。`field` 的 `traceTotal` 本來就不能在設計器改（§4.4）。新增狀態、新增不以 `to` 為目標的手動轉移照常允許。

**套用到內建套件：** 銷售訂單 `confirmed ⇄ shipped`，條件「每一列 `deliveredQty` ≥ `qty`」。理由：`shipped` 的意思是已出貨，對應全交；沒有「部分出貨」狀態，部分出貨停在 `confirmed`、進度看數量，短交由主管直接結案（原第 48 項）。條件只讀 `deliveredQty`，不論已出貨量來自出貨單或手記，各種開關組合都成立。服務列與沒有品項的列靠 §4.12 的手記滿足條件。

### 4.10 訂單確認建工令（s2e-b2）

**誰宣告：** 生產的整合 `fromSales`（已有 `orderLine`、`order`、`traceTotals`）多宣告一個**夥伴觸發事件**：來源是夥伴的模組 `sales/order`，目標是生產自己的 `workorder`。不需要成對整合（`pair`）。理由：

- 建工令要寫 `workorder.orderLine`，它是 `fromSales` 自己新增的欄位；s2c 規定事件只能引用「本整合」新增的欄位，所以宣告在別的地方（銷售的整合）就得做成對整合讓兩半互相引用，比這裡大得多。
- pb1 的整合轉換已經是「來源是夥伴、目標是自己」（`inv-order-to-shipment`：來源 `sales/order`、目標 `shipment`），夥伴觸發事件是同一個方向的事件版；邊界重劃 §5 表也把「訂單建工令」寫在生產。
- s2c §3.1「事件 `source` 必須是擁有者的模組」是為了不讓別人的事件寫進夥伴的資料；夥伴觸發事件只能 `create` 擁有者自己的模組（下方限制），夥伴的資料一筆都不寫。夥伴受到的影響只有兩項，都寫進開啟預覽與手冊：觸發失敗時夥伴的操作被擋（fail closed，例 `supplyType` 空值）；觸發成功後夥伴的記錄有事件事實（事實鎖，§4.13）。

**夥伴觸發事件的格式與限制（格式 17，`integrations[].events[]`）：**

- `source` 可以寫夥伴符號 `<積木包 id>/<模組代號>`，模組必須列在 `with[].modules`；`trigger.from`、`to` 是那個模組狀態機的選項代號，由夥伴對照表解析；`when`、`set[].from`、`formula`、`eachWhere` 引用夥伴來源的欄位用夥伴符號。
- 效果只能是 `create`，`target` 必須是擁有者自己的模組；不收 `update`、`reverse`、`custom`（夥伴的記錄不被改；要沖銷由擁有者自己的事件處理）。違反 → 400。
- 一般事件（模組的 `events`）不收夥伴符號，照舊。
- **建出的工令帶物料表、製程與用料（2026-12-05，s4p 設計 §6.4、§7.1）：** s4p 上線後，訂單確認建出的工令依預計開工日帶「當天生效的物料表版本」，並照常觸發「帶出製程與用料」事件（事件建立的記錄會不會跑預設鏈，實作前確認，不會就由建工令的事件補 `set`）；詳見 [s4p 設計](2026-12-05-s4p-production-purchase-planning-design.md)。
- **執行：** 事件照常以 `ModuleEvent` 存（`SourceModuleId` 是夥伴的模組 Id），由 `EventStage` 依來源模組選取，和一般事件同一條路；整合 `Suspended`（任一方關閉）、`Disabled`、`Blocked` 時調和已把它停用，不觸發。
- **入口守衛：** `IntegrationGuardStage.TriggeredAsync` 解析事件來源時，夥伴符號用夥伴的 `Dynamic_AppModule` 對照取模組 Id（現在只查擁有者的 `owner.Modules`）；只有正向項目（不收 `reverse`）。`Blocked` 時夥伴確認訂單會 409「整合「參照銷售訂單」目前被阻擋……」，這是 fail closed 的代價，寫進手冊。
- **循環判定：** 事件圖照常收這條邊（`sales/order → production/workorder`），目錄層與安裝時都檢查。
- **匯出：** 夥伴觸發事件掛在夥伴的模組上，`AppExporter` 匯出夥伴（銷售）時要排除**任何**整合 `ItemsJson` 登記的事件（現在只排除自己的整合，§10.5 T-43），匯出生產時照 pb1 TD-06 以整合宣告輸出。
- **升級（審查建議 4）：** 銷售升級時，`UpgradeItems` 不得把生產掛在 `sales/order` 上的夥伴觸發事件列成「套件沒有、要移除」。⚠️ 是否已被 T-43 涵蓋（`UpgradeItems` 以匯出結果當現況時才會）未驗證，一律加測試鎖住（T-B1(7)）；不成立時比對現況時同樣排除任何整合登記的事件。
- **讀夥伴欄位的權限（審查建議 5）：** `set[].from` 讀夥伴欄位用系統讀取，不受夥伴的欄位權限約束：可以把夥伴受 `pricing` 保護的欄位（單價、金額）抄進權限較寬的模組。管理員啟用整合就等於同意這件事；開啟預覽與手冊寫明。內建只抄 `qty`、`dueDate`，沒有價格欄位。
- **設計器：** 銷售訂單模組的事件清單看得到它，標「由「生產」的整合建立」；可停用（調和判 `Blocked`），內容照整合事件的既有規則（改了就 `itemConflict`）。事件編輯器保存時保留它看不懂的新鍵（`eachWhere`、`via`、`ofRecord`、`catchUp`）：沒帶保留、帶了不同 400（同 §4.3 的保存語意，T-42）。

**事件宣告（生產 `fromSales`）：**

```json
{ "code": "prod-order-to-workorder", "name": { "zh-TW": "訂單確認建工令", "en-US": "Create work orders on order confirmation", "th": "…", "vi": "…" },
  "active": true, "source": "sales/order",
  "trigger": { "on": "transition", "from": ["draft"], "to": "confirmed" }, "when": null,
  "catchUp": { "states": ["confirmed"] },
  "effects": [ { "code": "create", "kind": "create", "target": "workorder", "each": "sales/order-line",
    "eachWhere": [
      { "via": "sales/order-line.item", "field": "item/item.itemType", "in": ["goods"] },
      { "via": "sales/order-line.item", "field": "item/item.supplyType", "in": ["make"], "onEmpty": "fail" } ],
    "set": [
      { "to": "workorder.orderLine", "from": { "side": "line", "field": "$row" } },
      { "to": "workorder.qty",       "from": { "side": "line", "field": "sales/order-line.qty" } },
      { "to": "workorder.dueDate",   "from": { "side": "line", "field": "sales/order-line.dueDate" } },
      { "to": "workorder.status",    "const": "opt_draft" } ] } ] }
```

**`eachWhere`（格式 17，`create` 效果有 `each` 時才收）：** 陣列，每項是 pb1 D-09 的明細條件 `{ via?, field, in[] }` 加選填的 `onEmpty`。各項依序判斷、全部成立才建（且），前一項不成立就不再判斷後面的項目。

- `onEmpty` 省略或 `"skip"`：照 pb1 D-10「判斷不到當不符合」（`via` 空白、指向的記錄已刪除、`field` 沒有值），這一列不建、不報錯。
- `onEmpty: "fail"`：判斷不到時整個事件失敗，409 `EventEachValueMissing`「自動動作「{0}」無法判斷 {1}：{2}沒有設定，請先補上」，{1} 是判斷不到的列（「表頭標題 #列次」，以 `ListSeparator` 串接，最多 20 列，超過接 `TraceListMore`），{2} 是「{模組名稱}的「{欄位名稱}」」（例：「品項的「供應方式」」）。fail closed：`supplyType` 空值的實物品項不會被靜默略過（s2d §5.3）。任一列的單據、列或條件看不到時，整組改用不帶單號與欄位的通用句，代碼不變（[vg1 設計](2026-12-29-vg1-visibility-gate-design.md) §7.5，實作排 #536）。
- 判斷用系統讀取（pb1 D-11），只讀一層。套件驗證同 pb1 D-09（`via` 是 `each` 模組的參照欄位、`field` 是下拉欄位、`in` 是它的選項），並拒絕彙總與依賴彙總的公式（事件設計 §4.7）。
- 內建：服務列、沒有品項的列由第一項排除（不建、不報錯）；實物列的供應方式是「自製」才建；實物列沒填供應方式 → 整張訂單確認 409 並列出是哪幾列。外購列不建。

**`$row`（格式 17）：** `set[].from: { "side": "line", "field": "$row" }` 的值是目前列的記錄 Id，只能寫到指向 `each` 模組的 `lineTrace` 欄位（擁有者的欄位，含本整合新增的）。寫入走系統鍵，所以 §4.3 的可手選追溯照系統身分驗證：不看讀取權與資料範圍，仍驗 `headerGuard`（訂單已確認，事件在轉移後執行）與 `where`（實物），再推得 `order`、`item`，`item` 再觸發品號、品名、單位的帶值。V-B3 已由審查讀程式確認成立：`EffectWriter.CreateAsync` 把 `values.Keys` 全當系統鍵，`LinePickStep` 的 `asSystem` 為真；表頭以 `ListByIdsAsync` 查資料庫，轉移在 `EventStage` 讀日誌前已 flush 進同一交易，讀得到 `confirmed`；`EventStage` 依 `SourceModuleId` 選事件，存夥伴模組就會觸發（§9.3）。

- **已有追溯的列不重建：** 效果有 `$row` 時，若目標模組已有未刪除、不在取消類的記錄以該欄位指向這一列，這一列略過、不記事實（例：補連動前生管已手動挑這一列開了工令）。正常確認時不會發生（`headerGuard` 只收已確認，草稿訂單的列挑不到），補連動時才會（§4.14）。
- 每一列一筆事實（`ItemKey` = 列 Id，現行 `each` 的做法），重送不重建。

**建出的工令：** 草稿、數量 = 訂單列數量、交期 = 訂單列交期（明細交期預設帶表頭交期，pb2 D-03）、品項與來源訂單由 `orderLine` 推得；入庫倉空白（§4.11 要求發放前補）；記錄擁有者是訂單的擁有者（事件建立的既有規則，`EffectRun.OwnerUserId`）。不扣現有庫存、不看在途（不做 MRP，§2）：訂購 10 件、倉庫已有 4 件，仍建 10 件的工令，生管自己改數量或取消（§10.4 B-14）。

**之後的行為（都是 s2e-a 既有規則）：** 工令有報工後來源明細凍結；訂單有未取消的工令時不能取消（追溯守衛）；訂單已完成時工令不能取消、刪除、改掛。`supplyType` 是品項主檔的欄位，品項改成外購不影響已建的工令。

**只開銷售、只開生產：** 整合 `Waiting`，事件不存在，訂單確認照常、不建工令；工令一律手動。生產關閉期間確認的訂單：整合 `Suspended`、事件停用，不建工令；事後補救走補連動（§4.14）或生管手動挑列。

### 4.11 完工入庫（s2e-b2，不限單一末道）

**誰宣告：** 生產新增整合 `toInventory`「完工入庫」（夥伴 `inventory`，模組 `warehouse`、`move`，`onPartnerClosed: skip`），是 s2c 原本的形狀：來源是生產自己的報工、目標是夥伴的庫存異動，和已刪除的 `stockOut` 同方向，不需要夥伴觸發事件。邊界重劃 §5 表原寫「寫在庫存」，改成寫在生產（依 s2e-b 修訂，該文件已註記）：入庫倉要掛在工令上，整合只能在擁有者的模組加欄位，庫存不能替工令加欄位（§10.5 T-28）。

**整合內容：**

- 欄位：工令 `receiptWarehouse`「入庫倉」（參照 `inventory/warehouse`，選填、列表顯示）。
- 檢查 `prod-receipt-warehouse-required`：模組 `workorder`，`groupBy: ["workorder.no"]`、`function: count`、`where`：狀態 in（已發放、生產中、暫停）且 `receiptWarehouse` isEmpty、`assert: lte 0`；訊息「生產與庫存都開著時，已發放的工令要指定入庫倉」。草稿不擋（訂單建出的工令先沒有倉）；已完工（唯讀）不擋。**一定要逐張分組**（審查 M4）：`CheckValidator` 允許 `groupBy` 為空、空就是全域一組，不分組時只要系統裡有一張舊工令沒填倉（例：先開生產、後開庫存），任何碰到工令的寫入都會 400，包括報工時 `mes-report-progress` 對工令的更新與其他工令的發放。先開生產、後開庫存時，既有已發放的工令要逐張補倉；只有補倉的那張與之後碰到它的寫入受影響。
- 事件 `prod-receipt`「報工完工入庫」：來源 `report`、`trigger: create`、`when: finalGood > 0`、`catchUp: {}`；效果 `post`（`create` `inventory/move`）：品項與入庫倉經 `via: report.workOrder` 讀工令的 `item`、`receiptWarehouse`；數量 = `report.finalGood`；種類 = `opt_in`；日期 = `report.reportDate`；單號 = `report.no`。
- 事件 `prod-receipt-reverse`「報工沖銷沖銷入庫」：來源 `report`、`trigger: create`、`when: reverses` 不為空；效果 `undo`（`reverse` `inventory/move`，`ofEvent: prod-receipt`、`ofEffect: post`、`ofRecord: report.reverses`，§4.6）。

**`set[].from.via`（格式 17）：** `{ "side": "header", "via": "<來源上的參照欄位>", "field": "<目標模組的欄位>" }`，經一層參照讀值（系統讀取，不看操作者權限，同 D-11）。只讀一層，不鏈接；`via` 目標的欄位可以是本整合新增的欄位（`workorder.receiptWarehouse`）；不得是彙總或依賴彙總的公式（事件設計 §4.7）。`via` 空白或指向的記錄已刪除時值為空，由目標欄位的必填檢查擋下（`move.item`、`move.warehouse` 都必填 → 事件失敗 409，報工不成立），不靜默略過。

**可入庫量怎麼算（不限單一末道，mg1）：** 一筆報工的入庫量就是它的 `finalGood`；`finalGood` 是生產積木包的**公式欄位**，算法是資料，核心只認「`when: finalGood > 0` 就入庫這個數量」。現行公式 `IF({opSeq} = {finalSeq}, {goodQty}, 0)` 假設每張工令都有工序、只有一道會產出成品。改成兩種完工認定，由工令自己選：

| 工令「每筆報工都算完工」 | 誰的良品數算完工（入庫） | 適用 |
|---|---|---|
| 不勾（預設） | 工序序號等於「完工工序序號」的報工 | 有製程、只有指定那一道產出成品（原「末道」；可指定任何一道，不必是最後一道） |
| 勾選 | 每一筆報工 | 沒有製程或不分工序的生產（例：烘焙、組裝線只報一次完工）、每道都直接產出成品 |

- 生產積木包改動（純套件資料，鐵則 1）：工令加 `countAllReports`「每筆報工都算完工」（布林，預設不勾）；`finalSeq` 標籤改「完工工序序號」；規則「已發放以後必填 `finalSeq`」加條件「`countAllReports` 不勾」；`finalSeq` 的唯讀規則照舊（草稿以後唯讀），`countAllReports` 同樣草稿以後唯讀（已報的工不會因改設定而改變完工量）。報工加 `countAllReports`（唯讀，`workOrder` 的鎖定帶值帶入，同 `finalSeq`）；`finalGood` 公式改 `IF({countAllReports}, {goodQty}, IF({opSeq} = {finalSeq}, {goodQty}, 0))`。工令 `completedQty` 彙總 `finalGood` 不變，所以已完工量、短交規則、訂單已完工量都跟著同一個定義走。
- **公式引擎擴充：布林欄位當 `IF` 條件**（審查 M3，主控裁決採核心擴充，b2 範圍；V-B8 定案）。現況 `FormulaFieldTypes.ValueTypeOf` 只收數字、日期與結果是數字或日期的公式／彙總，布林與下拉都回 null（「欄位的型別不能用在公式」），tokenizer 也沒有字串常數，所以 `IF({countAllReports}, …)` 與下拉比字串的寫法都過不了解析。擴充內容：
  - 布林欄位的值型別是 `FormulaValueType.Boolean`，**只能**當 `IF` 的第一個參數；放在算術、比較、彙總或 `IF` 的結果位置 → 公式驗證 400（沿用「欄位的型別不能用在公式」那類訊息，指出欄位與位置）。
  - 求值：`true` 取第二個參數，`false` 或 null（未填）取第三個參數。null 視為 false。
  - 設計器公式驗證（欄位保存時的公式檢查）與套件驗證走同一個解析器；被引用的布林欄位照現行公式引用欄位的既有依賴保護（不能停用、刪除、改型別）。
  - Domain 單元測試涵蓋 true、false、null、巢狀 `IF`、錯誤位置；前端若有同一公式的即時試算或規則引擎共用案例（實作前 grep `frontend/src/domain` 與 `shared/`），同步支援並加共用案例。
  - 通用能力（鐵則 1）：任何布林欄位都能用，例：品項「含運費」決定金額公式、客服工單「保固內」決定收費。
- 不採用的備案：整數旗標（0／1）加 `IF({countAll} = 1, …)`：引擎現在就收，但使用者要在工令上填 0 或 1，體驗差；下拉欄位比字串：引擎不收，也要擴充，比布林更大。
- 不做：同一張工令有多道產出不同品項（半成品入庫）——那是多層 BOM（s4p）。
- 為什麼依報工、不依工令完工：Odoo 的製造單可以部分完工就把成品入庫（產出記錄逐筆過帳），庫存即時；工令要等全部做完才入庫，分批出貨就得先等。工令「已完工」只是生管的結案判斷，不帶任何庫存效果。

**沖銷：** 沖銷報工 R1 → 新增 R2（`reverses` = R1）→ `prod-receipt-reverse` 依 R1 的事實沖掉入庫（§4.6）；庫存已出貨不夠沖時被 `inv-no-negative-stock` 擋下（409，R2 不成立）；訂單已出貨量 ≥ 已完工量時被 `producedQty` 的下限擋（§4.4，T-S3）。

**只開生產、只開庫存、生產＋庫存：** 只開生產時整合 `Waiting`，工令沒有入庫倉欄位、報工不入庫；只開庫存時不受影響；兩者都開時報工即入庫。庫存關閉期間的報工不入庫（`skip`），事後補連動（§4.14）。關閉生產時報工唯讀，已入庫的不動。

### 4.12 服務品項與來源適用條件（s2e-b1）

**問題（s2e-a 的 B-6）：** 庫存開著時，訂單明細的已出貨量一律由出貨單計算、基準量鎖住；但出貨轉換只轉實物列（pb3 D-07、pb1 D-09），服務列與沒有品項的列永遠出不了貨，已出貨量卡在 0，§4.9 的自動轉移也永遠到不了「已出貨」。

**（2026-12-05 s3c 設計補：服務列與無品項列的已出貨量，s3c 加「發票明細 `orderLine` 的 `qty`、條件品項類型為服務」當 `deliveredQty` 的第二個來源——開了發票就算交付，訂單因此能自動完成；作廢發票時回 0；使用者 2026-11-17 裁決服務以開票或人工完成，見 [s3c 設計](2026-12-05-s3c-accounting-design.md) §7.3.3、U-05、T-IN5。）**

**做法：履約來源加適用條件。** `integrations[].traceTotals[]` 加選填的 `where`（格式 16），格式與判斷完全沿用 pb1 D-09～D-11，但作用在**目標列**（被追溯的列，例：訂單明細）上：`via` 是目標模組的參照欄位（夥伴符號），`field` 是下拉欄位。

```json
"traceTotals": [ { "target": "sales/order-line.deliveredQty", "module": "shipment-line", "trace": "shipment-line.sourceLine",
                   "sum": "shipment-line.qty", "states": ["shipped"],
                   "where": { "via": "sales/order-line.item", "field": "item/item.itemType", "in": ["goods"] } } ]
```

- **適用的意思：** 一個來源對某一列「適用」＝沒有 `where`，或這一列符合 `where`。§4.4 的「這一列沒有適用的 `Active` 來源時可人工改」在 s2e-a 只看來源列所屬整合是否 `Active`；s2e-b1 起再加上「對這一列符合 `where`」，兩者都成立才算適用。`manualTraceFields`、`TraceTotalLocked` 的判斷一起改。
- **判斷不到當不符合**（D-10）：品項空白、品項已刪除、品項類型沒有值 → 來源不適用 → 可手記。沒有品項的列本來就轉不了出貨單，手記是唯一的路，所以這是要的結果。
- **來源合計照算，不看適用：** 適用條件只決定基準量鎖不鎖，不改「值 ＝ 基準量 ＋ Σ 來源」：已經計入的出貨（例：列的品項後來從實物改成服務）照樣計入（資料模型 §3.4 原則 1「事實不歸零」）。這時那一列變成可手記，基準量 ＝ 輸入值 − 來源合計，不得小於 0（既有 `TraceTotalBelowSources`）。
- **判斷時點與身分：** 每次需要判斷時用系統讀取當下的品項類型（不存結果）；`TraceTotalSnapshot` 在算「這一列有沒有適用的 `Active` 來源」時一併判斷，同一請求快取。
- **依賴保護：** `where` 引用的 `via`、`field` 與選項加入 §4.4「來源失效時 fail closed」的依賴清單（`FieldUsedByTraceTotal`、`DeletePlanner` 的 `TraceTotalSource`）；執行期判斷用的欄位失效 → 409 `TraceTotalDependencyBroken`（不是「當不符合」：當不符合會讓鎖住的基準量突然開放，屬於放寬，fail closed）。
- **套件驗證（400）：** `via` 是 `target` 所在模組（夥伴）的參照欄位、`field` 是 `via` 目標模組的下拉欄位、`in` 至少一個且都是它的選項。夥伴欄位在調和時才看得到：解析不到 → 整合 `Blocked`（`unbound`，s2c §5.4 第 1 步）。
- **持久化：** 來源表 `Dynamic_TraceTotalSource` 加可空欄位 `WhereJson`（存解析後的欄位 Id 與選項 Id，同 pb1 轉換的 `where`）；`ItemsJson.traceTotals` 與 `UpgradeItems` 的整合項目比 `where`。**`IntegrationReconciler.SyncTraceSourcesAsync` 的 `Sig()` 要納入 `WhereJson`**（審查 M2）：現在只比 TargetField、SourceModule、Trace、Sum、StatesMode、States、StateModule，已安裝的庫存 2.1.0 升級到 2.2.0（只差 `where`）會被判「沒變」，來源列不更新，服務列在升級過的系統上仍然鎖住。
- **讀取時判斷不到（審查建議 3）：** 寫入時依賴失效回 409（見「依賴保護」）；讀取（`manualTraceFields`）不回 409，判斷不到的列一律不列入可手記（fail closed），記錄照常讀得到。

**內建：** 庫存 `fromSales` 的出貨來源加上面的 `where`。結果：

| 訂單明細 | 庫存開著時的已出貨量 |
|---|---|
| 實物、有品項 | 只由出貨單計算，不能手記（同 s2e-a） |
| 服務（例：安裝服務） | 業務或主管手記（交付了就記 1），可隨時改，不能小於出貨單已記的量 |
| 沒有品項（手打品名） | 同服務：手記 |

**與自動轉移：** 一張訂單有實物與服務各一列：實物全數出貨後，服務列已出貨量還是 0，訂單停在「已確認」；業務在服務列記 1 → 同一交易轉「已出貨」。忘了記的可以由主管短交結案。

**與 `fulfills`：** 不受影響。轉換本來就不轉服務列（轉換的 `where`），剩餘量只對實物列有意義。

**第二個用途（鐵則 3）：** 同一個 `where` 讓 s3c 的開票來源只適用某類列（例：依出貨開票的來源只適用實物列、服務列依訂單直接開票），以及採購明細的已進貨量只對實物列鎖住（§2 延後的 `receivedQty`）。

### 4.13 列層級事實鎖例外（s2e-b2）

**問題：** §4.10 讓訂單確認後有事件事實（每個建出工令的列一筆，事實掛在訂單表頭）。事實鎖（事件設計 §4.7）讓整張訂單只能改狀態：`UpdateRecordHandler` 對已記帳記錄「請求帶了明細就 409」。生產開著、庫存沒開（或服務列）時，業務就再也記不了已出貨量。

**例外：** 已記帳的表頭，請求可以帶明細，但只能是「對既有列的履約欄位人工輸入」：

1. 表頭的值只能有狀態欄位（現行規則不變）。
2. 每一筆明細列輸入都要有 Id（既有列）、不刪除；列裡除了履約欄位以外，其他欄位必須沒送或與保存值相同（同位數比較）。新增列、刪除列、改其他欄位 → 照舊 409（`EventFactLock.EditMessage`「這筆記錄已經產生連動記錄（已記帳），只能變更狀態；要更正請走轉移狀態與沖銷」）。
3. 通過後，履約欄位的輸入照 §4.4「人工輸入的寫入路徑」記進 `TraceTotalInputs`；能不能手記（`TraceTotalNotManual`、`TraceTotalLocked`、`TraceTotalBelowSources`）、上下限都由 `TraceTotalStage` 照舊判斷。欄位值本身不變（唯讀），基準量寫在旁表，`FactBackstopStage` 已豁免履約欄位（§4.4），所以後盾不必改。
4. 表頭在唯讀狀態（`completed`）或被規則整單唯讀時，既有守衛先擋（`WorkflowLockedDetails`／`RecordReadOnly`），例外不適用。

- `manualTraceFields` 對已記帳的表頭照常計算（不因事實鎖而清空）。
- **前端：** 記錄回應的 `frozenByEffects` 為真時，表單唯讀，只開放 `manualTraceFields` 列出的格子；存檔只送有改的列與欄位（`details` 裡每列 `{ id, rowVersion, values: { deliveredQty } }`，現行明細寫入對沒送的列不動）。
- **只放寬這一項：** 不放寬表頭欄位、不放寬其他明細欄位；事實鎖保護的「已建工令的訂單數量、品項不能悄悄改」不變（使用者裁決 4：確認後改明細走 s2f 訂單變更單）。
- **改狀態才變必填的表頭欄位（實作時發現；使用者 2026-12-03 裁決，照推薦，§10.1 第 10 項）：** 已建工令的訂單取消時要填「取消原因」，事實鎖卻擋下狀態以外的表頭欄位，訂單永遠取消不了。例外：已記帳記錄改狀態時，放行「保存值為空、且因這次改狀態才變必填」的表頭欄位；已有值的欄位一律照擋（不能藉改狀態覆寫）。
  - 判斷只用「保存值＋新狀態」投影（`EventFactLock.RequiredByStatusChange`）：以保存值換上新狀態求規則的必填集合，減去保存值本身的必填集合，再只留保存值為空的欄位。請求裡其他欄位的值不參與，所以放行範圍只由狀態決定；例：「取消原因選『其他』後說明才必填」這種靠另一個表頭欄位的規則，在已記帳的記錄上不會開放「說明」。
  - 後端前檢（`UpdateRecordHandler`）、值處理（`RecordValueProcessor` 的 `frozenWritable`）、後防線（`FactBackstopStage`）與前端表單（`DynamicForm` 的 `requiredByStatus`）用同一份判斷；前端以保存值（含伺服器算好的公式值）投影，不用即時值，含計算欄位條件的規則也照算。
  - 欄位權限、規則唯讀照舊檢查；放行的欄位仍要通過一般驗證。

### 4.14 補連動（s2e-b2）

`skip` 的整合在夥伴關閉期間不連動、事後不自動回補（s2c §5.3）。補連動是逐筆、人工觸發的補救，讓漏掉的連動回到原鏈（使用者裁決，原第 33 項）。

**宣告：** 整合事件加 `catchUp: { "states"?: [<來源模組狀態>] }`（格式 17）。有這個鍵才可補。`states` 只在來源模組有狀態機時收；省略時：`transition` 觸發的事件預設為 `[trigger.to]`，其他觸發不限狀態。內建：`prod-order-to-workorder` 宣告 `states: ["confirmed"]`（已出貨的訂單不必再建工令，而且 `headerGuard` 只收已確認）；`prod-receipt` 宣告 `{}`。

- **套件驗證（400）：** 只能在整合事件；效果必須全是 `create`（`reverse` 類事件不補）；`states` 是來源模組的狀態、不是取消類。

**入口：**

- `POST /api/v3/dynamic/records/{id}/catch-up`，body `{ "event": "<事件代號>" }`，交易請求、要 Idempotency-Key（同其他寫入）。
- 記錄的單筆讀取回應加 `catchUp: [{ event, name }]`：這筆記錄目前可補、而且呼叫者有權補的事件（依下方前提與授權算），前端據此在記錄頁顯示「補連動：{事件名稱}」按鈕，按下先確認「會依目前的資料補建連動記錄，之後與一般連動相同」。
- `GET /api/v3/dynamic/apps/{key}/integrations/{code}/catch-up-candidates?event=&after=&size=`：列出可補的來源記錄（`{ items: [{ id, title }], hasMore, next }`，`next` 是下一頁的 `after`，`size` 預設 20、上限 50），只列呼叫者有權補、可讀的記錄。這次只做 API（MCP 與維運用），不做畫面；手冊寫用法。**不回 `total`**（審查建議 6）：前提要逐筆判斷，算總數得掃完所有來源記錄；改成依 Id 順序逐筆判斷、湊滿一頁就停，單次請求最多掃 500 筆來源記錄，掃到上限仍未湊滿時回已找到的部分與 `hasMore: true`，`next` 是最後掃到的 Id（下一頁從它之後接續，所以用 `after` 游標、不用頁碼）。
- **寫入請求：** 補連動的請求實作 `IRecordWriteRequest`（審查建議 6），`RecordEffectsBehavior` 的各階段（守衛、事件連鎖、履約、自動轉移、檢查）才會跑；不另寫一條繞過管線的路徑。

**前提（全部成立才補，不成立 409 `CatchUpNotAllowed`「這筆記錄目前不能補連動：{0}」，{0} 是下列原因鍵之一）：**

- (a) 整合目前推導為 `Active`（`CatchUpReasonInactive`「整合沒有運作」）。
- (b) 補了會真的建出東西（`CatchUpReasonDone`「已經連動過」）：沒有 `each` 時，該事件對這筆記錄、這個效果沒有事實；有 `each` 時，依目前的列與 `eachWhere`、扣掉已有事實的列與已有追溯的列（§4.10 `$row`）之後，至少剩一列會建立（審查 M5）。只看「至少一列沒有事實」不夠：被 `eachWhere` 排除的列（服務、外購、無品項）與已有追溯而略過的列都沒有事實，正常確認過的訂單（自製 A＋外購 B＋服務 S）會永遠「可補」，POST 成功卻什麼都沒做。判斷與執行共用同一個函式（算出「這次會建立的列」），記錄回應的 `catchUp`、候選 API、POST 都呼叫它；`eachWhere` 的 `onEmpty: fail` 判斷不到時，前提判斷不報錯、把該列算成「會建立」（POST 時照常 409 `EventEachValueMissing`，讓使用者看到要補什麼）。
- (c) 記錄狀態在 `catchUp.states` 內、不在取消類（`CatchUpReasonState`「目前的狀態不適用」）。
- (d) 沒有未刪除記錄以同一整合任一 `reverse` 效果的 `ofRecord` 欄位指向它（`CatchUpReasonReversed`「已被沖銷」）：已沖銷的報工不補，兩邊都沒有入庫，一致。
- (e) 事件 `when` 對目前值成立（`CatchUpReasonWhen`「不符合連動條件」）。
- 事件不存在、沒有 `catchUp`、不是整合事件 → 404。

**執行：** 照一般事件的效果執行（同一個 `EffectApplier`，深度從 1 起算），有 `each` 時照目前的列與 `eachWhere` 跑，已有事實的列略過（現行冪等）、已有追溯的列略過（§4.10 `$row`）；之後的寫入管線照常（守衛、事件連鎖、履約、自動轉移、檢查）。重送得到同一結果（事實唯一索引）。

**授權：** 呼叫者要有「觸發這個事件的那個操作」的權限，而且來源記錄在資料範圍內：`transition` 觸發 → 能執行那條轉移（`TransitionAccess` 的群組規則與模組 Edit）；`create` 觸發 → 來源模組的 Add。效果照常以系統身分寫入。不符 403。內建：補建工令要能確認訂單（銷售業務、銷售主管）；補入庫要能新增報工（現場、生管）。

**追溯：** 事實照常寫入，`OperationId` 是補連動請求的操作識別；來源記錄的歷程加一筆註記列（`RecordHistoryOperation` 新增 `Note`）：`FieldId` 空、`Cause = catchUp`、`OperationId` 同事實、`NewValue` 是事件代號、`ChangedUserId` 是操作者、`TriggerRecordId` 空。歷程 API 的 `operation` 多一個值 `note`；註記列沒有欄位，不套欄位可見性：能讀這筆記錄的人就看得到，內容只有事件名稱、操作者與時間（前端顯示「補連動：訂單確認建工令」）。

**之後：** 補出來的連動與一般連動完全相同：補建的工令照常取消（受追溯守衛）；補入的完工入庫依原報工沖銷（`ofRecord`），入口守衛也查得到事實。

**不做「補連動並沖抵盤點調整」**（原設計的 `catchUp.offset`；使用者裁決 2026-12-02，§10.1 第 9 項）：它處理「庫存關閉期間的完工，重開後有人先用盤點調整入了庫」。理由：兩步就能做到同樣結果，而且發生頻率低（要先關閉庫存、期間有完工、重開後又有人先用盤點調整補庫存）。兩步的順序：先對報工補連動（庫存暫時多一份），再由庫存主管取消那張調整單（扣回）；反過來先取消調整單，若成品已出貨就會被負庫存擋下。順序寫進手冊。

### 4.15 整合卸除（s2e-b2）

**問題：** 夥伴觸發事件（§4.10）掛在夥伴的模組上，整合欄位與來源列也指向夥伴。刪除夥伴積木包（例：銷售，必須先關閉、沒有記錄）時，`DeletePlanner` 看到外部引用就擋。

**現況（V-B6 定案，審查讀程式）：是擋，不是漏。** `DeletePlanner.ModuleBlockersAsync` 掃所有不在刪除集合裡的模組：參照到被刪模組的欄位（生產的 `workorder.order`、`workorder.orderLine`，庫存的 `shipment.fromOrder`、`sourceLine`）產生 `ReferenceField` 阻擋；庫存的整合轉換 `inv-order-to-shipment` 產生 `Conversion` 阻擋；b2 的夥伴觸發事件會產生 `Event` 阻擋；`ExemptFieldIds` 只豁免共用主檔的貢獻欄位。所以**今天只要生產或庫存的 `fromSales` 已安裝，銷售就刪不掉**。本節與 T-S24 是新工作，同時適用已上線的庫存 `fromSales`，不只 b2 新增的項目。

**規則：** `DeleteApp` 刪除積木包 X 時，對**別的積木包**宣告、`with` 含 X 的每個已安裝整合，在同一交易做卸除判斷：

- **沒有歷史資料**（這個整合新增的欄位在任何記錄（含軟刪除）都沒有值、它的事件沒有任何事實）**而且沒有使用者建的引用**（下一點）→ 同一交易卸除：刪掉它建立的欄位、事件、檢查、轉換、來源列（`Dynamic_TraceTotalSource`，連同 §4.4「來源列的增刪」的重算與 §4.9 的自動轉移評估），`Installed = 否`、`ItemsJson` 清空、`IntegrationsJson` 保留宣告，狀態回 `Waiting`。之後 X 再開，調和重新安裝。`DeletePlanner` 把這些項目當成「一起刪除的集合」（同 `alsoDeleting`），不再列成 `ReferenceField`、`Conversion`、`Event` 阻擋。
- **整合欄位的其他引用（審查 M6、複審 R4）：** 卸除要刪的整合欄位（例：`workorder.order`、`orderLine`）可能已被使用者在擁有者端用來建檢視欄、篩選、報表、儀表板、規則、列印範本、任務規則。做法：
  - **卸除集合：** 每個要卸除的整合先組出完整的項目集合：欄位 Id、事件、檢查、轉換、來源列的識別（取自 `ItemsJson`）。
  - **規劃：** `DeletePlanner` 新增「卸除集合」輸入（現在的 `alsoDeleting` 只是模組 key 集合，傳不進欄位層）。對集合內的欄位**只豁免兩件事**：啟用狀態（`FieldBlockersAsync` 現在無條件把啟用欄位列成 `FieldActive`）與集合內項目之間的引用（例：`orderLine` 的 `derive` 引用 `order`、整合自己的檢查引用整合欄位）。集合外的引用照常阻擋：標題欄設定、使用者的規則、檢視、篩選、報表、儀表板、列印範本、任務規則，沿用既有阻擋種類，整個刪除 409。
  - **預檢與執行同一份規劃：** 刪除預檢（預覽）與 `DeleteApp` 執行呼叫同一個規劃函式、同一份卸除集合；執行時在交易內重算一次，結果有阻擋就 409。不先停用欄位再規劃（那樣預檢看到的和執行不同，也會掩蓋原本的阻擋）。
  - 不這樣做時，會留下懸空引用，或到 `FieldPurge` 才失敗（500 或含糊的 409）；若改成「忽略該模組全部阻擋」，又會漏掉使用者引用。
- **有歷史資料** → 整個刪除 409，阻擋種類 `IntegrationHistory`「「{0}」的整合「{1}」已有資料（{2}），不能刪除；只能關閉」（{0} 是宣告整合的積木包，{2} 用 `IntegrationHistoryField`「欄位「{名稱}」有 {N} 筆值」、`IntegrationHistoryEvent`「自動動作「{名稱}」有 {N} 筆連動紀錄」以 `ListSeparator` 串接）。刪除確認對話框列出同樣內容。
- 已確認現況：`DeleteApp` 要求被刪的積木包已關閉、沒有未軟刪除的記錄；本規則只多處理「別人掛在它身上的整合」。實作時先寫失敗測試把現況（擋下）固定，再改成卸除。
- 擁有者自己被刪除時，它的整合照現行規則一起刪（#179）；另外把它的**夥伴觸發事件**（來源掛在夥伴模組上）一起刪，不擋。

**不做獨立的卸除端點**（原設計的 `DELETE .../integrations/{code}`）：s2c §5.7「移除整合不另做，先用停用」照舊；成對整合不做之後，卸除只在刪除夥伴時需要（§10.5 T-39）。

## 5. 核心、格式與套件的改動

### 5.1 格式 14 → 15（s2e-a）→ 16（s2e-b1）→ 17（s2e-b2）

s2e-a 把 `CurrentFormatVersion` 從 14 提高到 **15**；s2e-b1 提高到 **16**、s2e-b2 提高到 **17**（不拆段時 s2e-b 只到 16，§10.5 T-41）。新鍵出現在較舊格式的檔案裡一律整份拒絕（fail closed）；`AppJson.StrictOptions` 本來就拒絕未知成員。下表的每個新鍵都要同步寫進格式定義檔 `backend/apps/app.schema.json`（`.claude/rules/app-packages.md`），含型別、列舉值與「格式 15 起」的說明。

| 位置 | 新鍵 | 用途 | 版本 |
|---|---|---|---|
| `workflows[].states[]` | `locksDownstream: true` | 上游唯讀守衛的鎖定狀態（§4.7） | 15 |
| 參照欄位 `config`（`relation: "lineTrace"`） | `linePick: { headerGuard?, where?, pickerFields? }` | 可手選的明細追溯（§4.3）；只收在整合新增的欄位（`integrations[].fields[].config`），積木包模組自己的欄位不收（s2e-a 實作範圍，審查建議 8 回寫） | 15 |
| 參照欄位 `config`（有 `linePick`） | `derive: [{ from, to }]` | 由追溯列推得並鎖住（§4.3）；收的位置同 `linePick` | 15 |
| 欄位 `config` | `traceTotal: { manual?, max?, min?, accepts[] }` | 履約欄位（§4.4） | 15 |
| `integrations[]` | `traceTotals[]: { target, module, trace, sum, states? }` | 整合宣告履約來源（§4.4） | 15 |
| `conversions[].lines`、`integrations[].conversions[].lines` | `fulfills` | 剩餘量扣基準量與其他來源（§4.5） | 15 |
| 整合欄位 `config` | 允許的鍵加 `linePick`、`derive`（`AppPackageValidator.V5` 的白名單） | 整合新增可手選的 `lineTrace` | 15 |
| 整合欄位 `config` | 允許的鍵再加 `refGuard`（[庫存強化](2026-12-03-inventory-enhancement-design.md) C-21） | 整合新增的參照欄位限目標狀態 | 20 |

**s2e-b 的鍵（2026-12-02 定案）：** 拆成兩段時 s2e-b1 用 16、s2e-b2 用 17；不拆時全部是 16（§10.5 T-41）。每個鍵都寫進 `app.schema.json`（型別、列舉值、「格式 16／17 起」的說明），舊格式帶新鍵整份拒絕。

| 位置 | 新鍵 | 用途 | 版本 |
|---|---|---|---|
| `workflows[].transitions[]` | `auto: { lines, match, field, op, compareTo: { field } \| { value } }` | 依履約量自動轉移（§4.9） | 16（b1） |
| `integrations[].traceTotals[]` | `where: { via?, field, in[] }` | 來源適用條件（§4.12） | 16（b1） |
| `integrations[].events[].source`（與 `trigger`、`when`、`set`、`eachWhere` 的引用） | 可寫夥伴符號 `<id>/<模組>` | 夥伴觸發事件（§4.10）；沒有新鍵名，但舊讀取器會把它當錯誤符號，所以一樣以版本擋 | 17（b2） |
| `effects[]`（`create` 且有 `each`） | `eachWhere: [{ via?, field, in[], onEmpty? }]` | 逐列篩選，可 fail closed（§4.10） | 17（b2） |
| `effects[].set[].from` | `field: "$row"` | 目前列的 Id（§4.10） | 17（b2） |
| `effects[].set[].from` | `via` | 經一層參照讀值（§4.11） | 17（b2） |
| `effects[]`（`reverse`） | `ofRecord` | 依沖銷對象查事實（§4.6） | 17（b2） |
| `integrations[].events[]` | `catchUp: { states? }` | 補連動（§4.14） | 17（b2） |

布林欄位當 `IF` 條件（§4.11）沒有新鍵：舊版引擎解析這種公式本來就 400，等於 fail closed；生產 2.4.0 照樣宣告格式 17。原本的 `pair`、`overrides`、`fillFrom`、`traceSlots`、`traceSlot`、`cancelled`（已由 pb1 用掉）、`catchUp.offset` 不再出現。`UpgradeItems`：轉移項目比 `auto`；事件項目比 `eachWhere`、`$row`、`via`、`ofRecord`、`catchUp`；整合項目比 `traceTotals[].where`（覆蓋率測試會擋沒比的屬性）。`AppExporter` 原樣輸出。

**升級與匯出：** `UpgradeItems` 的狀態項目比 `locksDownstream`、欄位項目比 `linePick`、`derive`、`traceTotal`、整合項目比 `traceTotals`、轉換項目比 `fulfills`（覆蓋率測試會擋沒比的屬性）。`AppExporter` 照原樣輸出這些鍵（整合建立的欄位與來源照 pb1 TD-06 以整合宣告匯出）。

### 5.2 s2e-b 的整合擴充（總表）

原設計（`git show f98dee72` 的 §5.2、§5.3）的成對整合、整合收轉換（pb1 已做）、覆蓋、`fillFrom`、`catchUp.offset` 都不做；依新邊界重判後留下的能力與規格位置：

| 能力 | 規格 | 段 | 內建用途 | 第二個用途（鐵則 3） |
|---|---|---|---|---|
| 自動轉移 `auto` | §4.9 | b1 | 銷售訂單 `confirmed ⇄ shipped` | 採購單依已進貨量轉「已到貨」（s3c 的 `receivedQty`）；s3c 發票依已收款量轉「已收款」 |
| 來源適用條件 `traceTotals[].where` | §4.12 | b1 | 服務與無品項列可手記已出貨量 | s3c 開票來源只適用某類列；採購明細已進貨量只鎖實物列 |
| 夥伴觸發事件 | §4.10 | b2 | 訂單確認建工令 | 階段 5 客服工單：工單結案（客服）時在庫存建領料（庫存宣告、來源是夥伴的工單）；合約到期（合約）時建續約報價 |
| `eachWhere`（含 `onEmpty: fail`）、`$row` | §4.10 | b2 | 只對自製品列建工令 | 採購：請購單核准時對「外購」列建採購單草稿（藍圖已排的請購併入採購）；`$row` 同理寫採購明細的來源請購列 |
| `set[].from.via` | §4.11 | b2 | 完工入庫讀工令的品項與入庫倉 | 客服工單用料扣庫存讀工單的倉庫；設備保養更換零件扣庫存讀設備所在倉 |
| `ofRecord` | §4.6 | b2 | 報工沖銷沖銷入庫 | 任何分錄型來源（保養更換零件、領料單）的沖銷要撤回它觸發的庫存異動 |
| 補連動 `catchUp` | §4.14 | b2 | 補建工令、補完工入庫 | 所有 `skip` 整合事件（例：客服用料扣庫存） |
| 整合卸除（刪除夥伴時） | §4.15 | b2 | 刪除銷售時卸除生產、庫存的 `fromSales` | 所有整合（例：刪除庫存時卸除生產的 `toInventory`） |
| 布林欄位當 `IF` 條件 | §4.11 | b2 | 工令「每筆報工都算完工」決定 `finalGood` | 客服工單「保固內」決定收費金額；品項「含運費」決定報價金額公式 |

第二個用途都在之後的段落（s3c、階段 5 的客服工單、請購），目前停在設計上，同 s2e-a 的 B-7（§10.2，分流判「不必問」）的處理方式；檢查結果見 §8.7。

**宣稱的第二個用途有兩個形狀限制（審查建議 8，s3c 開工時回頭驗；追蹤票由主控開）：**

1. 自動轉移驗證第 2 條規定「一個狀態只能出現在一個自動轉移」。採購若要「已確認 ⇄ 部分到貨 ⇄ 已到貨」這種鏈（部分到貨同時是兩個自動轉移的端點）就做不到；目前只能宣告「已確認 ⇄ 已到貨」一對。要支援鏈，得放寬第 2 條並定義鏈上的評估順序。**（2026-12-05 s3c 設計結論：不放寬，發票的「已結清 ⇄ 已開立」是兩條方向相反、來源狀態不同的規則，不衝突；見 [s3c 設計](2026-12-05-s3c-accounting-design.md) §10.5、#207。）**
2. `auto` 要求 `lines`（條件看明細的履約欄位）。發票「已收款」通常是表頭金額（已收金額 ≥ 發票金額），不是明細的履約欄位，現在的格式宣告不出來；要支援得加表頭條件的形狀。**（2026-12-05 s3c 設計結論：放寬——`auto` 的 `lines` 改選填，沒有 `lines` 時比對表頭欄位（核心 K-05，s3c3 實作）；#207 在該段合併後關票；見 [s3c 設計](2026-12-05-s3c-accounting-design.md) §10.5。）**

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
| `TraceUpstreamHidden` | — | 另有 {0} 筆你無權檢視的上游單據（#554 移除） |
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

{0} 模組名稱、{1} 單據標題、{2} 目前狀態名稱。模組名稱一定輸出（操作者已通過模組 Read 才會列出）；標題與狀態都看不到時只輸出模組名稱。超過 20 筆時最後接 `TraceListMore`，不可讀的另接 `TraceDownstreamHidden`／`TraceUpstreamHidden`（後者 #554 移除），片段之間用既有的 `ListSeparator`（內容相同，不另加鍵；審查建議 9 回寫）。

`DeleteBlockerKind` 新增 `TraceTotalSource`（欄位或模組被履約來源引用）、`LineTraceDerive`（欄位被 `derive` 引用）；前端刪除阻擋清單補兩種的顯示文字（`shared/i18n/<code>/ui.json`）。

### 5.6 共用檔與程式落點（給實作者）

- Domain：`WorkflowState` 加 `LocksDownstream`；`FieldConfig` 加 `LinePick`、`Derive`、`TraceTotal`（含 JSON 讀寫與相等比較）；`ConversionLines` 加 `FulfillsFieldId`；新實體 `TraceTotalSource`、`TraceTotalBaseline` 與 repository 介面。
- Persistence：`DbContext` 加兩個 `DbSet` 與設定（SQLite、PostgreSQL 共用）；repository 實作；migration `TraceTotals`；新 repository 的測試加進 PostgreSQL 雙跑集（`Category=Postgres`）。
- Application：`FieldService/Data/FieldRules.cs`（`linePick` 例外、`derive`、`traceTotal` 驗證）；`References/ReferenceValidator.cs`（可手選 `lineTrace` 的合法鍵）；新的推得步驟（放在記錄寫入流程、`ReferenceFill` 之前）；新查詢 `GetLineOptions`（`RecordService/Queries/`）；新寫入階段 `TraceGuardStage`（Order 7）、`TraceTotalStage`（Order 9），DI 註冊在 `DependencyInjection.cs` 寫入階段那一段；請求範圍服務 `TraceTotalInputs`、`TraceTotalSnapshot`（scoped 註冊，§4.4「人工輸入的寫入路徑」）；`RecordService/RecordValueProcessor.cs`、`DetailWriter.cs`（履約欄位輸入攔截）；`ConversionService/ConversionValidator`（`fulfills` 保存語意，D-F3）；`AppService/Commands/CloseReopenApp.cs` 的 `ReopenAppHandler`（重開整批重算）；`FactBackstopStage`、`ApprovalBackstopStage` 豁免履約欄位；`ConversionService/ConversionLedger.cs`、`ConversionQuantityStage.cs`、`GetRecordConversions`（`fulfills`）；`WorkflowService/WorkflowSaveValidator.cs`、`DeleteWorkflowHandler`（旗標與依賴保護）；`FieldService` 的停用、修改 handler；`DeleteService/DeletePlanner.cs`；`AppService/`（`AppPackageData.cs` 格式 15、`AppPackageValidator`、`Integrations/IntegrationReconciler.cs` 與 `IntegrationModels.cs`（`ItemsJson.traceTotals`、來源列增刪時的整批重算、`fulfills` 調和與 `itemConflict`）、`AppExporter.cs`、`Upgrade/UpgradeItems.cs`、`AppFlowInstaller`、積木包與模組、欄位刪除流程（刪來源列與基準量，§4.4））；記錄回應 `DynamicRecordResponse` 的明細列加 `ManualTraceFields`；`Common/MessageText.cs`。
- WebAPI：`GET /api/v3/dynamic/fields/{fieldId}/line-options` 只轉接。
- 前端：可手選 `lineTrace` 的挑選元件（下拉搜尋，顯示 label 與 `pickerFields`，空狀態寫「沒有可選的明細列：只列已確認訂單的實物明細」）；`derive` 目標欄位的唯讀顯示與提示；明細表格依 `manualTraceFields` 開放格子；`presentation/dynamic/workflow/WorkflowTab.vue` 加「鎖定下游」欄（未勾唯讀或勾了取消類時停用並顯示原因）；刪除阻擋的兩種新類別；四語 `shared/i18n/<code>/ui.json`。
- 前端另有：轉換編輯對話框 `ConversionEditorDialog` 把 `fulfills` 顯示為唯讀（D-F3）。
- 套件：`backend/apps/sales.app.json`、`production.app.json`、`inventory.app.json`（§5.3）；格式定義檔 `backend/apps/app.schema.json`（§5.1 的新鍵）；套件內建目錄自檢若檢查整合代號或來源對帳，補 `traceTotals` 與 `accepts` 的對帳（每個 `accepts` 指到的積木包與整合存在、每個 `traceTotals` 的 `target` 有對應的 `accepts`）。

### 5.7 套件逐檔改動（s2e-b）

**s2e-b1：**

- **銷售 `sales.app.json`（格式 16，1.4.0 → 1.5.0）：** 訂單狀態機 `confirmed → shipped` 加 `auto`（§4.9）、`groups` 維持空陣列（現況已是 `[]`）；刪除轉移 `shipped → confirmed`（pb3 D-07）；新增 `confirmed → completed`（`groups: ["manager"]`，短交結案）。其餘不改。
- **庫存 `inventory.app.json`（格式 16，2.1.0 → 2.2.0）：** 整合 `fromSales` 的 `traceTotals[0]` 加 `where`（§4.12）。
- 生產不動。

**s2e-b2：**

- **生產 `production.app.json`（格式 17，2.3.0 → 2.4.0）：**
  - 整合 `fromSales` 加事件 `prod-order-to-workorder`（§4.10 的完整宣告）。
  - 新整合 `toInventory`「完工入庫」（`with: [{ id: "inventory", modules: ["warehouse", "move"] }]`、`onPartnerClosed: "skip"`）：欄位 `workorder.receiptWarehouse`、檢查 `prod-receipt-warehouse-required`（`groupBy: ["workorder.no"]`，§4.11）、事件 `prod-receipt`、`prod-receipt-reverse`（§4.11）。
  - 工令加 `countAllReports`；`finalSeq` 改標籤「完工工序序號」，必填規則加條件；`countAllReports` 草稿以後唯讀；報工加 `countAllReports`（唯讀，`workOrder` 鎖定帶值）、`finalGood` 改公式（§4.11）。
  - 四語標籤（泰、越照慣例待校對）：入庫倉 Receiving warehouse／คลังรับเข้า／Kho nhập；每筆報工都算完工 Every report counts as completion／นับทุกการรายงานเป็นผลผลิตเสร็จ／Mọi báo cáo đều tính hoàn thành；完工工序序號 Completion operation no.／ลำดับขั้นตอนที่นับเป็นเสร็จ／STT công đoạn hoàn thành；訂單確認建工令 Create work orders on order confirmation；報工完工入庫 Receive finished goods from work reports；報工沖銷沖銷入庫 Reverse receipt when a work report is reversed。
- 銷售、庫存不動（夥伴觸發事件宣告在生產；完工入庫寫進庫存異動不需要庫存改檔）。
- **目錄自檢：** 夥伴觸發事件的來源模組在夥伴 `with[].modules`、夥伴觸發事件只有 `create` 擁有者模組；事件圖（含夥伴觸發事件）無環；自動轉移驗證第 4 條跨套件檢查（生產 `fromSales` 的觸發 `draft → confirmed` 不與 `confirmed ⇄ shipped` 衝突）。

**格式版號：** 只有上面列出的套件升版；`app.schema.json` 照 §5.1 補鍵。

### 5.8 資料模型（s2e-b）

一個 migration `FulfillmentFlow`（在 s2e-b1，SQLite 與 PostgreSQL 各一份，`scripts/db/add-migration.sh FulfillmentFlow`）：

| 異動 | 內容 |
|---|---|
| `Dynamic_RecordHistory` | 加可空欄位 `Cause`（字串，長度 32：`autoTransition`、`appReopen`、`recompute`、`catchUp`）、`OperationId`（64）、`TriggerRecordId`（long）；既有列全為空，查詢不變 |
| `RecordHistoryOperation` | 加 `Note`（排在最後；照既有的存法，不改既有值） |
| `Dynamic_TraceTotalSource` | 加可空欄位 `WhereJson`（§4.12） |
| 其他 | `auto` 在狀態機的轉移 JSON；`eachWhere`、`$row`、`via`、`ofRecord`、`catchUp` 在事件定義 JSON 與 `IntegrationsJson`、`ItemsJson`；補連動用既有事實表加歷程註記列 |

s2e-b2 不需要 migration（`Note` 與歷程三欄在 b1 已建；b2 才開始寫註記列）。不拆段時就是同一個 migration。核心程式不出現業務名詞（`NoBusinessWordsTests`）：用 auto transition、applicability（where）、partner-sourced event、each where、row、via、of record、catch-up，不用 shipped、workorder、receipt、order。

### 5.9 錯誤碼與訊息鍵（s2e-b）

進 `Common/MessageText.cs` 四語表（四語都列在下面；泰文、越南文待母語者校對），呼叫端集中在各功能的 `*Messages.cs`。套件驗證錯誤與 `EventValidator` 的設計器訊息照慣例是驗證器內的中文字串，不進表。

| 鍵 | HTTP | 繁中 | 英文 | 段 |
|---|---|---|---|---|
| `AutoTransitionManual` | 409 | 「{0}」由系統依明細的{1}自動切換，不能手動執行 | "{0}" is switched automatically from the lines' {1} and cannot be run by hand | b1 |
| `AutoTransitionApprovalPending` | 409 | {0}正在簽核，系統不能依數量改狀態；請先完成或撤回簽核 | {0} is under approval, so its status cannot follow the quantities; finish or withdraw the approval first | b1 |
| `WorkflowAutoDesignerLocked` | 400 | 自動轉移由積木包定義，不能在設計器修改 | Automatic transitions are defined by the app package and cannot be changed in the designer | b1 |
| `FieldUsedByAutoTransition` | 400 | 此欄位被自動轉移引用，不能停用、刪除或變更型別與位數 | This field is used by an automatic transition and cannot be disabled, deleted, or change type or decimals | b1 |
| `WorkflowUsedByAutoTransition` | 400 | 這個狀態流程有自動轉移，不能刪除或改動它用到的狀態 | This workflow has an automatic transition; the states it uses cannot be deleted or changed | b1 |
| `IntegrationAutoTransitionConflict` | （整合原因） | {0}與自動轉移衝突（{1}） | {0} conflicts with an automatic transition ({1}) | b1 |
| `EventEachValueMissing` | 409 | 自動動作「{0}」無法判斷 {1}：{2}沒有設定，請先補上 | Automation "{0}" cannot evaluate {1}: {2} is not set; fill it in first | b2 |
| `CatchUpNotAllowed` | 409 | 這筆記錄目前不能補連動：{0} | This record cannot be caught up now: {0} | b2 |
| `IntegrationHistory`（刪除阻擋） | 409 | 「{0}」的整合「{1}」已有資料（{2}），不能刪除；只能關閉 | Integration "{1}" of "{0}" already has data ({2}); it cannot be deleted, only closed | b2 |

`AutoTransitionManual` 由 `WorkflowEnforcer.CheckAsync` 發出，現行這個方法的錯誤是以狀態欄位為鍵的字典（400）；這一條要改成 Conflict 走錯誤碼（審查 M1，§4.9「錯誤碼」），而且在一般的 `wf.Find` 與「找不到轉移」分支之前發出，反向（`to → from`）也拿得到它（複審 R1）；其他轉移錯誤不變（400）。管線外的自動轉移失敗（重開、升級、刪除積木包、卸除時）以專用例外傳到外層，整筆 409：寫入失敗、簽核中沿用本表的鍵，寫入後檢查違規用該檢查自己的訊息（複審 R2）。一般寫入的檢查違規照舊 400（`CheckStage` 回 `ServiceResult.Invalid`）。

**主表的泰文、越南文（審查建議 7）：**

| 鍵 | 泰文 | 越南文 |
|---|---|---|
| `AutoTransitionManual` | "{0}" ระบบเปลี่ยนอัตโนมัติตาม{1}ของรายการ จึงดำเนินการเองไม่ได้ | "{0}" được hệ thống tự động chuyển theo {1} của các dòng, không thể thực hiện thủ công |
| `AutoTransitionApprovalPending` | {0} อยู่ระหว่างการอนุมัติ ระบบจึงเปลี่ยนสถานะตามปริมาณไม่ได้ กรุณาอนุมัติให้เสร็จหรือถอนการอนุมัติก่อน | {0} đang chờ phê duyệt nên hệ thống không thể đổi trạng thái theo số lượng; hãy hoàn tất hoặc rút lại phê duyệt trước |
| `WorkflowAutoDesignerLocked` | การเปลี่ยนสถานะอัตโนมัติกำหนดโดยแพ็กเกจแอป แก้ไขในตัวออกแบบไม่ได้ | Chuyển trạng thái tự động do gói ứng dụng định nghĩa, không thể sửa trong trình thiết kế |
| `FieldUsedByAutoTransition` | ฟิลด์นี้ถูกใช้โดยการเปลี่ยนสถานะอัตโนมัติ จึงปิดใช้งาน ลบ หรือเปลี่ยนชนิดและทศนิยมไม่ได้ | Trường này được dùng bởi chuyển trạng thái tự động, không thể tắt, xóa hoặc đổi kiểu và số chữ số thập phân |
| `WorkflowUsedByAutoTransition` | เวิร์กโฟลว์นี้มีการเปลี่ยนสถานะอัตโนมัติ จึงลบหรือแก้ไขสถานะที่ใช้อยู่ไม่ได้ | Quy trình trạng thái này có chuyển trạng thái tự động, không thể xóa hoặc thay đổi các trạng thái nó dùng |
| `IntegrationAutoTransitionConflict` | {0} ขัดแย้งกับการเปลี่ยนสถานะอัตโนมัติ ({1}) | {0} xung đột với chuyển trạng thái tự động ({1}) |
| `EventEachValueMissing` | การทำงานอัตโนมัติ "{0}" ประเมิน {1} ไม่ได้: ยังไม่ได้ตั้งค่า{2} กรุณากรอกก่อน | Tự động hóa "{0}" không thể đánh giá {1}: {2} chưa được thiết lập, hãy bổ sung trước |
| `CatchUpNotAllowed` | ระเบียนนี้ยังเชื่อมโยงย้อนหลังไม่ได้ในขณะนี้: {0} | Bản ghi này hiện không thể liên kết bổ sung: {0} |
| `IntegrationHistory` | การเชื่อมโยง "{1}" ของ "{0}" มีข้อมูลแล้ว ({2}) จึงลบไม่ได้ ทำได้เพียงปิด | Tích hợp "{1}" của "{0}" đã có dữ liệu ({2}), không thể xóa, chỉ có thể đóng |

用語和片段鍵一致：整合＝การเชื่อมโยง／tích hợp，自動動作＝การทำงานอัตโนมัติ／tự động hóa。

**片段鍵（四語）：**

| 鍵 | 繁中 | 英文 | 泰文 | 越南文 |
|---|---|---|---|---|
| `CatchUpReasonInactive` | 整合沒有運作 | the integration is not running | การเชื่อมโยงไม่ได้ทำงาน | tích hợp không hoạt động |
| `CatchUpReasonDone` | 已經連動過 | it has already been linked | เชื่อมโยงไปแล้ว | đã liên kết rồi |
| `CatchUpReasonState` | 目前的狀態不適用 | its current status does not qualify | สถานะปัจจุบันใช้ไม่ได้ | trạng thái hiện tại không phù hợp |
| `CatchUpReasonReversed` | 已被沖銷 | it has been reversed | ถูกกลับรายการแล้ว | đã bị đảo bút toán |
| `CatchUpReasonWhen` | 不符合連動條件 | it does not meet the automation condition | ไม่ตรงตามเงื่อนไขการเชื่อมโยง | không thỏa điều kiện liên kết |
| `IntegrationHistoryField` | 欄位「{0}」有 {1} 筆值 | field "{0}" has {1} values | ฟิลด์ "{0}" มีค่า {1} รายการ | trường "{0}" có {1} giá trị |
| `IntegrationHistoryEvent` | 自動動作「{0}」有 {1} 筆連動紀錄 | automation "{0}" has {1} link records | การทำงานอัตโนมัติ "{0}" มีบันทึกการเชื่อมโยง {1} รายการ | tự động hóa "{0}" có {1} bản ghi liên kết |
| `EventEachValueField` | {0}的「{1}」 | {0} "{1}" | "{1}" ของ{0} | "{1}" của {0} |

`DeleteBlockerKind` 新增 `AutoTransition`（b1）、`IntegrationHistory`（b2）；前端刪除阻擋清單補兩種的顯示文字。前端新字串（`shared/i18n/<code>/ui.json`，四語）：歷程「系統依數量自動轉移」「重新開啟積木包時依數量重算」「系統重算數量後自動轉移」「補連動：{0}」「另一張你無權檢視的單據」；記錄頁「補連動：{0}」按鈕與確認文字；狀態流程分頁「系統依{0}自動切換」「條件：每一列 {0} ≥ {1}」（`any` 時「至少一列」）；事件編輯器「由「{0}」的整合建立」。

### 5.10 共用檔與程式落點（s2e-b，給實作者）

**s2e-b1：**

- Domain：`WorkflowTransition` 加 `Auto`（`AutoTransitionRule`：明細模組 Id、`match`、欄位 Id、`op`、比較欄位 Id 或常數；JSON 讀寫與相等比較）；`RecordHistory` 加 `Cause`、`OperationId`、`TriggerRecordId`；`RecordHistoryOperation.Note`；`TraceTotalSource` 加 `WhereJson`。
- Persistence：migration `FulfillmentFlow`；`DbContext` 欄位設定；歷程 repository 讀寫三欄（加進 PostgreSQL 雙跑集）。
- Application：新階段 `WorkflowService/AutoTransitionStage.cs`（Order 10）與 DI；`CheckStage` 11、`TaskRecordStage` 12、`TaskRuleStage` 13；共用的 `WorkflowService/AutoTransitionExecutor.cs`（Stage 與整批重算都呼叫；授權與 `HistoryCause` 只包住單筆狀態寫入、離開即還原；寫入後的檢查評估；失敗丟 `AutoTransitionFailedException`，複審 R2）；請求範圍的歷程來由 `HistoryCause` 與 `RecordHistoryWriter` 讀它寫三欄；`WorkflowService/WorkflowEnforcer.cs`：`CheckAsync` 在一般 `wf.Find`／找不到轉移分支之前以 `auto` 定義辨識正反兩方向，沒有授權（記錄 Id＋方向）回 409、有授權只允許這一對，其他未定義轉移照舊 400（審查 M1、複審 R1）、`PermittedTransitionsAsync` 排除 `auto` 轉移；`IntegrationReconciler.EnsureInSavepointAsync`、`ReopenAppHandler`、升級與 `DeleteAppHandler` 的外層讓 `AutoTransitionFailedException` 穿過成 409，不轉成 log、警告或 `Blocked`（複審 R2）；`TraceService/TraceTotalSnapshot`（對指定列算交易後值；適用條件判斷）、`TraceTotalStage`、`TraceTotalCalculator`（`Active` 來源改「適用的 `Active` 來源」）、`manualTraceFields` 計算（判斷不到不列入）；`TraceTotalRecompute.RecomputeModulesAsync`（重算後評估自動轉移，涵蓋重開、升級、刪除積木包、卸除）；`AppService/Data/AppPackageData.cs`（格式 16）、`AppPackageValidator`（`auto` 四條、`where`）、`EventService/EventValidator.cs`（驗證第 4 條）、`Integrations/IntegrationReconciler.cs`（`where` 解析、`SyncTraceSourcesAsync` 的 `Sig()` 納入 `WhereJson`、`IntegrationAutoTransitionConflict`）、`IntegrationModels.cs`、`AppExporter.cs`、`Upgrade/UpgradeItems.cs`；`WorkflowSaveValidator`、`DeleteWorkflowHandler`、`FieldService` 停用與修改、`DeleteService/DeletePlanner.cs`（`AutoTransition`）；歷程查詢 `RecordHistoryResponse` 加 `cause`、`operationId`、`trigger`；`Common/MessageText.cs`。
- WebAPI：只轉接（沒有新端點）。
- 前端：狀態選單照伺服器的可執行清單（已排除 `auto` 轉移），不自己過濾；`presentation/dynamic/workflow/WorkflowTab.vue` 顯示自動轉移（唯讀、條件文字）；歷程分頁顯示來由與觸發單據；刪除阻擋 `AutoTransition`；四語 `ui.json`。
- 套件：`sales.app.json`、`inventory.app.json`、`app.schema.json`（格式 16 的鍵）。

**s2e-b2：**

- Domain：`EventEffect` 加 `EachWhere`（清單）、`OfRecordFieldId`；`EventFrom` 加 `ViaFieldId`、`Row`（`$row`）；`ModuleEvent` 或事件定義加 `CatchUp`（`States`）；公式：`FormulaFieldTypes.ValueTypeOf` 對布林欄位回 `FormulaValueType.Boolean`、解析器只允許它當 `IF` 的條件、求值時 null 視為 false（審查 M3，§4.11），含 Domain 測試。
- Application：`EventService/EffectApplier.cs`（`eachWhere`、`$row` 與「已有追溯的列略過」、`via`、`ofRecord`）、`EventValidator.cs`（新鍵驗證、夥伴觸發事件的限制）、`EventGraph.cs`（夥伴來源的邊）；`AppService/Integrations/IntegrationGuardStage.cs`（夥伴來源模組、`ofRecord` 查 R1）、`IntegrationReconciler.cs`（夥伴觸發事件的安裝與停用、`catchUp` 登記）；`AppExporter`（排除任何整合登記的事件）；`AppService/Data/AppPackageData.cs`（格式 17、`AppEffect`／`AppEventFrom`／`AppEvent` 新屬性）、`AppEffectsCodec`（夥伴符號的來源與 `$row`）、`AppPackageValidator`；新功能資料夾 `EventService/CatchUp/`（`CatchUpRecordRequest` 交易請求，實作 `IRecordWriteRequest`；前提判斷與執行共用的「這次會建立的列」函式；授權；候選查詢（`after` 游標、單次最多掃 500 筆））；`Upgrade/UpgradeItems.cs`（比對現況時排除任何整合登記的事件）；設計器公式驗證（布林只當 `IF` 條件）；記錄回應 `DynamicRecordResponse` 加 `CatchUp`；`RecordService/Commands/UpdateRecord/UpdateRecordHandler.cs` 與 `EventService/EventFactLock.cs`（§4.13 例外）；歷程註記列寫入；`AppService/Commands/DeleteApp.cs`、`AppDeleteInspector.cs`、`DeleteService/DeletePlanner.cs`（§4.15：新增「卸除集合」輸入（欄位 Id、事件、檢查、轉換、來源列識別），只對集合豁免 `FieldActive` 與集合內引用，集合外引用照常阻擋；預檢與執行同一個規劃函式；`IntegrationHistory`，複審 R4）；`Common/MessageText.cs`。
- WebAPI：`POST /api/v3/dynamic/records/{id}/catch-up`、`GET /api/v3/dynamic/apps/{key}/integrations/{code}/catch-up-candidates` 只轉接。
- 前端：記錄頁的補連動按鈕與確認對話框；已記帳記錄的履約格子（只開 `manualTraceFields`、只送改過的列）；事件編輯器保留新鍵並顯示「由「{0}」的整合建立」；歷程註記列；刪除阻擋 `IntegrationHistory`；四語 `ui.json`。
- 套件：`production.app.json`、`app.schema.json`（格式 17 的鍵）。

## 6. 權限與 fail closed

- **整合不替任何群組授權**（s2c §7 不變）。系統身分只用在推得（`derive`）與履約寫回。
- **挑選與寫入可手選的追溯：** 欄位所在模組 Add 或 Edit、欄位可編輯、追溯列表頭模組 Read、明細模組授權、表頭在資料範圍內、表頭與明細的標題可見；前兩項不符 403（挑選端點），後四項不符的列不列出、寫入 400（§4.3）。整合不是 `Active` 時挑選端點 404。生管要挑訂單明細，要對應銷售的 `viewer`（銷售查詢，含看價，pb3 TD-04），Demo 的生管帳號要加進去（§7）。
- **履約量變動的權限就是操作本身的權限：** 誰能過帳出貨單，誰就能讓 `deliveredQty` 變動；誰能新增報工，誰就能讓 `producedQty` 變動。觸發者不需要也不取得銷售的權限。
- **基準量的人工修改：** 訂單模組的 Edit 加上該欄位可編輯（一般欄位權限），不另設權限。
- **重開已完成的訂單：** 只有銷售主管（`manager`）。
- **守衛判斷不看權限、訊息依權限過濾**（§4.7）；上下限訊息同（§4.4）。
- **fail closed 清單：** 讀不到權限輸入當沒權限；`where`、`headerGuard` 判斷不到（含引用的欄位停用）當不符合；`derive` 的 `from` 讀不到時寫入 400；`accepts` 不符、`fulfills` 指向的夥伴欄位不合格時整合 `Blocked`；履約依賴失效時擋下會重算到它的寫入；旗標保護在變更狀態機時即時查，不存推得資料。

**可寫死的完整性守衛（列給使用者看過，鐵則 2）：** 有下游時不能取消或刪除上游、鎖定狀態擋下游；履約欄位的上下限比較（上限值本身來自訂購量與轉換的允許超轉比例，都是資料）；`min` 越界才擋；`lineTrace`、`linePick`、`derive`、`traceTotal`、`fulfills` 只能由積木包宣告（`linePick` 的 `headerGuard`、`where` 是業務政策，s2e-a 不開放設計器修改，待使用者確認，§10.2 B-8）；被引用的欄位與狀態不能停用、刪除；挑選清單每頁最多 50 筆（沿用既有上限）；訊息最多列 20 筆。

**s2e-b 的權限與 fail closed：**

- **自動轉移：** 不屬於任何群組；在 `WorkflowEnforcer.CheckAsync`（一般轉移查找之前）辨識兩個方向，手動與系統身分的寫入（含系統管理員、直接 API、MCP、事件 `update` 效果、外掛）一律 409，只放行自動轉移執行器對「指定記錄＋方向」的授權，授權只包住那一筆寫入、離開即還原；匯入只新增、受起始狀態限制，不是改狀態的入口；管線外的自動轉移失敗整筆 409 回滾，不降成警告；可執行清單不列它；觸發者不需要也不取得訂單的轉移權限或 Read；狀態寫入以系統身分進行。簽核中的表頭要改狀態 → 409，不繞過簽核。
- **短交結案** `confirmed → completed`：只有銷售主管。
- **夥伴觸發事件、完工入庫：** 以系統身分寫入（s2c §7），觸發權限就是確認訂單、新增報工本身的權限；整合不替任何群組授權。建出的工令擁有者是訂單擁有者；生管要看得到、改得動這些工令，生產的權限範圍要是「全部」（內建生管群組本來就是，Demo 照舊；客戶若把生管設成「只看自己的」，看不到業務確認出的工令，寫進手冊）。夥伴觸發事件的 `set[].from` 以系統讀取夥伴欄位，不受夥伴的欄位權限（例：`pricing`）約束；啟用整合就是同意，開啟預覽與手冊寫明（§4.10）。
- **補連動：** 呼叫者要有觸發操作的權限且記錄在資料範圍內，不符 403；效果系統身分寫入。
- **已記帳表頭的履約輸入：** 照一般欄位權限（訂單 Edit、欄位可編輯）。
- **fail closed 清單（s2e-b 新增）：** `eachWhere` 的 `onEmpty: fail` 判斷不到 → 事件失敗、觸發操作 409；`via` 讀不到 → 值為空、由目標必填擋下；夥伴觸發事件的整合 `Blocked` → 夥伴的觸發操作 409；`ofRecord` 指向的原記錄已連動而整合沒運作 → 409；來源適用條件引用的欄位失效 → 寫入 409（不當成「不適用」而放寬手記），讀取時該列不列入可手記；整合欄位有使用者建的引用 → 夥伴不能刪除；自動轉移寫入失敗 → 整筆 409；有歷史資料的整合 → 夥伴不能刪除。
- **可寫死的完整性守衛（s2e-b 新增，列給使用者看過）：** 自動轉移的四條驗證與依賴保護；自動轉移手動執行一律 409；已記帳表頭只放寬履約欄位的人工輸入；補連動的前提 (a)～(e)；夥伴觸發事件只能 `create` 擁有者的模組；有歷史資料或使用者引用的整合擋刪除夥伴；`eachWhere` 失敗訊息最多列 20 列；補連動候選單次最多掃 500 筆；布林欄位在公式裡只能當 `IF` 條件。業務政策（哪個轉移自動、條件、哪些品項建工令、哪些列可手記、入庫倉、完工認定）都在套件資料裡。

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

### 7.1 s2e-b 的使用者看得到的變化、Demo、手冊

**s2e-b1 合併後：** 訂單不能再手動改「已出貨」，全數出完（含手記）時自動變成「已出貨」，取消出貨單不足量時自動退回「已確認」；銷售主管多一個「短交結案」（已確認 → 已完成）；「已出貨 → 已確認」的手動退回拿掉；庫存開著時，服務列與沒有品項的列可以手記已出貨量；歷程看得到「系統依數量自動轉移」與觸發的出貨單；設計器狀態流程分頁顯示自動轉移（唯讀）。

**s2e-b2 合併後：** 生產開著時，訂單確認對自製品列自動建草稿工令；**只有建出工令的訂單才會鎖**（之後只能改狀態與可手記的已出貨量），沒有自製品列、沒建出工令的訂單照舊可改（使用者裁決 2026-12-02，§10.1 第 8 項）；品項是實物卻沒填供應方式時確認被擋；工令多「入庫倉」「每筆報工都算完工」，「末道工序序號」改名「完工工序序號」；庫存開著時報工即入庫、沖銷報工即沖回入庫；記錄頁可能出現「補連動」按鈕；刪除積木包時多一種「整合已有資料」的阻擋。

**Demo（改種子前先 grep 既有斷言，`.claude/rules/backend.md`）：**

- **s2e-b1：每張已出貨、已完成的訂單都有實際履約來源**（原第 64 項，s2e-a §7「已知差異」）。
  - `OrderScenario`：拿掉手動 `SetStatus("shipped")`。已出貨、已完成的訂單逐列補履約：連到共用主檔實物品項的列（`InMaster` 的 BS-02、BR-09、RM-003）由庫存轉出貨單並過帳（倉管 `keeper01`，出貨日期排在確認之後）；手打品名、沒有品項的列由業務手記已出貨量 = 數量（§4.12）。全部足量後自動轉「已出貨」；已完成的再由主管執行 `shipped → completed`，排在它所有下游的取消步驟之後（同 s2e-a）。出貨需要庫存：先確認期初盤點（`InventoryScenario` 每品項 500）涵蓋這些品項，不夠就在期初盤點補，不以盤點調整冒充出貨。
  - `ShipmentScenario`：拿掉「改已出貨」步驟（全數出完自動轉）；「A-100 先出 3 個」改成示範部分出貨停在已確認（原「業務提早改已出貨、主管退回」的劇本隨 D-07 拿掉而刪除）；「含安裝服務，只出實物」在實物出貨後由業務在服務列記 1 → 自動轉「已出貨」；新增一張「短交結案」示範：訂 10、出 6，主管短交結案。
  - `DemoStructure` 加斷言：每張已出貨、已完成訂單的每一列已出貨量 ≥ 數量（短交結案那張除外）；沒有訂單停在「已出貨」卻有列不足量。
  - 失敗分支（整合測試斷言、手冊寫明，Demo 不留失敗資料）：手動改已出貨 409；取消出貨單 → 訂單自動退回已確認；已完成訂單取消出貨單 409。
- **s2e-b2：**
  - `MesProductionScenario`：訂單確認時已自動建出自製品列的草稿工令，劇本改成**接手這些工令**（依 `orderLine` 找到），補入庫倉、完工工序序號後發放、報工，不再自己挑列新建（否則同一列兩張工令，已完工量重複）；另留一兩張備庫工令。挑一張示範「每筆報工都算完工」（沒有製程的工令）；挑一筆報工示範沖銷（入庫跟著沖回）。
  - 取消的訂單（第 3、17 張）若有自製品列，取消前先取消它的工令（追溯守衛）。
  - 出貨用的成品庫存改由完工入庫提供一部分（劇本時序：報工完工排在出貨之前）；期初盤點照舊。
  - 失敗分支（整合測試斷言、手冊寫明）：實物品項沒填供應方式時確認訂單 409；發放沒有入庫倉的工令 400（檢查，逐張分組）；有工令的訂單不能改數量（事實鎖）；補連動（要關閉積木包才會發生，Demo 無可示範，交付說明寫明）。
- 合併前在本機跑完整 Demo、`DemoStructure` 通過；四種寬度實機走查（§9.3 合併點驗收）。

**手冊（`docs/manual.md`）要改的段落（文案以畫面實際文字為準，實作完成後核對）：**

- §7.8 銷售段：訂單狀態改寫（自動轉移、短交結案、拿掉「太早改成已出貨時由銷售主管改回」那一句）；已出貨量：服務列與沒有品項的列可手記、手記也會讓訂單自動轉已出貨；（b2）生產開著時確認會自動建工令；**只有建出工令的訂單才會鎖**，之後只能改狀態與可手記的已出貨量，沒建出工令的訂單照舊可改；實物品項要先填供應方式，否則確認被擋並列出列次。
- §7.8 品項主檔段（b2）：提醒「生產上線前，先把所有實物品項的供應方式（自製／外購）補齊」，否則含那些品項的訂單確認會被擋（B-10）。
- §7.8 庫存段：拿掉「全部出完後，由業務自己把訂單改成已出貨（不會自動改）」；（b2）完工入庫的庫存異動（種類「入庫」、單號是報工單號）。
- §7.8 生產段（b2）：訂單建出的工令、入庫倉（發放前要填）、每筆報工都算完工與完工工序序號、報工入庫與沖銷、工令擁有者是訂單業務（權限範圍要「全部」才看得到）。
- §7.3 歷程：自動轉移、重開重算、其他重算、補連動四種來由與「另一張你無權檢視的單據」。
- 新增「補連動」一小節（b2，放在 §7.7.1 之後）：什麼時候會漏、按鈕在哪、誰能按、API 的候選清單；庫存關閉期間的完工若已有人用盤點調整補過庫存，**先對報工補連動、再由庫存主管取消那張調整單**，反過來先取消調整單，成品已出貨時會被負庫存擋下（B-15，使用者裁決）。
- 整合段（b2）：夥伴觸發事件以系統讀取夥伴欄位，不受夥伴的欄位權限約束，啟用整合即同意（§4.10）。
- §6.4 刪除被擋時：「整合已有資料」與「整合欄位被你建的檢視、報表、規則等引用」的阻擋（b2）；「被自動轉移引用」的欄位與狀態（b1）。
- §21.9 狀態流程分頁：自動轉移的唯讀顯示（b1）。
- 走查段（原「A-100 先出 3 個……以 `manager01` 改回已確認」那幾步）改寫成 Demo 新劇本。
- **官網：** 寫到訂單或生產能力的地方補「訂單依出貨量自動轉已出貨」（b1）、「訂單確認自動建工令、報工自動入庫」（b2）；只寫已上線的。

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

### 8.6 ERP 對照（s2e-b）

| 面向 | Odoo | SAP | Formwright（s2e-b） |
|---|---|---|---|
| 訂單出貨狀態 | `delivery_status`（未出、部分、全交）由出貨計算，不能手改 | 交貨狀態由單據流計算 | `confirmed ⇄ shipped` 依已出貨量自動切換；部分出貨停在已確認、看數量 |
| 短交結案 | 取消剩餘出貨（backorder 不建） | 訂單項目設拒絕原因 | 銷售主管 `confirmed → completed` |
| 服務的交付 | 服務的已交量手動填（`service_type = manual`）或依工時 | 服務項目不走交貨單 | 來源適用條件：服務與無品項列手記已出貨量 |
| 依訂單建製造 | `sale_mrp`：補貨路線「訂單生產（MTO）＋製造」，訂單確認時建製造單 | 訂單相關生產（策略 20） | 夥伴觸發事件：確認時對自製品列建草稿工令；品項供應方式為準 |
| 完工入庫 | 製造單逐筆產出、產出時成品入庫；可部分完工 | 生產訂單收貨（移動類型 101） | 每筆報工的完工量入庫；完工認定由工令設定（指定工序或每筆報工） |
| 完工沖銷 | 解除鎖定後改產出量或拆解單 | 移動類型 102 沖回 | 沖銷報工，依原報工的入庫事實沖回 |
| 確認後改訂單 | 可改，已建的製造單不跟著變 | 可改，相關需求重新計算 | 有工令的訂單鎖住，改單走 s2f 訂單變更單（使用者裁決 4） |
| 漏掉的連動 | 排程器重跑補貨規則 | MRP 重跑 | 人工補連動（不自動回補，`skip` 的語意） |

相同的是單據擁有者不變（銷售擁有訂單、生產擁有工令、庫存擁有異動）與依訂單生產的追溯；簡化的是不經 MRP（不扣現有庫存、不看在途）、確認後改單另做、自動轉移只有一對狀態。

**開關組合（s2e-b 新增的行為）：**

| 組合 | 訂單狀態 | 建工令 | 完工入庫 | 已出貨量手記 |
|---|---|---|---|---|
| 只開 S | 依手記自動轉 | — | — | 所有列 |
| S＋P | 依手記自動轉 | 確認時對自製品列建；之後訂單只能改狀態與手記 | — | 所有列（已記帳也可，§4.13） |
| S＋I | 依出貨與手記自動轉 | — | — | 服務與無品項列 |
| P＋I | — | — | 每筆完工報工入庫 | — |
| S＋P＋I | 依出貨與手記自動轉 | 同 S＋P | 同 P＋I | 服務與無品項列 |

中途改變組合：生產關閉期間確認的訂單不建工令，重開後補連動或生管手動挑列；庫存關閉期間的報工不入庫，重開後補連動；銷售關閉期間出貨單照常過帳（先前轉好的草稿），訂單狀態不動，銷售重開時整批重算並自動轉移。

**會計影響：** 完工入庫是庫存異動（數量），不產生傳票；存貨計價、在製品與成本結轉在 s3c 以後（資料模型 §3.5）。

**重複概念盤點：** 工令「已完工量」與庫存的完工入庫異動：前者是生產自己的彙總，後者是庫存帳，兩者都由同一筆報工的 `finalGood` 產生，不重複記帳。訂單狀態 `shipped` 與明細 `deliveredQty`：s2e-b1 起狀態由數量決定，不再各記各的（§8.4 那一列的「s2e-b 自動轉移」落地）。

### 8.7 宗旨檢查（s2e-b，鐵則 1～6）

1. **ERP 邏輯不寫死：** 通過。核心只多自動轉移、來源適用條件、夥伴觸發事件、`eachWhere`／`$row`／`via`／`ofRecord`、補連動、卸除、布林欄位當 `IF` 條件這些機制；「訂單全交才算已出貨」「自製品才建工令」「服務可手記」「報工入庫」「哪一道算完工」都是三份積木包的宣告或公式。
2. **業務政策可設定：** 通過，附可寫死清單（§6）。⚠️ 自動轉移、來源適用條件、`eachWhere` 同 s2e-a 的 `linePick` 一樣不能在設計器改（B-8 已裁決的同一類限制，#202），客戶要改得匯出改檔再匯入；完工認定、入庫倉由使用者在工令上選，是資料。
3. **兩個不相干的應用程式：** ⚠️ 每項能力在 s2e-b 內建各只有一個用途，第二個用途都在之後的段落（§5.2 表：採購單依已進貨量自動轉移、s3c 開票來源的適用條件、客服工單結案建領料、請購轉採購、保養零件扣庫存）。和 s2e-a 的 B-7 同樣處理：能力是訂單到出貨必需的，設計上沒有銷售或生產的特例，第二個用途用同一組設定接得上（§10.4 B-16）。審查判「有條件通過」：自動轉移宣稱的第二個用途有兩個形狀限制（狀態鏈、表頭條件），已列在 §5.2，s3c 開工時回頭驗。
4. **空系統是合法起點：** 通過。沒有積木包時沒有任何宣告；只開任一個積木包時，跨積木包的事件、來源、欄位都不存在；自動轉移只看自己的履約欄位，只開銷售也成立。
5. **核心反目標：** 通過。不做執行期 DDL（`FulfillmentFlow` 走 migration）；權限不 fail-open（§6；自動轉移的手動繞過已在 `CheckAsync` 封住，審查 M1）；不替個別模組手寫頁面（補連動按鈕、歷程來由、自動轉移顯示都依定義通用）；驗證在後端。
6. **ERP 慣例：** 通過，見 §8.6；單據擁有者照邊界重劃，主檔沒有新增重複；完工入庫改由生產宣告是依 s2c 的方向規則，不改單據歸屬。

## 9. 工作單元、測試與實作順序

### 9.1 切分總覽

| 單元 | 一句話 | 依賴 |
|---|---|---|
| s2e-a | 可手選明細追溯、履約核心（含 `fulfills`）、追溯守衛與鎖定旗標 | pb4 合併（已完成） |
| s2e-b1 | 自動轉移（含短交結案、歷程來由）、來源適用條件（服務品項履約）、Demo 每張已出貨訂單都有實際履約來源；格式 16 | s2e-a 合併（已完成） |
| s2e-b2 | 夥伴觸發事件（訂單確認建工令）、`eachWhere`／`$row`／`via`／`ofRecord`、布林欄位當 `IF` 條件、完工入庫（不限單一末道）、列層級事實鎖例外、補連動、整合卸除；格式 17 | s2e-b1 合併（共用 `app.schema.json`、套件檔；用 b1 的 migration 寫補連動註記；T-S21、T-S23 的預期用到 b1 的自動轉移） |

不拆時就是一個 s2e-b（格式 16），內部步驟照 b1、b2 的順序（§10.5 T-41）。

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

- **T-A1 格式與宣告驗證：** (1) 格式 14 檔案帶 `linePick`、`derive`、`traceTotal`、`traceTotals`、`fulfills`、`locksDownstream` 任一鍵 → 匯入 400、整份拒絕。(2) `linePick` 欄位同時 `readOnly: true` → 400；沒有 `linePick` 的 `lineTrace` 不唯讀 → 400（pb1 既有）。(3) `derive` 的 `from` 不在追溯列模組、`to` 不在本模組、兩邊型別不同、參照目標不同 → 各 400。(4) `traceTotal` 宣告在非明細模組、非小數欄位、非唯讀欄位、分錄模組、`accepts` 為空 → 各 400。(5) 設計器保存：帶了不同的 `linePick` 或 `derive`（含送空值移除）→ 400 `FieldLinePickDesignerLocked`；帶了不同的 `traceTotal` → 400 `TraceTotalDesignerLocked`；把 `linePick` 欄位設成唯讀、把履約欄位取消唯讀 → 各 400；請求**沒帶**這三個鍵、只改標籤 → 成功，保存後三個設定原樣保留；帶了相同值 → 成功。(6) `fulfills`（D-F1）：寫在沒有明細的轉換、模組不是 `lines.sourceModule`、一般轉換指向沒有 `traceTotal` 的欄位、整合轉換寫成非夥伴符號、同整合的 `traceTotals` 沒有一條對上 `lines.targetModule`／`lines.sourceLineField`、對上兩條 → 各 400；整合轉換指向夥伴上不存在或沒有 `traceTotal` 的欄位 → 調和 `Blocked`，原因 `IntegrationFulfillsInvalid`。設計器改或清除 `fulfills`（含改成只轉表頭）→ 400 `TraceTotalDesignerLocked`，沒帶 → 保留；設計器刪除帶 `fulfills` 的轉換：擁有者積木包開著 → 400 `TraceTotalDesignerLocked`，關閉後 → 成功，不屬於任何積木包或整合 → 成功（#240）；沒有 `fulfills` 的轉換照舊可改成只轉表頭與刪除；直接改資料庫的整合轉換 `fulfills` → 下次調和 `itemConflict`。(7) 匯出再匯入空庫，六種鍵原樣保留；沒有 `fulfills` 的轉換匯出不多出鍵；升級預覽列出 `fulfills` 的變更。
- **T-A2 挑選端點：** 前置：夥伴表頭 H1（已確認，操作者可讀）、H2（已確認，不在操作者資料範圍）、H3（草稿）、H4（已確認，操作者模組沒有 Read）各兩列，其中 H1 第 2 列品項是服務。操作：呼叫 `line-options`。預期：只回 H1 第 1 列；回應外層是 `{ items, total }`、`total` 1；label 為「H1 標題 #1 · 列標題」；`pickerFields` 的單價對看不到單價的操作者不出現，數量、日期、下拉、參照以顯示文字回傳；`keyword` 比對表頭與列標題；60 筆候選時 `size=50` 第 51 筆在第 2 頁、`size=80` 以 50 計、不帶 `size` 每頁 20；對沒有 `linePick` 的欄位 404；欄位所屬整合 `Suspended` 時 404；操作者對工令模組沒有 Add 也沒有 Edit → 403；`records/light` 對明細模組仍 404。標題欄位不可見：操作者對表頭模組的標題欄位、明細模組的標題欄位各設成不可見一次 → H1 第 1 列都不出現（不退成只顯示列次），直接寫入該列 → 400 `LineTraceNotSelectable`。
- **T-A3 寫入驗證：** 直接 API 寫入 T-A2 中 H2、H3、H4 的列、服務列、已刪除的列、表頭已刪除的列 → 各 400 `LineTraceNotSelectable`；寫入 H1 第 1 列成功；之後 H1 轉成已出貨，改工令的其他欄位照常成功（值沒變不重驗）。系統身分寫入（s2e-a 沒有正式的系統寫入路徑，測試直接呼叫記錄寫入服務並帶系統鍵，同轉換複製的呼叫方式）：寫入 H2 的列成功（不看範圍），寫入 H3 的列失敗（`headerGuard`）。分錄沖銷：測試套件的分錄模組帶可手選追溯指向 H1 第 1 列，H1 轉成已出貨後建立鏡像沖銷（`Mirrors: true`）→ 成功，追溯值照抄、不回 `LineTraceNotSelectable`。
- **T-A4 推得與凍結：** (1) 選 H1 第 1 列存檔 → `order` = H1、`item` = 列的品項，品號、品名照品項帶值。(2) 已存檔、來源明細不變時送不同的 `item` → 400 `LineTraceDerivedLocked`；整列原值送回、只改備註 → 成功。(3) 改選 H1 另一列（尚無報工）→ `order`、`item` 重新推得。(4) 清空來源明細 → `order` 清空、`item` 保留，之後可改 `item`。(5) 備庫（來源明細空）送 `order` → 值被丟掉、存檔成功、`order` 仍空。(6) 新增一筆報工指向工令後，改來源明細、清空、從空改成有值 → 各 409 `LineTraceFrozen`；有事件事實的記錄同樣 409。(7) 新增時先帶一個別的 `item` 再挑 H1 第 1 列一起送出 → 成功，`item` 是列的品項（推得覆蓋送來的值）。(8) 改選 H1 另一列時，請求還帶著舊列的 `item` → 成功，`item` 是新列的品項。(9) 依賴失效：夾具把追溯列模組的 `from` 欄位停用後挑選 → 400 `LineTraceDeriveBroken`，工令不變；`where` 引用的欄位停用後 → 挑選清單排除、寫入 400 `LineTraceNotSelectable`；`pickerFields` 的欄位停用後 → 該鍵不出現、挑選照常。
- **T-A5 來源宣告與安裝：** (1) 夥伴的 `accepts` 不含本整合 → 本整合 `Blocked`，原因 `IntegrationTraceTotalNotAccepted`，同一整合的整合欄位與轉換一起停（轉換 `POST` 404）；改成含之後重試 → `Active`，來源表有一列。(2) `target` 不存在、`trace` 不是本整合的 `lineTrace` → 套件驗證 400。(3) 兩種開啟順序（先擁有者、先夥伴）結果相同。(4) 整合 `Suspended`、`Disabled` 時來源列仍在、仍計入。
- **T-A6 重算與快照：** 前置：表頭＋明細來源（明細帶 `trace`、`sum`，`states: ["posted"]`）。(1) 只把來源表頭轉 `posted`（明細不動）→ 被追溯列 `F` 增加；只轉取消類 → 減少；刪除表頭 → 減少（程式沒有記錄還原功能，不測還原）。(2) 同一請求內改掛、改 `sum`、取消並存，前後值正確。(3) 明細換表頭時新舊表頭狀態各自套用。(4) 彙總來源（工令 `completedQty` 型）：新增報工 → `F` 增加（V1）。(5) 夾具先把保存的 `F` 改錯，判斷仍正確、寫回後被修正。(6) 重送同一請求（同 Idempotency-Key）不重複計算。(7) 寫回不觸發事件、不被事實後盾擋（目標表頭有事實時也一樣）。
- **T-A7 基準量與人工政策：** (1) `manual: none` 改值 → 400 `TraceTotalNotManual`。(2) 沒有 `Active` 來源時改 `F` 為 6 → 基準量 6；來源已有 2 時改成 1 → 400 `TraceTotalBelowSources`。(3) 有 `Active` 來源時改 → 400 `TraceTotalLocked`；把來源的整合停用後重新開放。(4) 讀取回應的 `manualTraceFields` 依上述狀態與欄位可編輯性變化。(5) 有 `Active` 來源時，把整張記錄（含 `F` 的保存值）原樣送回、只改表頭備註 → 成功，不回 `TraceTotalLocked`；送回的 `F` 與保存值位數不同但數值相等（`6` 與 `6.000`）同樣成功。(6) 表頭在唯讀狀態（測試套件的 `closed`，同訂單 `completed`）時送不同的 `F` → 既有 400 `WorkflowLockedDetails`（明細整個不能送）、基準量不變，`manualTraceFields` 為空；欄位對操作者不可編輯時照唯讀規則忽略、不報錯、基準量不變。(7) 同一請求改基準量並觸發 `fulfills` 的轉換數量檢查（T-A11）：兩個 Order 9 階段讀到同一份基準量前後值，對調兩者的 DI 註冊順序結果相同。
- **T-A8 上下限：** (1) max：來源 10 時 `F` 增加到 11 → 409；上限欄位從 10 改成 5（`F` = 6）→ 409。(2) 允許超轉：`fulfills` 本欄位的轉換比例 5%，`F` 10.5 放行、10.6 → 409；沒有 `fulfills` 的轉換時比例視為 0。(3) min（越界才擋）：`F` 從 ≥ 下限減少到低於下限 → 409；下限欄位增加到超過 `F` → 放行；已低於下限時再減少 → 放行（下限 10、`F` 3，沖銷 1 讓 `F` 變 2）；已低於下限時增加但仍低於 → 放行。(4) 訊息：可讀者看到標題、列次、欄位名、數字；表頭不可讀、標題不可見、數量欄位不可見各一 → `TraceTotalBoundHidden`，不帶標題與數量。
- **T-A9 依賴保護：** (1) 停用、刪除、改型別、改位數被引用的 `sum`、`trace`、上下限欄位 → 各 400，`DeletePlanner` 列 `TraceTotalSource`；停用 `derive` 的 `to` 欄位 → 400，列 `LineTraceDerive`。(2) `nonCancelled` 來源：取消一筆有量的來源後，改任一狀態的取消旗標、刪除狀態、刪除狀態機、換狀態欄位 → 各 400，被追溯列的值不變；新增狀態放行；來源模組原本沒有狀態機時新增 → 400。(3) `explicit` 來源：改列出狀態的取消旗標 → 400，改其他狀態放行。(4) 夾具直接寫壞來源定義 → 會重算到它的寫入 409 `TraceTotalDependencyBroken`，其他寫入照常。
- **T-A10 目標擁有者關閉：** 擁有者關閉期間，夥伴過帳讓 `F` 從 0 到 10 → 寫入成功、擁有者保存值仍 0；過帳讓 `F` 超過上限 → 409。夥伴把某列的來源全部取消到 0；擁有者經 `ReopenAppRequest` 重開 → 同一交易內所有列寫回正確值（含歸零的列）。夾具讓依賴失效時重開 → 409 並說明原因、擁有者仍關閉。連帶關閉（`CloseAppRequest(Cascade)`）擁有者與夥伴後，先重開擁有者、再重開夥伴，與反過來的順序，最後的值相同。
- **T-A11 `fulfills`：** 來源列 10、基準量 6 → 轉換清單剩餘 4、`maxQuantity` 4；轉 5 → 400「轉換數量超過剩餘量」（轉換入口預檢）；轉 4 → 成功。目標草稿 10 存在時把基準量改成 6 → 409（佔量 16）。比例 5% 時剩餘 4、上限 4.5。沒有 `fulfills` 的轉換剩餘量不扣基準量。目標草稿 10 存在時，另一個來源（不經本轉換的第二個 `traceTotals`）讓同一列的來源合計從 0 增加到 1 → 409（佔量 11 > 10，觸發條件「其他來源合計增加」）。兩條轉換都宣告 `fulfills` 指向本欄位、比例 5% 與 10% → max 用 10%；只有 5% 那條宣告 → max 用 5%。
- **T-A12 下游擋上游：** 三種追溯（表頭追溯、整數明細追溯、`lineTrace`）各一組。(1) 有未取消下游時取消上游 → 409 `TraceDownstreamExists`，下游全部取消後放行。(2) 刪上游記錄、刪上游明細列：有已取消的下游 → 409 `TraceDownstreamExistsDelete`；下游全部刪除後放行。(3) 訊息：可讀下游列模組、標題、狀態；超過 20 筆附「…共 N 筆」；下游模組沒有 Read、記錄不在範圍各一 → 只有「另有 N 筆你無權檢視的下游單據」；標題不可見、狀態不可見各一 → 該欄不輸出；可讀與不可讀混合時分開列；判斷不因權限放行。(4) 事件效果造成的取消不經守衛。
- **T-A13 鎖定狀態：** (1) 上游在鎖定狀態時：取消下游、刪下游記錄與明細列、建立 `reverses` 指向追溯到鎖定上游的分錄沖銷、把下游追溯欄位改成別的列或清空 → 各 409 `TraceUpstreamLocked`，整筆回滾、履約不變；把追溯改成指向鎖定上游 → 放行。(2) 重開上游後上述操作都放行，取消後 `F` 減少。(3) 下游已取消時刪除放行；一筆下游追溯到兩張上游、只有一張鎖定 → 409；下游是草稿 → 409。(4) 旗標驗證（套件、設計器、匯入各跑一次，各 400 `StateLockInvalid`）：標在非唯讀、取消類、沒有重開轉移、唯一出口通往另一個唯讀狀態、唯一出口通往取消類或有旗標的狀態、模組有「引用狀態欄位與彙總」的規則。(5) 受保護資料時：刪唯一重開轉移、把重開目的改成唯讀、清旗標、改成取消類、刪狀態、刪狀態機、換狀態欄位、新增規則 2 的規則 → 各 400 `StateLockProtected`，被拒後守衛仍有效；下游全取消後同樣變更依規則 1、2 放行。(6) 升級預覽把有受保護資料時的旗標變更歸「會影響既有資料」、不能勾。(7) 訊息權限同 T-A12，上游版本不列轉移名稱（#554 上線後看不到的上游不提、不寫筆數）；訊息片段用 `TraceListItem` 系列鍵組成，四語各跑一次。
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

### 9.3 s2e-b（2026-12-02 細化，建議拆成 b1、b2）

**範圍（s2e-b1）：** 格式 16；自動轉移（§4.9：宣告、四條驗證（含 `EventValidator`）、`AutoTransitionStage` Order 10 與檢查以後的階段改號、冪等、簽核中 409、目標關閉與重開及其他整批重算、`CheckAsync` 攔截與可執行清單排除、依賴保護、設計器唯讀、匯出入與升級）；歷程來由（migration `FulfillmentFlow`、歷程 API、前端）；來源適用條件（§4.12）；銷售、庫存兩份套件（§5.7）；Demo 每張已出貨、已完成訂單都有實際履約來源（§7.1）；手冊與官網。**不含：** b2 的任何項目。

**範圍（s2e-b2）：** 格式 17；夥伴觸發事件與訂單確認建工令（§4.10）；`eachWhere`（含 `onEmpty: fail`）、`$row`；`via`、`ofRecord`、布林欄位當 `IF` 條件（公式引擎擴充）、完工入庫與完工認定（§4.6、§4.11）；列層級事實鎖例外（§4.13）；補連動（§4.14）；整合卸除（§4.15）；生產套件（§5.7）；Demo、前端、手冊。

**與 s2e-a 的銜接點（已上線的做法，照用）：** 建工令寫 `workorder.orderLine` 走系統鍵，推得與 `headerGuard`、`where` 照 §4.3（事件在訂單轉 `confirmed` 之後執行）；自動轉移讀 `TraceTotalSnapshot` 的交易後值；`completed`（`locksDownstream`）不能是自動轉移的兩端；完工入庫的庫存異動不追溯到訂單、不影響 `deliveredQty`；上游唯讀守衛不需要為 `ofRecord` 擴充（§4.6）。

兩段都動 `backend/apps/*.app.json`，同一位實作者依序做，不能與其他改這些檔的工作並行。內部步驟各自一個 commit、各自全綠，段結束才合併；每個步驟自帶它造成的 Demo 與回歸修改。標「停」的可行性不成立時停下回報主控，不自行改用備案；任何備案都不得放寬權限、不得讓應該鎖住的欄位變可寫。

**內部步驟：**

| 步驟 | 內容 | 同步改的 Demo 與回歸 |
|---|---|---|
| b1-1 可行性 | V-B2、V-B7 的失敗測試；V-B1 已定案，寫一個測試把讀出的行為鎖住 | 無 |
| b1-2 自動轉移核心 | 格式 16 的 `auto`；驗證（含 `EventValidator`）與設計器保存；`AutoTransitionStage` 與改號；共用的 `AutoTransitionExecutor`（單筆授權與 `HistoryCause` 的範圍與還原、`AutoTransitionFailedException`）與管線外協調者的整批後檢查（取轉移前後兩邊的組）；`CheckAsync` 在一般轉移查找前辨識正反兩方向、Conflict 錯誤碼、可執行清單排除；冪等、簽核中、依賴保護；整批重算後評估（`RecomputeModulesAsync`）與失敗穿過調和 savepoint 及重開、升級、刪除的外層；migration `FulfillmentFlow`、歷程來由狀態與歷程 API；測試套件 | 內建套件仍是 s2e-a 狀態，Demo 不變；既有測試全綠；既有測試若以系統身分或事件把狀態寫進後來宣告 `auto` 的轉移，照新規則改 |
| b1-3 來源適用條件 | `traceTotals[].where`（驗證、調和、`WhereJson`、`Sig()` 納入、適用判斷、依賴保護、`manualTraceFields` 判斷不到不列入） | 同上 |
| b1-4 套件、Demo、前端 | 銷售、庫存套件（§5.7）；前端狀態選單、狀態流程分頁、歷程；Demo（§7.1 b1）；手冊、官網 | 既有測試中手動推進 `confirmed → shipped`、執行 `shipped → confirmed` 的改成由出貨或手記推進；`ShipmentScenario`、`OrderScenario` 的狀態分布斷言照舊通過（由數量推進得到同樣的分布） |
| b2-1 可行性 | V-B4、V-B5 的失敗測試；V-B3、V-B6 已定案，各寫一個測試把讀出的行為鎖住（V-B6 鎖「現在是擋」，b2-4 再改成卸除） | 無 |
| b2-2 夥伴觸發事件 | 格式 17；夥伴來源的驗證、安裝、守衛、事件圖、匯出與升級排除；`eachWhere`、`$row`；事件編輯器保留新鍵；事實鎖例外（§4.13） | 內建套件不變 |
| b2-3 完工入庫 | 公式引擎：布林欄位當 `IF` 條件（Domain、解析、設計器驗證、測試）；`via`、`ofRecord` 與守衛；生產 `toInventory`（檢查逐張分組）、`countAllReports`、`finalGood` 公式 | 生產套件測試（`ProductionPackageTests` 一類）對 `finalGood`、`finalSeq` 必填規則的斷言改寫 |
| b2-4 補連動與卸除 | 補連動（`IRecordWriteRequest`、端點、前提與執行共用函式、授權、候選（`after` 游標）、歷程註記列、記錄回應 `catchUp`）；整合卸除（§4.15，含庫存 `fromSales`；`DeletePlanner` 的卸除集合輸入，只豁免集合內的啟用狀態與互相引用，預檢與執行同一份規劃） | 同上 |
| b2-5 建工令上線與 Demo | 生產 `fromSales` 的建工令事件；前端補連動按鈕、已記帳記錄的履約格子；Demo（§7.1 b2）；手冊、官網 | `MesProductionScenario` 改接手自動建出的工令；取消訂單前先取消工令；既有「確認訂單」的測試在生產開著時多出工令，逐一檢查斷言 |

**可行性驗證：**

| # | 假設 | 不成立時 |
|---|---|---|
| V-B1（定案） | `AutoTransitionStage` 在 Order 10 能以系統身分只寫表頭的狀態欄位：不被 `ClosedDataGuard`、唯讀鎖誤擋；寫入進日誌、`CheckStage`（改成 11）看得到；歷程記觸發的使用者 | 審查讀程式判成立（下方說明）；歷程三欄要新加寫入管道（§4.9「寫入管道」） |
| V-B2 | `TraceTotalSnapshot` 能對「本次沒受影響、但同一張表頭」的列算交易後值，不讀保存值 | 先把同表頭的所有列加進受影響集合（多算，不少算）。審查判可行（`affected` 是集合） |
| V-B3（定案） | 夥伴觸發事件存成 `SourceModuleId` = 夥伴模組的 `ModuleEvent` 後，`EventStage` 照常觸發；`EffectWriter.CreateAsync` 寫 `$row` 時走系統鍵，`LinePickStep` 照系統身分驗 `headerGuard`（讀得到同一交易剛轉成 `confirmed` 的狀態）與 `where`、推得 `order`、`item`，`item` 的帶值照跑 | 審查讀程式判成立（下方說明） |
| V-B4 | `IntegrationGuardStage` 能以夥伴對照解析夥伴來源模組，且只多一次對照查詢 | 調和時把夥伴來源模組 Id 寫進 `ItemsJson`，守衛直接讀。審查判可行（`appList` 已載入夥伴的 `Modules`） |
| V-B5 | `ofRecord` 讓 `ReverseAsync` 查 R1 的事實、事實記在 R2，唯一索引不衝突；守衛查得到 R1 的事實 | 停：回報主控。審查判可行（R2 當來源、`ItemKey` 用原目標 Id 不會撞；`FindReversalOfAsync` 已防重複沖銷） |
| V-B6（定案） | 現行 `DeleteApp`／`DeletePlanner` 對「別人掛在被刪積木包上的整合欄位、事件、來源列」的行為 | 審查讀程式：**擋下**（`ReferenceField`、`Conversion`、`Event` 阻擋），所以 §4.15 是新工作，同時適用已上線的庫存 `fromSales`；卸除在 `DeleteApp` 先跑、再跑既有刪除規劃，同一交易 |
| V-B7 | 檢查以後的三個階段改號不影響既有測試（grep 測試對 `Order` 的斷言） | 照實改測試，行為不變。審查確認現值 Check 10、TaskRecord 11、TaskRule 12 |
| V-B8（定案） | 公式引擎接受布林欄位當 `IF` 的條件 | 審查讀程式：**不收**（布林、下拉都回 null，沒有字串常數）。主控裁決做核心擴充（§4.11），放進 b2-3 |

**定案說明（審查從程式讀出，2026-12-02）：**

- **V-B1：** `EffectWriter.UpdateAsync` 以 `system.Enter(null)` 呼叫更新 handler，只有表頭在唯讀狀態而且寫的不只是狀態欄位時才擋（`confirmed`、`shipped` 都不是唯讀）；`WorkflowEnforcer` 對系統身分只要求轉移有定義（反向 `to → from` 不是存下來的轉移，要靠 §4.9 攔截點先以 `auto` 辨識，複審 R1）；寫入經 `UnitOfWork.CommitAsync` 進日誌，Order 11 的檢查看得到。`SystemIdentity` 只換記錄擁有者，`ICurrentUser` 不變，所以 `ChangedUserId` 是觸發的使用者。歷程三欄目前沒有寫入管道，另加請求範圍的歷程來由狀態。M1 的攔截要和這條系統寫入區分開：用執行器對「指定記錄＋方向」的單筆授權（複審 R2）。
- **V-B3：** `EffectWriter.CreateAsync` 把 `values.Keys` 全部當系統鍵傳入，`LinePickStep` 的 `asSystem` 為真，`LinePickSelector` 略過讀取權，但照樣驗 `headerGuard` 與 `where`。表頭用 `ListByIdsAsync`（AsNoTracking）查資料庫；日誌在 `CommitAsync`（SaveChanges）之後才寫，`EventStage` 讀日誌時轉移已 flush 進同一個交易，讀得到 `confirmed`。推得 `order`、`item` 後，`item` 的帶值在後面的 ReferenceFill 照跑。`EventStage` 用 `ListActiveBySourceAsync(entry.ModuleId)` 選事件，`SourceModuleId` 存夥伴模組就會觸發。
- **V-B6：** `DeletePlanner.ModuleBlockersAsync` 掃所有不在刪除集合裡的模組，參照到被刪模組的欄位都會產生 `ReferenceField` 阻擋，整合轉換產生 `Conversion`，夥伴觸發事件會產生 `Event`；`ExemptFieldIds` 只豁免共用主檔的貢獻欄位（§4.15「現況」）。

**驗收案例（核心，用測試專用套件，放在測試專案；`test-owner`、`test-partner` 這類與業務無關的 id）：** 每條寫輸入、操作、預期。

- **T-B1 格式與宣告驗證：** (1) 格式 15 的檔案帶 `auto` 或 `traceTotals[].where` → 匯入 400、整份拒絕；格式 16 的檔案帶 `eachWhere`、`$row`、`via`、`ofRecord`、`catchUp`、夥伴來源任一項 → 400（拆段時）。(2) `auto` 驗證：`from`／`to` 唯讀、取消類、`locksDownstream`、`to` 是起始、同一狀態在兩個自動轉移、另有以 `to` 為目標的手動轉移、有 `to → from` 手動轉移、`field` 不是履約欄位、`compareTo` 同時給欄位與常數、`lines` 不是本模組的明細、有 `groups` 或簽核設定、本模組是履約來源的狀態判斷模組、有事件以這一對任一方向為觸發 → 各 400；整合安裝時遇到後兩種 → 整合 `Blocked`，原因 `IntegrationAutoTransitionConflict`；設計器新增一個以 `open → done` 為觸發的事件、把既有事件的觸發改成 `done → open` → 各 400（`EventValidator`）。(3) 設計器保存狀態機：沒帶 `auto` → 保留；帶不同（含移除）→ 400 `WorkflowAutoDesignerLocked`；帶相同 → 成功。(4) `traceTotals[].where`：`via` 不是目標模組的參照、`field` 不是下拉、`in` 空或不是它的選項 → 400；夥伴欄位解析不到 → 調和 `Blocked`（`unbound`）。(5) 夥伴觸發事件：效果是 `update`、`reverse`、`custom`，目標是夥伴模組，來源模組不在 `with[].modules`，一般事件寫夥伴符號 → 各 400。(6) `eachWhere` 用在沒有 `each` 的效果、`$row` 寫到非 `lineTrace` 或指向別的模組的欄位、`via` 不是來源的參照或讀彙總、`ofRecord` 不是指向來源模組自己的參照或用在非 `reverse`、`catchUp` 用在非整合事件或有 `reverse` 效果的事件、`states` 含取消類 → 各 400。(7) 匯出再匯入空庫，新鍵原樣保留；匯出夥伴（被掛夥伴觸發事件的那一份）不含別人的整合事件；升級預覽列出 `auto`、`where`、事件新鍵的變更；升級夥伴（新版與現版只差一個無關欄位標籤）時，升級預覽與執行都不把擁有者掛在夥伴模組上的夥伴觸發事件列成移除，升級後事件仍在、仍會觸發。
- **T-B2 自動轉移執行：** 前置：擁有者表頭＋明細（明細有履約欄位 `F`、`max` 是數量），夥伴來源 `states: ["posted"]`；表頭 `open ⇄ done` 自動轉移（`match: all`、`gte`、比數量）。(1) 兩列都過帳到足量 → 同一交易轉 `done`；歷程一筆 `cause = autoTransition`、`operationId`、`trigger` 是來源表頭、使用者是過帳者。(2) 一列足量、一列不足 → 停在 `open`；表頭沒有列 → 不轉。(3) 取消一張來源 → 退回 `open`；再過帳一張 → 回 `done`；只轉來源表頭的狀態（不改明細）同樣退回。夾具的狀態機只存正向 `open → done`（帶 `auto`），**沒有** `done → open` 這條轉移，退回照樣成功（§4.9 攔截點先以 `auto` 辨識反向，複審 R1）。(4) 在 `done` 時新增明細列或調高數量 → 退回；草稿已記足量基準量時手動 `draft → open` → 同一交易轉 `done`，`trigger` 是表頭自己；鎖定狀態重開回 `open` 且仍足量 → 直接回 `done`。(5) `match: any`、`op: gt`、`compareTo: { value: 0 }` 各一組。(6) 重送同一 Idempotency-Key 不多寫、不多記歷程；狀態已相符不寫。(7) 直接 API 手動執行 `open → done`、`done → open` → 各 409 `AutoTransitionManual`（系統管理員也是；回應是錯誤碼形狀，不是以狀態欄位為鍵的 400 字典；反向在狀態機裡沒有轉移，仍是 409 不是 400）；MCP 的記錄更新工具兩個方向各做一次 → 同樣 409、狀態不變；另一個模組的事件以 `update` 效果把表頭狀態設成 `done`、把在 `done` 的表頭設成 `open`（系統身分）→ 觸發它的寫入各整筆 409，寫入日誌與歷程都沒有那筆轉移；匯入（只新增，複審 R3）：帶非起始狀態 `done` 新增 → 既有 400、整批零新增；對有啟用來源事件的模組匯入 → 既有的不支援匯入錯誤；授權範圍內（測試直接以執行器對記錄 R 設定 `open → done` 的授權）對 R 做未定義轉移 `open → draft`、對另一筆記錄做 `open → done` → 前者 400、後者 409（授權只認記錄與方向，不略過狀態驗證）；`PermittedTransitionsAsync`（可執行清單）對任何使用者都不含這兩條；工作流程結構回應的這兩條轉移帶 `auto: true`。(8) 表頭有進行中的簽核實例時足量 → 409 `AutoTransitionApprovalPending`，過帳不成立。(9) 擁有者關閉時夥伴過帳到足量 → 狀態不變；重開 → 同一交易轉 `done`，歷程 `cause = appReopen`、`trigger` null、使用者是重開者；關閉期間取消到不足 → 重開後退回。(10) 夾具讓狀態寫入失敗 → 觸發的過帳整筆 409。(11) 依賴保護：刪狀態機、刪 `from`／`to`、標唯讀或取消類或 `locksDownstream`、換狀態欄位 → 400 `WorkflowUsedByAutoTransition`；停用、改型別、改位數、刪 `field`／`compareTo` → 400 `FieldUsedByAutoTransition`；刪明細模組 → `DeletePlanner` 列 `AutoTransition`；新增狀態放行。(12) 階段順序：一個「狀態是 `done` 而備註空白的筆數 ≤ 0」的檢查，讓自動轉到 `done` 的過帳整筆 400（一般檢查違規，`CheckStage` 回 `ServiceResult.Invalid`；整筆回滾、狀態與 `F` 都不變；檢查看得到自動轉移後的狀態，複審 R5）。(13) 歷程 API：可讀者的 `trigger` 帶模組、Id、標題（標題不可見時空字串）；不可讀者只有 `{ readable: false }`；看不到狀態欄位的讀者整列不回；重建 `DbContext` 後讀回不變；一般寫入三欄都是 null。(14) 管線外重算：表頭在 `done`，夥伴升級把來源的 `states` 從 `["posted"]` 改成 `["closed"]`（既有來源都還在 `posted`）→ 升級的同一交易內 `F` 歸零、表頭退回 `open`，歷程 `cause = recompute`、使用者是執行升級的人；刪除夥伴積木包（夥伴沒有記錄、只有來源列）同樣評估。(15) 管線外的失敗傳遞（複審 R2）：重開、升級、刪除積木包三個入口各讓自動轉移失敗一次（夾具讓狀態寫入失敗；另各跑一次「表頭簽核中」與「寫入後檢查違規」）→ 外層整筆 409，來源列、套件狀態與版號、`F`、表頭狀態、歷程全部回滾；升級不把整合標 `Blocked`、刪除不降成警告。同一情境改成只有履約依賴失效（夾具弄壞來源定義）→ 照現行行為（升級寫 log、刪除回警告），兩類失敗互不混用。(16) 授權還原：執行器返回後，同一請求範圍內以系統身分把同一記錄寫成 `open → done`、以事件 `update` 效果寫 → 都 409；之後一般寫入的歷程三欄為 null（`HistoryCause` 已還原）；成功返回與例外離開各驗一次還原，記錄先準備在實際的 `from` 狀態再測拒絕（避免同狀態直接返回的假驗收），巢狀來由還原成原值而不是一律清成 null。(17) 管線外檢查看整批最終狀態（複審 2 R2-a）：一次升級讓 A `done → open`、B `open → done`，檢查 `where: status = done`、count = 1 → 整批前後都合法，成功；改成最終 count 違規才 409 並全部回滾。(18) 管線外檢查納入轉移前的組（複審 2 R2-b）：(a) 檢查以狀態分組、count ≥ 1，原本 `open`、`done` 各一筆，唯一的 `done` 被自動退回 `open` → `done` 組歸零，409、套件狀態、來源列、履約值、歷程全部回滾；(b) 檢查 `where` 限 `done`，記錄離開 `done` 後原組違規 → 同樣 409；(c) 另一個與本批無關、本來就違規的組不被擴掃，不因它失敗。
- **T-B3 來源適用條件：** 來源 `where` 收「類型 = 甲」（測試主檔的下拉）。(1) 類型甲的列有 `Active` 來源 → 手記 400 `TraceTotalLocked`；類型乙的列 → 手記成功；參照空白、指向已刪除記錄、類型沒值的列 → 手記成功。(2) 類型甲的列已有來源 2，把它改成類型乙 → `F` 仍含來源 2；手記 1 → 400 `TraceTotalBelowSources`；手記 5 → 基準量 3。(3) 讀取回應的 `manualTraceFields` 依上述變化。(4) 停用 `where` 的欄位 → 400 `FieldUsedByTraceTotal`；夾具弄壞 → 手記與會重算到它的寫入 409 `TraceTotalDependencyBroken`（不開放手記），讀取記錄照常 200、`manualTraceFields` 不含那些列。(5) 沒有 `where` 的來源行為與 s2e-a 相同（既有 T-A7 全綠）。(6) 升級只改 `where`：夥伴先以沒有 `where` 的版本安裝（類型乙的列手記 400 `TraceTotalLocked`），升級到只多了 `where` 的版本 → 來源列的 `WhereJson` 更新，類型乙的列手記成功、類型甲仍 400；再發一個 **manifest version 更高**、內容移除 `where` 的版本升級（不是拿舊版降版，降版會被既有的降版守衛擋下）→ 來源列的 `WhereJson` 清空，類型乙又鎖住。
- **T-B4 夥伴觸發事件、`eachWhere`、`$row`：** 前置：夥伴 Y 有表頭＋明細（明細參照測試主檔，主檔有「類型」「方式」兩個下拉）；擁有者 X 的整合新增可手選 `lineTrace` 欄位（`headerGuard` 收 Y 表頭 `approved`、`where` 收類型甲），宣告夥伴觸發事件（Y `draft → approved` 時，`eachWhere` 類型甲且方式＝「建」（`onEmpty: fail`），`$row` 寫追溯欄位）。(1) Y 核准 → X 對符合的列各建一筆，帶推得值；每列一筆事實。(2) 類型乙、參照空白的列 → 不建、不報錯；類型甲而方式沒值的列 → 409 `EventEachValueMissing`，訊息列出「標題 #列次」，Y 的核准不成立；25 列都沒值 → 列 20 列加「…共 25 筆」。(3) X 已有未取消記錄指向某列 → 該列略過；指向它的記錄已取消 → 照建。(4) X 關閉（整合 `Suspended`）→ Y 核准成功、不建；整合 `Disabled` → 同；整合 `Blocked` → Y 核准 409。(5) 再加一個 X → Y 方向的事件形成環 → 安裝 `Blocked`。(6) Y 的記錄有事實後改表頭欄位 → 409（事實鎖）。(7) 重送同一請求不重建。
- **T-B5 `via` 與 `ofRecord`：** 前置：X 的分錄模組（報工型）參照 X 的主表（工令型），主表有整合欄位「倉」參照夥伴；事件 `create` 時經 `via` 讀主表的品項與倉，寫夥伴流水帳；沖銷事件 `ofRecord`。(1) 建 R1 → 夥伴流水帳一筆，品項與倉來自主表（操作者對主表沒有 Read 也成功）；主表的倉空白 → 409，R1 不成立。(2) 沖銷 R1 → 建 R2，沖掉 R1 的流水帳；事實記在 R2；再沖一次（重送）不重複。(3) 整合 `Suspended`、`Disabled` 時沖銷已連動的 R1 → 409、R2 不成立；R1 沒連動過 → R2 成立、什麼都不沖。(4) 沒有 `ofRecord` 的 `reverse` 行為不變（既有事件測試全綠）。
- **T-B6 列層級事實鎖例外：** 前置：表頭有事實（T-B4 的 Y），明細有 `manual: baseline` 的履約欄位、沒有適用的 `Active` 來源。(1) 只送既有列的履約欄位 → 基準量更新。(2) 整列送回、其他欄位與保存值相同 → 成功。(3) 改其他欄位、新增列、刪除列、表頭送狀態以外的欄位 → 各 409（事實鎖訊息）。(4) 有適用的 `Active` 來源的列 → 400 `TraceTotalLocked`。(5) 表頭在唯讀狀態 → 400 `WorkflowLockedDetails`。(6) 讀取回應的 `frozenByEffects` 為真且 `manualTraceFields` 照常列出。
- **T-B7 補連動：** (1) X 關閉期間 Y 核准 → 不建；X 重開 → 讀 Y 的記錄回應 `catchUp` 列出該事件；POST → 照常建立，事實的 `operationId` 等於這次請求，Y 的歷程有一筆 `operation = note`、`cause = catchUp`、`trigger` null、`newText` 是事件名稱；重送不重建、不多一列。(2) 前提逐條：整合不 `Active`、已全部連動、狀態不在 `states`（含取消類）、已被 `ofRecord` 沖銷、`when` 不成立 → 各 409 `CatchUpNotAllowed` 帶對應原因；Y 的記錄已正常連動，另有被 `eachWhere` 排除的列（類型乙、參照空白）與已有追溯而略過的列，都沒有事實 → 記錄回應的 `catchUp` 為空、POST 409 `CatchUpNotAllowed`（`CatchUpReasonDone`），不是 200 什麼都沒做；有一列類型甲而方式沒值（`onEmpty: fail`）→ 記錄回應列出可補、POST 409 `EventEachValueMissing`；事件不存在、沒有 `catchUp`、不是整合事件 → 404。(3) 沒有觸發轉移權限、記錄不在資料範圍 → 403；記錄回應的 `catchUp` 對他是空的。(4) 補之前已手動建了指向某列的記錄 → 該列略過。(5) T-B5 型：R1 在夥伴關閉期間建立，重開後補連動入帳；之後沖銷 R1 依事實沖回；R1 已在關閉期間被沖銷 → 409（已被沖銷）。(6) 候選 API：只列可補且呼叫者有權的記錄，`size` 上限 50；回應沒有 `total`，有 `hasMore`、`next`；夾具放 600 筆來源記錄、只有第 550 筆可補 → 第一次請求掃 500 筆回空的 `items`、`hasMore: true`、`next` 為第 500 筆的 Id，帶 `after` 再查一次回第 550 筆。(7) 讀得到 Y、看不到 Y 狀態欄位的讀者仍看得到註記列。(8) 補連動走寫入管線：擁有者 X 有一個「建出的記錄某欄位空白的筆數 ≤ 0」的檢查，補連動建出的記錄違反它 → 400（一般檢查違規，複審 R5）、什麼都沒建、沒有註記列（整筆回滾，證明檢查階段有跑）。
- **T-B8 整合卸除：** (1) Y 關閉、沒有記錄、X 的整合沒有歷史資料 → 刪除 Y 成功，同一交易刪掉 X 整合建立的欄位、事件、來源列，整合回 `Waiting`；再從目錄開 Y → 整合重新安裝、`Active`。夾具的整合欄位刪除前都是啟用狀態，集合內有 `derive`（可手選追溯欄位推得另一個整合欄位，同 `orderLine` → `order`）與整合自己宣告、引用整合欄位的檢查 → 照樣卸除，不回 `FieldActive` 或集合內引用的阻擋；實作不得先停用欄位再規劃（複審 R4）。(2) X 的整合欄位在一筆軟刪除記錄上有值、或事件有事實 → 刪除 Y 409 `IntegrationHistory`，列出欄位與筆數，什麼都沒刪；刪除檢查（預覽）列出同樣內容。(3) 刪除 X → 它掛在 Y 模組上的夥伴觸發事件一起刪，Y 不受影響。(4) 夾具讓卸除中途失敗 → 整筆回滾。(5) X 的使用者在 X 的模組建了一個檢視欄、一個篩選與一張報表引用整合欄位 → 刪除 Y 409，阻擋清單列出那三項（既有阻擋種類），什麼都沒刪；刪除預檢列出同樣內容；使用者移除那三項後刪除成功。整合自己宣告的檢查引用整合欄位 → 不列成阻擋，跟著卸除。只加一個集合外引用（使用者建的規則引用整合欄位）→ 409；刪除預檢與執行列出的阻擋相同（同一個規劃函式）。(6) 現況固定（實作前先寫、先綠）：卸除做之前，X 的整合已安裝時刪除 Y → 409，阻擋含 `ReferenceField`（以及有轉換時的 `Conversion`）。
- **T-B9 第二用途（鐵則 3）：** 用一組與銷售、生產無關的測試套件跑同一組能力，形狀刻意不同：「申請單 → 派工」：申請單（擁有者）明細的履約欄位「已派量」，自動轉移 `open ⇄ dispatched` 用 `match: any`、`op: gt`、`compareTo: { value: 0 }`（至少派出一件就算派工中）；派工套件（夥伴）以夥伴觸發事件在申請單核准時對「需外派」的列建派工單（`eachWhere` 只用 `onEmpty: skip`）；派工單的耗用分錄以 `via` 讀派工單的倉、以 `ofRecord` 沖回；來源適用條件只對「實體」類型的列鎖住手記。全部照預期運作，核心程式沒有任何為銷售、生產加的分支（`NoBusinessWordsTests` 通過）。
- **T-B10 布林欄位當 `IF` 條件（Domain 與欄位驗證）：** 測試模組有布林欄位 `b`、數字欄位 `n`。(1) 公式 `IF({b}, {n}, 0)`：`b` 為 true → `n`；false → 0；未填（null）→ 0。巢狀 `IF({b}, IF({b2}, 1, 2), 3)` 四種組合正確。(2) `{b} + 1`、`{b} = 1`、`IF({n} > 0, {b}, 0)`（布林在結果位置）、`SUM` 類彙總引用布林 → 設計器保存公式欄位 400，訊息指出欄位與位置；同樣的公式寫在套件檔 → 套件驗證 400。(3) 下拉欄位仍不能用在公式（行為不變）。(4) 被公式引用的布林欄位停用、刪除、改型別 → 400（既有依賴保護）。(5) 公式欄位重算：改 `b` 後同一請求內公式值更新；彙總引用這個公式（工令 `completedQty` 型）跟著更新。(6) 前端若有同一公式的試算，共用案例兩邊都跑。

**驗收案例（內建套件，資料模型 §11 情境；s2e-b 部分）：**

| # | 前置 | 操作 | 預期 | 段 |
|---|---|---|---|---|
| T-S15 | 銷售＋庫存，訂單兩列實物 10、5，已確認 | 第一列轉出貨 10 過帳；第二列轉 5 過帳；主管取消第二張出貨單；再轉 5 過帳；主管手動執行「已出貨 → 已確認」；倉管取消最後那張出貨單；訂單回「已確認」後，主管手動執行「已確認 → 已出貨」 | 第一張後仍「已確認」；第二張後自動「已出貨」，歷程有自動轉移列、觸發是那張出貨單；取消後自動退回「已確認」；再出後回「已出貨」；手動退回 409 `AutoTransitionManual`；取消後自動退回「已確認」；手動推進 409 `AutoTransitionManual`（先回到「已確認」再驗，避免寫相同狀態走到無變更返回） | b1 |
| T-S16 | 銷售＋庫存，訂單三列：實物 2、安裝服務 1、手打品名「驅動軸」3（沒有品項） | 實物轉出貨 2 過帳；業務手記服務列 1；手記手打列 3；業務手記實物列 | 實物出完仍「已確認」；服務列記 1 後仍「已確認」；手打列記 3 後自動「已出貨」；實物列手記 400 `TraceTotalLocked` | b1 |
| T-S17 | 銷售＋庫存，訂單 10 件 | 出貨 6 過帳；業務執行短交結案；主管執行短交結案；倉管取消那張出貨單；主管重開訂單 | 業務被拒（既有的轉移權限錯誤）；主管成功、`deliveredQty` 6、歷程沒有自動轉移；取消出貨 409 `TraceUpstreamLocked`；重開後停在「已確認」（6 < 10），之後取消出貨成功 | b1 |
| T-S18 | 只開銷售 | 草稿訂單手記全數後確認；改小一列的已出貨量；記回全數 | 確認同一交易轉「已出貨」；改小後退回「已確認」；記回後再轉「已出貨」；轉移選單沒有「已確認 → 已出貨」「已出貨 → 已確認」 | b1 |
| T-S1 | 生產＋庫存（情境 1），工令完工工序 2、入庫倉 W1 | 第 2 道報工 R1 良品 10；停用整合「完工入庫」後沖銷 R1；恢復後沖銷 R1 | R1 → W1 入庫 10；停用時沖銷 409、R2 不成立；恢復後沖銷成功，入庫被沖回，庫存回原值 | b2 |
| T-S19 | 生產＋庫存；另有一張先開生產、後開庫存而沒有入庫倉的已發放舊工令 W0 | 發放沒有入庫倉的工令 W1；補倉後發放；對 W1 第 1 道（非完工工序）報工；勾「每筆報工都算完工」的工令報工兩次；已出貨到庫存不夠時沖銷報工 | W1 沒倉發放 400（檢查訊息「生產與庫存都開著時，已發放的工令要指定入庫倉」）；W0 沒倉不影響 W1 的發放與報工（檢查逐張分組）；補倉後非完工工序的報工不入庫、`completedQty` 不變；兩次報工各入庫、`completedQty` 為兩次合計；沖銷 409（庫存不足，`inv-no-negative-stock`）；W0 本身（複審 R5）：非完工工序的報工（`finalGood` = 0，不入庫，但 `mes-report-progress` 會更新 W0）→ 400（入庫倉檢查）；完工工序的報工（`finalGood` > 0）→ 409（Order 8 完工入庫經 `via` 讀到空倉，庫存異動的倉庫必填擋下，到不了工令檢查）；補倉後兩種報工都成功 | b2 |
| T-S20 | 銷售＋生產，品項：自製 A、外購 B、服務 S、實物但沒填供應方式 C | 訂單 A×3、B×2、S×1、手打品名 1 列確認；另一張含 C 的訂單確認 | 第一張建出一張草稿工令（A、3、交期＝列交期、來源訂單明細＝該列）；第二張 409 `EventEachValueMissing`「…SO-… #1：品項的「供應方式」沒有設定」，訂單仍是草稿 | b2 |
| T-S21 | 銷售＋生產，T-S20 第一張訂單 | 業務改備註；業務在四列手記已出貨量至全數 | 改備註 409（事實鎖）；手記成功（§4.13），全數後自動「已出貨」 | b2 |
| T-S22 | 銷售＋生產，生產關閉 | 確認含自製品的訂單；重開生產；生管讀訂單；業務對訂單補連動；再補一次 | 確認成功、沒有工令；生管的記錄回應沒有補連動（沒有確認權限）；業務補連動建出工令、訂單歷程多一筆補連動註記；再補 409（已經連動過） | b2 |
| T-S23 | 銷售＋生產＋庫存（全鏈） | 報價轉訂單 → 確認（自動建工令）→ 生管補入庫倉、發放 → 報工完工入庫 → 轉出貨分兩批 → 第二批過帳 → 主管結案 | 第一批後「已確認」、第二批後自動「已出貨」；`producedQty`、`deliveredQty` 都等於數量；成品庫存＝期初＋完工−出貨 | b2 |
| T-S24 | 銷售＋生產＋庫存，乾淨資料庫，沒有訂單 | 關閉銷售、刪除銷售；再開銷售；另一次：庫存有一張出貨單的 `fromOrder` 有值（軟刪除）時刪除銷售 | 刪除成功，生產、庫存的 `fromSales` 都回 `Waiting`，工令上的兩個來源欄位、出貨單的 `fromOrder`、`sourceLine`、「訂單轉出貨單」都消失；再開銷售後兩個整合 `Active`、欄位與轉換回來；有值那次 409 `IntegrationHistory`（庫存的整合也適用，現況是 `ReferenceField` 擋下） | b2 |

s2e-a 的 T-S3、T-S8、T-S11 在 s2e-b2 合併前於三者全開下再跑一次（T-S11 的工令改用自動建出的那幾張）。

**合併點驗收（每段各自，全部要過才合併）：**

1. 後端全部測試綠（含 PostgreSQL 雙跑集），前端單元測試與 build 通過（`formwright-ship` 的 gate）。
2. 重建資料庫跑完整 Demo 部署流程無錯誤；`DemoStructure` 通過（b1 起含「已出貨、已完成訂單都有履約來源」）。
3. 既有 Demo 行為逐項比對，只容許 §7.1 列出的變化；訂單、工令狀態分布的既有斷言不放寬。
4. Demo 帳號逐一登入：業務看不到「已確認 → 已出貨」「已出貨 → 已確認」；主管看得到短交結案；（b2）業務看得到補連動按鈕（關閉生產再重開的情境下），生管看不到。
5. 前端與 RWD：狀態選單、狀態流程分頁的自動轉移顯示、歷程的來由與觸發單據、（b2）補連動按鈕與確認、已記帳訂單只開履約格子、工令的入庫倉與完工認定，390、820、1366、1920 四種寬度（淺色、深色）實機走一遍，不得橫向捲動。

**估計規模：**

| 段 | 後端（含測試約一半） | 前端 | 套件與 Demo | 合計 |
|---|---|---|---|---|
| s2e-b1 | 2,500～3,450 | 300～450 | 300～400 | 約 3,100～4,300 |
| s2e-b2 | 3,400～4,600 | 250～500 | 420～620 | 約 4,070～5,720 |
| 不拆 | 5,900～8,050 | 550～950 | 720～1,020 | 約 7,170～10,020 |

2026-12-02 修正輪（§12.10）的增量：b1 多了 `CheckAsync` 攔截與可執行清單排除、`Sig()`、整批重算後評估、`EventValidator`、歷程來由狀態與對應測試，約 +450～650；b2 多了公式引擎布林 `IF`（含測試）、檢查分組、補連動前提共用函式與游標候選、卸除的欄位層規劃、升級排除測試，約 +520～920。修正輪 2（§12.11）再加：b1 的共用執行器、授權範圍與還原、失敗穿過調和與外層、管線外的寫入後檢查與 T-B2(15)(16)，約 +250～400；b2 的卸除集合規劃，約 +100～200。

不拆遠超過一段約 4k 行的量，建議照上表拆（§10.5 T-41）：b1 先做，它解掉 pb3 已知限制 6 與 s2e-a 的 B-6、Demo 已知差異，和生產無關；b2 是生產的兩條事件與四個事件能力，b1 合併後開工。兩段都能各自上線：只有 b1 時，訂單靠出貨與手記自動轉移，工令照 s2e-a 手動挑列，完工入庫仍是 pb3 已知限制 2。b2 依賴 b1：用 b1 建的歷程欄位寫補連動註記，T-S21、T-S23 的預期用到 b1 的自動轉移，順序固定 b1 → b2。

**b2 修正後上緣超過 4k（主控判斷，待確認，§10.5 T-48）：** 中位約 4.9k（修正輪 2 後）。b1 上緣 4.3k、中位約 3.7k，不再拆。推薦**不再拆**：b2 內部已分五個各自全綠的 commit，增量多半是測試；再拆要多一次格式升版（18）、多一次合併與 Demo 重跑。若主控要再拆，切點是 b2-3「完工入庫」獨立成 b3（格式 18）：布林 `IF`、`via`、`ofRecord`、`toInventory`、`countAllReports` 與 T-B5、T-B10、T-S1、T-S19 搬過去，它不依賴建工令；補連動對 `prod-receipt` 的部分跟著 b3。拆後 b2 約 2.7k～3.8k、b3 約 1.4k～1.9k。

## 10. 使用者裁決與代為決定的事

### 10.1 使用者裁決（沿用，依新邊界標註）

1. **追溯守衛全面生效**（2026-11-09）：所有有追溯的單據都要先取消下游才能取消上游，含只開採購＋庫存時的採購 → 進貨；訊息列出要先取消的下游（§4.7）。新邊界照舊生效，涵蓋範圍改成新積木包的轉換與 `lineTrace`。
2. **拆成兩個依序交付的工作單元**（2026-11-09）。新邊界照舊；s2e-a、s2e-b 的內容依本次改寫重分（§9）。
3. **s2e-b 做依履約量自動轉移**（2026-11-09，推翻原第 21 項）。新邊界只剩銷售訂單（§4.9）。
4. **「訂單確認後不能改明細」接受為第一版限制**，後續 s2f 訂單變更單。新邊界照舊（s2e-b 有事實之後才會發生）。
5. **上游唯讀時擋下游取消、沖銷、刪除**（2026-11-09 第四輪）。新邊界照舊，旗標只標在銷售訂單「已完成」；本次多擋「改掛」（§10.2 B-3 的一部分）。
6. **2026-11-09 確認維持的判斷**：原第 6（上限＝訂購量，**本次由 B-5 提議放寬到允許超轉比例**）、12（整合用 `skip`）、13（覆蓋對管理員也生效，**新邊界不做覆蓋，作廢**）、16（表頭交期，**pb2 已改成表頭與明細都有交期，作廢**）、17（入庫倉在工令，s2e-b 照舊）、20（`viewer` 群組，**pb2、pb3 已建銷售查詢、採購查詢，作廢**）、33（補連動，s2e-b 照舊）、35（刪除上游時已取消的下游也擋，照舊）、43（狀態定義變更一律拒絕，照舊）、45（訊息只列可讀記錄，照舊）項。
7. **邊界重劃**（2026-11-29）：一種單據只歸一個積木包；生產不依賴銷售；沒有客戶，直接改寫、不做搬遷（邊界重劃 §3）。本次改寫的依據。
8. **建出工令的訂單整張鎖住**（2026-12-02，原 §10.4 B-9，照推薦）：生產開著時，訂單確認自動替「自製」品項的列建草稿工令；建出工令後，整張訂單除了狀態與可手記的已出貨量，其他都不能改（事實鎖，§4.13），改單等 s2f 訂單變更單。**只有建出工令的訂單才會鎖**：沒有自製品列、或生產沒開而沒建出工令的訂單照舊可改；§7.1 與手冊照這句寫。例：SO-0031（齒輪箱 10 件自製、螺絲 100 支外購）確認後建出一張工令，之後改備註被擋；SO-0033 只有外購與服務列，確認後照常可改。
9. **不做「一鍵補連動並沖抵盤點調整」，改成兩步**（2026-12-02，原 §10.4 B-15，照推薦）：理由是兩步可達、發生頻率低。手冊寫明順序：先對報工補連動，再由庫存主管取消那張盤點調整單；反過來先取消調整單，成品已出貨時會被負庫存擋下（§4.14）。
10. **鎖住的訂單改狀態時，只放行還空著、因改狀態才變必填的表頭欄位**（2026-12-03，實作 b2 時發現，照推薦）：建出工令的訂單整張鎖住後，取消時必填的「取消原因」也被擋，訂單永遠取消不了。例外只放行「保存值為空、且因這次改狀態才變必填」的欄位，已有值的照擋；放行哪些欄位由規則決定，不寫死。細節見 §4.13。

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
6. **T-6 格式 15（s2e-a）、16（s2e-b）。** 現行 14；兩個合併點各自 fail closed（取代原第 36 項的 7、8）。2026-12-02 依 T-41 改成 16（s2e-b1）、17（s2e-b2）。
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

**2026-12-02 s2e-b 細化後，上表「留 s2e-b」的去向：** 12（`skip`）→ §4.10、§4.11 照用；14（`via`）→ §4.11；15、33（補連動）→ §4.14，沖抵調整不做（§10.1 第 9 項）；17（入庫倉在工令）→ §4.11；44 → §4.6；47～52、62～66（自動轉移、短交結案、歷程、註記列）→ §4.9、§4.14，MES 的部分刪除；9、10、34（成對與卸除）→ 成對不做（T-27），卸除只在刪除夥伴時（T-39）。

### 10.4 使用者行為類（s2e-b，主控裁決，待使用者確認）

答案反過來時，使用者的操作、畫面或誰能做什麼會變。每條附例子，不看設計也能答。2026-12-02 背景 worker 起草；同日 domain-advisor 分流：B-9、B-15 轉交使用者，使用者照推薦裁決（移到 §10.1 第 8、9 項）；B-10～B-14、B-16 與拆段（T-41）判「不必問」，照推薦寫進設計，標「主控裁決，待使用者確認」，每條附可逆方式（改回來要動什麼）。

- **B-10（分流：不必問；主控裁決，待使用者確認）品項是實物卻沒填「供應方式」時，生產開著的公司確認訂單會被擋，訊息列出是哪幾列。** 推薦：是。例：新品項「控制箱」建檔時漏填供應方式，業務確認含它的訂單 → 「自動動作「訂單確認建工令」無法判斷 SO-0032 #2：品項的「供應方式」沒有設定，請先補上」，訂單停在草稿，請品項管理員補「自製」或「外購」後再確認。理由：不擋的話系統只能猜，猜外購就漏開工令、猜自製就多開（s2d §5.3 已定 fail closed）。選錯代價：若改成略過，漏開工令要到交期才被發現；若採推薦，品項主檔要先維護好，第一次上線時業務會碰到幾次。可逆：生產套件把 `eachWhere` 第二項的 `onEmpty` 改成 `skip`（套件資料、升版，不動核心）。分流備忘（已落地）：品項主檔設計（共用主檔設計「供應方式」段）原寫「`supplyType` 是空值的品項不建工令並提示原因」，改成「整張確認擋下並列出列次」與本設計一致；手冊提醒生產上線前先補齊實物品項的供應方式（§7.1）。
- **B-11（分流：不必問；主控裁決，待使用者確認）訂單不能再手動改「已出貨」或從「已出貨」改回「已確認」；全數出完（含手記）時系統自動改成「已出貨」，取消出貨造成不足量時自動退回「已確認」。銷售主管多一個「短交結案」（已確認 → 已完成）。** 推薦：是。例：SO-0012 訂 10 件，倉管分兩次出 6、4，第二張過帳時訂單自動變「已出貨」；客戶只要 6 件、不要剩下 4 件，由銷售主管按「短交結案」。原本業務提早手動改「已出貨」、再請主管改回的路線消失。理由：使用者裁決 3（狀態跟著履約量走）；保留手動推進就會回到「狀態寫已出貨、其實沒出完」。選錯代價：若保留手動，報表的狀態與數量會不一致；若採推薦，業務不能再用狀態當「我處理完了」的記號，沒出完的只能等出貨或請主管短交結案。可逆：銷售套件拿掉 `auto`、加回手動轉移（套件資料、升版）。分流備忘：pb2 D-04（訂單狀態含手動 `confirmed → shipped`，「拍板：顧問，待使用者確認」）與 pb3 D-07（手動退回 `shipped → confirmed`）原本都待確認，訂單出貨段的狀態轉移由本設計取代（兩份文件已加「依 s2e-b 修訂」註記）。
- **B-12（分流：不必問；主控裁決，待使用者確認）庫存開著時，服務列與沒有品項（手打品名）的列可以手記已出貨量；實物且有品項的列仍只由出貨單計算。** 推薦：是。例：SO-0040 有「齒輪箱 2 台」與「安裝服務 1 次」，倉管出完 2 台後訂單仍是「已確認」；業務在安裝完成後於服務列記 1，訂單自動變「已出貨」。手打品名「驅動軸 3 支」那一列同樣由業務手記。理由：這兩種列轉不了出貨單，不開放手記就永遠到不了「已出貨」（取代 s2e-a 的 B-6）。選錯代價：若服務列不能手記，含服務的訂單都要主管短交結案；若採推薦，業務忘了記服務，訂單會一直停在「已確認」。可逆：庫存套件拿掉 `traceTotals[].where`（升版即可；已記的基準量保留，重新鎖住）。
- **B-13（分流：不必問；主控裁決，待使用者確認）工令多一個「每筆報工都算完工」，「末道工序序號」改名「完工工序序號」：不勾時只有那一道的良品數算完工並入庫（可指定任何一道，不必是最後一道），勾了每筆報工的良品數都算。** 推薦：是。例：烘焙坊的工令沒有製程，勾「每筆報工都算完工」，早班報 200、晚班報 150，各自入庫；機加工的工令有車削、銑削、檢驗三道，完工工序填 3，只有檢驗那道的良品入庫。理由：mg1 的「不限單一末道」；沒有製程的生產很常見，原本強迫填末道工序。選錯代價：若只保留指定工序，沒有製程的公司每張工令要建一道假工序；若採推薦，生管勾錯會讓每道工序都入庫（多算），所以發放後就不能再改這個設定。可逆：生產套件拿掉 `countAllReports`、`finalGood` 公式改回 `IF({opSeq} = {finalSeq}, {goodQty}, 0)`（布林 `IF` 的核心能力留著，不影響）。
- **B-14（分流：不必問；主控裁決，待使用者確認）自動建出的工令數量就是訂單列數量，不扣現有庫存、不看已在生產的量。** 推薦：是。例：SO-0050 訂齒輪箱 10 台，倉庫已有 4 台，系統仍建 10 台的工令，生管自己把它改成 6 台或取消。理由：不做 MRP（§2）；扣庫存要先有預留，否則兩張訂單會扣同一批庫存。選錯代價：若要扣庫存，範圍變成簡易 MRP 與預留（另一段）；若採推薦，生管要逐張檢查自動建出的工令數量。可逆：不留資料包袱，已建的工令照常可改數量或取消；要扣庫存時另開簡易 MRP 段，改 `set` 的數量來源。
- **B-16（分流：不必問，同 B-7；主控裁決，待使用者確認）接受 s2e-b 的新能力（自動轉移、來源適用條件、夥伴觸發事件、`eachWhere`、`via`、`ofRecord`、補連動）在內建各只有一個用途，第二個用途等 s3c 與階段 5。** 推薦：是（接受）。例：s2e-b 只有銷售訂單會自動轉「已出貨」；採購單依已進貨量自動轉「已到貨」要等 s3c 的已進貨量。理由：都是訂單到出貨必需的能力，設計上沒有銷售或生產的特例；測試用一組與銷售、生產無關的套件跑過另一種形狀（T-B9）。選錯代價：若要求 s2e-b 內就有第二個內建用途，要多做一份採購或客服的套件改動；若採推薦，鐵則 3 的第二個內建用途延後到 s3c。可逆：s3c 接第二個用途時若發現機制有銷售假設，修核心；已知的兩個形狀限制列在 §5.2。
- **B-17（使用者裁決 2026-12-03）內建積木包升級時，舊版手動轉移和新版的自動轉移衝突：客戶沒改過的舊轉移自動移除；客戶改過（群組、簽核等任何屬性）就擋下整個升級並說明原因，請客戶先刪或改掉那條轉移再升級。** 例：客戶把「已出貨 → 已確認」改成要經理簽核，升級銷售積木包 1.4.0 → 1.5.0 時跳出說明（訊息鍵 `autoReplacesCustomized`），客戶刪掉那條轉移後再升級。不採「客製也自動移除」（會悄悄拿掉客製）與「保留客製、跳過自動轉移」（同一版積木包在不同客戶行為不一致）。這是「升級遇到客戶客製」的先例。
- **拆段（T-41；分流：不必問；主控裁決，待使用者確認）** s2e-b 拆成 b1（格式 16）、b2（格式 17）兩次上線。使用者感覺得到的差別只有「訂單自動轉已出貨」比「訂單確認建工令」早一段上線。可逆：合併成一段只要把 b2 的格式改 16、兩段的步驟依序做完再合併。

### 10.5 技術類（s2e-b，主控裁決）

27. **T-27 建工令由生產的 `fromSales` 以夥伴觸發事件宣告，不做成對整合。** `orderLine` 就在同一個整合；pb1 的整合轉換已是同方向（來源夥伴、目標自己）；夥伴觸發事件只能 `create` 擁有者的模組。否決：銷售宣告（要引用別的整合的欄位，必須成對）；成對整合（兩半一起安裝、卸除、目錄對帳，規模大一截）。
28. **T-28 完工入庫由生產新增整合 `toInventory` 宣告**（s2c 原本的方向），邊界重劃 §5 表的「寫在庫存」依此修訂。入庫倉要掛在工令上，只有生產能替工令加欄位；`stockOut` 是同一方向的先例。否決：庫存以夥伴觸發事件宣告（入庫倉沒地方放，只能每筆報工手選或用預設倉，後者是新的業務政策常數）。
29. **T-29 夥伴觸發事件不要求夥伴同意（沒有 `accepts` 類的鍵）。** 它不寫夥伴資料；夥伴受的影響（操作可能被 fail closed 擋、記錄被事實鎖）寫進開啟預覽與手冊；匯入套件的整合預設 `Disabled`、要管理員逐一啟用（s2c §7）就是同意的關卡。否決：夥伴在狀態機或模組上宣告 `acceptsTriggers`（多一組格式與調和規則，內建兩份都是我們自己的套件，價值低）。若之後第三方套件出現，再加。
30. **T-30 `eachWhere` 是 pb1 D-09 條件的陣列（且、依序、短路）加 `onEmpty`。** 一個條件不夠（要先排除服務再判斷供應方式，服務沒有供應方式），通用規則條件太大；`onEmpty: fail` 讓 fail closed 是宣告的一部分，不是全域行為。
31. **T-31 `$row` 寫追溯時，已有未取消目標追溯到該列就略過。** 補連動時避免與手動挑列重複；正常觸發不會遇到。用「未取消」判斷，已取消的工令不算（可以再建）。
32. **T-32 `via` 只讀一層、系統讀取、讀不到給空值由目標必填擋下。** 同 pb1 D-11 的理由；不另加「讀不到就失敗」的旗標（目標必填已經擋）。
33. **T-33 `ofRecord` 不擴充上游唯讀守衛。** 原文寫「加 `ofRecord` 時同一處擴充」，重判後兩條路徑都不碰鎖定上游（§4.6）。
34. **T-34 `AutoTransitionStage` 用 Order 10，檢查改 11、任務 12、任務規則 13。** 自動轉移要在履約寫回後、檢查前；Order 9 的階段之間不保證順序（T-21），不能放在 9。改三個常數的成本低於「8.5」之類的重新編號（`Order` 是整數）。簽核後盾在 Order 9 看不到自動轉移的寫入，所以本階段自己對簽核中的表頭 fail closed。
35. **T-35 自動轉移四條驗證**（兩端非唯讀、非取消、非鎖定、`to` 非起始；一狀態一個；沒有進入 `to` 的手動轉移與 `to → from`；本模組不是履約來源的狀態判斷模組；沒有事件以這一對為觸發），整合安裝時跑後兩條。否決：允許手動推進（原第 47 項）。
36. **T-36 歷程三欄（`Cause`、`OperationId`、`TriggerRecordId`）與 `Note` 在 b1 一次建好**（migration `FulfillmentFlow`），b2 只寫資料；三欄經請求範圍的歷程來由狀態寫入（V-B1 讀出現在沒有管道）；不做 `catchUpOffset`（§10.1 第 9 項）。
37. **T-37 來源適用條件只決定基準量鎖不鎖，不改來源合計**；判斷用的欄位失效時 409，不當成「不適用」。理由：事實不歸零（原則 1）；把失效當不適用會放寬手記（fail open）。
38. **T-38 事實鎖例外只放行「既有列的履約欄位輸入」**，其他欄位與保存值相同才算沒改；前端只送改過的列。否決：已記帳表頭整個開放明細（破壞事實鎖）。
39. **T-39 卸除只在刪除夥伴時、同一交易自動做，不做獨立端點。** s2c §5.7 的「移除整合先用停用」照舊；成對整合不做之後，需要卸除的只有「別人掛在被刪積木包上的整合」。
40. **T-40 補連動入口是記錄層級的按鈕（記錄回應帶 `catchUp`）＋候選 API，不做清單頁。** 補連動是少見的補救；做清單頁要先有積木包管理畫面（階段 5）。
41. **T-41 s2e-b 拆成 b1（格式 16）、b2（格式 17）**，修正前估計各約 2.4k～3.3k、3.5k～4.6k 行，不拆約 5.9k～7.9k（§9.3）。b1 先做：它解掉已上線功能的已知限制（pb3 已知限制 6、s2e-a B-6、Demo 已知差異），而且與生產無關、風險低。使用者裁決 2 只定了 s2e-a、s2e-b 兩段，再拆是交付粒度的判斷；2026-12-02 domain-advisor 分流判「不必問」，主控裁決照推薦，待使用者確認（§10.4「拆段」）。修正輪（§12.10）後改成 b1 約 2.9k～3.9k、b2 約 4.0k～5.5k；修正輪 2（§12.11）後是現行估計 b1 約 3.1k～4.3k、b2 約 4.1k～5.7k（§9.3、T-48）。
42. **T-42 事件編輯器保存時保留它看不懂的新鍵**（沒帶保留、帶了不同 400），避免設計器存一次就把整合事件改壞成 `itemConflict`。
43. **T-43 `AppExporter` 排除任何整合登記的事件**（不只自己的整合），否則匯出銷售會帶出生產的夥伴觸發事件。
44. **T-44 完工入庫依每筆報工、不依工令完工。** 庫存即時，可分批出貨；工令完工是生管的結案判斷。

以下是 2026-12-02 審查修正輪（§12.10）的技術裁決：

45. **T-45 自動轉移的手動攔截放在 `WorkflowEnforcer.CheckAsync`、排在一般 `wf.Find`／找不到轉移分支之前，以 `auto` 定義辨識正反兩方向；手動與系統身分都擋，只放行自動轉移執行器對「指定記錄＋方向」的授權，其他未定義轉移在授權範圍內照舊 400；回 409（改走 Conflict 錯誤碼）；`PermittedTransitionsAsync` 伺服器端排除 `auto` 轉移**（審查 M1、複審 R1，主控裁決）。理由：系統沒有轉移端點，改既有記錄的狀態都經 `UpdateRecordHandler` → `CheckAsync`；只在前端略過會讓 MCP、API、事件 `update` 效果繞過；反向不是存下來的轉移，不先辨識就會先撞一般 400。匯入只新增、受起始狀態限制，不新增匯入更新（複審 R3）。否決：用 `system.Active` 判斷（事件與外掛也是系統身分，會被放行）；改成 400（§5.9 原意是 409，和其他「規則不允許這個操作」的衝突一致）。
46. **T-46 布林欄位當 `IF` 條件做成核心公式能力**（審查 M3，主控裁決，b2）：只能在 `IF` 條件位置，null 視為 false。否決：整數 0／1 旗標（使用者體驗差）；下拉比字串（引擎也不收，擴充更大）。
47. **T-47 補連動的前提與執行共用「這次會建立的列」函式；候選 API 用 `after` 游標、不回 `total`、單次最多掃 500 筆；請求實作 `IRecordWriteRequest`**（審查 M5、建議 6）。否決：前提只看「有沒有沒事實的列」（被 `eachWhere` 排除的列也沒事實，恆成立）；逐筆判斷後回精確 `total`（要掃完全部來源記錄）。
48. **T-48 b2 修正後上緣約 5.7k（修正輪 2 後），仍不再拆**（主控判斷，待確認）：內部五個 commit 各自全綠，增量多是測試；再拆要多一次格式升版與合併。切點備好（b2-3 完工入庫獨立成 b3，§9.3）。
49. **T-49 自動轉移在所有整批重算後評估**（審查建議 1）：掛在 `TraceTotalRecompute.RecomputeModulesAsync`，涵蓋重開、升級、刪除積木包、卸除；非重開的歷程 `Cause = recompute`。另外 `SyncTraceSourcesAsync` 的 `Sig()` 納入 `WhereJson`（審查 M2），升級只改 `where` 也會更新來源列並重算。Stage 與整批重算共用同一個執行器（複審 R2，T-50）。
50. **T-50 自動轉移執行器共用、授權單筆、失敗分流**（複審 R2）：`AutoTransitionStage` 與整批重算共用 `AutoTransitionExecutor`；授權與 `HistoryCause` 只包住單筆狀態寫入、離開即還原；自動轉移失敗（寫入失敗、簽核中、寫入後檢查違規）丟專用例外，穿過調和 savepoint 與重開、升級、刪除的外層，整筆 409 回滾；既有的「履約依賴失效回 `MessageRef?`」照舊（log、警告、`Blocked`），兩類不混用；管線外寫完後跑同一個檢查評估器。否決：擴大 `system.Active` 的豁免（重開 M1 後門）；沿用 `MessageRef?` 回值（會被降成 log 或警告，升級／刪除照樣成功）；管線外不跑檢查（自動轉移後的狀態會繞過檢查）。管線外的檢查由協調者在整批寫入完成後統一跑，取轉移前與轉移後兩邊的組（§4.9「管線外的狀態後檢查」，複審 2 R2-a、R2-b）；否決：單筆執行器逐筆寫完就檢查（交換狀態的整批合法變更會被誤擋）、只看寫後所在的組（離開 `where` 或改組鍵時漏驗原組）。
51. **T-51 卸除用完整項目集合規劃**（複審 R4）：`DeletePlanner` 新增卸除集合輸入，只豁免集合內的啟用狀態與互相引用，集合外引用照常阻擋；預檢與執行同一個規劃函式，不先停用欄位。否決：逐欄直接跑既有規劃（乾淨的整合也被 `FieldActive` 與 `derive` 擋住）；忽略該模組全部阻擋（漏掉使用者引用）。
52. **T-52 一般檢查違規維持 400**（複審 R5）：`CheckStage` 照現行回 `ServiceResult.Invalid`，不為測試把檢查改成 Conflict；只有自動轉移在管線外的失敗（含寫入後檢查違規）是 409（T-50）。

## 11. 風險與已知限制

- **新增的核心能力仍多**（可手選追溯、推得、履約、`fulfills`、兩個寫入階段、鎖定旗標）。V1 不成立時 s2e-a 停在 a1；V4 不成立時守衛要分散到各 handler，風險是漏路徑。
- **上游改品項：** 訂單明細被工令追溯後仍可改品項（已確認訂單本來就可改明細）；工令保留選列當時推得的品項，不自動更新。要擋或連動，留給 s2f 訂單變更單。
- **改來源要重開工令：** 工令有報工後不能改來源明細（B-3）；選錯要取消重開。
- **為訂單做的半成品、零件工令掛不上訂單：** 選了訂單明細後品項由明細推得，所以工令品項一定等於訂單列的品項。替某張訂單先做的半成品或零件（品項不同）只能開成備庫工令，系統裡看不出它是為哪張訂單做的。多層 BOM 排在 s4p，屆時補「為某訂單生產」的追溯（B-1 的附帶限制）。**（2026-12-05：[s4p 設計](2026-12-05-s4p-production-purchase-planning-design.md) §10.6 改成工令的參考欄位 `forOrder`「為訂單」，單一訂單時 MRP 自動填，只供查詢與篩選，不改履約語意。）**
- **`accepts` 不符時整個整合停擺：** 例如管理員匯入改過的銷售積木包、不小心把庫存從已出貨量的 `accepts` 拿掉，庫存的「參照銷售訂單」整合整個 `Blocked`：出貨明細的來源訂單明細欄位、「訂單轉出貨單」都停，不只是已出貨量不再累計（§10.3 T-26）。整合頁會顯示原因 `IntegrationTraceTotalNotAccepted`，改回後重試即恢復。
- **服務品項：** 庫存開著時服務列的已出貨量是 0、不能手記，到 s2e-b（B-6）；s2e-a 的 Demo 交付說明照寫（§7）。s2e-b1 以來源適用條件解決（§4.12、B-12）。
- **Demo 的已出貨訂單：** 手動標成已出貨、已完成但沒有出貨單的訂單，已出貨量是 0，到 s2e-b 補齊（§7）。s2e-b1 補齊（§7.1）。
- **生管要有銷售的讀取權：** 挑選訂單明細要銷售的 Read（查詢群組），否則挑選清單是空的、寫入 400；由管理員對應群組，不代授。
- **上游唯讀守衛的邊界：** 只看直接上游：報工沖銷（追溯到工令，不直接追溯到訂單）會改變已完成訂單的 `producedQty`，不被擋，`producedQty` 不驅動任何狀態。結案後新增、過帳下游讓履約量增加，照常允許（原第 67 項）。採購單 `closed` 沒有重開轉移、不標旗標（§2 延後）。有受保護資料時標了旗標的狀態機幾乎不能調整。
- **重算量：** 履約重算是同步的，一次寫入影響的列數與下游筆數成正比；目標擁有者重開時的整批重算與列數成正比，大量資料時要量測。
- **刪除比以前嚴：** 已取消的下游也擋刪上游；明細列被追溯後不能刪；商機、報價、潛在客戶被轉換後也不能刪。
- **設計器不能改履約與挑選設定：** 客戶要調整得匯出改檔再匯入（同 pb1 D-17）；其中挑選條件屬業務政策，使用者 2026-12-02 裁決先列已知限制（B-8），與 `refGuard` 的編輯介面一起做（#202）。
- **鐵則 3 的第二個用途在 s3c：** 可手選明細追溯與鎖定旗標在 s2e-a 各只有一個內建用途（B-7）。
- **舊資料庫不升級：** 重建才套用 s2e。

**s2e-b 新增：**

- **新核心能力仍多**（自動轉移、適用條件、夥伴觸發事件、四個事件鍵、布林 `IF`、補連動、卸除）。門檻 V-B1、V-B3 已由審查讀程式確認成立（§9.3），剩下的可行性項目都有不放寬權限的備案。
- **確認後訂單鎖住：** 生產開著、訂單有自製品時，確認後只能改狀態與可手記的已出貨量；改單要取消重開（先取消工令）或等 s2f 訂單變更單（§10.1 第 8 項）。沒建出工令的訂單不鎖。
- **夥伴觸發事件的副作用落在夥伴：** 生產的整合被阻擋（`Blocked`）時，業務確認訂單會被擋；品項沒填供應方式時也會被擋（B-10）。訊息指出原因，但修的人（管理員、品項管理員）不是被擋的人。
- **自動建出的工令擁有者是業務：** 生產權限範圍設成「只看自己的」的生管看不到；內建與 Demo 的生管範圍是「全部」。
- **不扣庫存的建工令：** 自動工令數量等於訂購量（B-14），庫存夠的也照建，生管要檢查。
- **完工認定設定錯：** 「每筆報工都算完工」勾在有多道工序的工令上會讓每道都入庫；發放後不能改，只能沖銷報工、取消重開。
- **補連動要人記得：** 積木包關閉期間漏掉的連動不會自動回補，也沒有清單頁；只能從記錄頁的按鈕或 API 候選清單找（T-40）。先取消盤點調整再補連動會被負庫存擋（§10.1 第 9 項）。
- **自動轉移只有一對狀態：** 沒有「部分出貨」狀態；短交要主管結案。簽核中的訂單足量時會擋下出貨過帳（內建沒有簽核，客戶自己加簽核時才會碰到）。
- **設計器不能改的新設定：** 自動轉移、適用條件、`eachWhere` 同 s2e-a 的限制（B-8、#202），要匯出改檔再匯入。
- **半成品工令仍掛不上訂單**（s2e-a 的 B-1 附帶限制，s4p；2026-12-05：改由工令的參考欄位 `forOrder` 補，見 [s4p 設計](2026-12-05-s4p-production-purchase-planning-design.md) §10.6）。
- **先開生產、後開庫存：** 既有已發放而沒有入庫倉的工令，下一次被寫入（含報工對它的更新）時會被入庫倉檢查擋下，要逐張補倉；檢查逐張分組，不影響其他工令（§4.11）。
- **夥伴觸發事件讀夥伴欄位不看欄位權限：** 管理員啟用整合即同意；第三方套件若抄價格欄位到權限較寬的模組，看得到的人會變多（§4.10）。
- **自動轉移的形狀限制：** 一個狀態只能在一個自動轉移、條件只能看明細；採購的狀態鏈、發票的表頭金額條件做不到，s3c 回頭驗（§5.2）。
- **刪除夥伴更容易被擋：** 擁有者端有人用整合欄位建了檢視、報表、規則，刪除夥伴會列出這些引用要先移除（§4.15）。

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

### 12.9 s2e-b 細化（2026-12-02，自動駕駛背景 worker）

依 main `abf68fc7`（s2e-a 已上線、格式 15）的程式現況細化 s2e-b，原設計（`f98dee72`）的 §4.6、§4.9、§5.2、§5.3 依新邊界重判。

| 項 | 怎麼改 | 位置 |
|---|---|---|
| 範圍與拆段 | s2e-b 寫成完整範圍；建議拆 b1（自動轉移、適用條件，格式 16）與 b2（建工令、完工入庫、事件能力、事實鎖例外、補連動、卸除，格式 17） | 開頭、§9.1、§9.3、T-41 |
| 自動轉移 | 原 §4.9 沿用並刪 MES 部分；新增 Order 10 階段與檢查以後改號、簽核中 409、驗證第 4 條含夥伴觸發事件、pb3 D-07 退回轉移移除、短交結案 | §4.9、T-34、T-35 |
| 建工令誰宣告 | 生產 `fromSales` 以夥伴觸發事件宣告，不做成對整合 | §4.10、T-27、T-29 |
| 完工入庫 | 生產新增 `toInventory`；不限單一末道改成工令「每筆報工都算完工」＋完工工序序號；依每筆報工入庫 | §4.11、T-28、T-44、B-13 |
| `ofRecord` | 規格寫完；上游唯讀守衛不需擴充（原文作廢） | §4.6、T-33 |
| 服務品項 | 來源適用條件 `traceTotals[].where` | §4.12、T-37、B-12 |
| 事實鎖例外 | 已記帳表頭只放行既有列的履約欄位輸入 | §4.13、T-38 |
| 補連動 | 記錄層級按鈕＋候選 API；不做沖抵盤點調整 | §4.14、T-40、B-15 |
| 整合卸除 | 只在刪除夥伴時同一交易做，不做獨立端點 | §4.15、T-39 |
| 格式、套件、migration、訊息 | 格式 16／17 新鍵表；套件逐檔；migration `FulfillmentFlow`；訊息鍵四語與片段 | §5.1、§5.7～§5.10 |
| 權限、Demo、手冊 | s2e-b 的權限與 fail closed、可寫死清單；Demo 每張已出貨訂單有履約來源、生產劇本接手自動工令；手冊段落 | §6、§7.1 |
| ERP 對照與宗旨 | Odoo、SAP 對照與開關組合；鐵則 1～6 | §8.6、§8.7 |
| 驗收 | T-B1～T-B9、T-S1、T-S15～T-S24；可行性 V-B1～V-B8 | §9.3 |
| 裁決 | 行為類 B-9～B-16（待確認）、技術類 T-27～T-44；舊判斷「留 s2e-b」的去向 | §10.3、§10.4、§10.5 |
| 同步修訂 | 上游設計加「依 s2e-b 修訂」註記：邊界重劃 §5（完工入庫寫在生產）、s2c §3.1（夥伴觸發事件）、pb3 D-07 與已知限制 2、6 | 各該文件 |

GitHub #202（挑選條件不能在設計器改）：s2e-b 的自動轉移、適用條件、`eachWhere` 屬於同一類限制，s2e-b 不做編輯介面；要不要把這幾個鍵寫進 #202 的範圍由主控決定。#204（s2e-a 補測缺口）、#205（設計器把明細轉換改成只轉表頭時 `fulfills` 消失）：s2e-b 不碰轉換定義與 s2e-a 的那幾條測試，不併入。

### 12.10 s2e-b 審查修正（2026-12-02，自動駕駛背景 worker）

審查報告必修 M1～M6、建議 9 條，全部採用；V-B1、V-B3、V-B6、V-B8 依審查從程式讀出的答案改成定案。使用者 2026-12-02 裁決 B-9、B-15（照推薦）；domain-advisor 分流 B-10～B-14、B-16 與拆段判「不必問」。

| 項 | 怎麼改 | 位置 |
|---|---|---|
| M1 手動擋自動轉移 | 攔截點改成 `WorkflowEnforcer.CheckAsync`，手動與系統身分都擋、只放行 `AutoTransitionStage` 的專屬旗標；409 改走 Conflict 錯誤碼；`PermittedTransitionsAsync` 排除 `auto` | §4.9「權限與操作者」「寫入」「與手動轉移的衝突」、§5.9、§5.10、§6、T-45；T-B2(7) |
| M2 升級時 `where` 不落地 | `SyncTraceSourcesAsync` 的 `Sig()` 納入 `WhereJson` | §4.12「持久化」、§5.10、T-49；T-B3(6) |
| M3 `countAllReports` 公式 | 公式引擎擴充：布林欄位只當 `IF` 條件、null 視為 false，進 b2-3；備案改寫 | §4.11、§5.2、§5.10、§9.3 b2-3、V-B8、T-46；T-B10（新增） |
| M4 入庫倉檢查 | `groupBy: ["workorder.no"]`、`count`、`where`、`lte 0` | §4.11、§5.7；T-S19 |
| M5 補連動前提 (b) | 改成「扣掉 `eachWhere` 排除、已有事實、已有追溯的列後至少一列會建立」，判斷與執行共用函式 | §4.14、T-47；T-B7(2) |
| M6 卸除的其他引用 | 每個整合欄位跑欄位層 `DeletePlanner`，使用者建的引用列成阻擋 | §4.15、§5.10、§6、§11；T-B8(5)(6) |
| 建議 1 管線外重算 | 評估掛在 `TraceTotalRecompute.RecomputeModulesAsync`；新 `Cause = recompute` | §4.9、§5.8、§5.9、§5.10、T-49；T-B2(14) |
| 建議 2 事件設計器 | 驗證第 4 條也放進 `EventValidator` | §4.9、§5.10；T-B1(2) |
| 建議 3 讀取不 409 | `manualTraceFields` 判斷不到就不列入 | §4.12、§6；T-B3(4) |
| 建議 4 升級 diff | `UpgradeItems` 不把夥伴觸發事件列成移除，加測試 | §4.10、§5.10；T-B1(7) |
| 建議 5 讀夥伴欄位權限 | 寫明不受夥伴欄位權限約束，啟用即同意 | §4.10、§6、§7.1、§11 |
| 建議 6 補連動請求 | 實作 `IRecordWriteRequest`；候選 API 改 `after` 游標、不回 `total`、單次最多掃 500 筆 | §4.14、§5.10、T-47；T-B7(6)(8) |
| 建議 7 泰越 | 主表 9 鍵補泰文、越南文 | §5.9 |
| 建議 8 鐵則 3 形狀限制 | §5.2 註明狀態鏈與表頭條件兩個限制（追蹤票由主控開） | §5.2、§8.7、§11 |
| 建議 9 `groups` | 「改空」改成「維持空」 | §5.7 |
| V-B1、V-B3、V-B6、V-B8 定案 | 可行性表改寫並附說明；V-B6 確認現在是擋，§4.15、T-S24 是新工作且適用已上線的庫存 `fromSales`；b1-1、b2-1 改成鎖住讀出的行為 | §4.9、§4.10、§4.15、§9.3；T-S24 |
| 使用者裁決 B-9、B-15 | 移到 §10.1 第 8、9 項；§7.1 與手冊寫明「只有建出工令的訂單才會鎖」與兩步順序；B-15 理由改成「兩步可達、發生頻率低」 | §4.14、§7.1、§10.1、§10.3、§11 |
| 分流 B-10～B-14、B-16、拆段 | 標「主控裁決，待使用者確認」，每條附可逆方式；B-10 改共用主檔設計的供應方式段、手冊提醒；B-11 註明 pb2 D-04、pb3 D-07 由本設計取代 | §10.4、§7.1；上游文件 |
| 依賴與規模 | b2 依賴 b1（migration、T-S21、T-S23）；規模 b1 約 2.9k～3.9k、b2 約 4.0k～5.5k，b2 推薦不再拆、切點備好 | 開頭、§9.1、§9.3、T-41、T-48 |
| 自查順修 | §7.1 Demo 失敗分支「沒有入庫倉時報工 409」改成檢查的 400；§5.1 註明布林 `IF` 沒有新鍵 | §7.1、§5.1 |
| 同步修訂 | 上游加「依 s2e-b 修訂」註記：共用主檔設計（供應方式空值改成擋確認）、pb2 D-04（手動 `confirmed → shipped` 由自動轉移取代） | 各該文件 |

### 12.11 跨家族複審修正（2026-12-02，自動駕駛背景 worker）

複審（相對 `5afad8be`）判 M2、M3、M5 完整，M1、M4、M6 方向正確但接點未閉合；仍需修 R1～R5、建議 3 條，全部採用。業務裁決（B-9、B-15、§10.4 標記、b1 → b2 拆段）不動。

| 項 | 怎麼改 | 位置 |
|---|---|---|
| R1 反向轉移不在查找結果內 | `CheckAsync` 在一般 `wf.Find`／找不到轉移分支之前以 `auto` 辨識正反兩方向；沒授權 409、有授權只允許這一對；其他未定義轉移在授權範圍內照舊 400 | §4.9「攔截點」、V-B1 說明、§5.9、§5.10、§6、T-45；T-B2(3)(7) |
| R2 管線外的授權與失敗 | Stage 與整批重算共用 `AutoTransitionExecutor`；授權與 `HistoryCause` 只包單筆寫入、離開即還原；自動轉移失敗丟專用例外，穿過調和 savepoint 與外層整筆 409，與履約依賴失效的警告分開；管線外寫完跑檢查評估器 | §4.9「寫入」「管線外的失敗傳遞」「管線外的狀態後檢查」「寫入管道」、§5.9、§5.10、§6、§9.3 b1-2、T-49、T-50；T-B2(15)(16) |
| R3 匯入沒有更新功能 | 匯入只新增、受起始狀態限制，不新增匯入更新；409 改以直接 API／MCP 驗 | §4.9「匯入」、§6、T-45；T-B2(7) |
| R4 卸除規劃的豁免範圍 | `DeletePlanner` 新增卸除集合輸入，只豁免集合內的啟用狀態與互相引用；集合外引用照常擋；預檢與執行同一份規劃，不先停用欄位 | §4.15、§5.10、§9.3 b2-4、T-51；T-B8(1)(5) |
| R5 檢查失敗的 HTTP | 一般檢查違規維持 400：T-B2(12)、T-B7(8) 改 400；T-S19 的 W0 拆成非完工報工 400、完工報工 409 | §5.9、T-52；T-B2(12)、T-B7(8)、T-S19 |
| 建議：T-S15 | 先取消出貨回到「已確認」再驗手動推進，另驗手動退回 | T-S15 |
| 建議：T-B3(6) | 明寫用 manifest version 更高、移除 `where` 的版本升級，不拿舊版降版 | T-B3(6) |
| 建議：T-41 舊估算 | 舊數字標「修正前」，列出兩輪修正後的估計 | T-41 |
| 規模 | b1 約 3.1k～4.3k（中位約 3.7k）、b2 約 4.1k～5.7k；b2 仍推薦不再拆，切點拆後 b2 約 2.7k～3.8k | 開頭、§9.3、T-41、T-48 |
| 複審 2 R2-a、R2-b（主控補，2026-12-02） | 管線外檢查由協調者在整批寫入完成後統一跑，取轉移前後兩邊的組、Failure 也算失敗；單筆執行器不跑檢查；T-B2(16) 補成功與例外各驗還原，新增 T-B2(17)(18) | §4.9「管線外的狀態後檢查」、T-50；T-B2(16)(17)(18) |

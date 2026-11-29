# pb3 採購與庫存 Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** 採購積木包 `purchase` 成立、進銷存改成庫存 `inventory` 2.0.0、採購轉進貨與訂單轉出貨改成庫存的整合轉換（只轉實物列）、刪除生產的出貨單與 `stockOut`、新的共用主檔「送貨地址」`address` 與訂單／出貨單的送貨地址、採購與庫存數量 3 位小數；Demo、手冊、官網、README 跟著改。

**Architecture:** 全部是積木包資料、Demo 種子與測試的改寫，不加平台機制、不加 migration、不升格式（維持 13；送貨地址主檔用 7）。平台能力用 pb1、pb2、rf1 已上線的：整合欄位、整合轉換 `integrations[].conversions[]`（含 `lines`、`lines.where`）、`lineTrace`、取消類狀態、`parentFilter`、`refGuard`、轉換留白提示。整合事件生命週期的測試先搬到測試專用套件（TD-02），才刪 `stockOut`。

**Tech Stack:** .NET 8、EF Core（SQLite／PostgreSQL）、MediatR、xUnit；Vue 3＋Quasar、vitest；靜態官網 `site/`。

**Spec:** `docs/superpowers/specs/2026-11-29-pb3-purchase-inventory-design.md`（以下「設計」；D-xx、TD-xx、PB3-xx 都指這份；「pb0～pb2 上線後的差異」一節優先於「現況盤點」表）。現況證據：`.tmp/implement/pb3/scout.md`（本機，不進 git）。

## Global Constraints

- 格式：`purchase`、`inventory`、`sales`、`production` 都是 `formatVersion: 13`；`address` 是 `formatVersion: 7`、`manifest.kind: "master"`（照 `contact.app.json`）。`app.schema.json` 不改。
- 版號（D-01、TD-01）：`purchase` 1.0.0、`inventory` 2.0.0、`address` 1.0.0、`sales` 1.1.0、`production` 2.1.0。
- 名稱四語（D-01）：採購／Purchasing／การจัดซื้อ／Mua hàng（圖示 `shopping_cart`）；庫存／Inventory／คลังสินค้า／Kho hàng（圖示沿用 `inventory`）；送貨地址／Delivery addresses／ที่อยู่จัดส่ง／Địa chỉ giao hàng（圖示 `local_shipping`）。描述只列本積木包的模組；生產的描述拿掉「出貨」。
- 模組 key（D-02）：採購 `pur-po`、`pur-po-line`（`code` 沿用 `po`、`po-line`）；庫存 `inv-*` 不動；送貨地址 `master-address`（`code` `address`，符號 `address/address`，`extensible: true`，分區「主檔」）。報表、列印、簽核流程、事件、檢查、效果、狀態選項代號都不改（`.claude/rules/app-packages.md`）。
- 選單分區（D-02）：採購單、採購明細在「採購」；倉庫、進貨單、進貨明細、出貨單、出貨明細、盤點調整單、調整明細、庫存異動都在「庫存」。
- 整合（D-05、D-06）：都宣告在**庫存**（擁有者）的 `integrations[]`，`onPartnerClosed: "skip"`。
  - `fromPurchase`：`with: [{ id: "purchase", modules: ["po", "po-line"] }]`；整合欄位 `receipt.fromPo`「來源採購單」（參照 `purchase/po`，`readOnly`、`showInList`）、`receipt-line.sourceLine`「來源明細」（`relation: "lineTrace"`，參照 `purchase/po-line`，`readOnly`、`showInList`）；整合轉換 `inv-po-to-receipt`「採購單轉進貨單」：`source: "purchase/po"`、`target: "receipt"`、`sourceStates: ["confirmed"]`、表頭 copy 供應商（**不複製倉庫**）、明細 `quantity` `qty→qty`、copy `item`、`itemName`、`unit`、`price`、`where: { via: "purchase/po-line.item", field: "item/item.itemType", in: ["goods"] }`。包內的 `receipt.fromPo`、`receipt-line.sourceLine` 基本欄位與頂層轉換 `inv-po-to-receipt` 刪除。
  - `fromSales`：`with: [{ id: "sales", modules: ["order", "order-line"] }]`；整合欄位 `shipment.fromOrder`「來源訂單」（參照 `sales/order`，`readOnly`、`showInList`、`isFilterable`）、`shipment-line.sourceLine`「來源明細」（`lineTrace`，參照 `sales/order-line`，`readOnly`、`showInList`）；整合轉換 `inv-order-to-shipment`「訂單轉出貨單」：`source: "sales/order"`、`target: "shipment"`、`sourceStates: ["confirmed"]`、表頭 copy `customer`（Task 4 再加四個送貨地址欄位）、明細同上、`where: { via: "sales/order-line.item", field: "item/item.itemType", in: ["goods"] }`。
  - 寫法範例：`backend/tests/DynamicModules.WebAPITests/Dynamic/AppTestPackagesConversion.cs`（`Fields`、`ConversionJson`）；夥伴符號 `<夥伴 id>/<模組 code>[.<欄位>]`，目標用本包 `code`。執行期經 `IntegrationConversionGate.IsUsableAsync`（整合不是 Active 時轉換當不存在：沒按鈕、`POST` 404）。
- 群組（D-12）：
  - 採購 `buyer`「採購人員」、`manager`「採購主管」（對採購單、明細照現在進銷存 buyer、manager 的權限）、`viewer`「採購查詢」（採購單與明細讀＋列印＋**看價**；品項唯讀＋看價；往來對象、聯絡人唯讀）。
  - 庫存 `buyer`「庫存採購」（進貨單讀增改；出貨、盤點、異動唯讀）、`keeper`「庫存倉管」、`manager`「庫存主管」、`viewer`「庫存查詢」，權限照現況扣掉採購單；送貨地址：倉管、主管讀增改，採購、查詢唯讀。
  - 銷售 `viewer`「銷售查詢」改成訂單與明細讀＋列印＋**看價**、送貨地址唯讀；銷售業務、主管對送貨地址讀增改。
  - 送貨地址主檔 `steward`「送貨地址管理員」全權限（只有它能刪）。
  - 英泰越照 pb2 D-10 的原則加積木包名稱前綴。
  - Demo 對應：採購 `buyer→purchasing`、`manager→ops-manager`、`viewer→warehouse`；庫存不變（`buyer→purchasing`、`keeper→warehouse`、`manager→ops-manager`、`viewer→inv-viewer`）；銷售 `viewer→warehouse`（原 `planner`）；送貨地址 `steward→mis`。`AdjustSalesOrderPermissionsAsync` 照 `qa`、`floor` 的做法替 `planner` 補一列訂單與明細唯讀、不看價（讀出既有列再合併，不取代）。
- 數量（D-13）：`po-line.qty`、`receipt-line.qty`、`shipment-line.qty`、`adjust-line.qty`、`move.qty`、品項貢獻 `safetyStock` 的 `scale` 2 → 3；金額公式維持 `scale: 0`。
- 依賴（D-14）：採購 `requires.masters` 往來對象、聯絡人、品項（含款式照現況）；庫存往來對象、品項（含款式照現況）、送貨地址（Task 4 才加），**拿掉聯絡人**；銷售加送貨地址（Task 4）；生產不變。
- 訂單狀態機（D-07）：銷售訂單加轉移 `shipped → confirmed`，`groups: ["manager"]`。
- 正式程式不寫死積木包 id（宗旨檢查 6）；`DemoCatalog` 常數是唯一允許的地方（新增 `PurchaseAppId = "purchase"`、`AddressMasterId = "address"`）。
- 繁中可見文字逐字照設計：「採購單轉進貨單」「訂單轉出貨單」「來源採購單」「來源訂單」「來源明細」「送貨地址」「收件人」「收件電話」「送貨地址內容」「使用中」「停用」「送貨地址管理員」「此欄位必填」「小數最多 3 位」「庫存不足，不能出庫」「訂單轉出貨單：來源單據目前的狀態不能轉換」「送貨地址必須屬於本單的客戶」「目標記錄的狀態不符，不能選」「送貨地址已清空，因為客戶改了」「送貨地址台中廠已不屬於晨曦機械，沒有帶到出貨單」。最後四句由核心既有模板組字（`RefParentMismatch`、`RefStateMismatch`、`dynamic.reference.parentCleared`、`ConvertParentDropped`），欄位標籤要讓組出來的句子逐字吻合。「庫存不足，不能出庫」若與 `inv-no-negative-stock` 現行訊息不同，以現行訊息為準並回報。
- 既有核心行為（寫測試時照它，不改產品程式去配合計畫）：轉換超過剩餘量回 **409**（`ConversionQuantityStage`，`ConflictAsync`）；轉移不在狀態機回 `WorkflowNotAllowed`、群組不符回 `WorkflowNotPermitted`（`WorkflowEnforcer`）；採購單「草稿 → 已確認」要簽核，只能經送簽端點（金額低於門檻直接確認，`InventoryRig` 有輔助方法）；已出貨的出貨單取消只有庫存主管能做（Demo 是 `ops01`）；自製（匯入）套件的整合開啟後預設停用，內建套件才自動啟用（`OpenApp`、`AppUpgrader`）。
- 同代號整合：庫存的 `fromSales` 與生產的 `fromSales` 同名（唯一鍵是 AppId＋Code），測試撈整合時一律同時比 AppId 與 Code。
- 改名對照（使用者看得到的 Demo 名稱與區塊）：庫存四語名稱的舊值「進銷存」「ระบบซื้อขายและคลังสินค้า」「Mua bán và tồn kho」全部換新（積木包名稱、群組前綴、貢獻區塊名稱、介面文字）；庫存對品項、款式的貢獻區塊名稱「進銷存」改「庫存」；Demo 使用者 `ops01` 的顯示名「進銷存主管」改「庫存主管」；Demo 群組「進銷存管理組」（`ops-manager`）改「營運管理組」、「進銷存查詢組」（`inv-viewer`）改「庫存查詢組」（四語跟著改，代號不變）；簽核節點用到群組名的跟著改。前端 vitest 的假資料（`MainLayout`、`HomePage`、`menu-nav`、`ApprovalPanel`、`ReassignDialog`、`ApprovalActionLog`、`ModuleListPage` 的 spec）是任意字串，**刻意保留**，不改。
- 後端照 `.claude/rules/backend.md`、積木包照 `.claude/rules/app-packages.md`：改套件或種子前 grep 既有斷言（`AppCatalogChecks`、`SeedDataTests`、`Demo` 命名空間各情境測試）。動 `backend/apps/*.app.json` 的 task 不並行（Task 1～5 依序）。
- 測試只跑窄範圍：`dotnet test backend/tests/<專案> --filter "FullyQualifiedName~<類名>"`；改到積木包或種子時擴大到 `AppCatalogChecks`、`SeedDataTests`、`Demo` 命名空間。WebAPI 全套、gate 只由主控跑。前端 `bunx vitest run <路徑> --maxWorkers=2`、`bun run typecheck`。
- 公開 repo：Demo 資料全部虛構；計畫、程式、文件不寫公司名稱、個人絕對路徑、內網 IP；不出現單一產業專屬內容。
- git：逐檔 `git add`，不用 `-A`／`.`、不 `--no-verify`；commit 訊息 Conventional Commits（繁中描述），結尾附 attribution 兩行（主控在派工 prompt 給）。

## Review Focus

1. 鐵則 4：只開採購／只開庫存／只開銷售／只開生產時，任何欄位、規則、帶值、檢視、報表、列印、儀表板都不指向未開啟的積木包；採購不參照倉庫。→ Task 2 `PurchaseOnly_PoWorks_NoWarehouse_NoConversions`（PB3-06）、Task 3 `InventoryOnly_ManualReceiptAndShipment`（PB3-07）、`SalesOnly_NoShipment`（PB3-14）、`ProductionOnly_NoShipment_ReopenWorks`（PB3-15）
2. 整合不代授權限：倉管沒有銷售查詢 → 轉換 404、出貨單筆數不變；有銷售查詢 → 讀得到訂單與單價、改訂單 403、轉換列出。→ Task 3 `KeeperWithoutSalesViewer_ConversionNotFound`（PB3-17）、`KeeperWithSalesViewer_ReadsNotEdits_SeesConversion`（PB3-16）
3. 看價與單價複製（TD-04）：倉管以銷售查詢轉出的出貨明細單價等於訂單單價，不是品項參考售價。→ Task 3 `OrderToShipment_KeeperCopiesOrderPrice`
4. 夥伴關閉：採購關閉後 `fromPurchase` Suspended、轉換 404、追溯保留；銷售關閉後出貨明細改量仍受剩餘量約束。→ Task 2 `PurchaseClosed_ConversionGone_TraceKept`（PB3-08）、Task 3 `SalesClosed_ShipmentLineStillBoundByRemaining`
5. 整合事件生命週期不失覆蓋（TD-02）：搬家後的測試逐案對應原案例，刪 `stockOut` 前全綠。→ Task 1 對照表＋Step 3 的案例數核對（新案例數＝舊案例數－刪除清單）；內建套件開啟即自動啟用的覆蓋由 Task 2 `PoToReceipt_GoodsOnly_WarehouseRequired`（開內建採購與庫存後 `fromPurchase` 直接 Active）承接
6. 送貨地址：上層過濾＋參照守衛同時生效、舊值未變動照存、轉換以訂單快照為準不被主檔現值覆蓋、地址改屬別家時留白並提示。→ Task 4 `Order_InactiveAddress_Rejected_OldValueKept`（PB3-19B）、`Order_OtherPartnersAddress_Rejected`（PB3-21）、`OrderToShipment_SnapshotNotOverwritten`（PB3-26）、`OrderToShipment_AddressMoved_BlankWithNotice`（PB3-25）
7. 群組新建不撞名：空資料庫依序以「新建」開啟銷售、採購、庫存不回「已有同名的群組」。→ Task 4 `OpenSalesPurchaseInventory_GroupNames_NoClash`（PB3-29）
8. 數量第三位：庫存不可為負看得到 0.001 的差。→ Task 2 `NegativeStock_SeesThirdDecimal`（PB3-28）

---

### Task 1: 整合事件生命週期測試搬到測試專用套件（TD-02）

**Files:**
- Create: `backend/tests/DynamicModules.WebAPITests/Dynamic/AppTestPackagesEvents.cs`：兩個測試專用套件（格式 13）。夥伴 `test-stock`：倉別 `s-bin`（名稱）、異動 `s-move`（品名 `item` 文字、倉別參照、數量小數 3、類別下拉、日期、單號文字），`ledgers` 讓 `s-move` 可沖銷（照 `inventory.app.json` 的 `move.reverses`），檢查「依品名＋倉別加總不得為負」。擁有者 `test-shipper`：單據 `t-ship`（單號、品名文字、數量、狀態 draft→shipped→cancelled，cancelled 帶取消類旗標）；整合 `toStock`：`with: [{ id: "test-stock", modules: ["s-bin", "s-move"] }]`、整合欄位 `t-ship.stockBin`、事件「過帳建異動」「取消沖銷」、整合內檢查「已過帳必須有品名」，形狀照現在 `production.app.json` 的 `stockOut`（`mes-stock-out`、`mes-stock-out-cancel`、`mes-stock-item-required`）。用字照 `NoBusinessWordsTests` 的精神，不用庫存、出貨等業務詞當程式識別字以外的說明。
- Create: `backend/tests/DynamicModules.WebAPITests/Dynamic/IntegrationEventLifecycleTests.cs`：`MesInventoryIntegrationTests.cs` 的案例逐案改用上面兩個套件（匯入自製套件的寫法照 `IntegrationConversionTests.cs` 的 `SetupAsync`）。
  - 自製套件的整合開啟後預設**停用**：開啟輔助在兩邊都開好後先 Enable 整合；原案例「開啟後就是 Active／Waiting」的斷言改成「Enable 之後是 Active／Waiting」，另加一條 `ImportedOwner_IntegrationStartsDisabled` 固定自製套件預設停用；逐條列在對照表。
  - 原 mes-copy 案例（擁有者匯出再匯入成複本）改成匯出 `test-shipper`、匯入成複本，保留原斷言。
  - 原範本夥伴案例（夥伴標成範本）改成 `test-stock` 標成範本（`MarkAsTemplate` 的既有寫法）。
- Modify: `backend/tests/DynamicModules.WebAPITests/Dynamic/AppUpgradeIntegrationTests.cs`：用到 `stockOut` 的案例改用 `test-shipper`／`test-stock`；升版改走匯入新版（照 `IntegrationConversionTests` 的 `UpgradeOwnerAsync` 寫法），不再讀內建目錄版號；升級新增的整合同樣預設停用，斷言照這個前提改寫並在對照表註明。
- Delete: `MesInventoryIntegrationTests.cs` 裡只驗 MES 出貨單本身的案例（例如 `OnlyMes_IsWaiting_AndShipmentsStillWorkWithoutStockFields`），在結果檔列出刪了哪些、由 PB3 哪個案例取代（Task 3 的 `ProductionOnly_NoShipment_ReopenWorks`、`InventoryOnly_ManualReceiptAndShipment`）。
- 本 task **不改任何產品程式與內建積木包**；`MesInventoryIntegrationTests.cs` 搬完後整檔刪除。

**Interfaces:**
- Produces: `AppTestPackagesEvents.ShipperPackage(...)`、`AppTestPackagesEvents.StockPackage(...)`（參數化版號與欄位，供升級案例替換）；`IntegrationEventLifecycleTests` 類別。

- [ ] **Step 1:** 列 `MesInventoryIntegrationTests` 與 `AppUpgradeIntegrationTests` 中用到 `stockOut`／`stockWarehouse`／`production`／`inventory` 的每個案例，落檔 `.tmp/implement/pb3/td02-map.md`（舊案例名 → 新案例名，或「刪除：只驗 MES 出貨單，由 PB3-xx 取代」）。
- [ ] **Step 2:** 寫兩個測試套件與新類別；舊類別先保留，新舊兩邊都跑綠。
- [ ] **Step 3:** 刪舊類別；`AppUpgradeIntegrationTests` 改完跑綠。核對案例數：新類別的測試數（`dotnet test --list-tests` 計數）＝舊類別測試數－刪除清單筆數＋新增的 `ImportedOwner_IntegrationStartsDisabled`，數字寫在結果檔。`grep -n 'stockOut\|stockWarehouse' backend/tests` 只剩 Task 3 會刪的產品端斷言（列在結果檔）。
- [ ] **Step 4:** 跑 `IntegrationEventLifecycleTests`、`AppUpgradeIntegrationTests`、`IntegrationConversionTests`、`NoBusinessWordsTests`。commit `test(整合): 整合事件生命週期改用測試專用套件，不再依賴生產出貨扣庫存`。

### Task 2: 採購積木包成立、進銷存改庫存、採購轉進貨跨積木包（D-01～D-05、D-12～D-14 的採購與庫存部分；PB3-01、02、04～06、08、27、28 的後端）

**Files:**
- Create: `backend/apps/purchase.app.json`：從 `inventory.app.json` 搬出模組 `po`、`po-line`（key 改 `pur-po`、`pur-po-line`、分區「採購」），**刪除 `po.warehouse`**；採購單狀態機、兩條規則、簽核流程 `inv-po-large`、`inv-po-medium`（備援群組改 `manager`「採購主管」）、報表 `invPoStatus`、`invPurchaseBySupplier`（`shareWith` 改 `buyer`、`manager`、`viewer`，讓 Demo 倉管在「庫存與採購儀表板」看得到這兩張）、列印 `inv-po-sheet`（拿掉「預定入庫倉」那一格）；群組照 Global Constraints；貢獻往來對象、聯絡人、品項（含款式）照現況改成採購的群組（區塊代號 `purchase`、名稱「採購」四語）；`po-line.qty` scale 3。
- Modify: `backend/apps/inventory.app.json`：名稱「庫存」四語、2.0.0、描述；刪採購單、明細與上述搬走的項目；群組名照 Global Constraints；分區照 Global Constraints；品項、款式貢獻區塊名稱「進銷存」改「庫存」四語；泰越舊名全部換新；包內 `receipt.fromPo`、`receipt-line.sourceLine`、頂層轉換 `inv-po-to-receipt` 刪除，改成整合 `fromPurchase`（Global Constraints）；`requires.masters` 拿掉聯絡人、對聯絡人的貢獻刪除；數量 scale 3；儀表板、報表 `shareWith` 跟著群組。
- Modify: Demo（本 task 結束時 Demo 測試要綠）：
  - `DemoCatalog`：`PurchaseAppId`；開啟順序 客戶開發、銷售、生產、採購、庫存、品質檢驗、活動報名；情境順序 `PurchaseScenario` 緊接在 `InventoryScenario` 之前。
  - `DemoStructure`：採購群組對應；`DemoContext` 加 `Purchase`。
  - `MasterScenario` 的分配原則：原本因進銷存而建的資料，用在採購單的歸採購、用在進貨／出貨／庫存的歸庫存，兩邊都用的兩邊都列。具體：`Needs` 新增 `[PurchaseAppId] = (true, ["buyer01"], -100)`（聯絡人需要移給採購），`[InventoryAppId]` 改成不建聯絡人；供應商的 Apps 改採購＋庫存；`Stock`、`ItemCreators` 等品項清單凡是會出現在採購單的加採購；`MasterScenarioTests` 對這些清單的斷言跟著改。
  - 新 `Scenarios/PurchaseScenario.cs`：擁有 `PoSpec` 清單（靜態、`InventoryScenario` 讀得到）、建採購單、送簽、簽核變化；常數 `inv-po-graph-example` 一起搬。兩個情境裡引用採購單模組的地方（例如 `InventoryScenario.Receive` 的 `ctx.Inventory!.Ids.ModuleKeys["po-line"]`）都改用 `ctx.Purchase`。
  - `InventoryScenario`：照 `PoSpec` 轉進貨（整合轉換 `inv-po-to-receipt`，入庫倉在請求的 `values` 給）、過帳、取消；到貨後才把 `End == "closed"` 的採購單改已結案（以採購人員身分，結案在到貨之後）；pb1 D-19 的實物＋服務列、取消進貨釋放剩餘量照舊；簽核節點用到的群組名跟著改。
  - `DemoDashboards`：「進銷存儀表板」改「庫存與採購儀表板」四語，四份報表不變。
  - `Persistence/Seed/DemoPeople.cs`：`ops01` 顯示名、`ops-manager`、`inv-viewer` 群組名照 Global Constraints「改名對照」；`DemoLoginApiTests`、`SeedDataTests` 對這些名稱的斷言跟著改。
  - `DemoOldCrm`：推導舊版若涉及進銷存，照新 id 改。
- Modify: 測試：所有命中 `inv-po`、`"inventory"` 群組名、「進銷存」名稱、`po.warehouse` 的測試（scout §7 清單；`ItemMasterTests`、`InventoryAppTests`、`InventoryApprovalTests`、`Pb1InventoryPackageTests`、`BuiltInAppsRuntimeTests`、`Pb1PackagesTests`、`BuiltInFlowGraphEquivalenceTests`、`InventoryPackageTests`、`InventoryPoApprovalScenarioTests`、`Pb1DemoSeedTests`、`UpgradeDependencyRulesTests`、`InventoryRig`、`AppsApiTests`、`AppCombinationTests`、`SeedDataTests`、`DemoStructureTests`、`MasterScenarioTests` 等）改成新邊界；斷言內建清單的加 `purchase`。
- Test: `backend/tests/DynamicModules.WebAPITests/Dynamic/PurchasePackageTests.cs`（新）。

**Interfaces:**
- Consumes: 無。
- Produces: 內建 id `purchase`；模組 key `pur-po`、`pur-po-line`；庫存整合 `fromPurchase`、整合欄位 `receipt.fromPo`、`receipt-line.sourceLine`；`DemoCatalog.PurchaseAppId`；Demo 場景 `PurchaseScenario`。

- [ ] **Step 1:** grep 既有斷言（Files 的測試清單、`AppCatalogChecks`、`SeedDataTests`、`Demo` 命名空間），落檔要改的斷言清單。
- [ ] **Step 2: 寫失敗測試**（`PurchasePackageTests`）：
  - `Catalog_PurchaseAndInventoryNames`：內建清單有 `purchase`、`inventory`，四語名稱照 Global Constraints，沒有「進銷存」（PB3-01、03 的採購與庫存部分）
  - `Sections_PurchaseOnlyPo_InventoryHasTheRest`：採購單在「採購」，進貨、出貨、盤點、異動、倉庫在「庫存」，採購單 key `pur-po`（PB3-02 後端）
  - `PurchaseOnly_PoWorks_NoWarehouse_NoConversions`：只開採購；採購單欄位沒有 `warehouse`；建單（甲供應商、A-100 數量 5、金額低於簽核門檻）經送簽端點直接確認，狀態已確認；可做的轉換是空清單（PB3-06）
  - `PoToReceipt_GoodsOnly_WarehouseRequired`：開內建採購與庫存，`fromPurchase` 不用 Enable 就是 Active（內建自動啟用的覆蓋）；已確認採購單 A-100×10＋服務品項×1；轉換清單只有 A-100、剩餘量 10；不送入庫倉 → 400、入庫倉欄位「此欄位必填」、進貨單筆數不變；送主倉、數量 10 → 草稿進貨單供應商同採購單、`fromPo` 是採購單 Id、明細 `sourceLine` 是第 1 列 Id（PB3-04 後端）
  - `PoPrint_HasNoWarehouse`：`inv-po-sheet` 本文沒有 `warehouse`（PB3-05 後端）
  - `PurchaseClosed_ConversionGone_TraceKept`：關閉採購 → `fromPurchase` Suspended、進貨單 `fromPo` 與明細 `sourceLine` 仍是原 Id、轉換 `POST` 404（PB3-08）
  - `PoLine_Qty_ThreeDecimals`：2.125 存檔成功；2.1255 → 400「小數最多 3 位」（PB3-27 後端）
  - `NegativeStock_SeesThirdDecimal`：只開庫存；盤點入庫 1.5；出貨 1.501 過帳 → 400、訊息照 `inv-no-negative-stock`、仍是草稿；改 1.5 過帳成功、庫存 0（PB3-28）
  - `InventoryHasNoContactDependency`：庫存 `requires.masters` 沒有聯絡人
- [ ] **Step 3:** 改兩個套件；`AppCatalogChecks` 綠。
- [ ] **Step 4:** Demo 調整與既有測試改寫；`Demo` 命名空間、`SeedDataTests` 綠。
- [ ] **Step 5:** 跑新測試＋Files 列的既有測試類＋`AppCatalogChecks`；全綠。`grep -rn 'ระบบซื้อขายและคลังสินค้า\|Mua bán và tồn kho\|"inv-po"\|inv-po-line' backend` 0 筆；`grep -rn '進銷存' backend/apps backend/src` 0 筆（`MesProductionScenario` 出貨段的註解 Task 3 會整段刪，Task 2 可跳過）。commit `feat(採購): 採購積木包從進銷存拆出，庫存改名，採購轉進貨改成整合轉換`。

### Task 3: 訂單轉出貨、刪除生產出貨單與 stockOut（D-06～D-08、D-12 的銷售部分、TD-04；PB3-03、07、09～17 的後端）

**Files:**
- Modify: `backend/apps/inventory.app.json`：整合 `fromSales`（Global Constraints；表頭 copy 先只有 `customer`）。
- Modify: `backend/apps/sales.app.json`：1.1.0；`viewer` 改讀＋列印＋看價；訂單轉移 `shipped → confirmed`（`groups: ["manager"]`）。
- Modify: `backend/apps/production.app.json`：2.1.0、描述拿掉「出貨」；刪模組 `mes-shipment`、工令 `shippedQty`、`liveShipments`、規則「工令已有出貨單，請先取消出貨單才能重開」、檢查 `mes-shipment-within-completed`、報表 `mesShipMonthly`、列印 `mes-ship-sheet`、整合 `stockOut`，以及所有引用它們的權限、欄位權限、檢視欄、儀表板、`shareWith`。群組 `sales`、`salesManager` 保留。
- Modify: Demo：`MesProductionScenario` 刪出貨單（含樣品出貨取消）；`DemoStructure` 銷售 `viewer→warehouse`，`AdjustSalesOrderPermissionsAsync` 補 `planner` 唯讀不看價列（合併）；`WithIntegrationFieldsAsync` 的**呼叫保留**（生產 `fromSales` 的 `workorder.order` 還靠它），只拿掉 `stockWarehouse` 相關的部分與註解；`DemoDashboards` 生產儀表板拿掉「月別出貨量」；`DemoPeople.cs` 的 `inv-viewer` 註解改寫（成員不變）。
- Modify: 測試：刪 `ProductionPackageTests.Shipment_ThreeDecimals_StockOutCurrentBehavior`；`MesAppTests`、`MesItemMasterTests`、`EquipmentCareQualityScenarioTests`、`DemoStructureTests`、`MesInventoryScenarioTests` 等命中 `mes-shipment`／`shippedQty`／`liveShipments` 的斷言改成新邊界（Task 1 留下的 `stockOut` 斷言一併收掉）。
- Test: `backend/tests/DynamicModules.WebAPITests/Dynamic/OrderToShipmentTests.cs`（新）。

**Interfaces:**
- Consumes: Task 2 的庫存 2.0.0、`DemoCatalog.PurchaseAppId`。
- Produces: 庫存整合 `fromSales`、整合欄位 `shipment.fromOrder`、`shipment-line.sourceLine`、轉換 `inv-order-to-shipment`；銷售訂單轉移 `shipped→confirmed`。

- [ ] **Step 1: 寫失敗測試**（`OrderToShipmentTests`；倉管是只屬庫存倉管＋銷售查詢的測試使用者，業務、主管各屬銷售業務、銷售主管）：
  - `OrderToShipment_GoodsOnly_RemainingDrops`：已確認訂單 A-100×5 單價 120＋服務品項×1；轉換清單只有 A-100、剩餘 5；出庫倉主倉、數量 3 → 草稿出貨單客戶同訂單、`fromOrder` 是訂單 Id、明細單價 120、金額 360、`sourceLine` 是第 1 列；過帳後主倉 A-100 減 3；再讀剩餘 2；訂單的反向關聯分頁有「出貨單 · 來源訂單」並列出它（PB3-09 後端）
  - `OrderToShipment_KeeperCopiesOrderPrice`：品項 A-100 參考售價與訂單單價不同（例 100 對 120），倉管轉出的明細單價 120（TD-04）
  - `ShipmentLine_OverRemaining_Rejected`：數量改 6 → **409**、訊息照 pb1 現行「超過來源明細的數量：…共 5，轉出合計會是 6」、仍是 3；改 5 成功（PB3-10）
  - `ShipmentPost_InsufficientStock_StaysDraft`：A-200 庫存 2、出貨 3 過帳 → 400 不可為負訊息、仍草稿、庫存仍 2（PB3-11）
  - `CancelShipment_RemainingRestored_Reconvert`：已出貨的 H-1 由**庫存主管**改已取消成功、庫存回到出貨前；剩餘量 5；再轉 5 成功（PB3-12）
  - `DraftOrder_ConversionNotUsable`：草稿訂單的轉換清單有 `inv-order-to-shipment` 但不可用、原因是來源狀態；`POST` 被擋（PB3-13 後端，回應形狀照現行）
  - `ShippedBackToConfirmed_ManagerOnly`：業務把已出貨改已確認 → 400、訊息 `WorkflowNotPermitted`；主管成功；之後剩餘量 2 可轉（PB3-13A 後端）
  - `KeeperWithSalesViewer_ReadsNotEdits_SeesConversion`：讀訂單 200 且有明細與單價；改備註 403；轉換清單列出 `inv-order-to-shipment`（PB3-16）
  - `KeeperWithoutSalesViewer_ConversionNotFound`：只屬庫存倉管 → 轉換 404、出貨單筆數不變（PB3-17）
  - `SalesClosed_ShipmentLineStillBoundByRemaining`：關閉銷售 → 庫存的 `fromSales`（比 AppId）Suspended、轉換 404、出貨明細改超過剩餘量仍 409
  - `InventoryOnly_ManualReceiptAndShipment`：只開庫存；進貨、出貨模組沒有 `fromPo`、`fromOrder`、`sourceLine`；`fromPurchase`、`fromSales` 都是 Waiting；手動進 10 出 4、庫存 6（PB3-07）
  - `SalesOnly_NoShipment`：只開銷售；沒有出貨單模組；已確認訂單的轉換清單沒有 `inv-order-to-shipment`（PB3-14 前半；送貨地址主檔的斷言 Task 4 補）
  - `ProductionOnly_NoShipment_ReopenWorks`：只開生產；沒有出貨單模組；工令沒有 `shippedQty`、`liveShipments`；完工後改回生產中成功（PB3-15）
  - `Catalog_ProductionHasNoShipment`：生產沒有 `mes-shipment`、沒有整合 `stockOut`、描述沒有「出貨」（PB3-01、03 的生產部分）
- [ ] **Step 2:** 改三個套件；`AppCatalogChecks` 綠。
- [ ] **Step 3:** Demo 與既有測試改寫；`Demo` 命名空間、`SeedDataTests` 綠。
- [ ] **Step 4:** 跑新測試＋Files 列的既有測試類＋`SalesPackageTests`、`ProductionPackageTests`、`IntegrationEventLifecycleTests`；全綠。`grep -rn 'mes-shipment\|stockOut\|stockWarehouse\|mes-stock-\|shippedQty\|liveShipments' backend frontend shared` 0 筆。commit `feat(庫存): 訂單轉出貨改成整合轉換，生產不再有出貨單`。

### Task 4: 送貨地址主檔與訂單、出貨單的送貨地址（D-09～D-11、TD-03；PB3-03、14、18～26、29 的後端）

**Files:**
- Create: `backend/apps/address.app.json`：照設計 D-09 的欄位表（`name` 標題、`partner` 參照 `partner/partner` 必填 `onDelete: "restrict"` 可篩選、`recipient`、`phone` 電話、`address` 必填、`status` 下拉 `active`「使用中」／`inactive`「停用」預設使用中可篩選），群組 `steward`；寫法照 `contact.app.json`。
- Modify: `backend/apps/sales.app.json`：訂單表頭在客戶之後加 `shipAddress`（參照 `address/address`、`parentFilter: { sourceField: "order.customer", targetField: "address/address.partner" }`、`refGuard: { field: "address/address.status", in: ["active"] }`、刪除地址時清空、`fill` default：`recipient→shipToName`、`phone→shipToPhone`、`address→shipToAddress`）、`shipToName`、`shipToPhone`（電話）、`shipToAddress`；`requires.masters` 加 `address`；對送貨地址的權限貢獻（業務、主管讀增改，查詢唯讀）。
- Modify: `backend/apps/inventory.app.json`：出貨單表頭同四欄（`sourceField: "shipment.customer"`）；`requires.masters` 加 `address`、權限貢獻（倉管、主管讀增改，採購、查詢唯讀）；刪往來對象貢獻的 `shipAddress` 欄位（往來對象貢獻只剩權限）；`inv-order-to-shipment` 表頭 copy 加 `shipAddress`、`shipToName`、`shipToPhone`、`shipToAddress`；列印 `inv-ship-sheet` 加收件人、收件電話、送貨地址內容。
- Modify: Demo：`DemoCatalog.AddressMasterId`；`DemoStructure` 的主檔群組對應（masterMap）加 `steward→mis`、`MastersAsync` 加送貨地址；`MasterScenario` 建晨曦機械「台中廠」（林志明、04-2355-0101、台中市西屯區工業區一路 10 號）、「高雄倉」（地址「高雄市前鎮區倉儲路 5 號」，收件人電話虛構）、遠見電子「新竹倉」（虛構）；`InventoryScenario` 填 `shipAddress` 的步驟刪除。
- Modify: 測試：`BuiltInAppsMasterTests`、`InventoryPackageTests`、`SharedMasterPermissionTests`、`SharedMasterFreezeTests` 中內建 `shipAddress` 的斷言（`SharedMasterPackages.cs` 測試專用的 `shipAddress` 不動）；`SalesPackageTests.PartnerBlocks_Order` 改「基本資料、客戶開發、銷售」。
- Test: `backend/tests/DynamicModules.WebAPITests/Dynamic/AddressMasterTests.cs`（新）。

**Interfaces:**
- Consumes: Task 3 的 `inv-order-to-shipment`。
- Produces: 主檔 `address`、模組 `master-address`；訂單與出貨單欄位 `shipAddress`、`shipToName`、`shipToPhone`、`shipToAddress`；`DemoCatalog.AddressMasterId`。

- [ ] **Step 1: 寫失敗測試**（`AddressMasterTests`）：
  - `Catalog_AddressMaster_OpensWithSalesOrInventory`：內建主檔有 `address`；只開銷售、只開庫存時都自動開啟；只開採購、只開生產時沒有（PB3-03、14 後半、開關組合表）
  - `PartnerPage_AddressTab_NoInventoryBlock`：往來對象的反向關聯分頁「送貨地址 · 往來對象」列出兩筆；往來對象表單沒有「庫存」區塊、沒有「出貨地址」（PB3-18 後端）
  - `Order_AddressPicker_ParentFiltered_FillsSnapshot`：客戶晨曦機械時候選只有台中廠、高雄倉；選台中廠存檔，三個文字欄位等於地址內容（PB3-19 後端）
  - `Order_InactiveAddress_NotPickable`（PB3-19A 後端）、`Order_InactiveAddress_Rejected_OldValueKept`：新建選停用的高雄倉 → 400「目標記錄的狀態不符，不能選」、筆數不變；停用前就選了的草稿改備註 → 200、送貨地址仍是高雄倉（PB3-19B）
  - `Order_OtherPartnersAddress_Rejected`：晨曦機械選新竹倉 → 400「送貨地址必須屬於本單的客戶」（PB3-21）
  - PB3-20（換客戶清空送貨地址、三個文字保留）是前端 rf1 的既有行為（`DynamicForm.parent.vitest.spec.ts`），不另寫後端測試，靠走查；後端只由上一條保證換客戶後沒清空就存不進去
  - `Order_OneOffAddress_Saves`（PB3-22）
  - `OrderToShipment_CopiesAddress`：出貨單的送貨地址與三個文字等於訂單（PB3-23 後端）；`ShipmentPrint_HasShipTo`：`inv-ship-sheet` 本文含三個文字欄位
  - `OrderToShipment_OneOffAddress`（PB3-24）、`OrderToShipment_AddressMoved_BlankWithNotice`：notices 逐字「送貨地址台中廠已不屬於晨曦機械，沒有帶到出貨單」、`shipAddress` 空、`shipToAddress` 照訂單（PB3-25）、`OrderToShipment_SnapshotNotOverwritten`（PB3-26，TD-03）
  - `OpenSalesPurchaseInventory_GroupNames_NoClash`：空資料庫依序預覽開啟銷售、採購、庫存，建議新建的群組名照 PB3-29 逐字，含「送貨地址管理員」；三個都照新建開啟成功（PB3-29）
- [ ] **Step 2:** 改三個套件、新增主檔；`AppCatalogChecks` 綠。
- [ ] **Step 3:** Demo 與既有測試改寫；`Demo` 命名空間、`SeedDataTests` 綠。
- [ ] **Step 4:** 跑新測試＋改到的既有類＋`ParentFilterConversionTests`、`ParentFilterSaveTests`；全綠。commit `feat(送貨地址): 送貨地址共用主檔，訂單與出貨單選地址、轉出貨帶入`。

### Task 5: Demo 示範出貨與失敗分支（D-15；PB3-30 與各 [ui] 案例的種子）

**Files:**
- Create: `backend/src/DynamicModules.Application/Dynamic/DemoService/Scenarios/ShipmentScenario.cs`：排在採購、庫存、生產之後（`DemoCatalog` 情境順序）；成品先由期初盤點有庫存；從 6 張已確認銷售訂單轉出貨：兩張分兩批出完後業務改「已出貨」、一張只出一部分、一張出貨後取消沖回庫存並重轉、一張含服務列只轉實物列、一張選晨曦機械「台中廠」帶入地址。轉換以 Demo 倉管身分、出貨過帳照狀態轉移；已出貨的取消以庫存主管（`ops01`）身分。
- Modify: `InventoryScenario`：不經訂單的 4 張出貨單留 2 張。
- Modify: 種子（供走查）：
  - 品項：A-100「六角螺絲」（`MasterScenario` 現在只屬銷售）的 Apps 加採購、庫存，走期初盤點每品每倉 500 的既有迴圈；服務列一律用既有 SV-001「安裝服務」，**不新建**服務品項；新增 A-200「法蘭墊片」（實物，屬銷售、採購、庫存），**排除在 500 的期初迴圈外**，另做一張盤點調整讓主倉 A-200 是 2。
  - 單據：已確認訂單 A-200×3 已轉出草稿出貨單（PB3-11）；草稿訂單一張（PB3-13）；已確認訂單 A-100×5 已出貨 3（PB3-13A）；已確認訂單晨曦機械 A-100×5 單價 120＋SV-001×1 未轉（PB3-09）；已確認採購單 A-100×10＋SV-001×1 未轉（PB3-04）；草稿採購單含 A-100（PB3-27）；晨曦機械已確認訂單選台中廠、未轉（PB3-23）。
  - 扣量順序：`ShipmentScenario` 的出貨都在上列走查用單據建好之前完成；走查只驗增減（設計 PB3-09 以 N 記期初）。
  - 轉出貨用的 6 張訂單與上列走查用訂單都在 `ShipmentScenario` 另建（以 Demo 業務身分建、確認），不改 `OrderScenario` 既有訂單。
- Modify: `DemoOldCrm` 的更新頁說明「進銷存」改「庫存」「採購」（`DemoOldCrm` 推導項若有）。
- Test: `backend/tests/DynamicModules.ApplicationTests/Dynamic/Demo/ShipmentScenarioTests.cs`：`Demo_ShipmentsFromOrders`（至少 7 張出貨單有 `fromOrder`、其中一張已取消、該訂單另有重轉的出貨單且該列剩餘 0，PB3-30）、`Demo_SeedsForWalkthrough`（上列各筆存在且狀態正確）、`Demo_KeeperHasSalesAndPurchaseViewer`（`keeper01` 經 Demo 群組 `warehouse` 屬於庫存倉管、銷售查詢、採購查詢，PB3-16 前置）。

**Interfaces:**
- Consumes: Task 2～4 的模組、整合、欄位、`DemoCatalog` 常數。

- [ ] **Step 1:** grep 既有 Demo 斷言（`Demo` 命名空間、`SeedDataTests`、`DemoDataApiTests`），落檔。
- [ ] **Step 2:** 寫上列測試，看它紅。
- [ ] **Step 3:** 改種子。
- [ ] **Step 4:** 跑 `Demo` 命名空間、`SeedDataTests`、`DemoDataApiTests`。commit `feat(demo): 訂單轉出貨、取消重轉、庫存不足與草稿不能轉的示範`。

### Task 6: 手冊、官網、README、介面文字（D-16；與 Task 4、5 平行，另一個 worktree）

**Files:**
- Modify: `docs/manual.md`：所有「進銷存」（§6.7 往來對象區塊與出貨地址改送貨地址主檔、區塊順序「基本資料、客戶開發、銷售」；§7.7 改名稱；§7.8 刪生產出貨單 3 位的已知限制；§9 加設計已知限制 1、3、4、5（每次轉進貨要選入庫倉、不自動帶預設送貨地址、停用地址用狀態擋、地址改屬別家時轉出貨留白）；§10 Demo；積木包簽核小節改採購；更新頁）；加「送貨地址」「訂單轉出貨單」（只從已確認轉、只轉實物、出庫倉在轉換視窗選、分批出完由業務改已出貨、改錯由銷售主管退回）、「採購單轉進貨單」（入庫倉在轉換視窗選）、倉管要加進「銷售查詢」「採購查詢」才轉得了單、生產沒有出貨單（生產與庫存都開時完工入庫上線前成品用盤點調整入庫）；機器翻譯提醒保留、名稱換新。
- Modify: `site/index.html`：「進銷存」卡片拆「採購」「庫存」兩張（各列自己的模組、「可以用了」；卡片排版照 pb2 改成兩欄的現況，四張以上不排成 3＋1）；生產卡片拿掉「出貨」；標語與「挑起點」等處改「客戶開發、銷售、採購、庫存、生產」或同義一般名稱；「進銷存補強」改「庫存補強」。
- Modify: `site/assets/share.js` 的分享文案（同標語改法）。
- Modify: `README.md`、`README.en.md`、`CONTRIBUTING.md`：「進銷存」與其英文名換新。
- Modify: `shared/i18n/{zh-TW,en-US,th,vi}/ui.json` 的 `auth.tagline`、`demoData.description`（維持單行 JSON、四語鍵一致）；前端引用這兩句的 spec 跟著改。
- 本 task 不碰 `backend/`、`frontend/src` 的非 spec 檔。

- [ ] **Step 1:** 改文件；`grep -rn '進銷存\|ระบบซื้อขายและคลังสินค้า\|Mua bán và tồn kho' docs/manual.md site README.md README.en.md CONTRIBUTING.md shared/i18n` 0 筆（或只剩刻意保留、逐筆列在結果檔）。
- [ ] **Step 2:** 跑 `locales.vitest.spec.ts` 與改到的 spec（`--maxWorkers=2`）。commit `docs: 手冊、官網、README 改用採購、庫存與送貨地址`。官網四寬（390、820、1366、1920）與淺色、深色主題由主控驗。

### Task 7: 整合、審查、走查（主控）

- [ ] **Step 1:** Task 6 的 commit cherry-pick 回 `feature/pb3-purchase-inventory`；TD-05 收斂：`grep -rn 'mes-shipment\|stockOut\|stockWarehouse\|mes-stock-\|shippedQty\|liveShipments\|"inv-po"\|inv-po-line\|進銷存\|ระบบซื้อขายและคลังสินค้า\|Mua bán và tồn kho' backend frontend shared site docs/manual.md README.md README.en.md CONTRIBUTING.md` 只剩刻意保留的：前端 vitest 假資料（Global Constraints「改名對照」列的 spec）、`SharedMasterPackages.cs` 的 `shipAddress` 與測試專用套件 `stk` 的「進銷存」名稱、`AppFormat7Tests`／`AppFormat8Tests`／`ApiTestKit` 註解裡的「進銷存」（任意字串）；逐筆列在結果檔。
- [ ] **Step 2:** 整支分支審查（`route.mjs reviewer claude --final`；湊不到別家就同家新 context），必修修完。`formwright-purpose-check` 寫死掃描。
- [ ] **Step 3:** 本機 Demo 走查（`formwright-demo-verify`，四寬 390、820、1366、1920）：PB3-01、02、04、05、09、10、11、13、13A、18、19、19A、20、22、23、27、30；官網四寬兩主題。

### Task 8: 後段：對照驗收與回填（after.md）

- [ ] **Step 1:** 照 lifecycle plugin 的 `skills/implement/references/after.md` 做：驗收對照寫 `.tmp/implement/pb3/acceptance-trace.md`（PB3-01～30 逐案有測試名或走查紀錄）、feature.md 勾選並重算。
- [ ] **Step 2:** 收尾 `formwright-ship`：gate、外洩掃描、fast-forward 推 main；roadmap pb3 ✅、`roadmap-ticket-check.mjs` exit 0、`tower.py landed`。

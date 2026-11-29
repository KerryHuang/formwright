# pb2 銷售積木包 Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** 銷售積木包 `sales` 成立（報價訂單只留一份）、商機轉報價改成整合轉換、工令與品質異常經整合參照銷售訂單、CRM／MES 改名「客戶開發」`crm`／「生產」`production`、工序主檔與通用選項、數量 3 位小數；Demo、手冊、官網、README 跟著改。

**Architecture:** 全部是積木包資料與 Demo 種子的改寫，不加平台機制、不加 migration、不升格式（維持 13）。平台能力全用 pb1 已上線的：整合轉換 `integrations[].conversions[]`、整合欄位、取消類狀態、`lineTrace`。#160、#154（設計 D-14～D-17）已由別班上線（`5019c8c8`、`ed0d6ce9`、`50b908ff`、`959dcf4f`），本段只核對與補缺的驗收測試。

**Tech Stack:** .NET 8、EF Core（SQLite／PostgreSQL）、MediatR、xUnit；Vue 3＋Quasar、vitest；靜態官網 `site/`。

**Spec:** `docs/superpowers/specs/2026-11-29-pb2-sales-package-design.md`（以下「設計」；D-xx、TD-xx、PB2-xx 都指這份）。現況證據：`.tmp/implement/pb2-sales-package/scout.md`（本機，不進 git）。

## Global Constraints

- 格式版本維持 **13**（TD-01：pb2 不加新鍵）。三個積木包 `formatVersion: 13`；`app.schema.json` 不改。
- 版號：`crm` 2.0.0、`sales` 1.0.0、`production` 2.0.0（D-01）。內建目錄不再有 `crm-sales`、`mes`；不留別名（反目標）。
- 名稱四語（D-01）：客戶開發／Customer Development／พัฒนาลูกค้า／Phát triển khách hàng；銷售／Sales／การขาย／Bán hàng；生產／Production／การผลิต／Sản xuất。圖示 `handshake`、`request_quote`、`precision_manufacturing`。
- 模組 key（D-02）：`sales-quote`、`sales-quote-line`、`sales-order`、`sales-order-line`、`prod-workorder`、`prod-wo-op`、`prod-report`、`prod-process`；其餘生產模組（`mes-shipment`、`mes-repair`、`mes-equipment`、`mes-equipment-care`、`mes-equipment-care-part`、`mes-quality`）**維持 `mes-`**；客戶開發 `crm-*` 不動。模組 `code` 沿用（`quote`、`quote-line`、`order`、`order-line`、`workorder`、`wo-op`、`report`、新 `process`）。
- 貢獻區塊（D-18 與改名）：客戶開發的往來對象、聯絡人區塊代號 `crm`、名稱四語「客戶開發」；生產的往來對象、品項、款式區塊代號 `production`、名稱四語「生產」（往來對象區塊只帶權限、不帶欄位）；銷售的往來對象、聯絡人、品項、款式區塊代號 `sales`、名稱四語「銷售」。
- 群組（D-10，含 2026-11-30 補的 `viewer`）：客戶開發 `sales`「客戶開發業務」、`manager`「客戶開發主管」、`designer`「客戶開發產品設計」；銷售 `sales`「銷售業務」、`manager`「銷售主管」、`viewer`「銷售查詢」（訂單、訂單明細唯讀＋列印、不看價）；生產 `sales`「生產業務」、`salesManager`「生產業務主管」、`floor`「現場」、`maint`「設備」、`qa`「品保」、`planner`「生管」。英泰越照同一原則加積木包名稱前綴。
- 轉換：代號 `sales-quote-to-order`（顯示名稱沿用「報價單轉訂單」）、`sales-opportunity-to-quote`（沿用「商機轉報價單」）；`crm-quote-to-order`、`crm-opportunity-to-quote`、`mes-quote-to-order` 刪除。整合轉換的規則（pb1 交接）：宣告在擁有者（銷售）的 `integrations[].conversions[]`，`source` 是夥伴（客戶開發）的模組、`target` 是擁有者的模組；表頭與明細的追溯欄位都必須是整合欄位；copy 的 `from` 與 `via` 只能用夥伴欄位；執行期經 `IntegrationConversionGate.IsUsableAsync`（整合不是 Active 時轉換當不存在：記錄頁沒按鈕、POST 回 404）。範例：`backend/tests/DynamicModules.WebAPITests/Dynamic/IntegrationConversionTests.cs`、`AppTestPackagesConversion`。
- 不改名的代號：事件、檢查、效果（`effects[].code`）、報表、列印範本代號、狀態選項代號（`.claude/rules/app-packages.md`）。
- 正式程式不寫死積木包 id（宗旨檢查 6）；`DemoCatalog` 常數是唯一允許的地方。
- 不在本段：`ParentFilterSaveTests.Reversal_WithAParentTheOperatorCannotSee_IsStillChecked` 與 D-14 最新使用者裁決的衝突屬 #172，**不改它**。
- 後端照 `.claude/rules/backend.md`、積木包照 `.claude/rules/app-packages.md`：改套件或種子前 grep 既有斷言（`AppCatalogChecks`、`SeedDataTests`、各情境測試）。
- 測試只跑窄範圍：`dotnet test backend/tests/<專案> --filter "FullyQualifiedName~<類名>"`；改到積木包或種子時擴大到 `AppCatalogChecks`、`SeedDataTests`、`Demo` 命名空間。WebAPI 全套、gate 只由主控跑。前端 `bunx vitest run <路徑> --maxWorkers=2`、`bun run typecheck`。
- 公開 repo：Demo 資料全部虛構；計畫、程式、文件不寫公司名稱、個人絕對路徑、內網 IP；不出現單一產業專屬內容（模具業一律不提）。
- git：逐檔 `git add`，不用 `-A`／`.`、不 `--no-verify`；commit 訊息 Conventional Commits（繁中描述），結尾附 attribution 兩行（主控在派工 prompt 給）。
- 繁中可見文字逐字照設計：「交期不得早於訂單日期」「有效期限不得早於報價日期」「此欄位必填」「小數最多 3 位」「此工序累計良品數超過工令數量」「聯絡人必須屬於本單的客戶」。

## Review Focus

1. 鐵則 4：只開銷售／只開生產／只開客戶開發時，任何欄位（彙總、規則、帶值、檢視欄、報表、列印、儀表板）都不能指向未開啟的積木包。→ Task 2 `SalesOnly_OpensAndQuoteHasNoFromOpportunity`、`ProductionOnly_WorkorderAndQualityHaveNoOrder`、`CrmOnly_Opens`（PB2-06、13）
2. 整合不代授權限：商機轉報價時操作者沒有商機 Read → 404、沒有報價 Add → 403；Demo 業務群組同時對到兩個積木包才能走成功路徑。→ Task 2 `OpportunityToQuote_WithoutOpportunityRead_NotFound`、`OpportunityToQuote_WithoutQuoteAdd_Forbidden`
3. 夥伴關閉：客戶開發關閉後轉換回 404、`fromOpportunity` 保留；銷售關閉後工令 `order` 保留、選新訂單回 400（參照目標模組唯讀，TD-04）。→ Task 2 `CrmClosed_ConversionNotFound_FromOpportunityKept`、`SalesClosed_WorkorderOrderKept`、`SalesSuspended_WorkorderOrderNewValue_Rejected`（PB2-05、14）
4. 數量 3 位：工令數量 12.5 的累計良品檢查用小數比較；出貨單 3 位小數扣進銷存庫存異動的現行行為（已知限制 4）寫測試固定。→ Task 3 `Report_DecimalGoodQty_RemainingAndOverLimit`（PB2-16）、`Shipment_ThreeDecimals_StockOutCurrentBehavior`
5. 群組新建不撞名：空資料庫依序以「新建」開啟三個積木包不得回「已有同名的群組」。→ Task 2 `OpenAllThree_CreateGroups_NoNameClash`（PB2-27）
6. 生管、品保、現場經「銷售查詢」才能選訂單：沒加進去時選訂單 400、加了之後成功且看不到價。→ Task 2 `Workorder_OrderPick_RequiresSalesViewer`

---

### Task 1: 改名與新代號（D-01、D-02 的生產部分、D-10 的客戶開發與生產群組名、TD-05）

**Files:**
- Rename: `backend/apps/crm-sales.app.json` → `backend/apps/crm.app.json`；`backend/apps/mes.app.json` → `backend/apps/production.app.json`（`git mv`；csproj 用 `*.app.json` glob，不用改）
- Modify: 兩檔 manifest（id、四語名稱、描述、圖示、版號 2.0.0）；`production` 的模組 key `mes-workorder`→`prod-workorder`、`mes-wo-op`→`prod-wo-op`、`mes-report`→`prod-report` 及檔內所有引用；群組名照 Global Constraints（客戶開發三個、生產 `sales`／`salesManager`）；貢獻區塊照 Global Constraints（客戶開發 `crm`「客戶開發」、生產 `mes`→`production`「生產」）
- Modify: `backend/src/DynamicModules.Application/Dynamic/DemoService/DemoCatalog.cs`（`CrmAppId = "crm"`、`MesAppId` 改名 `ProductionAppId = "production"`，全部引用點跟著改，含 `EquipmentCareScenario`、`DesignCaseScenario`、`MasterScenario`）、`DemoOldCrm.cs`（對 2.0.0 推導 1.99.99）、`DemoStructure.cs`、`DemoDashboards.cs`（「CRM 儀表板」改「客戶開發儀表板」四語）；註解：`backend/src/DynamicModules.Persistence/Seed/DemoPeople.cs:39,41`、`AppService/AppExporter.cs:349`、`backend/src/DynamicModules.WebAPI/DynamicModules.WebAPI.csproj:41`（舊名改一般名稱）
- Modify: 所有測試（scout.md §7 清單）：`"crm-sales"`→`"crm"`、`"mes"`→`"production"`、`mes-workorder`/`mes-wo-op`/`mes-report`→`prod-*`；`AppsApiTests.cs:88` 等斷言內建清單的改新清單；斷言群組名、積木包名稱、區塊名稱的跟著改；`BuiltInAppsMasterTests.cs:226` 排列改 `production`；前端 `ModuleListPage.vitest.spec.ts`、`AppUpgradePage.vitest.spec.ts` fixtures 的 id 與名稱
- 這一 task 報價、訂單仍留在 `crm`（`crm-quote`…）與 `production`（`mes-order`…），Task 2 才搬

**Interfaces:**
- Produces: 內建目錄 id `crm`、`production`；`DemoCatalog.CrmAppId == "crm"`、`DemoCatalog.ProductionAppId == "production"`；生產模組 key `prod-workorder`、`prod-wo-op`、`prod-report`；生產貢獻區塊代號 `production`。

- [ ] **Step 1:** 落檔清單：`grep -rln '"crm-sales"\|"mes"\|mes-workorder\|mes-wo-op\|mes-report\|CRM\|MES\|MesAppId' backend frontend shared`（含英文名稱 `CRM and Sales`、`Manufacturing MES` 與區塊名稱）。
- [ ] **Step 2:** `git mv` 兩檔、改 manifest、模組 key、群組名、貢獻區塊。
- [ ] **Step 3:** 改 Demo 常數、儀表板名、註解、所有測試與前端 fixtures。
- [ ] **Step 4:** 跑：ApplicationTests `--filter "FullyQualifiedName~Dynamic"`；WebAPITests 逐類跑清單內的類（`AppsApiTests`、`AppCombinationTests`、`BuiltInAppsMasterTests`、`BuiltInAppsRuntimeTests`、`AppUpgrade*`、`AppBaselineTests`、`AppTemplateKindTests`、`MesInventoryIntegrationTests`、`MesItemMasterTests`、`MesAppTests`、`MesFlowTests`、`CrmMasterTests`、`CrmSalesAppTests`、`CrmDesignCaseAppTests`、`ItemMasterTests`、`BuiltInMasterRoundTripTests`、`AppTaskToggleTests`、`AppUpgradeLabelTests`、`DemoDataApiTests`、`SharedMasterPackages` 相關）；前端兩個 spec＋typecheck。全綠。
- [ ] **Step 5:** `grep -rn '"crm-sales"\|"mes"\|mes-workorder\|mes-wo-op\|mes-report[^-]' backend frontend shared` 0 筆（`mes-report-progress` 這類事件、檢查代號不改）；`grep -n 'CRM\|MES' backend/apps/crm.app.json backend/apps/production.app.json` 0 筆（大寫字樣都改成一般名稱；`crm-`、`mes-` 小寫代號不算）。commit `refactor(積木包): CRM 與銷售改名客戶開發 crm、MES 改名生產 production`。

### Task 2: 銷售積木包成立、整合、Demo 跟上（D-03～D-10、D-18、TD-04、D-19 的基本改寫；PB2-02 後端、03～14 後端、26 後端、27、28）

**Files:**
- Create: `backend/apps/sales.app.json`（格式 13、1.0.0、`requires.masters` partner、contact、item）：以 `crm` 的報價、報價明細、訂單、訂單明細為底搬過來，模組 key 改 `sales-*`，再照設計「逐欄比對」併入 MES 獨有項：
  - 訂單表頭 `dueDate`「交期」＋規則「交期不得早於訂單日期」；`cancelReason`「取消原因」＋「狀態是已取消時顯示、必填」兩條規則（條件 `opt_cancelled`）；`customer` 改必填；預設清單檢視「全部訂單」；報價規則「有效期限不得早於報價日期」、預設清單檢視「全部報價單」
  - 明細（D-09）：`product`→`item`（參照 `item/item`，**選填**）、`productName`→`itemName`（**必填**）、新增 `itemNo`「品號」；`itemNo`、`itemName`、`unit`、`price` 從品項 `fill` 預設可改；訂單明細 `dueDate`（預設帶表頭交期）；`fromLine` 維持 `lineTrace`
  - 訂單狀態機（D-04）：`draft`（起始）→`confirmed`（業務、主管）→`shipped`→`completed`（唯讀）；`draft→cancelled`、`confirmed→cancelled`（主管）；`cancelled` 唯讀＋`cancelled: true`
  - 捨棄：幣別、明細筆數、品質異常筆數、MES 的「本人」資料範圍
  - 轉換 `sales-quote-to-order`（D-05，明細 copy `item`、`itemNo`、`itemName`、`unit`、`price`；`sourceLineField` `order-line.fromLine`）
  - 整合 `fromCrm`（D-06）：`with: [{ id: "crm", modules: ["opportunity"] }]`、`onPartnerClosed: "skip"`；整合欄位 `quote.fromOpportunity`「來源商機」（refTarget `crm` 的 `opportunity`、readOnly、showInList）；`conversions[]` 一條 `sales-opportunity-to-quote`（表頭轉換、`sourceStates` `proposal`、`negotiation`、copy customer、owner、追溯欄位 `quote.fromOpportunity`）
  - 群組照 Global Constraints：`sales`（讀、新增、修改、列印匯出、看價）、`manager`（再加刪除、核准）、`viewer`（訂單、訂單明細唯讀＋列印、不看價；報價不給）
  - 報表 `orderAmountBySales`、列印範本 `quote-sheet`（明細欄位改 `itemName` 等新代號）從 `crm` 搬來
  - 貢獻（D-18）：往來對象區塊 `sales`「銷售」帶 `creditLevel`「信用等級」、`website`「網站」（從 production 搬來）；聯絡人區塊 `sales`（銷售另外宣告一份，客戶開發保留自己的）；品項、款式區塊從 `crm` 搬來：業務唯讀＋看價、`item/item.cost` 對業務隱藏、主管讀寫
- Modify: `backend/apps/crm.app.json`：刪報價、報價明細、訂單、訂單明細、`crm-quote-to-order`、`crm-opportunity-to-quote`、`orderAmountBySales`、`quote-sheet`（`printTemplates` 沒有項目就照慣例拿掉這個鍵）、`requires.masters` 的 item 與品項／款式貢獻；描述只列客戶開發模組
- Modify: `backend/apps/production.app.json`：刪 `mes-order`、`mes-order-line`、`mes-quote`、`mes-quote-line`、`mes-quote-to-order`、對它們的權限、往來對象貢獻的欄位（區塊只留權限）；`workorder.order` 與 `quality.order` 從基本欄位改成整合 `fromSales` 的整合欄位（D-07：`with: [{ id: "sales", modules: ["order"] }]`、`onPartnerClosed: "skip"`；`workorder.order`「來源訂單」isFilterable＋showInList，`quality.order`「訂單」showInList；**不帶 fill**，D-08）；品質異常兩個檢視「全部品質異常」「未結案的重大異常」的 columns 拿掉 `order`（整合欄位不在模組 fields，`TemplateValidator.cs:156` 會擋；改靠 showInList）；其他引用被刪模組或 `order` 的彙總、規則、檢視、報表、列印、欄位權限一併清掉
- Modify: Demo（本 task 結束時 Demo 測試要綠）：
  - `DemoCatalog.SalesAppId = "sales"`；開啟順序 客戶開發、銷售、生產、進銷存、品質檢驗、活動報名
  - `DemoStructure`：銷售群組 `sales→sales`、`manager→sales-manager`、`viewer→planner`；開啟後替 Demo 的 `qa`、`floor` 群組各補一列銷售訂單與訂單明細唯讀（不看價）的模組權限（模組權限存檔是整份取代，先讀出現有各列再合併送出，不能蓋掉 `sales`、`manager`、`viewer`）；銷售也以推導舊版開啟
  - `DemoOldCrm`：照常推導舊版客戶開發（拿掉列印範本那一項，`printTemplates` 鍵可能不存在要容忍）；新增 `DeriveSales`：列印範本 `quote-sheet` 本文少最後一行備註、版號減一；`DemoStructureTests.cs:128` 的更新項斷言改成銷售含 `printTemplate:quote-sheet`
  - `OrderScenario`：改建銷售訂單，狀態對照 `draft/confirmed/shipping/closed/cancel` → `draft/confirmed/shipped/completed/cancelled`，`salesRep`→`owner`，已取消的填取消原因；明細欄位改 `item`、`itemName` 等
  - `MesQuoteScenario.cs` 刪除；它餵給工令的訂單改由 `CrmScenario` 報價轉出的訂單提供（轉出是草稿，再確認）
  - `CrmScenario`：報價建在銷售、商機轉報價用 `sales-opportunity-to-quote`、報價轉訂單用 `sales-quote-to-order`
  - `MesProductionScenario.cs:41`（`"shipping" or "closed"`）、`QualityScenario.cs:53`（`"draft" or "cancel"`）的狀態篩選改新代號；`order` 指向銷售訂單
  - `MasterScenario`：原屬 CRM、MES 的客戶加上銷售（保留生產、客戶開發的標記，`EquipmentCareScenario` 用 `ForApp(ProductionAppId)` 取客戶）
  - `DemoReports`、`DemoDashboards`：訂單報表改指銷售；客戶開發儀表板引用的「各業務訂單金額（未稅）」改指銷售積木包的報表
- Modify: 引用舊報價訂單的測試（scout.md §7 的 `mes-order`、`mes-quote`、`crm-quote`、`crm-order` 清單，含前端 `ModuleListPage.vitest.spec.ts`）
- Test: 新 `backend/tests/DynamicModules.WebAPITests/Dynamic/SalesPackageTests.cs`、`SalesIntegrationTests.cs`（比照 `AppCombinationTests`、`IntegrationConversionTests`）

**Interfaces:**
- Consumes: Task 1 的 `crm`、`production`、`DemoCatalog.CrmAppId`／`ProductionAppId`、區塊代號 `production`。
- Produces: 內建目錄 `crm`、`sales`、`production`；`DemoCatalog.SalesAppId == "sales"`；銷售模組 key `sales-quote`、`sales-quote-line`、`sales-order`、`sales-order-line`；訂單狀態代號 `draft`、`confirmed`、`shipped`、`completed`、`cancelled`；整合 `sales.fromCrm`、`production.fromSales`；整合欄位 `quote.fromOpportunity`、`workorder.order`、`quality.order`；銷售群組 `sales`、`manager`、`viewer`；`DemoOldCrm.DeriveSales`。

- [ ] **Step 1: 寫失敗測試**（先寫、看它紅）
  - `Catalog_ListsCrmSalesProduction_NotOldIds`、`OpenPreview_CrmSales_Returns404`（PB2-28）
  - `SalesModuleKeys`：銷售模組 key 是 `sales-quote`、`sales-quote-line`、`sales-order`、`sales-order-line`（PB2-02 後端）
  - `OpenAllThree_CreateGroups_NoNameClash`：預覽建議名稱逐字等於 PB2-27 的 12 個（含「銷售查詢」），三者以「新建」開啟都成功（PB2-27）
  - `SalesOnly_OpensAndQuoteHasNoFromOpportunity`：只開銷售，報價欄位沒有 `fromOpportunity`、`fromCrm` 是 `Waiting`；建報價（A-100 數量 2）送審核准、轉訂單成功，新訂單狀態 `draft`、明細 A-100 數量 2、`fromLine` 指向報價第 1 列；改狀態 `confirmed` 成功（PB2-06、PB2-11 後端）
  - `ProductionOnly_WorkorderAndQualityHaveNoOrder`：只開生產，工令、品質異常沒有 `order`、`fromSales` 是 `Waiting`；工令建立成功（PB2-13）
  - `CrmOnly_Opens`：只開客戶開發，商機記錄沒有任何轉換
  - `OpportunityToQuote_FromProposal_CreatesDraftQuote`：C＋S，提案報價階段的商機轉出草稿報價，客戶、負責業務照抄、`fromOpportunity` = 商機 Id；商機的反向關聯分頁含「報價單 · 來源商機」（PB2-03 後端）
  - `OpportunityToQuote_FromQualification_NotConvertible`：需求確認階段，轉換清單回該轉換不可用與狀態原因（PB2-04 後端；畫面字「商機轉報價單：來源單據目前的狀態不能轉換」由走查驗）
  - `OpportunityToQuote_WithoutOpportunityRead_NotFound`（404）、`OpportunityToQuote_WithoutQuoteAdd_Forbidden`（403）（Review Focus 2）
  - `CrmClosed_ConversionNotFound_FromOpportunityKept`（PB2-05：`fromCrm` `Suspended`、Q-1 `fromOpportunity` 不變、轉換 404）
  - `SalesClosed_WorkorderOrderKept`（PB2-14：`fromSales` `Suspended`、W-1 `order` 不變）、`SalesSuspended_WorkorderOrderNewValue_Rejected`（TD-04：選新訂單 400，現行「參照目標模組唯讀」規則）
  - `SalesAndProduction_OrderHasWorkorderAndQualityTabs`：S＋P，訂單的反向關聯分頁有「工令 · 來源訂單」「品質異常 · 訂單」（PB2-12 後端）
  - `Workorder_OrderPick_RequiresSalesViewer`：S＋P，生管不在銷售查詢 → 工令選訂單 400；加進銷售查詢 → 成功、讀訂單看不到價（Review Focus 6）
  - `Order_DueDateBeforeOrderDate_Rejected`（PB2-09）、`Quote_ValidUntilBeforeQuoteDate_Rejected`、`Order_CancelWithoutReason_Rejected_ThenWithReason_Saved`（PB2-10，以銷售主管）、`OrderLine_NoItemNoName_Rejected_NameOnly_Saved`（PB2-07）、`OrderLine_ItemFillsNoNameUnitPrice`（A-100、盒、120、金額 240，PB2-08）
  - `PartnerBlocks_Order`：全開時往來對象區塊依序「基本資料」「客戶開發」「進銷存」「銷售」，銷售區塊有 `creditLevel`、`website`，沒有「CRM」「MES」「生產」區塊（PB2-26 後端）
- [ ] **Step 2:** 寫 `sales.app.json`、改 `crm.app.json`、`production.app.json`；`AppCatalogChecks` 與 Step 1 的套件類測試綠。commit `feat(積木包): 銷售積木包成立，報價訂單只留一份；商機轉報價與工令參照訂單改走整合`（此 commit 允許 Demo 測試暫時紅，下一個 commit 修）。
- [ ] **Step 3:** Demo 照 Files 改；改前 grep 斷言（`DemoGenerationTests`、`DemoStructureTests`、`CrmScenarioTests`、`Pb1DemoSeedTests`、`MasterScenarioTests`、`OrderRepairScenarioTests`、`EquipmentCareQualityScenarioTests`、`MesInventoryScenarioTests`、`DemoDashboardsTests`、`DemoReportsTests`、`SeedDataTests`、WebAPI `DemoDataApiTests`）；數量斷言照新資料改並在 commit 訊息寫為什麼。
- [ ] **Step 4:** 跑 Step 1 新測試＋Task 1 那批類別＋`Demo` 命名空間＋前端 `ModuleListPage.vitest.spec.ts`；全綠。
- [ ] **Step 5:** `grep -rn 'mes-order\|mes-quote\|crm-quote\|crm-order\|crm-opportunity-to-quote' backend frontend shared` 0 筆。commit `feat(demo): 示範資料改用銷售積木包的報價與訂單`。

### Task 3: 工序主檔、通用選項、數量 3 位（D-11、D-12、D-13、已知限制 4；PB2-15、16、17、17A、17B、17C 後端）

**Files:**
- Modify: `backend/apps/production.app.json`：
  - 新模組 `prod-process`（code `process`，分區「生產」；欄位 `no` 代碼必填、`name` 名稱必填標題、`standardHours` 標準工時小數 1 位、`active` 啟用布林預設是；權限：生管讀增改刪，其他生產群組唯讀）
  - `wo-op.process`、`report.process` 從下拉改參照 `process`、必填；`wo-op.process` 帶 `standardHours`→預計工時欄（`fill` 預設可改）
  - 報表 `mesDefectByProcess` 照舊依 `report.process` 分組（引擎對參照欄位分組時標籤用參照標題，`ReportRunner.Output.cs:164-183`，不用改報表定義以外的東西）；列印 `mes-wo-sheet` 的 `{{process}}` 不必改（`PrintRecordHandler.cs:82` 把明細列參照解析成標題）
  - 選項：`report.defectReason` = `dimension` 尺寸不符、`appearance` 外觀不良、`function` 功能不良、`material` 材料不良、`other` 其他；`quality.kind` = `appearance` 外觀、`dimension` 尺寸、`function` 功能、`material` 材料、`other` 其他；`quality.cause` = `man` 人員、`machine` 設備、`material` 材料、`method` 方法、`environment` 環境、`other` 其他（四語）；刪 `quality.rules` 裡三條 `optionFilter`
  - 數量照 D-13：`workorder.qty` 整數→小數 3、`remainingQty` scale 3、`completedQty`／`defectTotal`／`shippedQty` 3、`report.goodQty`／`defectQty` 整數→小數 3、`totalQty`／`finalGood` 3、`shipment.qty`／`doneQty` 整數→小數 3；不改工序序號、末道工序序號、`liveShipments`、工時
- Modify: `backend/apps/sales.app.json`：`quote-line.qty`、`order-line.qty` 小數 3
- Modify: Demo（結束時綠）：`MesProductionScenario` 先建九道工序記錄（備料、裁切、粗加工、精加工、熱處理、表面處理、組裝標準工時 1.5、成品檢驗、包裝；代碼虛構），製程明細與報工改填工序 Id；報工不良原因、品質異常類型與原因改新代號（`QualityScenario`）
- Test: `backend/tests/DynamicModules.WebAPITests/Dynamic/ProductionPackageTests.cs`

**Interfaces:**
- Consumes: Task 2 的 `production.fromSales`、銷售明細。
- Produces: 模組 `prod-process`（`no`、`name`、`standardHours`、`active`）；`wo-op.process`、`report.process` 是參照 `process`；選項代號如上。

- [ ] **Step 1: 寫失敗測試**
  - `ProductionOnly_ProcessListEmpty_CreateAndUse`：只開生產，工序清單空；建「包裝」（PK、0.5）後建製程明細選它，預計工時 0.5（PB2-17C）
  - `WoOp_ProcessFillsStandardHours`（組裝 1.5，PB2-17 後端）、`WoOp_ProcessMissing_Rejected`（「此欄位必填」，PB2-17A 後端）
  - `Options_AreGeneric`：三個下拉的選項代號與繁中標籤依序逐字等於上面清單，沒有毛邊、裂紋、刮傷；套件裡沒有 `optionFilter`（PB2-17B 後端）
  - `Report_DecimalGoodQty_RemainingAndOverLimit`：工令 12.5、一道末道組裝；報工良品 12.25、不良 0.25 → 合計 12.5、已完工 12.25、剩餘 0.25；再報良品 0.5 → 400「此工序累計良品數超過工令數量」（PB2-16）
  - `OrderLine_Qty_ThreeDecimals`：A-100 單價 120、2.125 存檔、金額 255；2.1255 → 400「小數最多 3 位」（PB2-15 後端；金額取整照 `amount` 欄位現行 scale）
  - `Shipment_ThreeDecimals_StockOutCurrentBehavior`：出貨 1.125 經整合扣進銷存庫存異動，斷言現行結果（四捨五入或擋下，先查現況再寫），註解「已知限制 4，pb3 改 3 位後移除」
  - `DefectByProcessReport_GroupsByProcessTitle`：報表分組標籤是工序名稱
- [ ] **Step 2:** 改兩個套件；`AppCatalogChecks` 綠。
- [ ] **Step 3:** Demo 調整，`Demo` 命名空間與 `SeedDataTests` 綠（改前 grep 斷言）。
- [ ] **Step 4:** 跑新測試＋`MesAppTests`、`MesFlowTests`、`MesInventoryIntegrationTests`、`Demo` 命名空間；全綠。commit `feat(生產): 工序改主檔、不良原因與異常類型改通用選項、數量改 3 位小數`。

### Task 4: Demo 示範分支（D-19 的失敗分支；PB2-03、04、10、12、17、18、25 的種子）

**Files:**
- Modify: `backend/src/DynamicModules.Application/Dynamic/DemoService/`：
  - `CrmScenario`：保證有商機「晨曦機械 產線擴充」（提案報價、客戶晨曦機械、負責業務是 Demo 業務帳號，尚未轉報價）與「遠見電子 試產評估」（需求確認）
  - `OrderScenario`：至少一張已確認訂單 SO-B 取消原因空白、一張已取消訂單有取消原因、一張草稿訂單 SO-A（客戶晨曦機械）
  - PB2-18 種子：在晨曦機械下建聯絡人「王雅婷」（`MasterScenario`；目前 Demo 沒有這筆，活動報名裡同名的與會者屬別家，不要混用）；已核准報價 QT-B（客戶晨曦機械、聯絡人王雅婷、一列 A-100 數量 1）；之後把王雅婷改屬遠見電子。**不在種子裡轉訂單**（留給走查）
  - 品項 A-100「六角螺絲」、單位「盒」、參考售價 120 要存在（沒有就在 `MasterScenario` 補）
  - 更新頁：Task 2 的 `DeriveSales` 已讓銷售顯示有新版；確認客戶開發也仍有新版
  - 資料範圍示範（設計 D-19 補充）：`DemoStructure` 開啟後把 Demo 業務群組（`sales`）在銷售訂單（明細跟隨表頭）的資料範圍改成「本人」，主管維持全部（權限存檔整份取代，先讀再合併）；Task 2 改成「業務與主管相同」的測試（`DemoReportsTests`、`DemoDashboardsTests`、`OrderRepairScenarioTests.Orders_ScopeAndPricing`、`DemoStructureTests.Generate_SupplementsPermissions`）改回業務只看到自己的
- Modify: `docs/demo.md`（Demo 劇本裡的 CRM、MES、舊選單說明改新名稱與新邊界；改完拿掉手冊 §22 標題前為舊錨點保留的 `<a id>`）、前端 `DemoDataPage.vitest.spec.ts` 跟著 `demoData.description` 改
- Modify: `shared/i18n/{zh-TW,en-US,th,vi}/ui.json` 的 `demoData.description`：改成開啟的實際積木包（客戶開發、銷售、生產、進銷存、品質檢驗、活動報名），不寫 CRM、MES、不寫錯的數量；維持單行 JSON
- Test: `backend/tests/DynamicModules.ApplicationTests/Dynamic/Demo/`：`Demo_HasOpportunitiesForConversionCases`、`Demo_HasQuoteWhoseContactChangedCompany`、`Demo_OrdersForCancelCases`、`Demo_ProcessesSeeded`（九道、組裝 1.5）、`Demo_SalesAndCrmHaveUpgrades`（PB2-25：兩者都有新版，銷售更新項含列印範本「報價單」）

**Interfaces:**
- Consumes: Task 2、3 的模組 key、選項代號、`DemoCatalog.SalesAppId`。

- [ ] **Step 1:** grep 既有 Demo 斷言（同 Task 2 Step 3 清單）。
- [ ] **Step 2:** 寫上列新測試，看它紅。
- [ ] **Step 3:** 改種子與 i18n。
- [ ] **Step 4:** 跑 `Demo` 命名空間、`SeedDataTests`、`DemoDataApiTests`、`frontend/src/i18n` 的 `locales.vitest.spec.ts`。commit `feat(demo): 銷售、客戶開發、生產的示範分支`。

### Task 5: #160／#154 核對與補測試（D-14～D-17；PB2-19～24）

**Files:**
- Test: `backend/tests/DynamicModules.WebAPITests/Dynamic/SalesIntegrationTests.cs`（Task 2 建的檔）、`ParentFilterSaveTests.cs`、`AppPackageValidation` 類的現有檔或新 `BlockPackWordingTests.cs`

- [ ] **Step 1:** `SalesQuoteToOrder_ContactMovedCompany_BlankWithNotice`：S，已核准報價客戶晨曦機械、聯絡人王雅婷，王雅婷改屬遠見電子後轉訂單、不送 `contact` → 201、`notices` 含逐字「聯絡人王雅婷已不屬於晨曦機械，沒有帶到訂單」、新訂單 `contact` 空值（PB2-18 後端、PB2-20）；`SalesQuoteToOrder_ExplicitMismatchedContact_Rejected`：明確送李家豪（屬遠見電子）→ 400「聯絡人必須屬於本單的客戶」、訂單筆數不變（PB2-19）。
- [ ] **Step 2:** `Reversal_OverrideReferenceValue_Rejected`（加在 `ParentFilterSaveTests`，用 `ParentFilterRig`）：沖銷「分錄二」、`values` 指定聯絡人＝乙一 → 400、錯誤鍵 `values.<聯絡人欄位鍵>`、訊息逐字「沖銷必須精確抵銷原紀錄，這個欄位不能覆寫；只能覆寫說明性欄位（文字、日期、布林、附件等）」、沒有沖銷記錄（PB2-22 步驟 1）。
- [ ] **Step 3:** `Import_IntegrationFieldUnknownModule_SaysBlockPack`：匯入整合欄位 `module: "ghost"` 的自製積木包 → 400、錯誤含「擁有者模組 ghost 不在積木包內」、全部錯誤沒有「套件」（PB2-23）。
- [ ] **Step 4:** 跑新測試＋`ParentFilterSaveTests`（PB2-21 `Reversal_CopiesTheOriginal_EvenWhenTheRelationChanged`、PB2-22 步驟 2）、`AppFormat6Tests`（PB2-24）、`ParentFilterConversionTests`、`BuiltinServerTextTests`；記測試名。commit `test(銷售): 轉訂單聯絡人留白提示、沖銷覆寫與積木包錯誤用詞的驗收測試`。

### Task 6: 手冊、官網、README（D-20；與 Task 2～5 平行，另一個 worktree）

**Files:**
- Modify: `docs/manual.md`（scout §8 行號；§6.7、§7、§10、§17、§18、§22 改新名稱與新邊界；刪「兩者都開啟時選單項目下方多一行小字」那段；:166 機器翻譯提醒保留、名稱換新；寫入：工序主檔、通用選項、數量 3 位、訂單草稿起始、商機轉報價要同時開客戶開發與銷售、工令來源訂單不帶交期（已知限制 1）、訂單上的品質異常改看反向關聯分頁、生管品保現場要加進「銷售查詢」才能選訂單（已知限制 10）；#160 段落別班已補，只核對用語）
- Modify: `site/index.html`（:294-308 卡片改「客戶開發」「銷售」「生產」三張，各自只列自己的模組，狀態「可以用了」；:592 改「從客戶開發、銷售、進銷存、生產挑起點」）
- Modify: `README.md`、`README.en.md`（行 3、25、27、59）、`CONTRIBUTING.md:90`（`:67` 的外部產品名不改）
- 「進銷存」字樣不動（pb3）

- [ ] **Step 1:** 改文件；`grep -nE 'CRM|MES' docs/manual.md site/index.html README.md README.en.md CONTRIBUTING.md` 只剩刻意保留的（外部產品名、`mes-` 代號說明），逐筆列在結果檔。
- [ ] **Step 2:** commit `docs: 手冊、官網、README 改用客戶開發、銷售、生產`。官網四寬（390、820、1366、1920）與淺色、深色主題由主控驗。

### Task 7: 整合、走查、後段（主控）

- [ ] **Step 1:** 把 Task 6 的 commit cherry-pick 到 `feature/pb2-sales-package`；TD-05 收斂：`grep -rn '"crm-sales"\|"mes"\|mes-order\|mes-quote\|crm-quote\|crm-order' backend frontend shared` 0 筆。
- [ ] **Step 2:** 整支分支審查（`route.mjs reviewer claude --final`；湊不到別家就同家新 context），必修修完。`formwright-purpose-check` 寫死掃描。
- [ ] **Step 3:** 本機 Demo 走查（`formwright-demo-verify`，四寬）：PB2-01、02、03、04、07、08、09、10、11、12、15、17、17A、17B、18、25、26；官網四寬兩主題。
- [ ] **Step 4:** 後段：照 lifecycle plugin 的 `skills/implement/references/after.md` 做（驗收對照寫 `.tmp/implement/pb2-sales-package/acceptance-trace.md`、feature.md 勾選與重算）。
- [ ] **Step 5:** `formwright-ship`：gate、外洩掃描、fast-forward 推 main；roadmap pb2 ✅、`roadmap-ticket-check.mjs` exit 0、`tower.py landed`。

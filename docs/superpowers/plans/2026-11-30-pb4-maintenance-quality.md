# pb4 設備保養與品質管理 Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** 設備升成共用主檔 `equipment`、設備保養 `maintenance` 與品質管理 `quality` 兩個積木包成立、設計案改成範本 `design-case`、品質檢驗範本移除、生產與客戶開發瘦身、生產業務群組合併與往來對象依賴拿掉、#124 活動報名升格式；Demo、手冊、官網、README 跟著改。

**Architecture:** 全部是積木包資料、Demo 種子與測試的改寫，不加平台機制、不加 migration、不加新鍵（格式 13；設備主檔用 7）。平台能力用既有的：共用主檔與 `contributions`、整合欄位 `integrations[].fields`、範本 `kind: template`、欄位存取、選項範圍、凍結欄位。唯一可能碰到核心的是「範本替主檔貢獻欄位」（TD-03），Task 1 先用測試專用範本驗，不通過就停下回報主控。

**Tech Stack:** .NET 8、EF Core（SQLite／PostgreSQL）、MediatR、xUnit；Vue 3＋Quasar、vitest；靜態官網 `site/`。

**Spec:** `docs/superpowers/specs/2026-11-29-pb4-maintenance-quality-design.md`（以下「設計」；D-xx、TD-xx、PB4-xx 都指這份；「pb0～pb3 上線後的差異」一節優先於「現況盤點」表）。

## Global Constraints

- 格式：`maintenance`、`quality`、`design-case`、`event-registration` 都是 `formatVersion: 13`；`equipment` 是 `formatVersion: 7`、`manifest.kind: "master"`（照 `item.app.json`，含 `x-translation`）。`app.schema.json` 不改。
- 版號（D-01、D-12b、D-14）：`equipment` 1.0.0、`maintenance` 1.0.0、`quality` 1.0.0、`design-case` 1.0.0、`production` 2.1.0 → 2.2.0、`crm` 2.0.0 → 2.1.0、`sales` 1.1.0 → 1.2.0、`event-registration` 1.0.0 → 1.1.0。一個積木包在本段只升一次，後面的 task 再改同一檔不再加。
- 名稱四語與圖示（D-01 表，逐字）：設備／Equipment／อุปกรณ์／Thiết bị（`precision_manufacturing`）；設備保養／Maintenance／การบำรุงรักษาอุปกรณ์／Bảo trì thiết bị（`build`）；品質管理／Quality／การจัดการคุณภาพ／Quản lý chất lượng（`fact_check`）；設計案／Design cases／โครงการออกแบบ／Dự án thiết kế（`design_services`）。描述照 D-01；設備主檔描述「設備本身的資料：編號、名稱、類別、型號、序號、放置地點；設備保養等積木包可以再加自己的欄位」／"Equipment itself: number, name, category, model, serial number and location; packages such as Maintenance can add their own fields"（th、vi 機翻，`x-translation` 註記）；生產、客戶開發的描述拿掉搬走的模組。英文不用 MES、QMS、CRM 縮寫。
- 模組 `code`／`key`（D-02）：設備主檔 `equipment`／`master-equipment`（符號 `equipment/equipment`，`extensible: true`，分區「主檔」，`titleTemplate` `{no} {name}`）；設備保養 `repair`、`care`、`part`／`maint-repair`、`maint-care`、`maint-care-part`（分區「設備保養」）；品質管理 `quality`／`quality-issue`，`insp-item`、`inspection`、`insp-line`／`quality-insp-item`、`quality-insp`、`quality-insp-line`（分區「品管」）；設計案 `design-case`、`design-drawing`／同名 key（分區「設計」）。簽核與任務規則代號 `design-case-review`、`design-case-intake`、`design-case-draw`、`design-case-confirm`。選項代號、報表代號不改（`.claude/rules/app-packages.md`）。
- 群組（逐字）：
  - 設備主檔 `steward`「設備管理員」全權。
  - 設備保養 `maint`「設備保養人員」、`floor`「設備報修人員」，權限照生產現況（`repair`：`floor` 本群組讀增改、`maint` 全部；`equipment`→貢獻：`maint` 讀增改、`floor` 唯讀；`care`、`part`：`maint` 全部＋看價、`floor` 唯讀）。
  - 品質管理 `qa`「品質管理人員」（品質異常、檢驗三模組全部）、`reporter`「品質管理回報」（品質異常讀＋新增、本群組範圍；檢驗無）、`viewer`「品質管理查詢」（全部唯讀）；對往來對象、品項的貢獻只帶權限，三群組唯讀、不看價、不列印。
  - 設計案 `sales`「設計案業務」、`manager`「設計案主管」、`designer`「設計案設計人員」，權限照客戶開發現況；往來對象貢獻只帶權限（`sales`、`manager` 讀增改、`designer` 唯讀）。
  - 生產：拿掉 `maint`、`sales`、`salesManager`，新增 `viewer`「生產查詢」（工令、報工、製程唯讀；品項、款式貢獻唯讀），`floor`、`qa`、`planner` 名稱不動。
  - 英泰越群組名照 pb2 D-10 加積木包名稱前綴。
- 欄位存取、選項範圍（D-08）：品質管理 `quality.defectRate` 對 `reporter` 隱藏、`quality.critical` 只給 `qa`；責任單位對業務唯讀那條刪除。設計案四條 `designer` 唯讀照搬。
- 整合（D-07）：都宣告在**品質管理**，`onPartnerClosed: "skip"`、沒有 conversions。`fromProduction`：`with: [{ id: "production", modules: ["workorder"] }]`，欄位 `quality.workOrder`「工令」（參照 `production/workorder`、`isFilterable`）；`fromSales`：`with: [{ id: "sales", modules: ["order"] }]`，欄位 `quality.order`「訂單」（參照 `sales/order`、`showInList`）。生產的 `fromSales` 只留 `workorder.order`。寫法照 `production.app.json` 現在的 `fromSales`。整合名稱四語：`fromProduction` 品質異常參照工令／Quality issues refer to work orders／ปัญหาคุณภาพอ้างอิงใบสั่งผลิต／Sự cố chất lượng tham chiếu lệnh sản xuất；`fromSales` 品質異常參照銷售訂單／Quality issues refer to sales orders／ปัญหาคุณภาพอ้างอิงใบสั่งขาย／Sự cố chất lượng tham chiếu đơn hàng bán。同代號整合：品質管理、庫存、生產都有 `fromSales`，測試撈整合時同時比 AppId 與 Code。
- 品項、往來對象參照（D-10）：檢驗紀錄 `inspection.item`「品項」（`item/item`，選填、列表顯示、可篩選），`inspection.target` 改名「批號或單號」；品質異常 `quality.item`「品項」（`item/item`，選填、可篩選）、`quality.partner`「往來對象」（`partner/partner`，選填、可篩選）。
- 依賴：設備保養 `requires.masters` 設備（`equipment`）；品質管理往來對象（`partner`）、品項（`item`）；設計案往來對象；生產只剩品項（含款式）；銷售不變。
- 設備保養對設備主檔的貢獻（D-04）：區塊 `maintenance`「設備保養」，欄位 `lastCareDate`（日期，列表顯示、可篩選）、`cycleDays`（整數，**選填**）、`runHours`（整數，列表顯示、可篩選）。報修、保養的 `equipment` 參照 `{ kind: "module", app: "equipment", key: "equipment" }`，`onDelete` 預設 `restrict`。
- 繁中可見文字逐字照設計與核心既有訊息：「此欄位必填」「完成日期不得早於報修日期」「還有其他資料參照這筆記錄，不能刪除」「範本開啟後屬於你，不提供更新」「欄位「{0}」屬於已關閉的積木包「{1}」，不能修改」。第一句是核心訊息 `MessageText.Required`（必填規則一律回這句，不顯示規則自帶的訊息；2026-11-30 Task 2 查證，PB4-15 也是這句），第二句是積木包現行驗證規則訊息，照搬不改；後兩句是核心訊息（凍結欄位要以看得到該欄位的人操作，否則是 `FrozenFieldHidden`）。
- Demo 對應（D-16、D-12a）：設備主檔 `steward→mis`；設備保養 `maint→maint`、`floor→floor`；品質管理 `qa→qa`、`reporter→floor`、`viewer→planner`；設計案 `sales→sales`、`manager→sales-manager`、`designer→design`；生產 `viewer→sales`、`floor→floor`、`qa→qa`、`planner→planner`。`DemoCatalog` 新增 `EquipmentMasterId = "equipment"`、`MaintenanceAppId = "maintenance"`、`QualityAppId = "quality"`、`DesignCaseAppId = "design-case"`，刪 `QualityInspectionAppId`；`AppIds` 順序：客戶開發、銷售、生產、採購、庫存、設備保養、品質管理、設計案、活動報名。`DemoContext` 新增 `Maintenance`、`Quality`、`DesignCase`（刪 `QualityInspection`）。
- 正式程式不寫死積木包 id（宗旨檢查 6）；`DemoCatalog` 常數是唯一允許的地方。
- 後端照 `.claude/rules/backend.md`、積木包照 `.claude/rules/app-packages.md`：改套件或種子前 grep 既有斷言（`AppCatalogChecks`、`SeedDataTests`、`Demo` 命名空間）。動 `backend/apps/*.app.json` 的 task 不並行（Task 1～5 依序）。
- 改名的機械範圍（TD-04 的兩道 grep，加上群組代號、版號與清單兩道判定；每個 task 的 commit 都要讓這四道對它動到的部分歸零，中間 commit 的測試不能紅）：
  1. `grep -rn 'mes-repair\|mes-equipment\|mes-quality\|crm-design-\|qc-item\|qc-inspection\|"quality-inspection"' backend frontend shared --include='*.cs' --include='*.ts' --include='*.vue' --include='*.json' | grep -v '/bin/\|/obj/\|node_modules'`：Task 6 結束時 0 筆。每個 task 結束時，屬於該 task 的代號 0 筆。
  2. 模組短碼：測試裡經生產（`"production"`、`ProductionAppId`、生產的 rig 或 `Open("production")`）或客戶開發讀 `repair`、`equipment`、`care`、`part`、`quality`、`design-case`、`design-drawing` 模組或 `"quality.…"`、`"repair.…"`、`"equipment.…"`、`"care.…"`、`"design-case…"`、`"state:design-case…"` 符號，逐筆改到新積木包或刪除；結果檔列「檔案：處置」。`DemoTemplatesTests`、`backend/tests/Fixtures/templates/equipment-care.json` 是模組範本（TemplateService），與積木包無關，不動。
  3. **群組代號**：開啟時 groupMap 帶積木包沒有的群組代號會回 400（`AppOpenPlanner.cs:116`「groupMap: 積木包沒有群組 {code}」），刪群組的 task 在同一個 commit 內把所有對照清乾淨。判定：`grep -rn '"maint"\|"salesManager"\|"designer"' backend/tests backend/src --include='*.cs'` 逐筆看，屬於生產（Task 1 的 `maint`、Task 3 的 `sales`／`salesManager`）或客戶開發（Task 4 的 `designer`）對照的 0 筆（已知命中：`SalesRig.cs`、`ItemMasterTests.cs`、`MesItemMasterTests.cs:27`、`MesAppTests.cs:32`、`MesFlowTests.cs`、`AppCombinationTests.cs`、`BuiltInAppsRuntimeTests.cs`、`DemoStructure.cs`；`AppUpgradeCompareTests.cs:94` 只對實際有的群組 skip，看過、不改）；Task 3 的 `sales` 另用「含 production 的對照行」判定（`sales` 在客戶開發、銷售的對照是合法的）。
  4. **版號、內建清單、依賴的斷言**：改版號、新增或刪除積木包、改 `requires` 的 task 在同一個 commit 內改掉對應斷言。判定：`grep -rn '"2\.1\.0"\|"2\.0\.0"\|"1\.1\.0"\|"1\.0\.0"\|"quality-inspection"\|"event-registration"\|"address"' backend/tests --include='*.cs'` 中斷言內建積木包版號、內建清單、主檔清單、生產 `requires` 的逐筆看過（已知：`BuiltInMasterPackagesTests.cs:92`（主檔清單，Task 1 加 `equipment`）、`:198-202`（版號）、`Pb1PackagesTests.cs:18-22`、`AppsApiTests.cs:88`（有序清單，每個新增／刪除積木包的 task 都改）、`AppCatalogChecksTests.cs:178`、`BuiltInAppsMasterTests.cs:72`、`CrmMasterTests.cs:135`（Task 3 改生產 requires）、`MesPackageTests.cs:128-143`（Task 3 刪生產的往來對象貢獻）、`ProductionPackageTests.Options_AreGeneric`（用 `SalesRig` 的 `R.Quality` 讀品質異常選項，Task 2 搬到品質管理）、`AppBaselineTests.cs:66-67`（客戶開發基準群組，Task 4）、`BuiltInMasterPackagesTests.cs:221`（客戶開發往來對象貢獻群組，Task 4））。
- **每個 task 跑的測試**＝Files 列的類別＋本 task 在四道判定命中的每個檔案的類別（不只 Step 裡點名的）；commit 前全部綠。
- 測試只跑窄範圍：`dotnet test backend/tests/<專案> --filter "FullyQualifiedName~<類名>"`；改到積木包或種子時擴大到 `AppCatalogChecks`、`SeedDataTests`、`Demo` 命名空間（`FullyQualifiedName~Dynamic.Demo`）。WebAPI 全套、gate 只由主控跑。前端 `bunx vitest run <路徑> --maxWorkers=2`、`bun run typecheck`。
- 公開 repo：Demo 資料全部虛構；計畫、程式、文件不寫公司名稱、個人絕對路徑、內網 IP；不出現單一產業專屬內容。
- git：逐檔 `git add`，不用 `-A`／`.`、不 `--no-verify`；commit 訊息 Conventional Commits（繁中描述），結尾附 attribution 兩行（主控在派工 prompt 給）。

## Review Focus

1. 鐵則 4：只開設備保養／只開品質管理／只開設計案／只開生產時，任何欄位、規則、檢視、報表、權限都不指向未開啟的積木包；只開品質管理沒有工令、訂單欄位。→ Task 1 `MaintenanceOnly_EquipmentMasterOpens`（PB4-02）、Task 2 `QualityOnly_NoWorkOrderOrOrder`（PB4-08）、Task 4 `DesignCaseOnly_FlowRunsToManagerReview`（PB4-19）、Task 3 `ProductionOnly_ModulesAndGroups`（PB4-17）
2. 共用主檔的貢獻生命週期：貢獻者關閉後欄位唯讀保留（409 凍結、值不變），主檔仍被另一個使用者開著；刪除後貢獻的授權移除；範本也能貢獻。→ Task 1 `TemplateContribution_FrozenAfterClose`（PB4-25）、`TemplateDeleted_ContributionGrantsRemoved`（TD-03）、`MaintenanceClosed_CareBlockFrozen`（PB4-26）
3. 整合不代授權限與夥伴關閉：只在品質管理群組、沒有生產群組的人讀品質異常時工令是 restricted、送工令值被擋；生產關閉後工令值保留、整合 Suspended；`reporter` 看不到別群組的品質異常（404）。→ Task 2 `QualityOnlyUser_WorkOrderNotGranted`、`ProductionClosed_WorkOrderKept`（PB4-11）、`Reporter_SeesOwnGroupOnly`（PB4-14）
4. 權限收窄與放寬都要鎖住：`reporter` 選不到「重大」、讀不到不良率；銷售查詢讀得到訂單的客戶、聯絡人、品項名稱但不能改、品項不看價。→ Task 2 `Reporter_CannotPickCritical_DefectRateHidden`（PB4-13）、Task 3 `SalesViewer_ReadsOrderMasters_NoEdit`（PB4-29）
5. 群組新建不撞名：空資料庫依序以「新建」開啟設備保養、品質管理、設計案、生產不回「已有同名的群組」。→ Task 4 `OpenAllNew_GroupNames_NoClash`（PB4-23）

---

### Task 1: 設備主檔與設備保養積木包、生產拿掉設備四模組（D-03～D-05、D-19 的 TD-03；PB4-02、07、25、26，PB4-04／05／06 的後端）

**Files:**
- Create: `backend/apps/equipment.app.json`（主檔，欄位照 D-03 表：`no`、`name`、`category` 下拉 `machine`／`vehicle`／`instrument`／`it`／`other`（四語標籤：生產設備、車輛、儀器、資訊設備、其他）、`model`、`serialNo`、`location`、`active` 布林預設是；`active` 欄位寫法照 `item.app.json`）。
- Create: `backend/apps/maintenance.app.json`：`repair`、`care`、`part` 三模組從 `production.app.json` 照搬（欄位、四條報修規則、檢視、權限），設備參照改指主檔；`contributions` 一筆對 `equipment/equipment`（D-04）。
- Modify: `backend/apps/production.app.json`：刪 `repair`、`equipment`、`care`、`part` 四模組與 `maint` 群組及它在所有模組、貢獻裡的權限列；升 2.2.0、描述拿掉設備保養與報修（品質異常在 Task 2 刪）。
- Modify: `DemoCatalog.cs`、`DemoStructure.cs`（主檔對照加 `equipment`、`MastersAsync` 加 `equipment`、開啟設備保養、`Maintenance` context、生產對照拿掉 `maint`）、`DemoContext.cs`、`Scenarios/EquipmentCareScenario.cs`、`Scenarios/RepairScenario.cs`：改用 `ctx.Maintenance`；設備記錄建在主檔：模組 key 從 `ctx.Masters` 取（`MastersAsync` 加了 `equipment`），基本欄位用 `ctx.Masters` 的符號、保養貢獻欄位用 `ctx.Maintenance!.Values("equipment/equipment", …)`（TD-05，照 `EquipmentCareScenario` 寫往來對象 `creditLevel` 的 `ctx.Sales!.Values(MasterScenario.PartnerSymbol, …)`；`ctx.Maintenance` 的對照裡有沒有主檔模組 key 先實證）。`DemoReports.cs`：報修、保養的報表 `Spec` 的 `AppId` 改 `DemoCatalog.MaintenanceAppId`（預設是生產）。本 task 只讓情境照原內容跑通；類別、停用等新內容在 Task 6。
- Create: `backend/tests/DynamicModules.WebAPITests/Dynamic/MaintenancePackageTests.cs`、`backend/tests/DynamicModules.WebAPITests/Dynamic/AppTestPackagesAsset.cs`（測試專用範本 `tpl-asset`「資產測試」：`kind: template`、格式 13、`requires.masters` 設備、貢獻區塊「資產」欄位 `acquiredDate` 取得日期（日期）、`acquiredCost` 取得成本（金額）、群組一個 `asset`）。
- Modify: 第二道 grep 命中、屬於設備／報修／保養的測試（至少 `MesAppTests`、`MesFlowTests`、`MesPackageTests`、`EquipmentCareQualityScenarioTests` 的設備部分、`OrderRepairScenarioTests`、`BuiltInAppsRuntimeTests`、`UpgradeDependencyRulesTests` 的設備部分（`state:design-case.*` 屬 Task 4））：搬到新積木包或刪除。第三道（`maint` 群組代號：`SalesRig.cs`、`ItemMasterTests.cs`、`AppCombinationTests.cs`、`MesFlowTests.cs`、`BuiltInAppsRuntimeTests.cs` 的生產對照）、第四道（`BuiltInMasterPackagesTests.cs:92` 主檔清單加 `equipment`、`:198-202` 與 `Pb1PackagesTests.cs:18-22` 的生產版號改 2.2.0、`AppsApiTests.cs:88` 清單加 `maintenance`）同一個 commit 改。

**Interfaces:**
- Produces: `DemoCatalog.EquipmentMasterId`、`DemoCatalog.MaintenanceAppId`；`DemoContext.Maintenance`；`AppTestPackagesAsset.Template(string version = "1.0.0")`（回 JSON 字串）；`MaintenancePackageTests` 內的開啟輔助（照 `AppCombinationTests.Open` 的 `MapOf` 寫法，群組對照 `maint→maint`、`floor→floor`、主檔 `steward→mis`）。

- [ ] **Step 1:** 寫 `MaintenancePackageTests` 失敗測試：
  - `MaintenanceOnly_EquipmentMasterOpens`（PB4-02）：只開 `maintenance` → `GET apps` 有 `equipment` 且狀態開啟；設備模組區塊依序「基本資料」「設備保養」；基本欄位標籤集合＝設備編號、名稱、類別、型號、序號、放置地點、啟用；保養區塊＝上次保養日、保養週期（天）、累計運轉時數；建 E-1（EQ-001、空壓機、類別生產設備、週期 30）回 201。
  - `Equipment_NoMissing_Required`（PB4-03 後端）：不給設備編號 → 400，錯誤含「此欄位必填」。
  - `Equipment_CycleOptional_CareCycleRequired`（PB4-04 後端）：設備不填週期 201；保養紀錄不填週期 400「此欄位必填」；填 30 → 201，下次保養日＝保養日＋30 天。
  - `Repair_CloseRequiresResolution_ThenReadOnly`（PB4-05 後端）：處理中改結案不填處理說明、完成日期 → 400 兩個欄位都「此欄位必填」，狀態仍處理中；補上後 200，再改任一欄位被擋（結案唯讀）。
  - `Repair_FinishBeforeReport_Rejected`（PB4-06 後端）：完成日期＝報修日期－1 → 400「完成日期不得早於報修日期」。
  - `Equipment_WithRepair_CannotDelete`（PB4-07）：E-2 有一張報修 → `DELETE` 409「還有其他資料參照這筆記錄，不能刪除」，E-2 仍在。
  - `TemplateContribution_FrozenAfterClose`（PB4-25）：只開 `tpl-asset`（匯入測試範本的寫法照 `AppTemplateKindTests`）→ 設備主檔開啟、E-3（EQ-003 影印機）存取得日期 2026-01-15、取得成本 48000；開設備保養、關 `tpl-asset`、改取得成本 50000 → 409「欄位「取得成本」屬於已關閉的積木包「資產測試」，不能修改」；讀回 2026-01-15、48000。
  - `TemplateDeleted_ContributionGrantsRemoved`（TD-03 的刪除）：只開 `tpl-asset` 並把 `asset` 對到一個群組 GA、使用者 U∈GA；U 讀得到設備主檔與「資產」區塊；開設備保養（主檔維持開啟）、關閉並刪除 `tpl-asset` → U 讀設備主檔被擋（實際狀態碼照現行，寫死進斷言，不留區間），設備主檔的模組權限沒有 GA 的列；設備保養的群組照常讀得到。
  - `MaintenanceClosed_CareBlockFrozen`（PB4-26）：開設備保養與 `tpl-asset`，E-4 上次保養日 2026-11-01；關設備保養 → 設備主檔仍開啟；管理員讀 E-4 上次保養日 2026-11-01；改成 2026-11-20 → 409「欄位「上次保養日」屬於已關閉的積木包「設備保養」，不能修改」，值不變。
- [ ] **Step 2:** 跑 `MaintenancePackageTests`，確認因為積木包不存在而失敗。
- [ ] **Step 3:** 建兩個積木包檔、改生產；`TemplateContribution_FrozenAfterClose` 若因核心不接受範本貢獻而失敗（不是測試寫法問題），停下，把錯誤與重現步驟寫進結果檔回報主控（TD-03），不改核心。
- [ ] **Step 4:** 改 Demo（Files 所列），跑 `MaintenancePackageTests`、`AppCatalogChecks`、`SeedDataTests`、`FullyQualifiedName~Dynamic.Demo` 綠。
- [ ] **Step 5:** 四道判定中屬於本 task 的命中逐筆處置：第一道的 `mes-repair`、`mes-equipment` 0 筆；第三道生產對照的 `maint` 0 筆；第四道列出的斷言已改。跑受影響的測試類別（至少 `SalesRig` 的使用者 `ProductionPackageTests`、`SalesPackageTests`、`OrderToShipmentTests`，以及 `ItemMasterTests`、`AppCombinationTests`、`MesFlowTests`、`MesAppTests`、`MesItemMasterTests`、`BuiltInAppsRuntimeTests`、`BuiltInMasterPackagesTests`、`Pb1PackagesTests`、`AppsApiTests`、`UpgradeDependencyRulesTests`）綠。結果檔列處置清單。
- [ ] **Step 6:** commit `feat(設備保養): 設備升成共用主檔、設備保養積木包成立，生產拿掉設備與報修`。

### Task 2: 品質管理積木包、品質檢驗範本移除、生產拿掉品質異常（D-06～D-10、D-14 的品質部分；PB4-08、11～14、24，PB4-12／15／16 的後端）

**Files:**
- Create: `backend/apps/quality.app.json`：品質異常從生產照搬（欄位、結案唯讀規則、權限換成 D-08 三群組）、加 `item`、`partner`（D-10）、`workOrder` 改成整合欄位；檢驗三模組從 `quality-inspection.app.json` 照搬、`code` 改 `insp-item`、`insp-line`（`failCount.rollup.sourceField` 改 `insp-line.inspection`；檢驗明細原本指向檢驗項目的參照 `refTarget.key` 從 `item` 改 `insp-item`，其他模組內參照也照新 `code` 改）、加 `inspection.item`、`target` 改名；報表 `qcResultStats` 名稱四語（檢驗結果統計／Inspection results／สถิติผลการตรวจสอบ／Thống kê kết quả kiểm tra，`x-translation` 註記 th、vi），`shareWith` 照現況只有 `qa`；`fieldAccess`、`optionScopes` 照 Global Constraints；兩個整合。
- Delete: `backend/apps/quality-inspection.app.json`。
- Modify: `backend/apps/production.app.json`：刪 `quality` 模組、它的 `fieldAccess`、`optionScopes`，`fromSales` 只留 `workorder.order`（整合名稱四語改成只講工令：工令參照銷售訂單／Work orders refer to sales orders／ใบสั่งผลิตอ้างอิงใบสั่งขาย／Lệnh sản xuất tham chiếu đơn hàng bán）；描述拿掉品質異常。
- Modify: Demo：`DemoCatalog`（`QualityAppId`、刪 `QualityInspectionAppId`）、`DemoStructure`（開品質管理、對照、`Quality` context，品質管理的 id 對照照生產用 `WithIntegrationFieldsAsync` 補整合欄位）、`DemoContext`、`Scenarios/QualityScenario.cs`、`Scenarios/QualityInspectionScenario.cs` 改用 `ctx.Quality`、新代號；`DemoReports.cs` 的四張品質異常報表（近 60 天品質異常嚴重度、近 60 天重大異常（依類型）、品質異常筆數、近 3 個月品質異常筆數趨勢）`Spec` 的 `AppId` 改 `DemoCatalog.QualityAppId`（生產自己的 `mesDefectReason` 與積木包內建的 `qcResultStats` 不在 `DemoReports`）；本 task 只讓原內容跑通。
- Create: `backend/tests/DynamicModules.WebAPITests/Dynamic/QualityPackageTests.cs`。
- Modify: 第二道 grep 中屬於品質異常、檢驗的測試（`EquipmentCareQualityScenarioTests` 的品質部分、`QualityInspectionScenarioTests`、`AppTemplateKindTests.cs:414-420` 改用 `event-registration`、`AppCatalogChecksTests.cs:178` 暫改成只有 `event-registration`（Task 4 加 `design-case`）、`AppsApiTests.cs:88`（本 task 的清單：`crm`、`event-registration`、`inventory`、`maintenance`、`production`、`purchase`、`quality`、`sales`）、`DemoDataApiTests`、`SalesRig` 等）；第四道的生產版號已在 Task 1 改。

**Interfaces:**
- Consumes: Task 1 的 Demo 結構寫法。
- Produces: `DemoCatalog.QualityAppId`、`DemoContext.Quality`（含整合欄位 `quality.workOrder`、`quality.order` 的 FieldKeys）；`QualityPackageTests` 的開啟輔助（`qa→qa`、`reporter→floor`、`viewer→planner`）。

- [ ] **Step 1:** 寫 `QualityPackageTests` 失敗測試：
  - `QualityOnly_NoWorkOrderOrOrder`（PB4-08）：只開 `quality` → 品質異常模組的**實際欄位**（`GET modules/quality-issue` 的欄位，照 `SalesRig.FieldsAsync` 的讀法；匯出檔本來就排除整合欄位，不能用）標籤沒有「工令」「訂單」；`fromProduction`、`fromSales`（AppId＝quality）都是 `Waiting`；建 Q-1（今天、外觀、一般、品項 A-100）201；建 I-1（進料、合格、品項 A-100）＋一列合格明細，`failCount` 0。
  - `WithProductionAndSales_FieldsAndReverseTabs`（PB4-09、10 後端；也是 PB4-08 的對照組）：開生產、銷售、品質管理 → 兩個整合 Active，同一種讀法讀得到「工令」「訂單」兩個欄位；品質異常填工令 WO-A、訂單 SO-C 存檔 201；工令的反向關聯清單有「品質異常 · 工令」並列出該筆。
  - `QualityOnlyUser_WorkOrderNotGranted`（Review Focus 3）：開生產與品質管理，工令 W-1 由管理員建；U 只在品質管理 `qa` 對到的群組、不在任何生產群組；管理員建 Q-4 工令 W-1 → U 讀 Q-4 時工令參照狀態是 restricted（不顯示單號）；U 新建品質異常送工令 W-1 → 被擋、筆數不變（實際狀態碼照現行，寫死進斷言）。
  - `ProductionClosed_WorkOrderKept`（PB4-11）：Q-2 工令 W-1，關生產 → `fromProduction` `Suspended`，讀 Q-2 `workOrder` 仍是 W-1 的 Id。
  - `Cause_NotFilteredByKind`（PB4-12 後端）：匯出的 `quality` 模組沒有 `optionFilter` 規則；不良原因選項代號＝`man`、`machine`、`cause-material`、`method`、`environment`、`cause-other`。
  - `Reporter_CannotPickCritical_DefectRateHidden`（PB4-13）：R 只在 `reporter`、A 只在 `qa`；R 送「重大」400 且筆數不變；R 送「一般」201，讀回沒有不良率欄位；A 送「重大」201。
  - `Reporter_SeesOwnGroupOnly`（PB4-14）：開啟時 `reporter` 對到 G1；開啟後以 `SaveModulePermissions`（讀出既有列再合併，照 `AdjustSalesOrderPermissionsAsync`）替 G2 加一列與 G1 相同的品質異常權限（讀＋新增、範圍本群組）；R1∈G1 建 Q-3；R2 列表沒有 Q-3、`GET` 404；R1 列表有 Q-3。
  - `Inspection_FailWithoutResolution_Rejected`（PB4-15 後端）：結果不合格、處置說明空 → 400「此欄位必填」（處置說明欄位）；填「整批重工」201。
  - `Inspection_ItemFilter`（PB4-16 後端）：檢驗紀錄品項 A-100、批號或單號「L-0611」存檔；依品項篩選 A-100 結果含這筆；欄位標籤「批號或單號」。
  - `OldQualityInspection_NotInCatalog`（PB4-24 的 `quality-inspection` 部分）：目錄沒有 `quality-inspection`；`POST apps/packages/quality-inspection/preview` 404。
- [ ] **Step 2:** 跑，確認失敗。
- [ ] **Step 3:** 建 `quality.app.json`、刪範本、改生產。
- [ ] **Step 4:** 改 Demo，跑 `QualityPackageTests`、`ProductionPackageTests`、`DemoDataApiTests`、`AppCatalogChecks`、`SeedDataTests`、`AppTemplateKindTests`、`AppsApiTests`、`FullyQualifiedName~Dynamic.Demo` 綠。
- [ ] **Step 5:** 第二道 grep 中屬於品質異常、檢驗的命中逐筆處置；第一道 grep 的 `mes-quality`、`qc-item`、`qc-inspection`、`"quality-inspection"` 0 筆；結果檔列處置清單。
- [ ] **Step 6:** commit `feat(品質管理): 品質管理積木包成立，併入品質檢驗範本，工令與訂單改成整合欄位`。

### Task 3: 生產群組合併、拿掉往來對象依賴、銷售查詢補讀主檔（D-12、D-12a、D-12b；PB4-17、29）

**Files:**
- Modify: `backend/apps/production.app.json`：`sales`、`salesManager` 換成 `viewer`「生產查詢」（Global Constraints）；`requires.masters` 拿掉 `partner`、刪那筆往來對象貢獻；品項、款式貢獻的 `viewer` 唯讀（不列印、不看價）。版號已在 Task 1 升過，不再升。
- Modify: `backend/apps/sales.app.json`：往來對象、聯絡人、品項、款式四筆貢獻各加 `viewer` 唯讀列（`read: true`，其餘 false）；升 1.2.0。
- Modify: `DemoStructure.cs`：生產對照改 `viewer→sales`；照 `AdjustSalesOrderPermissionsAsync` 新增 `AdjustProductionPermissionsAsync(TemplateIdMap production, IReadOnlyDictionary<string,long> groupIds, CancellationToken ct)`，替 Demo 群組 `sales-manager` 對工令、報工、製程各補一列唯讀（All 範圍；讀出既有列再合併）。
- Modify: 第三道判定的生產對照（`SalesRig.cs`、`ItemMasterTests.cs`、`MesFlowTests.cs`、`AppCombinationTests.cs`、`DemoStructure.cs` 等含 production 的對照行裡的 `sales`、`salesManager`）、斷言「生產業務」的測試；第四道的 `BuiltInAppsMasterTests.cs:72`（生產 requires 只剩 `item`）、`CrmMasterTests.cs:135`（只開生產只開 `item`）、`BuiltInMasterPackagesTests.cs:198-202` 與 `Pb1PackagesTests.cs:18-22` 的銷售版號改 1.2.0；`MasterScenario`／`MasterScenarioTests` 裡依「生產開啟就有往來對象」的地方（Demo 有銷售，往來對象仍開；只開生產的測試要改預期）。
- Test: `backend/tests/DynamicModules.ApplicationTests/Dynamic/Demo/DemoStructureTests.cs`（加一個 Demo 測試，見 Step 1）。
- Test: `backend/tests/DynamicModules.WebAPITests/Dynamic/ProductionPackageTests.cs`（既有檔，加案例）。

**Interfaces:**
- Consumes: Task 1、2 的生產檔。
- Produces: `AdjustProductionPermissionsAsync`（只在 `DemoStructure` 內部用）。

- [ ] **Step 1:** 在 `ProductionPackageTests` 加失敗測試：
  - `ProductionOnly_ModulesAndGroups`（PB4-17）：只開生產 → 模組 key 集合＝`prod-workorder`、`prod-wo-op`、`prod-report`、`prod-process`；群組名稱含「品保」「生產查詢」、不含「設備」「生產業務」「生產業務主管」；`GET apps` 沒有開啟中的 `partner`（主檔往來對象沒開）、有 `item`。
  - `SalesViewer_ReadsOrderMasters_NoEdit`（PB4-29）：開銷售＋生產（不開別的），V 只在銷售 `viewer`；SO-D（客戶晨曦機械、聯絡人王小明、明細品項 A-100）→ V 讀 SO-D：客戶、聯絡人的參照狀態不是 restricted、顯示名稱正確；明細品項顯示 A-100；V 讀品項 A-100 200 且回應沒有參考售價、成本；V `PUT` SO-D 改客戶 403。
  - `DemoStructureTests.Demo_PlannerReadsOrderCustomer_ManagerReadsWorkOrders`：Demo 建好後，`planner01` 讀一張訂單時客戶參照不是 restricted；`manager01` 列得到工令（`AdjustProductionPermissionsAsync` 生效）。這是回歸鎖：改之前就是綠的（讀權原本來自生產的往來對象貢獻與 `salesManager`），Step 2 不要求它失敗，改完仍要綠。
- [ ] **Step 2:** 跑，確認失敗。
- [ ] **Step 3:** 改兩個積木包檔與 Demo。
- [ ] **Step 4:** 跑 `ProductionPackageTests`、`SalesPackageTests`、`MesPackageTests`、`MesAppTests`、`MesItemMasterTests`、`BuiltInAppsRuntimeTests`、`BuiltInAppsMasterTests`、`CrmMasterTests`、`BuiltInMasterPackagesTests`、`Pb1PackagesTests`、`ItemMasterTests`、`MesFlowTests`、`AppCombinationTests`、`AppCatalogChecks`、`SeedDataTests`、`FullyQualifiedName~Dynamic.Demo` 綠；第三道判定「含 production 的對照行」裡的 `sales`、`salesManager` 0 筆。
- [ ] **Step 5:** commit `feat(生產): 業務兩群組合成生產查詢、拿掉往來對象依賴，銷售查詢可讀訂單引用的主檔`。

### Task 4: 設計案範本、客戶開發瘦身、更新頁示範搬到採購（D-13、D-17；PB4-18、19、23、24，PB4-27 的後端）

**Files:**
- Create: `backend/apps/design-case.app.json`（`kind: template`、格式 13）：模組、狀態機、簽核 `design-case-review`、三條任務規則、四條欄位存取從 `crm.app.json` 照搬（代號照 Global Constraints），群組三個、往來對象貢獻只帶權限。
- Modify: `backend/apps/crm.app.json`：刪設計案、設計圖、design-case 狀態機、簽核、三條任務規則、四條欄位存取、`designer` 群組與它在往來對象貢獻的列；升 2.1.0、描述拿掉設計案。
- Modify: `DemoOldCrm.cs`：`Derive` 刪設計案兩項；新增 `public static string DerivePurchase(string original)`：版號減一、採購單轉移 `draft>confirmed` 的 `groups` 拿掉 `manager`、`inv-po-large` 的 `gm` 關卡名稱只改 zh-TW 為「總經理核准」（照 `Derive` 改簽核關卡名稱的寫法，其他語系不動）；採購目前 1.0.0，`Older` 推出 0.99.99，照現行 `Older` 規則，結果檔記一筆。`DemoStructure`：採購改用 `DerivePurchase` 開啟；設計案範本開啟、對照、`DesignCase` context；`DemoDrawings.cs`、`DemoApprovalSteps.cs`、`Scenarios/DesignCaseScenario.cs` 改用 `ctx.DesignCase`、新代號。
- Modify: `CrmDesignCaseAppTests`（改名 `DesignCaseTemplateTests`，WebAPITests，空資料庫只開範本）、`CrmPackageApprovalTests`、`BuiltInFlowGraphEquivalenceTests`、`DesignCaseFlowTests`、`DesignCaseScenarioTests`、`DesignCaseLiveTests`、`DemoStructureTests`、`DemoGenerationTests`、更新頁相關的 Demo 測試（grep `DemoOldCrm`、`NarrowedTransition`、`RenamedFlow`）；`UpgradeNormalizationReverseTests`（拿客戶開發 `design-case` 的轉移與欄位當反例的案例，改用正式積木包裡有 `groups` 的轉移與欄位，首選採購 `po` 的 `draft>confirmed`；範本沒有升級基準，不能當替代）、`UpgradeDependencyRulesTests` 的 `state:design-case.*`（同樣改到正式積木包）、`BuiltInAppsRuntimeTests`（客戶開發對照的 `designer`）；第三道的 `designer`（`SalesRig.cs`、`ItemMasterTests.cs`、`BuiltInAppsRuntimeTests.cs`、`DemoStructure.cs`）、第四道的客戶開發版號 2.1.0（`BuiltInMasterPackagesTests`、`Pb1PackagesTests`，`Pb1PackagesTests` 的 `design-case.cancelled` 一起處置）；`AppCatalogChecksTests.cs:178` 改 `design-case`、`event-registration`；`AppsApiTests.cs:88` 加 `design-case`。
- Create: `backend/tests/DynamicModules.WebAPITests/Dynamic/Pb4CatalogTests.cs`。

**Interfaces:**
- Consumes: Task 1～3 的 Demo 結構。
- Produces: `DemoCatalog.DesignCaseAppId`、`DemoContext.DesignCase`、`DemoOldCrm.DerivePurchase(string)`；`Pb4CatalogTests`、`DesignCaseTemplateTests`（Task 5 在 `Pb4CatalogTests` 加案例）。

- [ ] **Step 1:** 寫失敗測試：
  - `Pb4CatalogTests.Catalog_NamesAndKinds`（PB4-01、24 後端）：目錄 id 含 `maintenance`、`quality`、`design-case`、`event-registration`，不含 `quality-inspection`；四語名稱逐字照 Global Constraints（`apps/packages` 不列主檔，設備主檔的名稱改從 `AppCatalog` 的內建清單驗）；`design-case`、`event-registration` 的 kind 是 `template`；所有名稱、描述的 en-US 不含「MES」「CRM」。
  - `Pb4CatalogTests.DesignCase_NoUpgrade`（PB4-18）：開設計案 → 預覽更新 409「範本開啟後屬於你，不提供更新」。
  - `Pb4CatalogTests.OpenAllNew_GroupNames_NoClash`（PB4-23）：空資料庫依序預覽開啟設備保養、品質管理、設計案、生產 → 建議新建的群組名稱逐字＝設備管理員、設備保養人員、設備報修人員；品質管理人員、品質管理回報、品質管理查詢；設計案業務、設計案主管、設計案設計人員；生產的「現場」「品保」「生管」「生產查詢」；四個都以「新建」開啟回 201。
  - `DesignCaseTemplateTests.DesignCaseOnly_FlowRunsToManagerReview`（PB4-19；`DesignCaseFlowTests` 用全開的 Demo fixture，做不到只開設計案）：空資料庫只開設計案；S∈`sales`、直屬主管 M∈`manager`；S 建 DC-1（客戶晨曦機械、設計負責人 D、需求「門市燈箱」）→ S 有一筆「確認需求並交設計」任務；設計中 → 客戶確認中 → 送簽「待主管確認」成功、簽核中；M 核准後狀態「待主管確認」。
  - `DemoStructureTests`（既有類別加案例）`PurchaseOpenedFromDerivedOlder_UpdateShowsTwoItems`（PB4-27 後端）：Demo 建好後採購有新版可更新；更新預覽含轉移「草稿 → 已確認」多給 `manager`（不能勾）與 `inv-po-large` 只改關卡名稱（可勾、有 1 張簽核中的單）；客戶開發的更新預覽沒有 design-case 相關項目。
- [ ] **Step 2:** 跑，確認失敗。
- [ ] **Step 3:** 建範本、改客戶開發、改 Demo 與 `DemoOldCrm`。
- [ ] **Step 4:** 跑 Step 1 的類別與 Files 所列既有類別、`AppBaselineTests`、`BuiltInMasterPackagesTests`、`AppCatalogChecks`、`SeedDataTests`、`FullyQualifiedName~Dynamic.Demo` 綠；第一道 grep 的 `crm-design-` 0 筆、第二道的 `design-case` 短碼處置完、第三道客戶開發對照的 `designer` 0 筆。
- [ ] **Step 5:** commit `feat(設計案): 設計案從客戶開發移出成範本，更新頁示範改用採購單`。

### Task 5: #124 活動報名升格式（D-14；PB4-21、22 的後端）

**Files:**
- Modify: `backend/apps/event-registration.app.json`：`formatVersion` 13、`manifest.version` 1.1.0、`eventStats` 名稱四語（活動報名統計／Event registrations／สถิติการลงทะเบียนกิจกรรม／Thống kê đăng ký sự kiện，`x-translation` 註記 th、vi）；格式 9～13 若要求其他鍵的寫法改變，照驗證器錯誤逐項改並列在結果檔。
- Test: `Pb4CatalogTests`。

- [ ] **Step 1:** 加失敗測試 `Pb4CatalogTests.EventRegistration_FormatAndReportNames`（PB4-22、21 後端）：目錄 `event-registration` 版號 1.1.0、`formatVersion` 等於 `AppPackageData.CurrentFormatVersion`；開活動報名與品質管理後，報表清單以 `X-Locale: en-US` 讀，名稱含 Inspection results、Event registrations。
- [ ] **Step 2:** 跑，確認失敗；改檔；第四道判定中 `event-registration` 的版號、格式斷言一起改；跑 `Pb4CatalogTests`、`AppCatalogChecks`、`AppTemplateKindTests`、`EventRegistration` 相關類別（`FullyQualifiedName~EventRegistration`）綠。
- [ ] **Step 3:** commit `fix(活動報名): 內建活動報名範本升格式 13、報表名稱四語（#124）`。

### Task 6: Demo 內容（D-16；PB4-28 與 UI 案例的種子）

**Files:**
- Modify: `Scenarios/EquipmentCareScenario.cs`：設備記錄填類別、型號、放置地點（虛構通用值），其中一台 `active` 否；`Scenarios/QualityScenario.cs`：30 筆裡 10 筆填工令（`ctx.Quality` 的整合欄位）、全部填品項。工令來自 `MesProductionScenario`，所以 `DemoCatalog.ScenariosFor` 把 `QualityScenario` 移到 `MesProductionScenario` 之後（`ShipmentScenario` 之前）；只挑不是草稿、不是取消的工令；那 10 筆的發現日期不早於該工令的建立日（原日期較早就改成工令建立日＋1 天，且早於今天：`At` ≥ 今天的步驟會被丟掉）。移動情境順序前 grep `ScenariosFor` 與情境順序相關的斷言（`DemoGenerationTests` 等）。`Scenarios/QualityInspectionScenario.cs`：4 筆加品項。
- Modify: `EquipmentCareQualityScenarioTests`、`OrderRepairScenarioTests`、`QualityInspectionScenarioTests`（加案例）。
- 改種子前先 grep 既有斷言（筆數、群組成員、報表數字）。

- [ ] **Step 1:** 加失敗測試：`EquipmentCareQualityScenarioTests.Demo_EquipmentHasCategoryAndOneInactive`（至少一台 `active=false`、全部有類別）；`Demo_QualityIssues_TenWithWorkOrder_AllWithItem`（品質異常 30 筆、10 筆工令非空、30 筆品項非空）；`QualityInspectionScenarioTests.Demo_InspectionsHaveItem`（4 筆都有品項）；`Demo_FailureBranchesAvailable`（有一張處理中、處理說明空的報修；`floor` 群組在品質管理對應 `reporter`；至少一台設備有報修紀錄）。
- [ ] **Step 2:** 跑，確認失敗；改情境；跑 `FullyQualifiedName~Dynamic.Demo`、`SeedDataTests`、`DemoDataApiTests` 綠。
- [ ] **Step 3:** 第一道 grep 全部 0 筆、第二道 grep 全部處置完；結果檔附兩道 grep 的最終輸出。
- [ ] **Step 4:** commit `feat(demo): Demo 設備填類別與停用示範，品質異常與檢驗紀錄帶品項與工令`。

### Task 7: 手冊、官網、README（D-18、D-19 的 feature.md）

**Files:**
- Modify: `docs/manual.md`（§6.7、§10、§18、§22，以 `grep -n '設備\|品質\|設計案\|保養\|報修\|品質檢驗\|生產業務'` 為準；文案照畫面實際文字；生產群組改名、銷售查詢可讀主檔也寫進對應段落）、`site/index.html`（D-18：新增「設備保養」「品質管理」卡片、生產卡片拿掉品質異常與設備保養、範本區改「設計案」「活動報名」）、`README.md`、`README.en.md`、`CONTRIBUTING.md` 有列積木包的地方、`docs/feature.md` 第 406 行「固定資產登記範本」改寫成「設備主檔已在 pb4 成立，接法見 pb4 設計 D-19」。
- 不改 roadmap 狀態（Task 9）。

- [ ] **Step 1:** 改文件；`grep -n 'quality-inspection\|品質檢驗範本\|MES\b' site/index.html README.md README.en.md` 只剩刻意保留的歷史敘述（列在結果檔）。
- [ ] **Step 2:** 官網本機開 `site/index.html`，390、820、1366、1920 四寬 × 淺色、深色截圖檢查不破版、不橫捲（主控或走查 worker 做，需要瀏覽器 MCP）。
- [ ] **Step 3:** commit `docs: 手冊、官網、README 改成設備保養、品質管理與設計案範本`。

### Task 8: 本機走查（主控派走查 worker）

- [ ] **Step 1:** `scripts/unattended/local-demo.sh` 起本機 Demo，照 `formwright-demo-verify` 走 PB4-01、03、04、05、06、09、10、12、15、16、20、21、27、28，各在 390、820、1366、1920 四寬檢查不橫捲；FAIL 先交 `lifecycle:domain-advisor`（triage）分流，修完補驗。
- [ ] **Step 2:** 紀錄寫在主 repo 的 `.tmp/20261130-pb4/workers/walk/result.md`（主控的 worker 目錄，不進 git）。

### Task 9: 後段（對照驗收與回填）

- [ ] **Step 1:** 照 lifecycle plugin 的 `skills/implement/references/after.md` 做：設計驗收案例轉檔、逐條列證據（測試名或走查紀錄）寫 `.tmp/implement/pb4/acceptance-trace.md`；feature.md 三項勾 `[x]` 加完成日、跑 `feature_checklist.py docs/feature.md --write`；設計文件狀態改「已實作」；逐檔 add、commit。

## 收尾（計畫外，主控在 Task 9 之後做）

- `formwright-ship`（gate、外洩掃描、fast-forward 推 main）；推上後 roadmap pb4 改 `✅ 已上線（YYYY-MM-DD，<SHA>）`、`node scripts/unattended/roadmap-ticket-check.mjs` exit 0、#124 關票留 SHA。

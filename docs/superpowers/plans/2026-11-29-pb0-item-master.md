# pb0 品項共用主檔 實作計畫

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** CRM 產品（`crm-product`）與進銷存品項（`inv-item`）併成共用主檔 `item`（品項、款式兩個模組），MES 文字品號改參照它；加實物／服務類型與守衛、進價基本欄位且業務看不到。

**Architecture:** 重用 s2d-1 的主檔機制（`kind: master`、`requires.masters`、`contributions[]`），新增一份內建主檔套件 `backend/apps/item.app.json`；三個內建積木包改寫為引用主檔符號 `item/item`。核心只補一項通用能力：貢獻的 `fieldAccess[]` 可以收緊主檔**基本欄位**，並記來源（新表），刪除貢獻者時只收回它自己的收緊、不動管理員的設定。

**Tech Stack:** .NET 8、EF Core（SQLite＋PostgreSQL 兩份 migration）、xUnit、Vue 3＋Quasar（預期不改前端程式）。

**Spec:** `docs/superpowers/specs/2026-11-10-shared-master-design.md`（§4.3、§5.3、§6、§10 修訂、§11.1～§11.3 品項列、§11.5、§14.2、§18 第 15～17 點、文末「驗收」P0-1～P0-22）；`docs/superpowers/specs/2026-11-29-package-boundary-design.md` §6.1.1、§7。

## Global Constraints

- 鐵則：ERP 邏輯不寫死；業務政策（預設值、選項）放在套件資料；空系統合法；權限 fail closed；不做執行期 DDL。
- 沒有客戶（記憶 formwright-no-customers-yet）：內建積木包直接改寫，不寫舊資料遷移，Demo 重新產生。
- 改套件內容要升 `manifest.version`：CRM `1.5.0 → 1.6.0`、進銷存 `1.3.0 → 1.4.0`、MES `1.3.0 → 1.4.0`；新主檔 `item` 是 `1.0.0`、`formatVersion: 7`（與 `partner`、`contact` 一致）。
- 已發行的效果代號、狀態選項代號不改名（`mes-stock-out`、`post`、`mes-stock-out-cancel`、`undo`、`mes-stock-item-required` 都保留）。
- CRM 明細欄位代號維持 `product`、`productName`（主控判斷，§11.1）。
- 不做：整合解析主檔目標（§10 的四處）、品號唯一、轉換明細依條件過濾、訂單履約。
- migration：本段只一組，`scripts/db/add-migration.sh MasterFieldRestrictions` 一次產兩份，跑 `MigrationConsistencyTests`；新 repository 測試標 `[Trait("Category", "Postgres")]`。
- 使用者看得到的文字四語（zh-TW、en-US、th、vi），th、vi 是機器翻譯，套件已有 `x-translation` 註記；新主檔檔案開頭也加同一句註記。
- 後端訊息集中在同功能的 `*Messages.cs`，經 `IMessageCatalog`。
- 測試只跑相關類別：`dotnet test <專案> --filter "FullyQualifiedName~<類名>"`；重測試一律用 workspace plugin 的 `unattended/scripts/test-lock.sh <指令>` 包起來（下文寫 `<test-lock>`，絕對路徑由主控在派工時給）；完整套件交 CI。
- git：逐檔 `git add`，不用 `-A`／`.`、不 `--no-verify`；每個 task 結尾 commit（Conventional Commits，繁中說明）。
- 公開 repo：不寫公司名稱、個人絕對路徑、內網 IP（本計畫也一樣，plugin 檔案只寫 plugin 內相對路徑）；Demo 資料全虛構，不出現模具內容。

## Review Focus

1. **同一群組被兩個積木包映射、開啟順序相反**：一邊把 `cost` 設 Hidden、一邊沒設，不論誰先開都看不到進價（Task 1 `BothOpenOrders_StayHidden`；Task 2 `P0_15`）。
2. **管理員設定與貢獻收緊重疊後刪除貢獻者**：管理員原本設的、或事後改的，刪除貢獻者後都要留著（Task 1 `Delete_KeepsTheAdminsEarlierRestriction`、`Delete_KeepsARestrictionTheAdminChanged`、`Delete_KeepsAFieldTheAdminUnhid`）。
3. **進價經其他讀取路徑外洩**：一個**有合法操作權**的身分（g1＝CRM `sales`＋進銷存 `buyer`，可採購、可匯出）在品項 CSV 匯出、報表、採購明細帶值都拿不到 `cost`（Task 2 `CostHidden_AcrossExportReportAndFill`）。
4. **品項改成服務後，舊單據仍可讀**：已被進貨明細引用的實物品項改成服務，品項照常存檔、進貨單照常可讀（Task 2 `ItemChangedToService_ExistingReceiptStaysReadable`）。
5. **升版帶新的基本欄位收緊**：舊版貢獻只帶權限、新版只對基本欄位加 Hidden（沒有新增欄位），預覽列出、勾選套用後生效、不勾不寫（Task 1 `Upgrade_AddsABaseFieldRestriction`、`Upgrade_UncheckedRestriction_IsNotWritten`）。

---

## 已拍板（不要重問）

- 款式是品項主檔的第二個模組 `master-item-style`（符號 `item/style`），品項 `style` 參照它；各積木包對款式的貢獻只帶權限、不帶欄位。
- `itemType` 必填、預設 `goods`；`supplyType` 選填，`itemType` 是服務時以規則隱藏；`category` 是基本欄位，選項加「商品」；`cost` 是基本欄位，CRM `sales`、MES `sales` 經貢獻 `fieldAccess` 設 Hidden；`safetyStock` 是進銷存貢獻欄位。
- MES 工令 `item` 必填；報價明細、訂單明細的 `item` 選填；`itemNo`／`itemName`（明細另有 `unit`、`price`）保留為帶值快照（`fill.mode: "default"`）。
- MES 出貨單自己加選填 `item`（不從工令帶值：`FieldRules.CheckFillAsync` 不允許目的欄位是參照），扣庫存事件改用 `shipment.item`，整合欄位 `stockItem` 刪除，檢查 `mes-stock-item-required` 保留、改查 `shipment.item`；`stockOut.with[0].modules` 改為 `["warehouse", "move"]`。
- 服務守衛（`refGuard` `item/item.itemType` in `["goods"]`）只加在：進貨明細、出貨明細、盤點明細、庫存異動、MES 工令、MES 出貨單。報價、訂單、採購明細不限。

## 主控技術裁決（記帳，不問）

- **基本欄位收緊的來源記錄用新表** `Dynamic_MasterFieldRestriction`，來源分「積木包」與「手動」兩種（比照 `Dynamic_FieldGrant`）。理由：`Dynamic_FieldPermission` 只有（欄位, 群組, 存取），分不出誰加的；同一群組可能被兩個積木包各自收緊，也可能管理員自己設過。
- **管理員的設定以管理員為準**（比照設計 §6「收回權限永遠以管理員為準」）：
  - 積木包第一次對某（欄位, 群組）收緊時，該列原本已有欄位權限、又沒有任何來源 → 先把原值記成「手動」來源。
  - 管理員在權限頁存主檔模組時，對有來源的（欄位, 群組），值有改變（含拿掉）→ 刪掉該對的所有來源、改寫一筆「手動」來源等於新值（拿掉就不寫），之後刪除哪個積木包都不再動它。
  - 刪除貢獻者 A：只處理 A 有來源的（欄位, 群組）；A 的來源 cascade 後，剩下的來源（別的積木包＋手動）取最嚴寫回，沒有來源就刪掉欄位權限。
- **不升 formatVersion**：基本欄位收緊沿用既有的 `contributions[].fieldAccess[]`，舊版驗證器本來就拒絕（「只能限制本貢獻自己的欄位」），不會靜默略過，符合 fail closed。
- **CRM 訂單明細加帶值**：P0-7 要求新增 CRM 訂單明細選品項就帶出售價，現行訂單明細沒有 `fill`，照驗收補上（`mode: "default"`，可改）。使用者看得到的改變，記主控裁決待確認。
- **P0-22 是驗收修訂**：`DemoOldCrm.Derive` 從**目前**目錄推導舊版（只改標籤、版號等），pb0 之後的舊版 CRM 本來就沒有「產品」模組；參照目標改變在升版規則裡本來就不可套用（`ReasonReferenceChanged`）。新測試只證明「推導的舊版 CRM 升版流程在品項主檔下照常」，**不**證明產品模組移除或參照搬遷。設計文件 P0-22 依此改寫並標主控裁決待確認。

---

## File Structure

| 檔案 | 責任 |
|---|---|
| `backend/src/DynamicModules.Domain/Entities/Dynamic/SharedMaster.cs` | 新實體 `MasterFieldRestriction` |
| Persistence 的 DbContext 設定、`SharedMasterRepository`、兩份 migration | 新表與存取 |
| `backend/src/DynamicModules.Application/Dynamic/AppService/SharedMasters/MasterFieldRestrictions.cs`（新） | 開啟寫入、刪除後重算、管理員存檔、匯出、升版共用 |
| `AppPackageValidator.V6.cs`、`Commands/OpenApp.cs`、`Commands/DeleteApp.cs`、`AppExporter.cs`、`Upgrade/AppUpgradePreviewer.cs`、`Upgrade/AppUpgrader.cs`、`Upgrade/UpgradeItems.cs`、主檔模組權限存檔的路徑 | 接上基本欄位收緊 |
| `backend/apps/item.app.json`（新）、`crm-sales.app.json`、`inventory.app.json`、`mes.app.json` | 品項主檔與改用 |
| `backend/src/DynamicModules.Application/Dynamic/DemoService/**` | Demo 種子 |
| `docs/manual.md` | 使用者看得到的行為 |

---

### Task 1: 核心——貢獻的 fieldAccess 可收緊主檔基本欄位（含來源記錄）

**模型：** 動到 DB 結構與權限 → opus 實作，跨家族審查。

**Files:**
- Modify: `backend/src/DynamicModules.Domain/Entities/Dynamic/SharedMaster.cs`
- Modify: Persistence 的實體設定、`backend/src/DynamicModules.Persistence/Repositories/Dynamic/SharedMasterRepository.cs` 與其介面
- Create: migration `MasterFieldRestrictions`（`scripts/db/add-migration.sh`）
- Create: `backend/src/DynamicModules.Application/Dynamic/AppService/SharedMasters/MasterFieldRestrictions.cs`
- Modify: `AppService/AppPackageValidator.V6.cs:222-232`、`AppService/Commands/OpenApp.cs:250-268`、`AppService/Commands/DeleteApp.cs`、`AppService/AppExporter.cs:340-362`、`AppService/Upgrade/AppUpgradePreviewer.cs:~483`、`AppService/Upgrade/AppUpgrader.cs:~247、~815`、`AppService/Upgrade/UpgradeItems.cs:~274`、主檔模組權限存檔（`SaveModulePermissions` 對主檔模組走的差異寫回，`SharedMasters/MasterGrants.cs` 附近）
- Test: `backend/tests/DynamicModules.ApplicationTests/Dynamic/ContributionBaseFieldAccessTests.cs`（新）、`backend/tests/DynamicModules.WebAPITests/Dynamic/MasterBaseFieldRestrictionTests.cs`（新）

**Interfaces:**
- Produces:
  - 實體 `public class MasterFieldRestriction { long Id; GrantSource SourceKind; long? AppId; long FieldId; long GroupId; FieldAccess Access; }`（`SourceKind` 只用 `App`、`Manual`；手動的 `AppId` 是 null），表 `Dynamic_MasterFieldRestriction`；唯一索引：積木包來源（`AppId`, `FieldId`, `GroupId`）、手動來源（`FieldId`, `GroupId`），用篩選式唯一索引比照 `Dynamic_FieldGrant`；外鍵對 App、Field、Group 都 cascade。
  - `MasterFieldRestrictions`（Application，scoped）：
    - `Task ApplyAsync(App contributor, Module masterModule, IReadOnlyList<(long FieldId, long GroupId, FieldAccess Access)> declared, CancellationToken ct)`：同一（欄位, 群組）多筆先合併成最嚴；寫積木包來源（已存在就更新）；第一次有來源時把既有欄位權限記成手動來源；欄位權限設成所有來源取最嚴（Hidden 優先於 ReadOnly）。
    - `Task<IReadOnlyList<MasterFieldRestriction>> SnapshotAsync(long appId, CancellationToken ct)`、`Task ReleaseAsync(IReadOnlyList<MasterFieldRestriction> removed, CancellationToken ct)`：刪除前取、刪除後（來源已 cascade）重算。
    - `Task RecordAdminChangesAsync(Module masterModule, IReadOnlyList<FieldPermission> before, IReadOnlyList<FieldPermission> after, CancellationToken ct)`：管理員存檔時呼叫。
    - `Task<IReadOnlyList<MasterFieldRestriction>> ListAsync(long appId, long moduleId, CancellationToken ct)`：匯出、升版比對用。
  - 貢獻 `fieldAccess[].field` 可以是 `<主檔>/<模組>.<基本欄位代號>`。

- [ ] **Step 1: 寫失敗的驗證測試**（`ContributionBaseFieldAccessTests`，用往來對象主檔 `partner/partner.purchasePaymentTerms` 當基本欄位，不依賴後面的 task）

```csharp
// 測試用套件：requires.masters partner、群組 g、貢獻 partner/partner（不帶欄位）
[Fact] OnABaseField_OfOwnGroup_IsValid()                     // Hidden、ReadOnly 各一案都 0 錯誤
[Fact] OnABaseField_OfAnotherPackagesGroup_IsRejected()      // 錯誤含 "contributions[0].fieldAccess[0].group"
[Fact] HidingTheMastersTitleField_IsRejected()               // Hidden partner/partner.name → 錯誤含 "fieldAccess[0]"
[Fact] HidingAFieldUsedByTheMastersTitleTemplate_IsRejected() // 主檔定義 titleTemplate 引用 purchasePaymentTerms → 錯誤含 "fieldAccess[0]"
[Fact] OnAnUnknownBaseField_IsRejected()                     // partner/partner.nope → 錯誤含 "fieldAccess[0].field"
[Fact] WithAccessVisible_IsRejected()                        // JSON "access": "visible" 匯入 → 400，訊息指出 fieldAccess[0]
```

- [ ] **Step 2: 跑測試確認失敗**

Run: `cd backend && dotnet test tests/DynamicModules.ApplicationTests --filter "FullyQualifiedName~ContributionBaseFieldAccessTests"`
Expected: 第一案 FAIL（現在只收本貢獻欄位）

- [ ] **Step 3: 放寬驗證**（`AppPackageValidator.V6.cs` 約 222 行）：`own` 改成「本貢獻欄位，或主檔定義已知時是該模組的基本欄位」；主檔定義未知時符號第一段在 `requires.masters` 就放行，留給開啟時解析。Hidden 的對象是主檔模組的 `titleField` 或 `titleTemplate` 引用的欄位時拒絕（訊息比照 `AppPackageValidator.cs:390-392`）。`visible` 若在反序列化就失敗，確認匯入回應的錯誤含 `fieldAccess[0]`，沒有就在錯誤轉換處補上路徑。

- [ ] **Step 4: 跑驗證測試確認通過**（同 Step 2 指令，全 PASS）

- [ ] **Step 5: 寫失敗的整合測試**（WebAPITests `MasterBaseFieldRestrictionTests`；只在測試專案註冊的套件 `fa-lite-a`、`fa-lite-b`，各自 `requires.masters partner`、各一群組，`a` 對 `partner/partner.purchasePaymentTerms` 設 Hidden、`b` 不設；兩份的群組都映射到同一個既有群組 `g1`）

```csharp
[Fact] Open_HidesTheBaseField_ForTheMappedGroup()                 // g1 成員讀往來對象：回應沒有 purchasePaymentTerms
[Theory, InlineData(0), InlineData(1)] BothOpenOrders_StayHidden(int order)   // a→b、b→a，g1 都看不到
[Fact] OnePackage_TwoGroupsMappedToOne_MergesToTheStrictest()      // a 的兩個群組（Hidden、ReadOnly）都映射到 g1 → Hidden，來源一列
[Fact] Close_KeepsTheRestriction()                                // 關閉 a 後仍看不到
[Fact] Delete_ReleasesOnlyItsOwnRestriction()                     // 刪除 a 後看得到；另案 a、b 都 Hidden 時刪 a 仍看不到
[Fact] Delete_KeepsTheAdminsEarlierRestriction()                  // 管理員先設 ReadOnly → 開 a（Hidden）→ 刪 a → ReadOnly
[Fact] Delete_KeepsARestrictionTheAdminChanged()                  // 開 a → 管理員改 ReadOnly → 刪 a → ReadOnly
[Fact] Delete_KeepsAFieldTheAdminUnhid()                          // 開 a、b（都 Hidden）→ 管理員拿掉 → 刪 a → 仍可見
[Fact] Open_UnresolvableBaseField_Conflicts()                     // 客戶刪了主檔的 purchasePaymentTerms 後開 a → 409 unbound，列出符號
[Fact] Open_FieldNowInTheMastersTitleTemplate_Conflicts()         // 客戶把主檔標題樣板改成引用該欄位後開 a → 409（照實際主檔設定檢查）
[Fact] Export_CarriesTheBaseFieldRestriction_AsAMasterSymbol()    // 匯出 a：contributions[0].fieldAccess 含 {field:"partner/partner.purchasePaymentTerms", access:"hidden"}
[Fact] Upgrade_AddsABaseFieldRestriction()                        // a 的 v1 貢獻只帶權限、v2 只加基本欄位 Hidden → 預覽列出欄位例外項目（預設勾選、可套用）→ 套用後 g1 看不到
[Fact] Upgrade_UncheckedRestriction_IsNotWritten()                // 同上但不勾 → 套用後 g1 看得到、沒有來源列
[Fact] Upgrade_RestrictionOnATitleTemplateField_IsRejected()     // 管理員把主檔標題樣板改成引用該欄位、v2 對它加 Hidden → 套用 409、沒有來源列、g1 仍看得到
[Fact] Export_UsesItsOwnDeclaredAccess()                          // a=ReadOnly、b=Hidden（有效 Hidden）→ 匯出 a 是 readOnly；只把 a 匯入新庫開啟 → g1 是 ReadOnly
```

repository 類測試標 `[Trait("Category", "Postgres")]`。

- [ ] **Step 6: 跑測試確認失敗**

Run: `cd backend && sh <test-lock> dotnet test tests/DynamicModules.WebAPITests --filter "FullyQualifiedName~MasterBaseFieldRestrictionTests"`
Expected: FAIL

- [ ] **Step 7: 實作**
  - 實體、設定、repository、migration。
  - `MasterFieldRestrictions`（介面見上，規則見「主控技術裁決」）。
  - `OpenApp.cs` 約 250 行：`c.FieldAccess` 分兩份——本貢獻欄位照舊寫欄位權限；基本欄位經合併的 `TemplateIdMap` 解析成主檔欄位 id 交 `ApplyAsync`。解析不到 → 整批 409 `unbound`（列出符號）；以**資料庫裡實際的主檔模組**（`TitleField`、`TitleTemplate`）再檢查一次標題欄位，命中 → 409。
  - `DeleteApp.cs`：`apps.Remove(app)` **之前** `SnapshotAsync`、**之後**（同一交易）`ReleaseAsync`。
  - 管理員存主檔模組權限：在既有寫回欄位權限之後呼叫 `RecordAdminChangesAsync`。
  - `AppExporter.ContributionOfAsync`：把 `ListAsync` 的積木包來源列，以**來源列自己的** `Access`（不是目前的有效值，有效值可能混入別的來源）、主檔符號 `<主檔>/<模組>.<代號>` 加進 `fieldAccess`。管理員改過的那一對，來源已依規則清掉，自然不匯出。
  - 升版：
    - 預覽（`AppUpgradePreviewer` 約 483 行）：基本欄位收緊是歸屬該貢獻的欄位例外項目，現況沒有對應欄位物件也要列出。新增的預設勾選、可套用；新版拿掉或放寬既有收緊的，列出但不可套用（不放寬，照既有權限項目的 `ReasonExistingPermission`）。
    - 套用（`AppUpgrader`）：基本欄位收緊走獨立的套用途徑，不依附「新增欄位」（約 247 行跳過沒有新增欄位的貢獻、授權處理的 `fieldIds.Count == 0` 都不能擋到它）；勾選的才呼叫 `ApplyAsync`，未勾選不寫。寫入前跟開啟一樣以資料庫裡實際的主檔模組檢查標題欄位與標題樣板，命中就整筆套用 409、不寫任何來源列（標題檢查放進 `ApplyAsync` 本身，開啟與升版共用）。
  - `NoBusinessWordsTests`：新程式不出現業務名詞。

- [ ] **Step 8: 跑 Step 2、Step 6 的測試、`MigrationConsistencyTests`、升版既有類別（`AppUpgrade*`），全 PASS；PostgreSQL 跑一次 Step 6**

Run: `cd backend && FORMWRIGHT_TEST_DB=postgres sh <test-lock> dotnet test tests/DynamicModules.WebAPITests --filter "FullyQualifiedName~MasterBaseFieldRestrictionTests"`

- [ ] **Step 9: Commit**（`feat(core): 貢獻的欄位存取設定可收緊主檔基本欄位`）

---

### Task 2: 品項主檔＋CRM、進銷存、MES 改用主檔品項

**模型：** sonnet；三份套件與目錄對帳互相牽動（MES `stockOut` 依賴進銷存品項），必須同一個 task 改完才能啟動測試主機。可以分多個 commit，但 task 結束時全部測試綠。

**Files:**
- Create: `backend/apps/item.app.json`
- Modify: `backend/apps/crm-sales.app.json`、`backend/apps/inventory.app.json`、`backend/apps/mes.app.json`
- Modify: `backend/tests/DynamicModules.ApplicationTests/Dynamic/BuiltInMasterPackagesTests.cs`、`RollupRecalcTests.cs`、`backend/tests/DynamicModules.WebAPITests/Dynamic/CrmSalesAppTests.cs`、`InventoryAppTests.cs`、`MesInventoryIntegrationTests.cs`、`AppCombinationTests.cs`、`AppUpgradeIntegrationTests.cs:240-265`、`MesAppEquivalenceTests`（白名單）；改前 `grep -rn 'crm-product\|inv-item\|stockItem' backend/tests` 列全
- Create: `backend/tests/DynamicModules.WebAPITests/Dynamic/ItemMasterTests.cs`、`MesItemMasterTests.cs`

**Interfaces:**
- Consumes: Task 1 的基本欄位收緊。
- Produces（Task 3、4 依賴）：
  - 主檔 `item`：模組 `item`（key `master-item`）、`style`（key `master-item-style`），都 `extensible`、分區「主檔」、`tasksEnabled: false`、群組 `steward`（品項管理員）全權限。
  - `item/item` 欄位（一個基本區塊 `main`，4 欄）：`no` 文字必填、可篩選、清單、可排序；`name` 文字必填、標題；`itemType` 下拉必填、`defaultValue: "opt_goods"`，選項 `goods` 實物、`service` 服務；`category` 下拉選填，選項 `raw` 原料、`part` 零件、`finished` 成品、`merchandise` 商品、`consumable` 耗材；`unit` 文字；`price` 金額（scale 0）參考售價；`cost` 金額（scale 0）進價；`supplyType` 下拉選填，選項 `make` 自製、`buy` 外購；`style` 參照 `style`（同主檔模組）選填；`active` 布林預設是。規則：`visibility` 目標 `field:supplyType`，條件 `{ "field": "itemType", "op": "ne", "value": "opt_service" }`。
  - `item/style` 欄位：`no` 款式代號（文字選填）、`name` 名稱（文字必填、標題）、`active` 布林預設是。
  - 參照寫法 `"refTarget": { "kind": "module", "key": "item", "app": "item" }`；服務守衛 `"refGuard": { "field": "item/item.itemType", "in": ["goods"] }`。
  - MES 欄位 `workorder.item`（必填）、`line.item`、`quote-line.item`（選填）、`shipment.item`（選填、守衛）；整合 `stockOut` 不再有 `stockItem`。

- [ ] **Step 1: 寫失敗的測試**

`BuiltInMasterPackagesTests`：`TheCatalog_HasExactlyTheTwoMasters` 改成 `TheCatalog_HasExactlyTheThreeMasters`；加 `Item_HasTwoExtensibleModules_WithTheBaseFieldsOfTheDesign`、`Item_HidesSupplyTypeForServices`（規則存在且用共用規則引擎評估：`itemType=opt_service` → supplyType 隱藏、`opt_goods` → 顯示；P0-6 的自動化部分）、`Apps_UseTheItemMasterInsteadOfTheirOwnProductAndItem`。

`ItemMasterTests`（前綴對應驗收編號）：

```csharp
P0_1_ItemMaster_OpensWithInventory_AndClosesWithIt()   // Open；master-item、master-item-style 分區「主檔」；關閉 → Closed、讀得到、新增 409；另兩案只開 CRM、只開 MES → Open
P0_2_OldProductAndItemModules_AreGone()                // 依序開 CRM、進銷存、MES：沒有 crm-product、inv-item；選單「主檔」有「品項」「款式」，CRM、進銷存沒有「產品」「品項」
P0_4_ContributionFieldAccess_OnlyTightensOwnGroups()   // 三份測試套件：別人的群組、visible → 拒絕且指出那一筆；自己的群組 Hidden cost → 通過
P0_5_RequiredFieldsAndDefaults()                       // 只填名稱 → 錯誤指出品號必填；A-100「示範品」→ itemType=goods、supplyType 空
P0_7_PriceAndCost_FillSeparately()                     // A-100 售價 100、進價 60：採購明細 60；出貨明細、CRM 報價明細、CRM 訂單明細 100
P0_9_StyleListsItsItems_AndIsNotPickable()             // 款式「經典款」、B-1、B-2 指向它 → 款式的反向關聯回 B-1、B-2；採購明細品項候選沒有「經典款」
P0_10_StockDocuments_CannotPickServiceItems()           // 進貨明細候選有 A-100 無 S-1；進貨、出貨、盤點明細、庫存異動寫 S-1 都被守衛擋、筆數不變
P0_12_SalesAndPurchase_CanPickServiceItems()            // CRM 報價明細、CRM 訂單明細、採購明細給 S-1 都成功
P0_13_SalesCannotSeeCost()                             // CRM sales、MES sales 讀清單與單筆沒有 cost；CRM manager、MES salesManager 有 cost=60；MES sales（有列印匯出權）CSV 匯出沒有 cost；CRM sales 沒有匯出權（照原權限），匯出 403
P0_14_ItemPermissions()                                // keeper 改名 403；viewer 讀得到、沒有 price 與 cost；MES planner 新增 P-1 成功；CRM sales 新增 403
P0_15_SameGroupMappedTwice_TighteningWins()            // g1 同時對應 CRM sales 與進銷存 buyer：沒有 cost
P0_16_CloseAndDeleteContributor_CostVisibility()        // 關 CRM 後仍沒有 cost；刪 CRM 後 cost=60
CostHidden_AcrossExportReportAndFill()                 // Review Focus 3：g1 成員 CSV 匯出品項沒有 cost；報表含 cost 欄位時被遮；新增採購明細選 A-100，price 不是 60（帶值不帶出隱藏欄位）
ItemChangedToService_ExistingReceiptStaysReadable()    // Review Focus 4
```

`MesItemMasterTests`：

```csharp
P0_3_OpenOrder_DoesNotChangeItemFields()               // 6 種開啟順序：欄位代號集合相同；區塊序列 = [基本, 進銷存貢獻(含 safetyStock)]（只帶權限的貢獻不建區塊；實際不是這樣就停下回報）
P0_8_WorkOrderAndLines_SnapshotTheItem()               // 工令選 A-100 改品名「示範品（藍）」→ itemNo=A-100、itemName=示範品（藍）；訂單明細帶 A-100／示範品／個／100；報價明細不選品項、品號 X-1 → 成功、item 空
P0_11_WorkOrder_RejectsServiceItems_AndRequiresAnItem()  // S-1 → 守衛擋；不給 → 錯誤指出品項必填；A-100 → 成功
MesShipment_RejectsServiceItems()                      // 出貨單 item 給 S-1 → 守衛擋
MesShipment_ItemIsNotFilledFromTheWorkOrder()           // 選工令 WO-1（A-100）後 shipment.item 仍空白
P0_17_MesShipment_DeductsStockWithItsOwnItem()          // W1 有 A-100 10、B-200 10；工令 A-100、出貨選 B-200 數量 3 出貨 → 只扣 B-200（剩 7）、A-100 不變；取消 → 回 10；不選品項出貨 → 檢查擋下「整合啟用中，已出貨的出貨單必須指定庫存品項」；套件沒有 stockItem
P0_18_MesAlone_ShipmentSaves()                         // 只開 MES：工令 A-100、出貨 3 → 已出貨；沒有庫存異動模組
```

- [ ] **Step 2: 跑測試確認失敗**

Run: `cd backend && dotnet test tests/DynamicModules.ApplicationTests --filter "FullyQualifiedName~BuiltInMasterPackagesTests"`；`sh <test-lock> dotnet test tests/DynamicModules.WebAPITests --filter "FullyQualifiedName~ItemMasterTests|FullyQualifiedName~MesItemMasterTests"`
Expected: FAIL

- [ ] **Step 3: 寫 `item.app.json`**（照 Interfaces；結構仿 `partner.app.json`；四語標籤；`x-translation` 註記）

- [ ] **Step 4: 改 `inventory.app.json`（1.4.0）**
  - 刪模組 `item`；`requires.masters` 加 `{ "id": "item", "modules": ["item", "style"] }`。
  - 貢獻 `item/item`：區塊 `inventory`「進銷存」，欄位 `safetyStock`（照原設定）；權限照原 `inv-item`（`buyer`、`manager` 讀增改刪＋列印匯出＋看價，`keeper` 讀＋列印匯出＋看價，`viewer` 只讀）。貢獻 `item/style`：不帶欄位，權限同上。
  - `po-line.item`：參照主檔，`fill` 從 `item/item.name`→`itemName`、`item/item.unit`→`unit`、`item/item.cost`→`price`，不加守衛。
  - `receipt-line.item`、`shipment-line.item`、`adjust-line.item`、`move.item`：參照主檔＋服務守衛；`fill` 來源改主檔符號（出貨明細 `price` 從 `item/item.price`）。
  - 驗收：`grep -n '"from": "item\.' backend/apps/inventory.app.json` 為 0。

- [ ] **Step 5: 改 `crm-sales.app.json`（1.6.0）**
  - 刪模組 `product`；`requires.masters` 加 `item`（模組 `item`、`style`）。
  - `quote-line.product`、`order-line.product`：參照主檔，`fill`（`mode: "default"`）從 `item/item.name`→`productName`、`unit`、`price`（訂單明細的帶值是新加的，主控裁決）。欄位代號、轉換、列印不動。
  - 貢獻 `item/item`：不帶欄位（區塊 `crm`「CRM」），權限照原 `crm-product`（`sales` 讀＋看價、列印匯出 false；`manager` 全部）；`fieldAccess`：`{ "field": "item/item.cost", "group": "sales", "access": "hidden" }`。貢獻 `item/style`：權限同上、無 fieldAccess。

- [ ] **Step 6: 改 `mes.app.json`（1.4.0）**
  - `requires.masters` 加 `item`（模組 `item`、`style`）。
  - `workorder.item`：參照主檔、必填、服務守衛，`fill`（`mode: "default"`）`item/item.no`→`itemNo`、`name`→`itemName`、`unit`→`unit`。
  - `line.item`、`quote-line.item`：參照主檔、選填、不加守衛，`fill`（`mode: "default"`）`no`→`itemNo`、`name`→`itemName`、`unit`→`unit`、`price`→`price`；報價轉訂單的轉換加 `quote-line.item → line.item`。
  - `shipment.item`：參照主檔、選填、服務守衛，放在 `workOrder` 後面，不設 `fill`。
  - 整合 `stockOut`：刪 `stockItem`；`with[0].modules` 改 `["warehouse", "move"]`；事件 `post` 的 `move.item` 改從 `shipment.item`；檢查 `mes-stock-item-required` 改查 `shipment.item`（代號、訊息不變）。
  - 貢獻 `item/item`：不帶欄位（區塊 `mes`「MES」），權限 `planner` 讀增改＋列印匯出＋看價（不刪），`sales`、`salesManager` 讀＋列印匯出＋看價，`floor`、`maint`、`qa` 只讀；`fieldAccess`：`item/item.cost` 對 `sales` Hidden。貢獻 `item/style`：權限同上。

- [ ] **Step 7: 修既有測試**（Files 列的類別；夾具建品項時帶 `no`、`name`；工令夾具帶 `item`）

- [ ] **Step 8: 跑 Step 2 與 Files 列的既有類別、`AppCatalogChecks`、`SeedDataTests`，全 PASS**

- [ ] **Step 9: Commit**（`feat(apps): 品項共用主檔，CRM、進銷存、MES 改用主檔品項`）

---

### Task 3: Demo 種子改用主檔品項

**模型：** sonnet。改種子前照 `.claude/rules/backend.md` 先 grep 既有斷言。

**Files:**
- Modify: `backend/src/DynamicModules.Application/Dynamic/DemoService/Scenarios/MasterScenario.cs`、`CrmScenario.cs`、`InventoryScenario.cs`、`MesProductionScenario.cs`、`MesQuoteScenario.cs`、`OrderScenario.cs`、`TaskBoardScenario.cs`（有引用就改）、`DemoStructure.cs:152`（主檔清單加 `"item"`）
- Modify: `backend/tests/DynamicModules.ApplicationTests/Dynamic/Demo/DemoStructureTests.cs`（`inv-item` 等）
- Modify: `docs/superpowers/specs/2026-11-10-shared-master-design.md` 的 P0-22（依主控裁決改寫，標「主控裁決 2026-11-29，待使用者確認」）
- Test: `DemoStructureTests` 加 `P0_19_DemoItems_FollowTheItemMasterRules`；既有測 `DemoOldCrm` 的類別加 `P0_22_DerivedOldCrm_UpgradesOntoTheItemMaster`

**Interfaces:**
- Consumes: Task 2 的欄位代號。
- Produces：`MasterScenario.ItemModule = "item"`、`StyleModule = "style"`；品項記錄放 `DemoPlan.Records["item"]`，`Facts` 有 `"no"`（string）、`"apps"`（string[]）、`"itemType"`（string）、`"category"`（string）；`public static List<DemoRecord> ItemsForApp(DemoPlan plan, string appId)` 依主表順序回該應用程式用的品項；`public static DemoRecord ItemByNo(DemoPlan plan, string no)` 用品號取（情境一律用品號取，不用數字索引）。

- [ ] **Step 1: 寫失敗的測試**

```csharp
P0_19_DemoItems_FollowTheItemMasterRules()   // 每筆有 itemType；被工令參照的都是 goods＋make；category=raw 的是 buy；service ≥ 3 筆且 supplyType 空；至少一筆款式有 ≥2 品項；no 不重複；期初盤點與所有庫存單據明細沒有服務品項
P0_22_DerivedOldCrm_UpgradesOntoTheItemMaster() // 推導的舊版 CRM 開啟 → 預覽成功無阻擋 → 套用後 quote-line.product 的參照目標是 master-item、item 主檔 Open
```

- [ ] **Step 2: 跑測試確認失敗**

Run: `cd backend && sh <test-lock> dotnet test tests/DynamicModules.ApplicationTests --filter "FullyQualifiedName~DemoStructureTests|FullyQualifiedName~P0_22"`
Expected: FAIL

- [ ] **Step 3: 實作**
  - `MasterScenario`：品項約 24 筆（以原 `InventoryScenario.Items` 為基礎，CRM 原產品併入成品類，同名合併成一筆），每筆指定 `no`（例 `RM-001`、`FG-101`）、`itemType`、`category`、`unit`、`price`、`cost`、`supplyType`（成品 `make`、原料與其他實物 `buy`、服務不設）；服務 3 筆：安裝服務、運費、保固延長；款式至少一組（例「經典款」底下同款不同顏色的兩個成品）。只建立已開啟應用程式需要的品項，建立時間早於最早引用它的單據；進銷存開啟時同一筆寫 `safetyStock`。
  - `CrmScenario`：不再建產品，報價明細從 `ItemsForApp` 的成品取用。
  - `InventoryScenario`：不再建 `inv-item`；期初盤點只遍歷實物品項；採購明細單價變成進價。
  - `MesProductionScenario`：工令帶 `item`；出貨單填 `item`（不再填 `stockItem`；`stockWarehouse` 仍是整合欄位，`DemoStructure.WithIntegrationFieldsAsync` 照舊保留）。`MesQuoteScenario`、`OrderScenario`：有對應品項的明細填 `item`，其餘維持手打品號。
  - `DemoStructure`：主檔清單加 `item`；確認預檢衝突訊息涵蓋 `master-item`、`master-item-style`。
  - 改寫設計文件 P0-22。

- [ ] **Step 4: 跑 Step 2 與 `DemoGeneration*`、`SeedDataTests`，全 PASS**（Demo 類測試重，經 `<test-lock>`）

- [ ] **Step 5: Commit**（`feat(demo): Demo 種子改用主檔品項、款式與服務品項`）

---

### Task 4: 手冊、官網核對與本機走查

**由主控自己做**（要瀏覽器 MCP）；文案可派文件 worker。

**Files:**
- Modify: `docs/manual.md`
- 核對：`site/index.html`

- [ ] **Step 1: 改手冊**：§6.7 共用主檔加「品項」（品項與款式、品項類型與供應方式的顯示、**進價對 CRM 與 MES 的業務群組隱藏，其他對品項有看價權的群組看得到**、服務品項選不到的單據）；§10 Demo 說明加品項、服務、款式；「共用主檔的模組代碼」清單加 `master-item`、`master-item-style`；「內建的共用主檔預設關任務」清單加品項；§18 共用主檔清單加品項；CRM、進銷存章節的「產品」「品項」選單改指主檔；MES 工令品項必填、出貨單的品項欄位。文案以畫面實際文字為準。
- [ ] **Step 2: 官網核對**：`site/index.html` 寫到的「品項、倉庫…」仍成立；沒有寫到產品／品項分屬的句子就不改，交付說明寫「官網不需改」。
- [ ] **Step 3: 本機 Demo 走查**：`bash scripts/unattended/local-demo.sh <worktree 絕對路徑>`，照 `formwright-demo-verify` skill：
  - P0-6：主檔→品項→新增，品項類型選服務 → 供應方式消失；改回實物 → 出現。
  - P0-9：新增款式「經典款」、品項 B-1、B-2 選它 → 款式頁反向關聯分頁兩筆；採購明細品項挑選器沒有「經典款」。
  - P0-20：業務帳號看品項沒有進價；採購帳號看得到；倉管開進貨單挑選器沒有服務品項。
  - RWD：品項清單、品項表單、款式表單用 `scripts/unattended/rwd-check.js` 量 390、820、1366、1920，`failed` 都是 false；淺色、深色各看一次。
- [ ] **Step 4: Commit**（`docs(manual): 品項共用主檔`）

---

### Task 5: 後段（對照驗收、回填）

- [ ] 照 lifecycle plugin 的 `skills/implement/references/after.md`（絕對路徑由主控給）做：逐案對照設計文件驗收 P0-1～P0-22（測試名稱或走查結果，沒跑到的標未驗證）。P0-21 的證據是 CI gate 的後端全套與前端 vitest（含 `MainLayout.vitest.spec.ts`；前端夾具裡的 `inv-item` 只是測試資料，不需改，交付說明寫明）。回填設計文件與 feature.md、完成條件。

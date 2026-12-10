# s2g1 單位換算與庫存異動結構 Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** 補上 s2g 與稅別幣別共用的核心能力（查表 `lookup`、位數來源 `scaleFrom`、被引用後鎖欄位 `lockWhenReferenced`、主檔套件 `checks`、主檔出廠記錄 `seedRecords`），加上每單位價格 `perUnitOf`、唯讀明細追溯的 `derive`、記錄來源 `origin`；再用它們把品項改成「單位主檔＋換算明細」，所有單據明細選單位、帶換算率快照、算庫存單位數量，庫存異動一律以庫存單位入帳並存單據單位快照，異動類型一次定全 14 種。

**Architecture:** 新設定全部是欄位設定（`FieldConfig` 新屬性）與套件鍵，格式升到 19。寫入管線在既有 `ReferenceFill → DefaultChainFill` 之後加 `LookupFill`（查表帶值）與 `PerUnitPrice`（每單位價格），`RecordValueProcessor.Process` 之後加 `LookupCandidates`（候選驗證）與 `ScaleFromCheck`（位數），三條寫入路徑（`RecordCreator`、`UpdateRecordHandler`、`DetailWriter`）都呼叫同一組元件；被引用後鎖欄位與「用過的查表列」守衛是寫入階段 `ReferenceLockStage`（Order 9，在事件之後讀日誌）。前端即時預覽走新的列預覽 API（同一組元件算，前端不另算一份）。記錄來源從 `Dynamic_EventFact` 推得，不加欄位、不做 migration。

**Tech Stack:** .NET 8、EF Core（SQLite／PostgreSQL）、MediatR、xUnit；Vue 3＋Quasar、vitest；靜態官網 `site/`。

**Spec:** `docs/superpowers/specs/2026-12-03-inventory-enhancement-design.md`（以下「設計」；§、C-xx、D-xx、T-G 都指這份）。s2g1 範圍：§3、§5、§6、§11 的 C-01、C-02、C-03、C-04、C-13、C-16、C-17、C-19、§13 的 s2g1 部分、§14 屬 s2g1 的開關組合、§17 的 s2g1 部分、T-G1～T-G11、T-G54、T-G60 的查表部分。已拍板不重問：設計 §15 全部、D-29、D-30（格式 19）、「沒有客戶」（內建積木包直接改寫、不做搬遷、Demo 重建）、設計器對新設定只檢視、保留、不提供編輯。

## Global Constraints

- 格式：`AppPackageData.CurrentFormatVersion` 18 → **19**；新常數 `AppPackageValidator.UnitFormatVersion = 19`（新檔 `AppPackageValidator.V19.cs`）。格式 18 以下出現 19 的鍵整份拒絕，錯誤文字照既有格式「`{at}: formatVersion 19 才支援 {鍵}`」；`AppJson.Format19KeysInOlderFormat` 與 `app.schema.json`（`formatVersion` enum 加 19、`allOf` 加「18 以下不收」）同步。格式 19 的鍵：欄位 `config.lookup`、`config.scaleFrom`、`config.lockWhenReferenced`、`config.perUnitOf`；`defaultChain` 鏈項 `{ "lookup": {…} }`；沒有 `linePick` 的 `lineTrace` 帶 `derive`；主檔套件的 `checks`、`seedRecords`。
- 套件版號與格式（只升一次，第一個動到該檔的 task 升）：`item` 1.0.0 → **2.0.0**、格式 7 → 19；`sales` 1.6.0 → **2.0.0**、18 → 19；`purchase` 1.1.0 → **2.0.0**、18 → 19；`inventory` 2.2.0 → **3.0.0**、16 → 19；`production` 2.5.0 → **3.0.0**、18 → 19。已發行的效果代號、狀態選項代號不改名（`.claude/rules/app-packages.md`）。依「沒有客戶」直接改寫：刪掉的欄位與選項不做搬遷。
- 錯誤碼與繁中訊息（設計 §13.4；英、泰、越由實作者翻，語氣照同表既有鍵）：
  - `LookupNotCandidate` 400「「{0}」不在{1}可選的範圍內」（{0} 選到的值的標題，{1} 欄位名稱），錯誤掛在該欄位鍵。
  - `ScaleExceeded` 沿用；位數來自 `scaleFrom` 時改用新文字鍵 `ScaleExceededFrom`「小數最多 {0} 位（依「{1}」的設定）」（{1} 是提供位數的記錄標題，例「瓶」）。錯誤類別仍是 `ScaleExceeded`（見決策紀錄 P-07）。
  - `FieldLockedByReference` 409「「{0}」已經被「{1}」使用，不能改「{2}」」（{0} 記錄標題、{1} 引用它的模組名稱、{2} 欄位名稱）；讀者對引用模組沒有讀取權時 {1} 用新鍵 `ReferenceOtherRecords`「其他記錄」。
  - `LookupRowInUse` 409「「{0}」已經被「{1}」使用，不能刪除，不再使用請改成停用」（決策 P-08；設計 §13.4 沒列，屬 C-04「被查表引用過就鎖刪除」的訊息）。
  - 訊息遮罩（#277、#280 補記，實作以此為準）：`LookupNotCandidate`、`FieldLockedByReference`、`LookupRowInUse` 的 {0} 只在操作者通過目標模組 Read、資料範圍、標題欄位可見（`TitleVisibleTo`）時是記錄標題，否則用記錄 Id；後兩者的 {1} 在操作者讀不到引用模組時用 `ReferenceOtherRecords`「其他記錄」。系統身分下的寫入（事件回寫、外部資料來源）也照原操作者判斷，身分不是使用者就都不揭露。只影響訊息，不影響守衛。
  - `LineTraceDerivedLocked` 沿用既有 400「{0}由{1}帶入，不能修改」。
- 錯誤碼字串＝`MessageText` 鍵名；後端訊息進 `Common/MessageText.cs` 四語表（常數＋`Table` 條目），前端文字進 `shared/i18n/{zh-TW,en-US,th,vi}/ui.json` 四語、鍵集合一致、維持單行 JSON。新的 `FieldConfig` 屬性要在四語 `ui.json` 補 `apps.upgrade.prop.<鍵>`（`UpgradeDisplayKeyTests`），以 Id 為值的屬性登記在該測試的 `ConfigRenames`。
- 換算的可寫死清單（設計 §14.3 第 1 點，交付說明逐條列出）：數量 3 位小數、換算後四捨五入 3 位；換算率「1 交易單位＝N 庫存單位」、6 位小數；單位小數位上限 3；有異動後不能改庫存單位；單位被引用後不能改小數位；換算率快照不隨主檔變；單位代碼唯一；用過的換算列不能刪。其餘一律是套件資料。
- 業務詞：核心新程式（`References/`、`RecordService/`、`EventService/`、`CheckService/` 等）不出現「單位、換算、品項、庫存、訂單」等業務詞，用「查表、位數、引用、來源、比例」；新檔若放進 `NoBusinessWordsTests` 掃描的目錄就受它約束。
- migration：**本段沒有**（C-13 的 `Dynamic_EventFact.TargetRecordId` 索引已存在；C-17 的「第一次開啟」＝App 表沒有該主檔的列，不需旗標，決策 P-03）。任何 task 若發現非加不可，停下回報主控，不自行加。
- 測試只跑窄範圍：`dotnet test backend/tests/<專案> --filter "FullyQualifiedName~<類名>"`；改到套件或種子再加 `AppCatalogChecks`、`SeedDataTests`、`Demo` 命名空間；改到 `ui.json` 加 `locales.vitest.spec.ts`。新增或修改 repository、raw SQL、並行相關測試的類別標 `[Trait("Category", "Postgres")]`，並用 `FORMWRIGHT_TEST_DB=postgres` 跑一次（`docs/ai/testing.md`）。`[Theory]` 參數只放可序列化的值。前端 `cd frontend && bunx vitest run <路徑> --maxWorkers=2`、`bun run typecheck`。WebAPI 全套與 gate 只由主控跑。
- 有畫面的 task 用 `scripts/unattended/local-demo.sh` 起本機 Demo（背景執行，印 `READY` 才開始），以 390、820、1366、1920 四寬、淺深兩主題驗過，`scripts/unattended/rwd-check.js`（`evaluate_script` 用）回 `failed: false`；截圖存 `.tmp/implement/s2g1/rwd/`。
- 公開 repo：Demo 資料虛構、不寫公司名稱與個人絕對路徑、不出現單一產業專屬內容（不提模具業）。
- git：逐檔 `git add`，不用 `-A`／`.`、不 `--no-verify`；commit 訊息 Conventional Commits、繁中描述、scope 用 `s2g1`，結尾附主控給的 attribution。

## Review Focus

1. **轉換建出的明細帶來源的換算率快照，不被查表重算**：品項主檔的換算率在採購單建立後改了，採購轉進貨時進貨明細的 `unitRatio` 仍是採購明細的值。→ Task 4 `LookupValue_ProvidedBySystemKey_NotRecomputed`、`LookupValue_EventSetKey_NotRecomputed`；Task 13 `PoToReceipt_MasterRatioChanged_KeepsPoLineRatio`。
2. **新增列直接選非預設單位、沒送單價（API 或 MCP 呼叫）**：單價依「預設單位的換算率」換成所選單位（帶 480／箱、選「打」→ 240），不能把每箱價格當成每打價格。→ Task 7 `NewRow_NonDefaultUnit_NoPrice_PriceConvertedFromDefault`。
3. **沒有品項的列（服務或自由文字列）**：單位可選任何啟用中的單位、換算率 1、不檢查庫存單位小數位；挑選器不顯示「請先選品項」。→ Task 5 `NoParentValue_CandidatesAreAllActive`、Task 6 `ScaleFrom_ViaEmpty_NotChecked`、Task 16 `unitPicker_NoItem_NotBlocked`。
4. **單位停用後**：新列選不到、存檔 400；既有列保留原單位照常可存（不溯及既有）。→ Task 5 `InactiveTarget_NotListed_NewValue400_StoredValueKept`。
5. **沖銷（取消出貨、取消盤點）**：沖銷異動的 `docQty` 與 `qty` 一起取負，`docUnit`、`unitRatio` 照抄；沖銷寫入不觸發位數、候選、鎖定檢查（鏡像值）。→ Task 14 `ShipmentCancel_MirrorNegatesDocQty_CopiesUnitAndRatio`。；檢查被跳過的證據在核心層：Task 5 `Mirror_SkipsCandidateCheck`、Task 6 `Mirror_SkipsScaleCheck`（通用夾具的 `log` 宣告為分錄，沖銷寫出停用目標與超位數的鏡像值仍成功）。

---

## g1-1 共用核心（Task 1～10）

所有核心 task 共用一份測試套件 `backend/tests/DynamicModules.WebAPITests/Dynamic/AppTestPackagesLookup.cs`（Task 1 建立，之後每個 task 把自己的鍵加進去；不用業務詞，照 `NoBusinessWordsTests` 精神）。完整形狀：

- 主檔 `test-lk`（`kind: master`、格式 19）：
  - `measure`（key `master-lk-measure`、extensible）：`code` 文字必填、`name` 文字必填、`places` 整數必填預設 0（驗證規則 0～3）、`active` 布林預設勾。
  - `thing`（key `master-lk-thing`、extensible）：`name`、`baseMeasure` 參照 `measure` 必填、`sellMeasure` 參照 `measure`、`price` 貨幣 0 位。
  - `thing-alt`（key `master-lk-thing-alt`，`thing` 的明細）：`thing`（明細關係）、`measure` 參照必填、`factor` 小數 6 位必填、`active` 布林預設勾。
- 應用程式 `test-lk-doc`（requires 主檔 `test-lk` 三個模組）：
  - `doc`（`no`、`docDate` 日期、`status`：`draft`→`posted`→`cancelled`）、`line`（`doc` 明細的明細模組）：`thing` 參照（`fill` default：`price ← thing.price`）、`measure` 參照、`factor` 小數 6 位唯讀、`qty` 小數 3 位、`baseQty` 公式 `ROUND({qty} * {factor}, 3)` 3 位、`price` 貨幣 0 位。
  - `log`（獨立）：`thing` 參照、`measure` 參照、`qty` 小數 3 位、`docNo` 文字。事件 `lk-doc-post`（`draft → posted`，`create` each `line` → `log`，效果代號 `post`）。
  - `out`（`no`、`status`）＋`out-line`：`sourceLine` lineTrace 唯讀 → `line`、`measure` 參照、`factor` 小數 6 位、`qty`；轉換 `lk-doc-to-out`（`sourceStates: ["posted"]`，`copy` `measure`、`factor`，寫法照 `AppTestPackagesConversion`）。
- 夾具入口：`AppTestPackagesLookup.Master(int formatVersion = 19)`、`AppTestPackagesLookup.Doc(int formatVersion = 19)` 回 JSON 字串；`ImportBothAsync(HttpClient)` 匯入並開啟兩份（照 `PartnerEventTestKit.ImportAsync`）。

### Task 1: 格式 19 骨架＋C-16 主檔套件可帶檢查（T-G11 第 1 步的 `checks` 部分）

**Files:**
- Modify: `backend/src/DynamicModules.Application/Dynamic/AppService/Data/AppPackageData.cs`（`CurrentFormatVersion = 19`；doc comment 補「19：s2g1 查表、位數來源、被引用鎖、每單位價格、主檔檢查與出廠記錄、唯讀追溯 derive」）
- Create: `backend/src/DynamicModules.Application/Dynamic/AppService/AppPackageValidator.V19.cs`（`UnitFormatVersion = 19`、`Format19Structure`、`Format19FieldReferences`，檔頭註解「之後同版新鍵也加在這裡」）；Modify: `AppPackageValidator.cs:146`（`Structure()` 內接在 `Format18Structure` 後呼叫）、`AppPackageValidator.V3.cs:158`（接在 `Format18FieldReferences` 後）
- Modify: `AppService/AppJson.cs:99`（新增 `Format19KeysInOlderFormat(JsonObject obj, int version)`，掃 `modules[].blocks[].fields[].config`、`contributions[].fields[].config`、`integrations[].fields[].config`；本 task 只放主檔的 `checks`）
- Modify: `AppService/AppPackageValidator.V6.cs:88`（`MasterStructure`：格式 19 起 `checks` 只收 `function: "count"`、`module` 是本主檔模組、`groupBy` 與 `where` 只引用本主檔欄位；其餘 `events` 等照舊拒絕；18 以下帶 `checks` 照舊「主檔積木包不收 checks」）
- Modify: `AppService/AppFlowInstaller.cs:62-72`（主檔開啟也呼叫 `InstallChecksAsync`；確認 `OpenApp.cs` 的主檔分支 `OpenCoreAsync(asMaster: true)` 會走到 flows 安裝，沒有就補呼叫）
- Modify: `backend/apps/app.schema.json`（`formatVersion` enum 加 19；`allOf` 加「`maximum: 18` 時主檔 `checks` 必須為空」與 config 新鍵的 `not.required`，`$comment` 照 18 版寫法）
- Modify（18 → 19，斷言理由改「格式 19：s2g1 單位換算共用核心」）：`backend/tests/DynamicModules.ApplicationTests/Dynamic/AppFormat10PackageTests.cs:62`；`backend/tests/DynamicModules.WebAPITests/Dynamic/` 的 `AppV3Tests.cs:170`、`AppFormat10ApiTests.cs:171`、`InventoryAppTests.cs:353`、`InventoryApprovalTests.cs:311`、`AppMeasureLabelPackageTests.cs:76`、`EventAmendDeclarationTests.cs:52`、`ParentFilterPackageTests.cs:99`、`AppFormat8Tests.cs:554,784`、`RefGuardTests.cs:278`、`AppFormat18Tests.cs:163`、`SharedMasterMergeTests.cs:238`、`ConversionToleranceTests.cs:571`、`AppV4Tests.cs:134`、`AppFormat13Tests.cs:118`、`AppTaskToggleTests.cs:115`、`AppFormat7Tests.cs:196`、`IntegrationEventLifecycleTests.cs:678`。閘訊息「formatVersion 18 才支援…」的斷言（`EventAmendDeclarationTests.cs:68,143,152`、`AppFormat18Tests.cs:141`、`LineToleranceTests.cs:126,133`）與套件自己的格式（`InventoryPackageTests.cs:34`、`MesPackageTests.cs:20`、`AppFormat10PackageTests.cs:380`）本 task 不改。
- Create: `backend/tests/DynamicModules.WebAPITests/Dynamic/AppTestPackagesLookup.cs`（先只有主檔 `measure` 與 `code` 唯一檢查、`doc`／`line`／`log`／`out` 的最小欄位）、`backend/tests/DynamicModules.WebAPITests/Dynamic/AppFormat19Tests.cs`（照 `AppFormat18Tests.cs:25` 的 `Package(int formatVersion = 19, …)` 工具）

**Interfaces:**
- Produces: `AppPackageValidator.UnitFormatVersion`（`const int`，19）；`AppPackageValidator.Format19Structure(AppPackageData p, List<string> errors, Dictionary<string, MessageRef> refs)`（呼叫點 `AppPackageValidator.cs:146` 之後）、`Format19FieldReferences(AppPackageData p, Dictionary<string, TemplateField> fields, MasterScope scope, Func<…> targetField, List<string> errors)`（參數型別照 `AppPackageValidator.V18.cs:160` `Format18FieldReferences` 抄）；`AppJson.Format19KeysInOlderFormat(JsonObject obj, int version) : List<string>`。Task 2～8 各自往這三處加自己的鍵。
- 主檔檢查的錯誤字串：`checks[{i}].function: 主檔積木包的檢查只收 count`、`checks[{i}].module: 只能檢查本主檔的模組`。

- [ ] **Step 1: 寫失敗測試** `AppFormat19Tests`：
  - `Format18_MasterWithChecks_Rejected`：格式 18 主檔帶 `checks` → 400，訊息含「formatVersion 19 才支援 checks」。
  - `Format19_MasterCountCheck_Installed_DuplicateCode400`：匯入 `AppTestPackagesLookup.Master()`，新增兩筆 `code` 相同的 `measure` → 第二筆 400，訊息是檢查自己的訊息。
  - `Format19_MasterSumCheck_Rejected`：主檔帶 `function: "sum"` → 400 含「主檔積木包的檢查只收 count」。
  - `Format19_MasterEvents_StillRejected`：主檔帶 `events` → 照舊「主檔積木包不收 events」。
  - `CurrentFormat_Is19`（在 `AppFormat10PackageTests.cs:62` 改名為 `CurrentFormatVersion_Is19`）。
- [ ] **Step 2: 跑測試確認失敗**：`dotnet test backend/tests/DynamicModules.WebAPITests --filter "FullyQualifiedName~AppFormat19Tests"`。
- [ ] **Step 3: 實作** 常數、V19 骨架、閘、主檔檢查放寬與安裝、schema；改上列 19 處 18 → 19。
- [ ] **Step 4: 跑測試**：`AppFormat19Tests`、`AppSchemaTests`、`AppFormat10PackageTests`、`AppCatalogChecksTests`、`BuiltInMasterPackagesTests`，以及上列改過的測試類別（逐個 `--filter`），全綠。
- [ ] **Step 5: Commit** `feat(s2g1): 套件格式 19 與主檔套件可帶唯一類檢查（C-16）`

### Task 2: C-17 主檔出廠記錄 `seedRecords`

**Files:**
- Modify: `AppService/Data/AppPackageData.cs`（`AppPackageData` 加 init `List<AppSeedRecord> SeedRecords`（預設空）；新 `record AppSeedRecord(string Module, JsonObject Values)`）、`AppService/Upgrade/UpgradeItems.cs:96-`（`SeedRecords` 登記在 `NotCompared`：只在第一次開啟建，升版不比對，設計 §11 C-17）
- Modify: `AppService/AppPackageValidator.V19.cs`（`seedRecords` 只能出現在主檔套件、格式 19 起；`module` 是本主檔模組；`values` 的鍵是該模組欄位代號，值照欄位型別驗；下拉值寫選項代號；每個主檔最多 100 筆，錯誤「seedRecords: 最多 100 筆」）、`AppJson.cs`（閘加 `seedRecords`）、`app.schema.json`
- Create: `AppService/SharedMasters/MasterSeedRecords.cs`；Modify: `AppService/Commands/OpenApp.cs:94-103`（只在 `master is null` 的首次開啟分支、`OpenCoreAsync(asMaster: true)` 完成後呼叫；重新開啟分支 105-108 與已開啟分支不呼叫）
- Modify: `AppTestPackagesLookup.cs`（`measure` 加兩筆出廠記錄：`{ code: "A", name: "甲", places: 0 }`、`{ code: "B", name: "乙", places: 3 }`）
- Test: `AppFormat19Tests.cs`（續）

**Interfaces:**
- Produces: `MasterSeedRecords.CreateAsync(App master, AppPackageData package, CancellationToken ct) : Task<ServiceResult?>`——以系統身分（`ISystemIdentity`）逐筆走 `RecordCreator.ValidateAsync`＋`InsertAsync`（記錄驗證、自動編號、索引、歷程都照一般新增），全部寫入並 `SaveChanges` 後**直接呼叫注入的 `CheckStage.RunAsync`**（`OpenAppRequest` 不是 `IRecordWriteRequest`，`RecordEffectsBehavior.cs:23` 不會替它跑寫入階段；日誌裡已有這批 `Added` 項目，主檔的 count 檢查在 Task 1 已於同一交易安裝）。任一筆驗證失敗或檢查不過回 409（訊息列出模組與第幾筆，檢查失敗照檢查自己的訊息），OpenApp 回傳它、交易回滾；成功回 null，由 OpenApp 的交易一起 commit。
- 決策 P-03：「第一次開啟」＝App 表沒有該 Key 的列；主檔被刪除後再開視為第一次，會再建。

- [ ] **Step 1: 寫失敗測試**：
  - `SeedRecords_FirstOpen_CreatesTwo`：開 `test-lk-doc`（帶出主檔）→ `measure` 有甲、乙兩筆，`places` 分別 0、3。
  - `SeedRecords_EditedThenUpgrade_NotRecreatedNorOverwritten`：改「甲」名稱、刪「乙」，再以同主檔 1.0.1 升版 → 仍只有改過名的甲。
  - `SeedRecords_AppClosedAndReopened_NotRecreated`：關閉再重開 `test-lk-doc`（主檔不會關，仍驗證不重建）。
  - `SeedRecords_InNonMaster_Rejected`、`SeedRecords_Format18_Rejected`（「formatVersion 19 才支援 seedRecords」）、`SeedRecords_BadFieldCode_Rejected`、`SeedRecords_ViolatesOwnCheck_OpenFails409`（兩筆同 `code`，被 Task 1 的唯一檢查擋，開啟整個回滾、App 表沒有主檔列）。
- [ ] **Step 2: 跑測試確認失敗**。
- [ ] **Step 3: 實作** DTO、驗證、`MasterSeedRecords`、OpenApp 首次分支、升版不比對登記（`UpgradeClassifierTests` 要求新屬性歸類）。
- [ ] **Step 4: 跑測試**：`AppFormat19Tests`、`UpgradeClassifierTests`、`AppSchemaTests`、`BuiltInMasterPackagesTests`、`SharedMasterMergeTests`，全綠。
- [ ] **Step 5: Commit** `feat(s2g1): 主檔出廠記錄 seedRecords，只在第一次開啟時建立（C-17）`

### Task 3: C-04 被引用後鎖欄位 `lockWhenReferenced`（T-G5 第 1、2 步的核心）

**Files:**
- Modify: `backend/src/DynamicModules.Domain/ValueObjects/FieldConfig.cs`（新屬性與 record）
- Create: `backend/src/DynamicModules.Application/Dynamic/References/ReferenceLockStage.cs`（`IWriteStage`，`Order => 9`）；Modify: `backend/src/DynamicModules.Application/DependencyInjection.cs`（照 `TraceGuardStage` 的註冊位置）、`RecordService/Data/RecordResponses.cs`、`RecordService/Queries/GetRecord/GetRecordHandler.cs`（`LockedByReference`）
- Modify: `FieldService/Data/FieldRules.cs`＋新 partial `FieldRules.Lock.cs`（`KeepLockSettings`：設計器沒帶保留、帶了不同 → 400 新鍵 `FieldPackageSettingLocked`「這個設定由積木包宣告，設計器不能修改」，寫法照 `KeepLinePick`，`FieldRules.LinePick.cs:20-29`）；`FieldService/Commands/UpdateField/UpdateFieldHandler.cs:50-54`、`AddField/AddFieldHandler.cs:48`（設計器新增帶這個設定 → 同一則 400）
- Modify: `TemplateService/TemplateInstantiator.cs`（`Config` 504 行起：`lockWhenReferenced` 原樣轉成 Domain 值，清單項不換 Id，決策 P-04）、`TemplateService/TemplateExporter.cs:240-336`（原樣匯出）
- Modify: `AppService/AppPackageValidator.cs:46-51`（`ConfigKeys` 加 `lockWhenReferenced`）、`AppPackageValidator.V19.cs`（形狀：`true` 或字串陣列，每項 `<app>/<module>.<field>`；`false`、空陣列拒絕）、`AppJson.cs`（閘）、`AppCatalogChecks.cs`（內建套件之間：清單項指到的 app、模組、欄位必須存在於目錄，且是參照本模組的參照欄位，錯誤「`{app}/{module}.{field}.config.lockWhenReferenced: 找不到 {項}`」）
- Modify: `Common/MessageText.cs`（`FieldLockedByReference`、`ReferenceOtherRecords`、`FieldPackageSettingLocked`）；`shared/i18n/*/ui.json`（`apps.upgrade.prop.lockWhenReferenced`）
- Modify: `AppTestPackagesLookup.cs`（`measure.places` 宣告 `lockWhenReferenced: true`；`thing.baseMeasure` 宣告 `["test-lk-doc/log.thing"]`）
- Test: `backend/tests/DynamicModules.WebAPITests/Dynamic/LockWhenReferencedTests.cs`（新，`[Trait("Category", "Postgres")]`：查引用走索引 raw SQL）

**Interfaces:**
- Produces:
  - Domain：`FieldConfig.LockWhenReferenced : LockWhenReferencedConfig?`；`public record LockWhenReferencedConfig(bool Any, List<LockReference>? Fields)`；`public record LockReference(string App, string Field)`（`Field` 是 `<module>.<field>` 套件代號）。JSON 讀寫：套件與 DB 都存 `true` 或 `["app/module.field", …]`（`[JsonConverter]`，照 s2f `AmendingFlag` 的 converter 寫法）。
  - 階段順序 `Order => 9`（`EventStage` 是 8；事件效果經 `EffectWriter.cs:64` 直接呼叫 handler、不再進 MediatR 階段，所以放在事件之後才看得到事件 `set` 與鏡像沖銷寫入的日誌項目）。
  - 判定（`ReferenceLockStage.RunAsync`）：對日誌（`IWriteJournal.Entries`，`JournalKind` 只有 `Added`、`Modified`）中 `Kind == Modified`、`AfterDeleted == false`、模組有宣告欄位、且該欄位前後值不同的項目：`Any` → `IModuleRepository.ListIncomingReferenceFieldsAsync(module.Key)` 中**非明細關係**的參照欄位（同模組的其他參照照算，例：分類的父分類），任一 `IRecordRepository.ListByRefAsync(fieldId, recordId)` 有未刪除記錄就鎖；`Fields` → 依 `App` 取已開啟的 App（`IAppRepository.GetByKeyAsync`、狀態 Open 或 Closed 都算，記錄是資料）與 `GetBindingsAsync` 的 `Field` 對應 Id，有未刪除記錄引用就鎖；找不到 App 或綁定（夥伴沒開）→ 該項略過。鎖住回 `ServiceResult.Conflict(MessageRef.Of(MessageText.FieldLockedByReference, 記錄標題, 模組名稱或「其他記錄」, 欄位標籤), MessageText.FieldLockedByReference)`。系統寫入（鏡像沖銷、事件 `set`）同樣受鎖（完整性守衛）。
  - `ReferenceLockStage.LockedFieldsAsync(Module module, long recordId, CancellationToken ct) : Task<IReadOnlySet<long>>`（記錄頁與前端唯讀提示用）。本 task 一併接上回應：`RecordService/Data/RecordResponses.cs` 的 `DynamicRecordResponse` 加 init `IReadOnlyList<string>? LockedByReference`（欄位 Key，只列讀者看得到的欄位，沒有就 null），`RecordService/Queries/GetRecord/GetRecordHandler.cs:48-60` 填入。Task 16 前端只消費它。
- 決策 P-04：清單項跨 app 時以套件代號存、執行時經 App 綁定解析（主檔套件不能 requires 一般應用程式，`AppPackageValidator.V6.cs` 的 requires 只能有 masters）。

- [ ] **Step 1: 寫失敗測試** `LockWhenReferencedTests`：
  - `Any_NotReferenced_CanChange`、`Any_ReferencedByThingBaseMeasure_409_MessageNamesModuleAndField`：甲被某 `thing.baseMeasure` 引用後改 `places` → 409 `FieldLockedByReference`，訊息「「甲」已經被「thing 模組名稱」使用，不能改「places 標籤」」。
  - `Any_ReferencedOnlyByDeletedRecord_CanChange`。
  - `Any_SameModuleOtherRecordReference_Locks`：夾具 `measure` 加 `parentMeasure`（參照 `measure`）；乙的 `parentMeasure = 甲` 後改甲的 `places` → 409；刪掉乙後可改。
  - `EventSet_ChangesLockedField_WholeRequestRolledBack`：夾具加一個事件 `set` 會改到 `thing.baseMeasure` 的效果；`log` 已引用該 `thing` 時觸發事件 → 409，整個請求回滾（觸發記錄也沒存）。
  - `GetRecord_ReturnsLockedByReference`：被引用後讀甲 → `lockedByReference` 含 `places`；未被引用時為 null。
  - `Any_DetailChildReferenceDoesNotCount`：`thing-alt` 對 `thing` 的明細關係不算引用（`thing` 上若宣告 `true` 也不因有明細列而鎖；夾具另加一個暫時欄位驗證）。
  - `List_LogReferencesThing_409`（T-G5 第 2 步的核心形狀）：建一筆 `log.thing = X` 後改 X 的 `baseMeasure` → 409；沒有 `log` 時可改（T-G5 第 1 步）。
  - `List_PartnerAppNotOpen_Ignored`：只開主檔（以另一個只依賴主檔的測試應用程式帶出）時，`baseMeasure` 可改。
  - `ReaderCannotReadReferencingModule_SaysOtherRecords`：引用模組對操作者不可讀 → {1} 是「其他記錄」。
  - `Designer_ChangeOrRemove_400_OmitKeeps`：設計器 `PUT` 欄位不帶 → 保留；帶不同 → 400 `FieldPackageSettingLocked`；設計器新增欄位帶它 → 400。
  - `Format18_WithLockWhenReferenced_Rejected`、`Package_BadShape_Rejected`（`false`、`[]`、`"x"`）。
  - `ImportExport_RoundTrip`：匯出後 `lockWhenReferenced` 與原文一致。
- [ ] **Step 2: 跑測試確認失敗**：`dotnet test backend/tests/DynamicModules.WebAPITests --filter "FullyQualifiedName~LockWhenReferencedTests"`。
- [ ] **Step 3: 實作** Domain、stage、設計器保留、套件讀寫與驗證、目錄對帳、訊息。
- [ ] **Step 4: 跑測試**：`LockWhenReferencedTests`（SQLite 與 `FORMWRIGHT_TEST_DB=postgres` 各一次）、`UpgradeDisplayKeyTests`、`AppCatalogChecksTests`、`IntegrationEventLifecycleTests`、`EventAmendDeclarationTests`（確認 Order 9 的既有階段與事件流程不受影響），全綠。
- [ ] **Step 5: Commit** `feat(s2g1): 被引用後鎖欄位 lockWhenReferenced（C-04）`

### Task 4: C-01a 查表帶值——`lookup` 的 `value` 模式與 `defaultChain` 鏈項

**Files:**
- Modify: `FieldConfig.cs`（`Lookup`；`DefaultChainLink` 改成二選一）
- Create: `backend/src/DynamicModules.Domain/Lookups/LookupMatch.cs`（純函式：從候選列挑一筆）、`backend/src/DynamicModules.Application/Dynamic/References/LookupReader.cs`（查表 IO：讀查表模組的列、權限、`asSystem`）、`References/LookupFill.cs`
- Modify: `References/DefaultChainFill.cs`（鏈項 `Lookup` 分支呼叫 `LookupReader`）；`RecordService/RecordCreator.cs:48`、`Commands/UpdateRecord/UpdateRecordHandler.cs:78`、`RecordService/DetailWriter.cs:220`（`chainFill.ApplyAsync` 之後呼叫 `lookupFill.ApplyAsync`，回傳的鍵併入 `systemKeys`）；`backend/src/DynamicModules.Application/DependencyInjection.cs`（本段新元件都註冊在這裡）
- Modify: `FieldService/Data/FieldRules.Tolerance.cs`（`CheckDefaultChainAsync` 驗鏈項 `lookup`；`ToleranceReferences` 收 lookup 引用的欄位 Id 給停用與刪除守衛）、`FieldRules.Lock.cs`（`KeepLockSettings` 一併保留 `Lookup`）
- Modify: `TemplateInstantiator.cs`（`HasDefaults` 426-430 加 `lookup`；`Config` 523-529 把 `lookup` 的欄位代號換 Id；`DefaultChain(m, chain)` 594 行支援 lookup 鏈項）、`TemplateGraph.cs:76-82`（lookup 引用的欄位加相依邊）、`TemplateExporter.cs:323-331`（Id 換回代號；解析不到整條不匯出並 `ExportFillSkipped`）
- Modify: `AppPackageValidator.cs`（`ConfigKeys` 加 `lookup`）、`AppPackageValidator.V18.cs:132`（`DefaultChainKeys` 改成「`ref`＋`field`」或「`lookup`」二選一；`lookup` 鏈項在格式 18 以下拒絕）、`V19.cs`（形狀與引用）、`AppJson.cs`（閘：config `lookup`、`defaultChain[].lookup`）、`app.schema.json`、`DeletePlanner.cs:336-368`（被 lookup 引用的欄位刪除守衛，blocker 種類沿用 `defaultChain` 那一種）
- Modify: `Common/MessageText.cs`（設計器與套件驗證鍵，見下）；`ui.json`（`apps.upgrade.prop.lookup`）
- Modify: `AppTestPackagesLookup.cs`（`line.factor` 宣告 lookup value 模式）
- Test: `backend/tests/DynamicModules.DomainTests/Lookups/LookupMatchTests.cs`（新）、`backend/tests/DynamicModules.WebAPITests/Dynamic/LookupValueTests.cs`（新）

**Interfaces:**
- Produces:
  - 套件形狀（設計 §11 C-01；匹配寫法與稅別幣別設計 §8.5 一致）：
    ```json
    "lookup": {
      "module": "test-lk/thing-alt",
      "match": [ { "field": "test-lk/thing-alt.thing", "eq": "thing" },
                 { "field": "test-lk/thing-alt.measure", "eq": "measure" },
                 { "field": "test-lk/thing-alt.active", "const": true } ],
      "date": { "field": "…", "onOrBefore": "docDate" },
      "value": "test-lk/thing-alt.factor",
      "candidates": "test-lk/thing-alt.measure",
      "baseline": { "ref": "thing", "field": "test-lk/thing.baseMeasure", "value": 1, "on": "measure" },
      "activeField": "test-lk/measure.active",
      "except": false,
      "asSystem": false }
    ```
    `eq` 是本模組欄位代號，或 `"$self"`（本筆 Id，給表頭查自己的明細，Task 5 用）、`"$parent.<代號>"`（表頭欄位）。`date`、`value`、`candidates`、`baseline`、`activeField`、`except`、`asSystem` 選填；`value` 與 `candidates` 至少一個。`baseline.value` 給 value 模式用（`on` 必填：本筆哪個欄位等於基準值時回 `value`）；candidates 模式 `baseline` 是一筆固定候選（`value`、`on` 不填）。`baseline.ref` 省略時 `field` 是**本模組欄位**，取本次請求合併後的值（新建、還沒有 Id 的表頭也可用；Task 11 品項的預設銷售單位用它指本筆的庫存單位）。`except: true` 只配 `candidates`：候選改成「`activeField` 啟用的全部目標，扣掉符合 `match` 的查表列的 `candidates` 值」（`baseline` 不可同時設定），Task 11 用它表達「庫存單位不能等於換算明細的單位」（決策 P-10）。
  - Domain：`FieldConfig.Lookup : LookupConfig?`；`public record LookupConfig(long ModuleId, List<LookupMatchItem> Match, LookupDate? Date, long? ValueFieldId, long? CandidateFieldId, LookupBaseline? Baseline, long? ActiveFieldId, bool Except, bool AsSystem)`；`public record LookupMatchItem(long FieldId, long? EqFieldId, string? EqSpecial /* "$self" */, bool EqParent, JsonElement? Const)`；`public record LookupDate(long FieldId, long OnOrBeforeFieldId, bool Parent)`；`public record LookupBaseline(long? RefFieldId, long FieldId, JsonElement? Value, long? OnFieldId)`（`RefFieldId` null＝本模組欄位）。
  - `DefaultChainLink` 改成 `public record DefaultChainLink(long RefFieldId, bool Parent, long FieldId, LookupConfig? Lookup = null)`；`Lookup` 有值時 `RefFieldId`、`FieldId` 為 0、`Parent` false。`DefaultChainFill` 與 s2f 既有測試（`DefaultChainCasesTests`）行為不變。
  - `LookupMatch.Pick(IReadOnlyList<LookupRow> rows, DateOnly? onOrBefore) : LookupPick`（`public record LookupRow(long Id, DateOnly? Date, DateTime ModifiedTime, JsonElement? Value)`；`public record LookupPick(LookupRow? Row, bool Ambiguous)`，沒有符合時 `Row` null、`Ambiguous` false；有 `onOrBefore` 時取日期 ≤ 它的最新一筆、同日取最後修改；沒有日期條件時多筆符合取 Id 最小的一筆、`Ambiguous` true。`LookupReader` 遇到 `Ambiguous` 照取、不報錯，唯一性由套件的 count 檢查保證）。
  - `LookupReader.ValueAsync(Module module, Field field, LookupConfig lookup, IReadOnlyDictionary<string, JsonElement?> row, IReadOnlyDictionary<string, JsonElement?>? header, long? selfId, CancellationToken ct) : Task<JsonElement?>`：任一 `eq` 來源空白 → 有 `baseline.value` 回它，否則 null（決策 P-05：沒有查表條件的列，例「沒有品項的列」，換算率取基準值 1）；`baseline` 命中（`on` 欄位值＝基準參照目標的 `field` 值）→ 回 `baseline.value`；否則依 `match` 查查表模組未刪除列（`ListWhereValuesInAsync`），`Pick` 後取 `value` 欄位。權限：一般情形照呼叫端對查表模組的讀取權與資料範圍（看不到當成沒查到，照 `DefaultChainFill.SourceValueAsync`）；`asSystem` 時以系統身分只讀那一個值。
  - `LookupFill.ApplyAsync(Module module, Dictionary<string, JsonElement?> input, IReadOnlyDictionary<string, JsonElement?>? previous, IReadOnlyDictionary<string, JsonElement?>? header, long? selfId, IReadOnlySet<string> requestSystemKeys, CancellationToken ct) : Task<IReadOnlySet<string>>`：對宣告 `lookup.value` 的欄位，在「新增列」或「`match`／`baseline.on`／`date.onOrBefore` 引用的本模組欄位這次值有變」時求值寫入；**欄位已在 `requestSystemKeys`（轉換 `copy`、`derive`、事件 `set` 寫入）時不重算**（Review Focus 1）；查不到時寫 null。只寫快照，之後主檔變動不跟著變。
  - 驗證訊息鍵（設計器與套件共用，400）：`FieldLookupModuleInvalid`「查表模組「{0}」不存在或未啟用」、`FieldLookupMatchInvalid`「查表條件「{0}」的兩邊必須是同型別的欄位，參照要指向同一個模組」、`FieldLookupValueTypeMismatch`「查表取值欄位「{0}」的型別和本欄位不同」、`FieldLookupNeedsTarget`「查表至少要設定取值或候選其中一項」、`FieldLookupBaselineInvalid`「查表基準「{0}」必須是本模組欄位或本模組參照欄位指向的欄位，且型別和候選相同」、`FieldLookupExceptInvalid`「查表排除模式只能搭配候選，且不能同時設定基準」。
- 決策 P-05、P-06 見決策紀錄。

- [ ] **Step 1: 寫 Domain 失敗測試** `LookupMatchTests`：`NoDate_SingleRow_Picked`、`NoDate_TwoRows_LowestIdAndAmbiguous`、`OnOrBefore_PicksLatestNotAfter`、`OnOrBefore_SameDay_LastModified`、`OnOrBefore_AllLater_Null`。
- [ ] **Step 2: 跑** `dotnet test backend/tests/DynamicModules.DomainTests --filter "FullyQualifiedName~LookupMatchTests"` 確認失敗，實作 `LookupMatch`，再跑通過。
- [ ] **Step 3: 寫 API 失敗測試** `LookupValueTests`（夾具：`thing` X 的 `baseMeasure` 甲；`thing-alt`：乙＝24、丙＝12）：
  - `NewLine_BaseMeasure_FactorOne`：`line` 選 X、甲 → `factor` 1（基準）。
  - `NewLine_AltMeasure_FactorFromRow`：選乙 → 24；之後把 X 的乙改 20，既有列仍 24、新列 20（T-G2 的核心形狀）。
  - `ChangeMeasure_FactorRecomputed`、`ChangeOtherField_FactorNotRecomputed`。
  - `NoThing_FactorIsBaselineValue`：`thing` 空白 → `factor` 1。
  - `LookupValue_ProvidedBySystemKey_NotRecomputed`（Review Focus 1）：`lk-doc-to-out` 轉換時把來源 `factor` 改成與主檔不同的值，轉出的 `out-line.factor` 等於來源值（`out-line.factor` 也宣告同一個 lookup）。
  - `LookupValue_EventSetKey_NotRecomputed`：`lk-doc-post` 事件 `set` 寫 `log` 一個有 `lookup.value` 的欄位（夾具 `log.factor`），值與查表結果不同 → 保留事件寫的值。
  - `Reader_NoReadOnLookupModule_Null`、`AsSystem_NoRead_StillGetsValue`（夾具變體 `asSystem: true`）。
  - `DefaultChain_LookupLink_FillsFromDatedRow`：夾具變體在 `log` 加 `docDate` 與以 `date.onOrBefore` 取值的鏈項，取到日期 ≤ 的最新一筆。
  - `Designer_ChangeLookup_400_OmitKeeps`、`Format18_WithLookup_Rejected`、`Format18_DefaultChainLookupLink_Rejected`、`Package_LookupBadShape_Rejected`（五則訊息各一案，`[Theory]` 參數只放編號）、`ImportExport_RoundTrip`。
- [ ] **Step 4: 跑測試確認失敗**。
- [ ] **Step 5: 實作** Domain、`LookupReader`、`LookupFill`、三條寫入路徑、`DefaultChainFill` 分支、設計器保留、套件讀寫與驗證、刪除守衛。
- [ ] **Step 6: 跑測試**：`LookupValueTests`、`LookupMatchTests`、`DefaultChainCasesTests`、`LineToleranceTests`、`BuiltinAmendToleranceTests`、`DeletePlanner`（grep 測試類別）、`UpgradeDisplayKeyTests`，全綠。
- [ ] **Step 7: Commit** `feat(s2g1): 查表帶值 lookup 與帶值鏈的查表項（C-01）`

### Task 5: C-01b 查表候選——挑選器、存檔驗證、用過的查表列守衛（T-G1、T-G5 第 3、4 步的核心）

**Files:**
- Create: `References/LookupCandidates.cs`
- Modify: `backend/src/DynamicModules.Domain/Repositories/Dynamic/IRecordRepository.cs:37-39`（`QueryLightAsync` 加選填 `IReadOnlyCollection<long>? ids = null, IReadOnlyCollection<long>? excludeIds = null`）、`backend/src/DynamicModules.Persistence/Repositories/Dynamic/RecordRepository.cs:86-98`（EF `ids.Contains(r.Id)`、`!excludeIds.Contains(r.Id)`；`ids` 為空集合回空）
- Modify: `RecordService/Queries/GetLightRecords/GetLightRecordsHandler.cs`（來源欄位有 `lookup.candidates`：呼叫 `LookupCandidates.AllowedIdsAsync` 取集合後以 `ids` 篩；`activeField` 轉成 `FieldValueIn`；新查詢參數 `ids`、`excludeIds`（逗號分隔）只給 `$self` 查表的表單用：一般模式前端送 `ids`（明細列的候選值加基準），`except` 模式送 `excludeIds`（明細列的候選值）；`$self` 時伺服器不算集合，只套 `activeField` 與呼叫端給的集合，存檔照驗。非 `$self` 的 `except` 查表由伺服器算排除集合，走 `excludeIds`）、`GetLightRecordsRequest.cs`、`WebAPI/Controllers/v3/Dynamic/RecordsController.cs:41-45`（`RawQuery("ids")`、`RawQuery("excludeIds")`）
- Modify: `SchemaService/Queries/GetModuleSchema/ModuleSchemaBuilder.cs:171-176`（有 `lookup.candidates` 的參照欄位也組 `pickUrl`；`SchemaReference.parent` 填查表的那個 `eq` 參照欄位，另加 `parentOptional: true`；`$self` 查表時不填 `parent`，改填 `lookupSelf: { detailKey, candidateField, baselineField, activeField }`）、`SchemaService/Data/SchemaResponses.cs`
- Modify: 三條寫入路徑（`RecordCreator.cs:55`、`UpdateRecordHandler.cs:92`、`DetailWriter.cs:230`，在 `AddParentErrorsAsync` 旁呼叫 `LookupCandidates.AddErrorsAsync`；`UpdateRecordHandler`／`CreateRecordHandler` 把 `details.PrepareAsync` 的列值傳進來給 `$self`）
- Modify: `References/ReferenceLockStage.cs`（用過的查表列：見 Interfaces）
- Modify: `Common/MessageText.cs`（`LookupNotCandidate`、`LookupRowInUse`、`FieldLookupCandidatesInvalid`「查表候選「{0}」必須是參照本欄位目標模組的參照欄位」）
- Modify: `AppTestPackagesLookup.cs`（`line.measure`：`lookup.candidates`＋`baseline`＋`activeField`、`defaultChain [thing.sellMeasure, thing.baseMeasure]`；`thing.sellMeasure`：`$self` 候選查表，`baseline: { field: "baseMeasure" }`；`thing.baseMeasure`：`$self` 的 `except` 候選查表）
- Test: `backend/tests/DynamicModules.WebAPITests/Dynamic/LookupCandidatesTests.cs`（新，`[Trait("Category", "Postgres")]`：改了 repository）

**Interfaces:**
- Consumes: Task 4 `LookupConfig`、`LookupReader`。
- Produces:
  - `LookupCandidates.AllowedIdsAsync(Module module, Field field, IReadOnlyDictionary<string, JsonElement?> row, IReadOnlyDictionary<string, JsonElement?>? header, long? selfId, IReadOnlyList<IReadOnlyDictionary<string, JsonElement?>>? ownDetailRows, CancellationToken ct) : Task<LookupAllowed?>`（`public sealed record LookupAllowed(IReadOnlySet<long> Ids, bool Except, long? ActiveFieldId)`，`bool Allows(long id, bool targetActive)`）：回 null 表示「不限制」（任一 `eq` 來源空白，決策 P-05；仍只套 `activeField`）；一般模式 `Ids`＝`baseline` 指到的那筆 ∪ 符合 `match` 的查表列的 `candidates` 值；`except` 模式 `Ids` 是要排除的集合；兩種都再排除 `activeField` 為 false 的目標記錄。`$self`：`ownDetailRows` 有給（這次存檔後的明細列值）就用它，不讀資料庫。候選判斷以伺服器身分讀（不洩漏記錄，只回 Id 集合）。
  - `LookupCandidates.AddErrorsAsync(Module module, IReadOnlyDictionary<string, JsonElement?> values, IReadOnlyDictionary<string, JsonElement?>? previous, IReadOnlyDictionary<string, JsonElement?>? header, long? selfId, IReadOnlyList<IReadOnlyDictionary<string, JsonElement?>>? ownDetailRows, bool ownDetailRowsChanged, IReadOnlySet<string>? mirrored, Dictionary<string, string[]> errors, CancellationToken ct) : Task`：本欄位值有變、`match` 或 `baseline` 引用的本模組欄位有變（換品項、改庫存單位）、或 `$self` 查表而本次明細列有新增、刪除、改候選欄位（`ownDetailRowsChanged`）時檢查；`ownDetailRows` 是存檔後的完整明細集合（已存的列合併本次變更、扣掉刪除的列，由表頭寫入路徑在 `details.PrepareAsync` 後組好）；不在集合 → `errors[field.Key] = LookupNotCandidate(值的標題, 欄位標籤)`；目標記錄 `activeField` 為 false 也是不在集合。鏡像沖銷（`mirrored`）與值沒變時不檢查（停用的既有值照存，Review Focus 4）。
  - 換品項時預設重帶：`defaultChain` 在參照改變時本來就重求值（`DefaultChainFill`）；鏈的結果若不在候選內就往下一項（例：預設銷售單位的換算列被停用 → 帶庫存單位），全部不合法則留空。這個判斷加在 `DefaultChainFill` 對「本欄位有 `lookup.candidates`」的欄位（呼叫 `AllowedIdsAsync`）。
  - 用過的查表列（設計 §5.2「用過的換算明細不能刪」）：`ReferenceLockStage` 對日誌中「刪除」（`Modified` 且 `!BeforeDeleted && AfterDeleted`，寫法照 `TraceGuardStage.cs:41`；明細列在表頭存檔時被移除也是這種項目）、或 `match` 引用的欄位有變的 `Modified` 項目，若其模組是任何欄位的 `lookup.module`：以該列的 `match` 欄位值（`eq` 指向的本模組欄位 → 查表列的對應欄位值）查宣告欄位所在模組是否有未刪除記錄同時等於這些值（`ListWhereValuesInAsync`），有 → 刪除回 409 `LookupRowInUse`（{0} 該列標題、{1} 使用它的模組名稱或「其他記錄」），改 match 欄位回 409 `FieldLockedByReference`。停用（改 `active`）不擋。
  - Schema：`SchemaReference` 加 `bool ParentOptional`、`LookupSelfInfo? LookupSelf`（`record LookupSelfInfo(string DetailKey, string CandidateField, string? BaselineField, string? ActiveField, bool Except)`；欄位都是 Field.Key）。

- [ ] **Step 1: 寫失敗測試** `LookupCandidatesTests`（夾具同 Task 4，再加 `thing-alt` 丁＝6 停用）：
  - `Picker_ListsBaselineAndActiveRows`（T-G1 第 1 步形狀）：`GET …/records/light?sourceModule=…&sourceField=measure&parentValue=X` 只有甲、乙、丙。
  - `Save_NotCandidate_400_Message`（T-G1 第 2 步）：送丁 → 400，`errors.measure` 為「「丁」不在 measure 標籤可選的範圍內」。
  - `ChangeThing_MeasureRedefaulted`（T-G1 第 3 步）：換成 `thing` Y（沒有乙）且沒送 `measure` → 重帶 Y 的預設；同請求手送不在 Y 候選內的單位 → 400。
  - `DefaultNotCandidate_FallsToNext`：X 的 `sellMeasure` 是乙、乙的換算列停用 → 新列帶甲。
  - `NoParentValue_CandidatesAreAllActive`（Review Focus 3）：`thing` 空白的列可存任何啟用中的 `measure`；挑選器不帶 `parentValue` 時列出全部啟用中的。
  - `InactiveTarget_NotListed_NewValue400_StoredValueKept`（Review Focus 4）：把「乙」`measure` 停用 → 挑選器不列；新列送乙 400；既有選乙的列改 `qty` 照常 200。
  - `SelfLookup_SellMeasureMustBeBaseOrAltRow`：`thing` 同一請求新增換算列乙並設 `sellMeasure = 乙` → 200；`sellMeasure = 丙`（沒有換算列）→ 400。
  - `UsedAltRow_Delete409_Deactivate200`（T-G5 第 3、4 步核心）：有 `line` 用 X＋乙後，從 X 刪換算列乙 → 409 `LookupRowInUse`；改成停用 → 200；改那一列的 `measure` → 409 `FieldLockedByReference`；沒被用過的丙可刪。
  - `Schema_MeasureHasPickUrlParentOptional`、`Schema_SellMeasureHasLookupSelf`、`Schema_BaseMeasureLookupSelfExcept`。
  - `Picker_Except_ExcludesAltRowMeasures`：`GET …/records/light?…&excludeIds=<乙>` 列出甲、丙、不列乙。
  - `Mirror_SkipsCandidateCheck`：夾具 `log` 宣告為分錄（`ledgers`，`negate` `log.qty`）並加取消沖銷事件；`log.measure` 宣告候選查表；原 `log` 的單位停用後取消 → 沖銷成功、單位照抄。
  - `SelfExcept_BaseMeasureEqualsAltRow_400_BothDirections`（夾具 `thing.baseMeasure` 宣告 `except` 查表）：已有換算列乙時把 `baseMeasure` 改成乙 → 400 `LookupNotCandidate` 掛 `baseMeasure`；同一請求刪掉換算列乙再改 → 200；`baseMeasure` 是甲時新增換算列甲 → 400 掛 `baseMeasure`。
- [ ] **Step 2: 跑測試確認失敗**。
- [ ] **Step 3: 實作** repository `ids`／`excludeIds`、light handler、schema、`LookupCandidates`、三條寫入路徑、`DefaultChainFill` 候選判斷、stage 的查表列守衛、訊息。
- [ ] **Step 4: 跑測試**：`LookupCandidatesTests`（SQLite 與 PostgreSQL 各一次）、`LookupValueTests`、`ParentFilter`（grep `ParentFilterTests`、`ParentFilterPackageTests`）、`RefGuardTests`、`DefaultChainCasesTests`，全綠。
- [ ] **Step 5: Commit** `feat(s2g1): 查表候選——挑選器過濾、存檔驗證 LookupNotCandidate、用過的查表列不能刪（C-01）`

### Task 6: C-02 位數來源 `scaleFrom`（T-G3 的核心）

**Files:**
- Modify: `FieldConfig.cs`（`ScaleFrom`）
- Create: `References/ScaleFromResolver.cs`、`References/ScaleFromCheck.cs`
- Modify: 三條寫入路徑（`Process` 之後、`AddParentErrorsAsync` 旁呼叫 `ScaleFromCheck.AddErrorsAsync`；表頭寫入路徑另呼叫 `ScaleFromCheck.AddParentNarrowedErrorsAsync`）；`RecordService/RecordValueProcessor.cs:108,226`（公式欄位有 `scaleFrom` 且不是 `reject` 時依解析到的位數取位：`Process` 與 `ApplyFormulas` 收選填 `IReadOnlyDictionary<string, int>? scaleOverrides`，由寫入路徑在 `Process` 前用 `ScaleFromResolver` 對「保存值合併本次輸入」先解析；位數只依參照與整數欄位，不依公式結果，所以可以先算）；`Rollups/RollupRecalc.cs:110,136` 與 `RecordService/DetailWriter.cs:268 ComputeRollups`（表頭帶明細存檔走後者，兩處都要：彙總欄位有 `scaleFrom`（只收本筆寫法）時依表頭本次合併後的值解析位數再取位）
- Modify: `Common/MessageText.cs`（`ScaleExceededFrom`；`ScaleSourceNarrowed`「已有明細的「{0}」超過 {1} 位小數，請先修改明細」；驗證鍵 `FieldScaleFromInvalid`「位數來源「{0}」必須是整數欄位，經參照最多兩層」、`FieldScaleFromNotLocked`「位數來源「{0}」經參照讀取，必須宣告被引用後鎖定，或是帶值鎖定的快照」）
- Modify: `FieldRules.Lock.cs`（保留 `ScaleFrom`）、`TemplateInstantiator.cs`（`HasDefaults`、`Config` 換 Id）、`TemplateGraph.cs`、`TemplateExporter.cs`、`AppPackageValidator.cs`（`ConfigKeys`）、`V19.cs`（形狀、引用、**不變式**）、`AppJson.cs`、`app.schema.json`、`ui.json`（`apps.upgrade.prop.scaleFrom`）
- Modify: `AppTestPackagesLookup.cs`（`line.qty`：`scaleFrom: { "via": ["measure"], "field": "test-lk/measure.places" }`；`line.baseQty`：`scaleFrom: { "via": ["thing", "test-lk/thing.baseMeasure"], "field": "test-lk/measure.places", "reject": true }`；`doc` 加 `places`（整數）與彙總 `total`（加總 `line.amt`，`scaleFrom: { "field": "places" }`）；`line` 加 `amt`（小數 1 位）、`line.price2`（貨幣 2 位，`scaleFrom: { "field": "$parent.places" }`）、`line.price2x`（公式 `{price2} * 1`、2 位，同一個 `scaleFrom`））
- Test: `backend/tests/DynamicModules.WebAPITests/Dynamic/ScaleFromTests.cs`（新）、`backend/tests/DynamicModules.ApplicationTests/Dynamic/ScaleFromCheckTests.cs`（新）

**Interfaces:**
- Produces:
  - 套件形狀：本筆 `{ "field": "<整數欄位>" }`、表頭 `{ "field": "$parent.<整數欄位>" }`（稅別幣別設計 §8.4 的用法）、經參照 `{ "via": ["<本模組參照>", "<中間模組參照>"?], "field": "<最終模組整數欄位>" }`（`via` 1～2 項）；選填 `"reject": true`（只收在公式欄位）。
  - Domain：`FieldConfig.ScaleFrom : ScaleFromConfig?`；`public record ScaleFromConfig(long FieldId, bool Parent, List<long>? Via, bool Reject)`。
  - 語意（設計 C-02「寫入時依該值驗證、公式與彙總依該值取位」，決策 P-06）：值欄位（decimal、currency、percent）超過位數擋下；公式與彙總欄位依解析到的位數**取位**（`MidpointRounding.AwayFromZero`）；公式欄位宣告 `reject: true` 時改成「結果超過位數擋下、不取位」——T-G3 第 3 步與 D-04 的庫存單位數量（0.3 箱＝7.2 瓶要 400，不能捨成 7）。
  - `ScaleFromResolver.ResolveAsync(Module module, Field field, IReadOnlyDictionary<string, JsonElement?> row, IReadOnlyDictionary<string, JsonElement?>? header, CancellationToken ct) : Task<(int Scale, string SourceTitle)?>`：任一層參照空白 → null（不檢查，Review Focus 3）；讀到的值夾在 0～該欄位 `Config.Scale ?? 2`（不會比欄位本身的儲存位數寬）。以系統身分讀（位數不是機密）。
  - `ScaleFromCheck.AddErrorsAsync(Module module, IReadOnlyDictionary<string, JsonElement?> values, IReadOnlyDictionary<string, JsonElement?>? previous, IReadOnlyDictionary<string, JsonElement?>? header, IReadOnlySet<string>? mirrored, Dictionary<string, string[]> errors, CancellationToken ct) : Task`：值欄位與 `reject` 公式欄位，在新增、本欄位值有變、或位數路徑上的本筆欄位有變（本筆寫法的 `field`、`via` 第一層參照）時檢查；超過 → `errors[field.Key] = ScaleExceededFrom(scale, SourceTitle)`；已有錯誤的欄位不覆蓋。鏡像沖銷不檢查。
  - `ScaleFromCheck.AddParentNarrowedErrorsAsync(Module header, IReadOnlyDictionary<string, JsonElement?> values, IReadOnlyDictionary<string, JsonElement?>? previous, IReadOnlyList<(Module Child, IReadOnlyList<IReadOnlyDictionary<string, JsonElement?>> Rows)> finalDetails, Dictionary<string, string[]> errors, CancellationToken ct) : Task`：表頭欄位被明細的 `$parent` 位數來源引用、而這次值變小時，檢查存檔後的完整明細集合（沒送出的已存列也算）；值欄位與公式欄位（含 `reject` 與一般公式）已存的值超過新位數 → `errors[表頭欄位 Key] = ScaleSourceNarrowed(明細欄位標籤, 新位數)`：一律擋下、請使用者先改明細，不在背景改寫沒送出的已存列（已存公式值不會停在舊精度）。
  - 查表日期與表頭來源：`LookupFill` 只在明細列本身被寫入時求值；表頭日期改了不回頭重算沒送出的已存明細（快照語意，同既有 `fill`）。
  - 不變式（設計 §11 C-02）：`via` 讀到的最終欄位必須宣告 `lockWhenReferenced`（任一形式），或是本模組帶值鎖定（`fill.mode = lock`）的快照；本筆／`$parent` 欄位不受此限。設計器端不能編輯 `scaleFrom`（同 Task 3 的保留規則）。

- [ ] **Step 1: 寫失敗測試** `ScaleFromTests`（甲 0 位、乙 3 位；X 基準甲、換算乙＝0.5）：
  - `ViaMeasure_Places0_1_5_400_MessageNamesSource`（T-G3 第 1 步形狀）：選甲、`qty` 1.5 → 400，`errors.qty` 為「小數最多 0 位（依「甲」的設定）」。
  - `ViaMeasure_Places3_Ok`。
  - `TwoLevel_FormulaResultFractional_400`（T-G3 第 3 步形狀）：X、乙（0.5）、`qty` 3 → `baseQty` 1.5 → 400 掛 `baseQty`，訊息依「甲」；`qty` 4 → 2 通過（第 2 步形狀）。
  - `ScaleFrom_ViaEmpty_NotChecked`（Review Focus 3）：`thing` 空白的列不檢查 `baseQty`。
  - `ViaSource_LockedAfterReference_409`：甲被 `line` 引用後改 `places` → 409（Task 3 的鎖，C-02 不變式的實際效果）。
  - `SelfForm_SourceFieldChangedAlone_Rechecked`：夾具 `log` 加 `places2`（整數）與 `qty2`（`scaleFrom: { "field": "places2" }`）；存 `places2 = 3`、`qty2 = 1.5`，只把 `places2` 改成 0 → 400 掛 `qty2`。
  - `ParentForm_HeaderNarrowed_UnsentRows400`：`doc.places = 2`、明細 `price2 = 1.25` 已存；只送表頭把 `places` 改成 1 → 400 掛 `places`，訊息「已有明細的「price2 標籤」超過 1 位小數，請先修改明細」；同請求把那列改成 1.2 → 200。
  - `Formula_NoReject_RoundsToSource`：夾具 `line` 加公式 `half = {qty} / 2`（`scaleFrom` 經 `measure`、不設 `reject`）；甲（0 位）`qty` 3 → `half` 存 2（1.5 取位），不報錯。
  - `Mirror_SkipsScaleCheck`（`backend/tests/DynamicModules.ApplicationTests/Dynamic/ScaleFromCheckTests.cs`，直接呼叫元件；API 層造不出「已存值超過目前位數」的分錄，因為位數來源被引用後就鎖住）：`values.qty` 1.5、解析位數 0、`mirrored` 含 `qty` → 不加錯誤；同輸入 `mirrored` 為 null → 加 `ScaleExceeded` 錯誤。
  - `Rollup_RoundsToSource_HeaderSave`：表頭帶兩列明細一起存（走 `DetailWriter.ComputeRollups`），`doc.places = 0`、`amt` 0.4、0.4 → `total` 1（0.8 取位）。
  - `Rollup_RoundsToSource_DetailOnlyRecalc`：只改一列明細觸發 `RollupRecalc` 的路徑，結果同樣取位。
  - `ParentForm_HeaderNarrowed_UnsentFormulaRow400`：夾具 `line.price2x`（公式 `{price2} * 1`，`scaleFrom: { field: "$parent.places" }`）已存 1.25；只把 `doc.places` 改成 1 → 400 掛 `places`。
  - `Package_ViaFieldNotLocked_Rejected`（不變式）：`measure.places` 拿掉 `lockWhenReferenced` → 匯入 400 `FieldScaleFromNotLocked`。
  - `Package_ViaThreeLevels_Rejected`、`Package_TargetNotInteger_Rejected`、`Format18_WithScaleFrom_Rejected`、`Designer_ChangeScaleFrom_400_OmitKeeps`、`ImportExport_RoundTrip`。
- [ ] **Step 2: 跑測試確認失敗**。
- [ ] **Step 3: 實作**。
- [ ] **Step 4: 跑測試**：`ScaleFromTests`、`LookupValueTests`、`LookupCandidatesTests`、`RecordValueProcessor`（grep 測試類別）、`UpgradeDisplayKeyTests`，全綠。
- [ ] **Step 5: Commit** `feat(s2g1): 位數來源 scaleFrom，經參照讀位數並強制鎖定不變式（C-02）`

### Task 7: C-03 每單位價格 `perUnitOf`（T-G4 的核心）

**Files:**
- Modify: `FieldConfig.cs`（`PerUnitOfFieldId`）
- Create: `References/PerUnitPrice.cs`
- Modify: 三條寫入路徑（`lookupFill.ApplyAsync` 之後呼叫 `perUnit.ApplyAsync`，回傳鍵併入 `systemKeys`；`DefaultChainFill.ApplyAsync` 要多回傳它這次替各欄位求出的預設值 `chainDefaults`，即使欄位已有輸入也算出來）
- Modify: `FieldRules.Lock.cs`（保留）、`TemplateInstantiator.cs`、`TemplateGraph.cs`、`TemplateExporter.cs`、`AppPackageValidator.cs`（`ConfigKeys`）、`V19.cs`（`perUnitOf` 指同模組的數字欄位；本欄是 currency 或 decimal）、`AppJson.cs`、`app.schema.json`、`ui.json`（`apps.upgrade.prop.perUnitOf`，並在 `UpgradeDisplayKeyTests.ConfigRenames` 登記 `perUnitOfFieldId → perUnitOf`）、`MessageText.cs`（`FieldPerUnitOfInvalid`「每單位價格依據的「{0}」必須是同模組、以查表取值且設定基準欄位的數字欄位」）
- Modify: `AppTestPackagesLookup.cs`（`line.price`：`perUnitOf: "factor"`）
- Test: `backend/tests/DynamicModules.WebAPITests/Dynamic/PerUnitPriceTests.cs`（新）

**Interfaces:**
- Consumes: Task 4 `LookupFill`（新比例已寫進 `input`）、`LookupReader.ValueAsync`、`DefaultChainFill` 的預設單位結果。
- Produces:
  - `PerUnitPrice.ApplyAsync(Module module, Dictionary<string, JsonElement?> input, IReadOnlyDictionary<string, JsonElement?>? previous, IReadOnlyDictionary<string, JsonElement?>? header, IReadOnlySet<string> filledThisRequest, IReadOnlyDictionary<string, JsonElement?> chainDefaults, CancellationToken ct) : Task<IReadOnlySet<string>>`。通用判準（核心不認得「品項」「單位」）：比例欄位 R＝`perUnitOf` 指的欄位，它必須宣告 `lookup.value` 與帶 `on` 的 `lookup.baseline`（V19 驗證，缺任一回 `FieldPerUnitOfInvalid`）；「選擇欄位」S＝R 的 `lookup.baseline.on`（例：單位）；「依據欄位」＝R 的 `lookup.match` 中 `eq` 指向的本模組欄位扣掉 S（例：品項）。預設比例＝把本列 S 換成 `chainDefaults[S]`（`DefaultChainFill` 這次替 S 求出的預設值）後呼叫 `LookupReader.ValueAsync` 得到的值；S 沒有 `defaultChain`、或這次求不到預設值時，規則 2 不套用（價格照 `fill` 帶入值，不換算）。
    1. 既有列：R「舊值→新值」有變、依據欄位都沒變、價格「沒送或送回保存值」 → 價格＝舊價格 × 新比例 ÷ 舊比例，四捨五入到價格欄位位數（`MidpointRounding.AwayFromZero`）。
    2. 新列或依據欄位這次改了：價格由 `fill` 在本請求帶入（`filledThisRequest` 含價格）、而列的比例 ≠ 預設比例 → 價格＝帶入價 × 本列比例 ÷ 預設比例（Review Focus 2）；比例相同（選的就是預設單位）不動。
    3. 使用者同請求手改價格（送值與保存值不同、且不在 `filledThisRequest`）→ 不動。任一比例空白或 0 → 不動。
  - Domain：`FieldConfig.PerUnitOfFieldId : long?`（套件鍵 `perUnitOf`，同模組欄位代號）。

- [ ] **Step 1: 寫失敗測試** `PerUnitPriceTests`（X 價 480、`sellMeasure` 乙＝24、丙＝12、基準甲）：
  - `ChangeMeasure_PriceScaled`（T-G4 第 1 步形狀）：乙、480 → 改丙 → 240；改甲 → 20。
  - `ChangeMeasureAndPriceSameRequest_KeepsTyped`（T-G4 第 2 步）：改丙並送 250 → 250。
  - `ChangeThing_PriceRefilledNotScaled`（T-G4 第 3 步）：換 Y → Y 的價格。
  - `NewRow_NonDefaultUnit_NoPrice_PriceConvertedFromDefault`（Review Focus 2）：新列 X、丙、不送價格 → 240；送價格 300 → 300。
  - `Rounding_ToPriceScale`：價格 0 位、100／乙改丙 → 50；100／丙（12）改乙（24）→ 200；7／乙改丙 → 4（3.5 四捨五入）。
  - `NoChainDefault_Rule2Skipped`：夾具變體拿掉 `line.measure` 的 `defaultChain`，新列 X、丙、不送價格 → 480（不換算）。
  - `Package_PerUnitOfRatioWithoutBaselineOn_Rejected`、`Package_PerUnitOfNotNumeric_Rejected`、`Format18_WithPerUnitOf_Rejected`、`Designer_ChangePerUnitOf_400_OmitKeeps`、`ImportExport_RoundTrip`。
- [ ] **Step 2: 跑測試確認失敗**。
- [ ] **Step 3: 實作**。
- [ ] **Step 4: 跑測試**：`PerUnitPriceTests`、`LookupValueTests`、`DefaultChainCasesTests`、`UpgradeDisplayKeyTests`，全綠。
- [ ] **Step 5: Commit** `feat(s2g1): 每單位價格 perUnitOf，比例改變時單價依比例換算（C-03）`

### Task 8: C-19 唯讀明細追溯可宣告 `derive`（只鎖不推得）（T-G10 的核心）

**Files:**
- Modify: `FieldService/Data/FieldRules.cs:148-158`（`CheckLineTrace`：沒有 `linePick` 的唯讀 lineTrace 可帶 `derive`；仍要求唯讀；刪掉 157 行的拒絕）、`FieldRules.LinePick.cs`（`derive` 的 from／to 型別與參照目標驗證（117-125 行）改成在「有 `derive`」時就跑，不再只在有 `linePick` 時）
- Modify: `References/LinePickStep.cs:37-58`（`picks` 改成「有 `LinePick` 或有 `Derive` 的 lineTrace」；沒有 `LinePick` 的欄位只跑規則 2（追溯有值且沒變時 `to` 不能改，`LineTraceDerivedLocked`），不跑規則 1 推得、規則 3 清空、凍結檢查）
- Modify: `AppService/AppPackageValidator.V15.cs:25-33`（`IntegrationLinePick`：格式 19 起沒有 `linePick` 也可設 `derive`，前提是唯讀 lineTrace；18 以下照舊「要有 linePick 才能設 derive」）、`V13.cs:65-78`（`IntegrationLineTrace` 的 else-if 讓唯讀＋derive 成立）、`AppPackageValidator.cs`（一般模組欄位 `ConfigKeys` 加 `derive`，只收在唯讀 lineTrace、格式 19 起）、`AppJson.cs`（閘：有 `derive` 而沒有 `linePick`）
- Modify: `AppService/Integrations/IntegrationReconciler.cs:938-1012`（`ConfigOf`／`LinePickSymbols`：沒有 `linePick` 時也轉 `derive`）、`TemplateInstantiator.cs`／`TemplateExporter.cs`（一般模組欄位的 `derive` 換 Id 與匯出）
- Modify: `AppTestPackagesLookup.cs`（`out-line.sourceLine`：`derive: [{from: "line.measure", to: "out-line.measure"}, {from: "line.factor", to: "out-line.factor"}]`）
- Test: `backend/tests/DynamicModules.WebAPITests/Dynamic/ReadOnlyTraceDeriveTests.cs`（新）

**Interfaces:**
- Produces: `LinePickStep` 行為：只鎖不推得的欄位在新增時（`before` 為 null）不檢查、不帶值（值由轉換 `copy` 寫入）；之後 `to` 送不同值 → 400 `LineTraceDerivedLocked`（鍵掛 `to` 欄位）。`TracedLineFieldLocked` 範圍不變。前端 Task 16 依 schema 的 `config.derive`＋追溯欄位有值判斷唯讀（`fill.ts:52 derivedLocks` 同一個條件）。

- [ ] **Step 1: 寫失敗測試** `ReadOnlyTraceDeriveTests`：
  - `Converted_ChangeMeasure_400`（T-G10 第 1 步形狀）：`lk-doc-to-out` 轉出後改 `out-line.measure` → 400 `LineTraceDerivedLocked`，訊息「measure 標籤由 sourceLine 標籤帶入，不能修改」；改 `factor` 同。
  - `Converted_ChangeQty_Ok`、`Converted_SendSameValue_Ok`。
  - `Manual_NoTrace_ChangeMeasure_Ok`（T-G10 第 2 步形狀）。
  - `Create_ByConversion_ValuesFromCopyNotDerived`：轉換 `copy` 寫的值保留，沒有被推得覆蓋（把來源列 `measure` 在轉換後改掉不影響已轉出列）。
  - `Integration_ReadOnlyTraceWithDerive_Format19_Ok_Format18_Rejected`（整合欄位路徑）。
  - `Module_ReadOnlyTraceWithDerive_Ok_NotReadOnly_Rejected`。
- [ ] **Step 2: 跑測試確認失敗**。
- [ ] **Step 3: 實作**。
- [ ] **Step 4: 跑測試**：`ReadOnlyTraceDeriveTests`、`LinePick`（grep `LinePickTests` 等類別）、`IntegrationLinePick`（grep）、`OrderToWorkorderTests`、`AppFormat13Tests`、`AppFormat15`（grep），全綠。
- [ ] **Step 5: Commit** `feat(s2g1): 唯讀明細追溯可宣告 derive，只鎖不推得（C-19）`

### Task 9: C-13 記錄來源 `origin`（T-G8 的核心）

**Files:**
- Modify: `backend/src/DynamicModules.Domain/Repositories/Dynamic/IEffectsRepositories.cs:18-43`（`IEventFactRepository.FirstByTargetAsync(long targetRecordId, CancellationToken ct) : Task<EventFact?>`，依 `Id` 取最早一筆）；實作照既有 `ListByTargetAsync`
- Create: `EventService/RecordOrigin.cs`
- Modify: `RecordService/Data/RecordResponses.cs:16-45`（init `RecordOriginResponse? Origin`）、`RecordService/Queries/GetRecord/GetRecordHandler.cs:48-60`
- Modify: `backend/src/DynamicModules.Domain/Repositories/Dynamic/RecordQuery.cs:9-11`（加 `long? OriginRecordId = null`）、`RecordService/RecordQueryBuilder.cs:18-44`（新參數 `origin`）、`RecordService/Queries/GetPagedRecords/GetPagedRecordsRequest.cs`、`RecordsController.cs:26-31`（`RawQuery("origin")`）、`backend/src/DynamicModules.Persistence/Dynamic/Query/DynamicQueryBuilder.cs`（子查詢 `EXISTS (SELECT 1 FROM "Dynamic_EventFact" f WHERE f."TargetRecordId" = r."Id" AND f."SourceRecordId" = @origin)`，識別字加雙引號、走 `ISqlDialect`）
- Modify: `AppTestPackagesLookup.cs`（事件 `lk-doc-post`）
- Test: `backend/tests/DynamicModules.WebAPITests/Dynamic/RecordOriginTests.cs`（新，`[Trait("Category", "Postgres")]`：raw SQL 子查詢）

**Interfaces:**
- Produces:
  - `RecordOrigin.OfAsync(long recordId, CancellationToken ct) : Task<RecordOriginResponse?>`：沒有事實 → null。`public record RecordOriginResponse(bool Readable, string? ModuleKey, string? ModuleName, long? RecordId, string? Title, string? LineModuleKey, long? LineId, int? LineSeq)`；讀者對來源記錄沒有讀取權（`RecordReadGate`，含資料範圍）→ 只回 `Readable = false`，其餘 null（不洩漏來源存在哪個模組）。`LineId` 取 `EventFact.ItemKey`（非 0 時）；`LineSeq` 是該列在來源明細中依 Id 排序的 1 起序號。**沖銷建出的記錄**：`EffectApplier.cs:315` 的沖銷事實 `ItemKey` 放的是原記錄 Id，不是明細列，所以先用既有的 `ILedgerRepository.FindReversalByAsync(recordId)`（`IEffectsRepositories.cs:63`）判斷，是沖銷記錄就改用原記錄的建立事實（`FirstByTargetAsync(original.Id)`）求來源模組、記錄、明細列與項次。
  - 列表：`GET modules/{key}/records?origin={recordId}` 只列事件事實的 `TargetRecordId` 是本模組記錄、`SourceRecordId` 等於它的記錄；照常套讀取權與資料範圍；非數字 → 400 既有篩選錯誤。
  - 報表依來源分組：**本段不做**（顧問建議，使用者 2026-12-04 確認：沒有驗收案例、Demo 或內建報表用到；延到第一份用到的報表，預計 s2g5 批號追溯 `invLotTrace`）。

- [ ] **Step 1: 寫失敗測試** `RecordOriginTests`：
  - `EventCreatedLog_HasOrigin_DocAndLine`（T-G8 第 1 步形狀）：`doc` 兩列過帳 → 每筆 `log` 的 `origin` 是 `doc`、`lineId` 對應、`lineSeq` 1、2、`title` 是單號。
  - `ReaderCannotReadDoc_ReadableFalseOnly`（T-G8 第 2 步）：只對 `log` 有讀取權的群組 → `origin = { readable: false }`，其餘欄位 null。
  - `ManualLog_NoOrigin`。
  - `List_FilterByOrigin`（T-G8 第 3 步）：兩張 `doc` 過帳，`?origin=<第一張>` 只回第一張的 `log`；`?origin=abc` → 400。
  - `ReversalCreated_OriginIsSameDocAndLine`：夾具加取消沖銷事件（`reverse` 效果，`log` 宣告為分錄 `ledgers`）；兩列的 `doc` 過帳後取消，兩筆沖銷 `log` 的 `origin` 模組、記錄是那張 `doc`，`lineId` 與 `lineSeq` 分別對應原本的第 1、2 列（不是原 `log` 的 Id）。
- [ ] **Step 2: 跑測試確認失敗**。
- [ ] **Step 3: 實作**。
- [ ] **Step 4: 跑測試**：`RecordOriginTests`（SQLite 與 PostgreSQL 各一次）、`RecordEffects`（grep 測試類別）、`GetPagedRecords`（grep），全綠。
- [ ] **Step 5: Commit** `feat(s2g1): 記錄來源 origin 由事件事實推得，列表可依來源篩選（C-13）`

### Task 10: 列預覽 API（前端即時預覽單位預設、換算率、單價、位數）

設計要求「單價換算即時預覽」（T-G54）與「數量小數位依單位」；前端沒有公式引擎，也沒有逐列位數。為了單一來源，前端不自己算，改呼叫伺服器以同一組元件算（決策 P-09）。

**Files:**
- Create: `RecordService/Queries/PreviewRow/PreviewRowRequest.cs`、`PreviewRowHandler.cs`、`RecordService/Data/RowPreviewResponse.cs`
- Modify: `RecordsController.cs`（`[HttpPost("modules/{key}/rows/preview")]`）
- Test: `backend/tests/DynamicModules.WebAPITests/Dynamic/RowPreviewTests.cs`（新）

**Interfaces:**
- Consumes: Task 4 `LookupFill`、Task 5 `LookupCandidates`、Task 6 `ScaleFromResolver`、Task 7 `PerUnitPrice`、既有 `ReferenceFill`、`DefaultChainFill`、`RecordValueProcessor.ApplyFormulas`。
- Produces:
  - `PreviewRowRequest(string ModuleKey, Dictionary<string, JsonElement?> Values, Dictionary<string, JsonElement?>? Previous, Dictionary<string, JsonElement?>? HeaderValues, long? RecordId) : IRequest<ServiceResult>`（`ModuleKey` 可以是明細模組；權限照表頭的讀取權＋明細可寫）。不寫入、不實作 `ITransactionalRequest`。
  - 回應 `RowPreviewResponse(Dictionary<string, JsonElement?> Patch, Dictionary<string, int> Scales, Dictionary<string, ReferenceInfo> References)`：`Patch` 只含這次由系統帶的鍵（`fill`、`defaultChain`、`lookup`、`perUnitOf`、公式）；`Scales` 是有 `scaleFrom` 的欄位此列目前的有效位數（解析不到的不列）；`References` 給 `Patch` 內參照值的標題。
  - 前端 Task 16 在明細列「品項、單位、數量、單價」改變時呼叫（同一列防抖 300 ms，只取最後一次回應）。
  - 請求的組法與存檔一致（Review 必修 5）：`Values` 只放使用者手動的值（與 `buildDetailPayload` 同一個 `isAutoValue` 判準，自動值不送），`Previous` 一律是**保存值**（`r.original`，新列為 null），不是上一次預覽的結果；所以伺服器每次都從保存值推算，連續換單位不會把上一次預覽的單價當成手改。

- [ ] **Step 1: 寫失敗測試** `RowPreviewTests`：`NewRow_ThingPicked_PatchHasDefaultMeasureFactorPrice`、`ChangeMeasure_PatchHasFactorAndScaledPrice`、`Scales_ForQtyAndBaseQty`、`NoReadOnHeader_403`、`DoesNotWrite`（呼叫後記錄數與歷程不變）。
- [ ] **Step 2: 跑測試確認失敗**，實作，再跑 `RowPreviewTests`、`PerUnitPriceTests`、`LookupValueTests` 全綠。
- [ ] **Step 3: Commit** `feat(s2g1): 明細列預覽 API，前端即時預覽換算率、單價與位數`

---

## g1-2 內建積木包（Task 11～15；動 `backend/apps/*.app.json`，依序做、不並行）

每個 task 的第一步都是「改套件前 grep 既有斷言」（`.claude/rules/app-packages.md`）。所有新增或改動的 `requires.masters` 的 `item` 模組清單改成 `["item", "style", "unit", "item-uom"]`（有用到才加）。`BuiltinAutoUpgradeTests.cs:36-82` 與 `AppSchemaTests.cs:33-60` 的 `Judge` 把內建套件降成舊格式時，要一併拿掉格式 19 的鍵（由第一個讓該套件出現 19 鍵的 task 改）。

### Task 11: 品項主檔 `item` 2.0.0——單位主檔、庫存單位、換算明細（T-G5、T-G2 的主檔部分）

**Files:**
- Modify: `backend/apps/item.app.json`
- Modify: `backend/src/DynamicModules.Application/Dynamic/DemoService/Scenarios/MasterScenario.cs:128-149,375-377`（Demo 不能斷：品項多寫 `stockUnit`，由 `ItemSpec.Unit` 對到出廠單位代碼：`pcs`→`PC`、`個`→`EA`、`kg`→`KG`、`L`→`L`、`pack`→`PK`、`式`→`LOT`；出廠沒有的 `set`／`組`、`台`、`具`、`年`、`條` 由劇本在建品項前先建單位「組 `SET`」「台 `UNIT`」「具 `SETS`」「年 `YR`」「條 `STRIP`」，小數位 0。`unit` 文字照寫，Task 15 才拿掉）
- Modify（受影響斷言）：`backend/tests/DynamicModules.ApplicationTests/Dynamic/BuiltInMasterPackagesTests.cs:85-86,113-134,172-179`、`backend/tests/DynamicModules.WebAPITests/Dynamic/MesItemMasterTests.cs:81,97,113`、`ItemMasterTests.cs:271`、`ApiTestKit.cs:142`（以 Step 1 的 grep 結果為準）
- Test: `backend/tests/DynamicModules.WebAPITests/Dynamic/ItemUnitPackageTests.cs`（新）

**Interfaces:**
- Produces（後續 task 用的代號）：
  - 模組 `unit`（key `master-unit`、extensible、titleField `name`）：`code` 文字必填、`name` 文字必填、`decimals` 整數必填預設 0（驗證規則 0～3，訊息「小數位只能是 0 到 3」）、`decimals` 宣告 `lockWhenReferenced: true`、`active` 布林預設勾。檢查 `item-unit-code-unique`（`groupBy: ["unit.code"]`、count、`lte 1`，訊息「單位代碼「{代碼}」已經有了」，照既有檢查訊息寫法）。`seedRecords` 12 筆：個 `EA` 0、件 `PC` 0、瓶 `BTL` 0、箱 `BOX` 0、打 `DZ` 0、包 `PK` 0、公斤 `KG` 3、公克 `G` 0、公升 `L` 3、公尺 `M` 3、小時 `HR` 2、式 `LOT` 0。
  - 品項 `item`：`unit` 文字欄位**暫留**（`sales`、`inventory`、`production` 的 `fill` 還讀它，Task 15 最後一個使用者改完時刪，決策 P-16）；加 `stockUnit`「庫存單位」（參照 `unit` 必填，`lockWhenReferenced: ["inventory/move.item"]`；`lookup`：`module: "item-uom"`、`match: [{ field: "item-uom.item", eq: "$self" }]`、`candidates: "item-uom.unit"`、`except: true`、`activeField: "unit.active"`——「庫存單位不能是換算明細的單位」，兩個方向都由這個欄位擋，決策 P-10）、`purchaseUnit`「預設採購單位」與 `salesUnit`「預設銷售單位」（參照 `unit` 選填，同一個 `lookup`：`module: "item-uom"`、`match: [{ field: "item-uom.item", eq: "$self" }, { field: "item-uom.active", const: true }]`、`candidates: "item-uom.unit"`、`baseline: { field: "stockUnit" }`（省略 `ref`＝本筆欄位）、`activeField: "unit.active"`）。`price` 說明改「本位幣、每一預設銷售單位」，`cost` 改「本位幣、每一預設採購單位」（四語）。
  - 明細模組 `item-uom`（key `master-item-uom`，`item` 的明細）：`item`（明細關係）、`unit`「單位」參照 `unit` 必填（`activeField` 候選）、`ratio`「換算率」小數 6 位必填（驗證規則 > 0）、`active` 布林預設勾。檢查 `item-uom-unit-unique`（`groupBy: ["item-uom.item", "item-uom.unit"]`、count、`lte 1`，訊息「同一品項的換算單位不能重複」）。
  - `manifest.version` 2.0.0、`formatVersion` 19。

- [ ] **Step 1: 改套件前 grep 既有斷言**：`grep -rn "\"unit\"\|單位\|item\.unit\|1\.0\.0" backend/tests --include=*.cs | grep -i "item\|單位"`、`BuiltInMasterPackagesTests`、`MesItemMasterTests`、`ItemMasterTests`、`SalesPackageTests.cs:253`、`InventoryAppTests.cs:120`、`MesMigrationEquivalenceTests.cs:287-293`；記下受影響斷言（`sales`、`inventory` 的那些在 Task 12、13 改）。
- [ ] **Step 2: 寫失敗測試** `ItemUnitPackageTests`：
  - `Open_SeedsTwelveUnits_WithDecimals`：開任一用到品項的應用程式 → 12 筆單位，瓶 0、公斤 3。
  - `UnitCodeDuplicate_400`、`UnitDecimals4_400`、`UomRatioZero_400`、`UomUnitDuplicate_400`。
  - `UomUnitEqualsStockUnit_400_BothDirections`（必修 9）：庫存單位瓶時新增換算列瓶 → 400 掛 `stockUnit`；已有換算列箱、尚無異動時只把庫存單位改成箱 → 400；同一請求刪掉換算列箱再改 → 200。
  - `PurchaseUnit_NotStockOrUom_400`：同 `SalesUnit_*`，對預設採購單位。
  - `UnitDecimals_ReferencedByItem_409`：瓶被某品項的庫存單位引用後改 `decimals` → 409 `FieldLockedByReference`。
  - `StockUnit_NoMoves_CanChange`（T-G5 第 1 步）。
  - `SalesUnit_NotStockOrUom_400`：銷售單位設成沒有換算列的單位 → 400 `LookupNotCandidate`；同請求新增換算列再設 → 200。
- [ ] **Step 3: 改 `item.app.json`**，修 Step 1 中屬於品項主檔的斷言。
- [ ] **Step 4: 跑測試**：`ItemUnitPackageTests`、`BuiltInMasterPackagesTests`、`MesItemMasterTests`、`ItemMasterTests`、`AppCatalogChecksTests`、`AppSchemaTests`、`SeedDataTests`、`Demo` 命名空間（`--filter "FullyQualifiedName~Dynamic.Demo"`），全綠。
- [ ] **Step 5: Commit** `feat(s2g1): 品項主檔 2.0.0——單位主檔、庫存單位、換算明細與預設採購、銷售單位`

### Task 12: 銷售 `sales` 2.0.0＋庫存出貨明細——報價、訂單、出貨明細單位換算（T-G1～T-G4、T-G10 內建版）

訂單轉出貨的轉換定義在 `inventory` 的整合裡、`copy` 了 `order-line.unit`；訂單明細單位改成參照時，出貨明細必須在同一個 task 改，否則 `ConversionValidator.cs:182` 型別不相容、整個目錄載入失敗（審查必修 7）。

**Files:**
- Modify: `backend/apps/sales.app.json`、`backend/apps/inventory.app.json`（只動 `shipment-line` 與 `fromSales` 整合；`inventory` 的 `manifest.version` 3.0.0、`formatVersion` 19 在這裡升，Task 13、14 不再升）；`backend/tests/DynamicModules.WebAPITests/Dynamic/BuiltinAutoUpgradeTests.cs:36-82`、`backend/tests/DynamicModules.ApplicationTests/Dynamic/AppSchemaTests.cs:33-60`（降版時拿掉 19 的鍵）
- Modify: `backend/src/DynamicModules.Application/Dynamic/DemoService/Scenarios/OrderScenario.cs:21-26,79-82,198-206`（Demo 不能斷：連到品項的明細（`InMaster` 的 BS-02、BR-09、RM-003）不送 `unit`，由預設帶；沒連品項的自由文字列（`Items` 其餘品號）兩段 `defaultChain` 都取不到值，改成明確寫入單位主檔的 Id，`Items` 的單位文字照 Task 11 的對應表換成單位代碼再查 Id（`pcs`→`PC`、`set`→`SET`、`kg`→`KG`）；202 行的 `("unit", "pcs")` 同樣改成 `PC` 的 Id）
- Modify（受影響斷言）：`SalesPackageTests.cs:253`、`MesMigrationEquivalenceTests.cs:287-293`（改成斷言單位是參照 `item/unit`，方法改名 `LineUnit_IsReferenceToUnitMaster`）、`BuiltInMasterPackagesTests.cs:199,201`（sales 2.0.0、inventory 3.0.0）、`BuiltinAmendToleranceTests.cs:340-359`（往返比對多出的鍵）、`backend/tests/DynamicModules.ApplicationTests/Dynamic/Pb1PackagesTests.cs:20,22`（`("sales", 19, "2.0.0", …)`、`("inventory", 19, "3.0.0", …)`）、`AppFormat10PackageTests.cs:379`（inventory 19）、`InventoryPackageTests.cs:23-35` 中 inventory 自己的格式與版號斷言、`ItemMasterTests.cs:315-328`（inventory 讀品項單位的斷言）；本 task 讓 `inventory` 升版，所以它的格式、版號斷言都在這裡改，不留給 Task 14
- Test: `backend/tests/DynamicModules.WebAPITests/Dynamic/BuiltinUnitSalesTests.cs`（新）

**Interfaces:**
- Produces（`quote-line`、`order-line` 同一組；Task 13～15 依此代號）：
  - `item` 的 `fill.map` 拿掉 `item/item.unit → unit`，其餘不變（`price ← item/item.price` 保留）。
  - `unit`「單位」：參照 `item/unit` 必填；`defaultChain: [{ ref: "item", field: "item/item.salesUnit" }, { ref: "item", field: "item/item.stockUnit" }]`；`lookup: { module: "item/item-uom", match: [{ field: "item/item-uom.item", eq: "item" }, { field: "item/item-uom.active", const: true }], candidates: "item/item-uom.unit", baseline: { ref: "item", field: "item/item.stockUnit" }, activeField: "item/unit.active" }`。
  - `unitRatio`「換算率」：小數 6 位、唯讀；`lookup: { module: "item/item-uom", match: [{ field: "item/item-uom.item", eq: "item" }, { field: "item/item-uom.unit", eq: "unit" }], value: "item/item-uom.ratio", baseline: { ref: "item", field: "item/item.stockUnit", value: 1, on: "unit" } }`（停用的換算列仍可算出比例：既有列不受停用影響；新列由 `unit` 的候選擋）。
  - `qty`：加 `scaleFrom: { via: ["unit"], field: "item/unit.decimals" }`（`scale: 3`、`toleranceField` 不變）。
  - `stockQty`「庫存單位數量」：公式 `ROUND({qty} * {unitRatio}, 3)`、`resultType: number`、`scale: 3`、`scaleFrom: { via: ["item", "item/item.stockUnit"], field: "item/unit.decimals", reject: true }`（`reject` 不可漏：沒有它會取位成 7 瓶而不報錯，T-G3 第 3 步失敗；Task 12～14 所有單據明細的 `stockQty` 都是這一組）、`showInList: false`。
  - `price`：加 `perUnitOf: "unitRatio"`。
  - 轉換 `sales-quote-to-order` 的 `lines.copy` 加 `quote-line.unitRatio → order-line.unitRatio`（`unit` 原本就有）。
  - `requires.masters` item 模組加 `unit`、`item-uom`；`manifest.version` 2.0.0、`formatVersion` 19。`withInventory` 整合、`reservedQty` 等屬 s2g4，本 task 不加。
  - `inventory` 的 `shipment-line`：`unit` 照上面的欄位組（`defaultChain` 只有 `item/item.stockUnit`，設計 §5.3 庫存自己的單據帶庫存單位）、加 `unitRatio`、`stockQty`、`qty.scaleFrom`；`item.fill.map` 拿掉 `item/item.unit`；單價不加 `perUnitOf`（P-14）。`fromSales` 整合的 `shipment-line.sourceLine` 加 `derive: [{ from: "sales/order-line.unit", to: "shipment-line.unit" }, { from: "sales/order-line.unitRatio", to: "shipment-line.unitRatio" }]`（C-19）；訂單轉出貨的 `lines.copy` 加 `unitRatio`。`inventory` 的 `requires.masters` item 加 `unit`、`item-uom`。出貨過帳事件此時仍寫 `move.qty ← shipment-line.qty`（Task 14 才改）。

- [ ] **Step 1: 改套件前 grep 既有斷言**：`grep -rn "order-line\|quote-line\|shipment-line\|\"單位\"\|1\.6\.0\|2\.2\.0" backend/tests --include=*.cs`，加上 `BuiltinAutoUpgradeTests`、`AppSchemaTests`、`SalesPackageTests`、`CrmSalesAppTests`、`OrderAmendTests`、`BuiltinAmendToleranceTests`；記下清單。
- [ ] **Step 2: 寫失敗測試** `BuiltinUnitSalesTests`（只開銷售，T-G10 那一案另開庫存；品項「氣泡水」庫存單位瓶、換算箱 24、打 12（停用）、銷售單位箱、售價 480；**出廠的「箱」是 0 位，測試在它被引用前先改成 1 位**，T-G3 只要求瓶 0 位，否則 0.5 箱會先在 `qty` 被擋，驗不到第 3 步「指向庫存單位」，審查必修 8）：
  - `OrderLine_UnitCandidates_BottleBoxOnly`（T-G1 第 1 步）、`OrderLine_SendDozen_400LookupNotCandidate`（T-G1 第 2 步）、`OrderLine_ChangeItem_UnitClearedAndRedefaulted`（T-G1 第 3 步）。
  - `OrderLine_Box_RatioAndStockQty`、`ItemRatioChanged_ExistingKept_NewLine20`（T-G2）。
  - `Bottle0_Qty1_5_400`、`Box_Qty0_5_StockQty12_Ok`、`Box_Qty0_3_400_NamesBottle`（T-G3，第 3 步訊息「小數最多 0 位（依「瓶」的設定）」掛在 `stockQty`）。
  - `Box480_ToDozen240`（把打改回啟用）、`ChangeUnitAndPrice_Keeps250`、`ChangeItem_RefillsPrice`（T-G4）。
  - `QuoteToOrder_CopiesUnitAndRatio`。
  - `OrderToShipment_CopiesUnitAndRatio_ChangeUnit400_ManualShipmentOk`（T-G10，開銷售＋庫存）：訂單 2 箱轉出貨 → 出貨明細箱、24；改出貨明細單位 → 400 `LineTraceDerivedLocked`；手動出貨單可改。
  - `ServiceLine_NoItem_AnyUnitRatio1`（Review Focus 3 內建版；`itemType = service` 的品項照樣有庫存單位，所以另測「沒選品項、只填品名」的列）。
  - `SalesOnly_ItemUnitStockUnitEditable`（§14.1「只開銷售」：沒有庫存異動，庫存單位可改）。
- [ ] **Step 3: 改 `sales.app.json`** 與 Step 1 清單的斷言。
- [ ] **Step 4: 跑測試**：`BuiltinUnitSalesTests`、Step 1 清單的類別、`InventoryPackageTests`、`InventoryAppTests`、`ShipmentScenarioTests`、`AppCatalogChecksTests`、`AppSchemaTests`、`BuiltinAutoUpgradeTests`、`Demo` 命名空間，全綠。
- [ ] **Step 5: Commit** `feat(s2g1): 銷售 2.0.0——報價、訂單、出貨明細選單位、換算率快照、庫存單位數量、單價依單位換算、轉單鎖單位`

### Task 13: 採購 `purchase` 2.0.0＋庫存進貨明細——採購、進貨明細單位換算（理由同 Task 12）

**Files:**
- Modify: `backend/apps/purchase.app.json`、`backend/apps/inventory.app.json`（只動 `receipt-line` 與 `fromPurchase` 整合）；受影響斷言（`InventoryPackageTests.cs:34` 的 `(18, "1.1.0")` → `(19, "2.0.0")`、`BuiltInMasterPackagesTests.cs:200`、`PurchasePackageTests.cs:354-362`、`Pb1PackagesTests.cs:21`）
- Test: `backend/tests/DynamicModules.WebAPITests/Dynamic/BuiltinUnitPurchaseTests.cs`（新）

**Interfaces:**
- Consumes: Task 12 的欄位組。
- Produces：`po-line` 照 Task 12 同一組欄位，差別只在 `unit.defaultChain` 第一項是 `item/item.purchaseUnit`；`item.fill.map` 拿掉 `item/item.unit → unit`（`price ← item/item.cost` 保留）；`price.perUnitOf: "unitRatio"`。`receivedQty` 屬 s2g2，本 task 不加。`inventory` 的 `receipt-line` 與 `fromPurchase` 整合照 Task 12 對 `shipment-line`、`fromSales` 的同一套改（`derive` 來源是 `purchase/po-line.unit`、`purchase/po-line.unitRatio`；採購轉進貨 `lines.copy` 加 `unitRatio`）。`manifest.version` 2.0.0、`formatVersion` 19、`requires.masters` 加 `unit`、`item-uom`。

- [ ] **Step 1: 改套件前 grep**：`grep -rn "po-line\|pur-po\|1\.1\.0" backend/tests --include=*.cs`，加上 `InventoryApprovalTests`、`InventoryPoApprovalScenarioTests`；記下清單。
- [ ] **Step 2: 寫失敗測試** `BuiltinUnitPurchaseTests`（棧板 1440、採購單位棧板、進價 25920）：`PoLine_DefaultsPallet_Ratio1440`、`PoLine_PalletToBox_Price432`（25920×24÷1440）、`PoLine_Bottle_Qty1_5_400`、`PurchaseOnly_Works`（§14.1「只開採購」）、`PoToReceipt_MasterRatioChanged_KeepsPoLineRatio`（Review Focus 1，開採購＋庫存：採購單建立後把品項棧板換算率改 1200，轉進貨的明細 `unitRatio` 仍 1440）、`PoToReceipt_ChangeUnit_400`。
- [ ] **Step 3: 改 `purchase.app.json`** 與斷言。
- [ ] **Step 4: 跑測試**：`BuiltinUnitPurchaseTests`、Step 1 清單類別、`InventoryAppTests`、`InventoryApprovalTests`、`AppCatalogChecksTests`、`AppSchemaTests`、`Demo` 命名空間，全綠。
- [ ] **Step 5: Commit** `feat(s2g1): 採購 2.0.0——採購、進貨明細選單位、換算率快照、單價依單位換算、轉單鎖單位`

### Task 14: 庫存異動結構與 14 種類型＋生產完工入庫（T-G6、T-G7、T-G8、T-G5 第 2～4 步內建版）

刪掉舊的 `in`、`out`、`adjust` 選項時，生產 `prod-receipt` 還寫 `opt_in`（`production.app.json:2358`），所以生產的完工入庫映射與工令單位必須同一個 task 改（審查必修 7）。

**Files:**
- Modify: `backend/apps/inventory.app.json`、`backend/apps/production.app.json`（`production` 的 `manifest.version` 3.0.0、`formatVersion` 19 在這裡升，Task 15 不再升）
- Modify: `backend/src/DynamicModules.Application/Dynamic/DemoService/Scenarios/MesProductionScenario.cs:243-245`（拿掉寫死的 `("unit", "pcs")`，由品項庫存單位帶）
- Modify（受影響斷言）：`MesPackageTests.cs:17-26`（格式 19）、`Pb1PackagesTests.cs:23`（production 19、3.0.0）、`AppFormat10PackageTests.cs:380`（production 19）、`BuiltInMasterPackagesTests.cs:202`（production 3.0.0）、`InventoryPackageTests.cs:101,132-133,182-186`（異動類型與事件）、`InventoryAppTests.cs:120,137,205-221,294`、`BuiltinAutoUpgradeTests.cs:117-118,185,190`（以 Step 1 為準）
- Test: `backend/tests/DynamicModules.WebAPITests/Dynamic/BuiltinStockMoveTests.cs`（新）

**Interfaces:**
- Consumes: Task 12、13 的明細欄位（`shipment-line`、`receipt-line` 已有 `unit`、`unitRatio`、`stockQty`）；Task 9（`origin`）。
- Produces:
  - `move`：新增 `docUnit`「單據單位」（參照 `item/unit`）、`docQty`「單據數量」（小數 3 位，入正出負）、`unitRatio`「換算率」（小數 6 位）；`qty` 標籤改「數量（庫存單位，入正出負）」；`kind` 選項換成設計 §6.2 的 14 個代號（`receipt`、`purchase-return`、`shipment`、`sales-return`、`production-receipt`、`issue`、`issue-return`、`transfer-out`、`transfer-in`、`misc-in`、`misc-out`、`scrap`、`count`、`opening`），繁中標籤照設計表，英文：Receipt、Purchase return、Shipment、Sales return、Production receipt、Production issue、Production return、Transfer out、Transfer in、Misc. receipt、Misc. issue、Scrap、Stock count、Opening balance，泰越由實作者翻；舊的 `in`、`out`、`adjust` 刪除。
  - `ledgers[move].negate` 改 `["move.qty", "move.docQty"]`。
  - `adjust-line` 新增 Task 12 同一組 `unit`（`defaultChain` 只有 `item/item.stockUnit`）、`unitRatio`、`stockQty`（`qty` 可負，`stockQty` 跟著正負）、`qty.scaleFrom`；`item.fill.map` 拿掉 `item/item.unit`。單價不加 `perUnitOf`（P-14）。
  - 生產 `workorder.unit` 由文字改成參照 `item/unit`、唯讀，`defaultChain: [{ ref: "item", field: "item/item.stockUnit" }]`；`item.fill.map` 拿掉 `item/item.unit`（決策 P-11）。`toInventory` 事件 `prod-receipt` 的 `post` 效果：`move.kind ← opt_production-receipt`、`move.docUnit ← workorder.unit`（經 `report.workOrder`）、`move.docQty ← report.finalGood`、`move.unitRatio` 常數 1。`production` 的 `requires.masters` item 加 `unit`。
  - 事件映射（設計 §6.3）：`inv-receipt-post`、`inv-shipment-post`、`inv-adjust-post` 的 `post` 效果改成 `move.qty ← line.stockQty`（出貨 `-{shipment-line.stockQty}`）、`move.docUnit ← line.unit`、`move.docQty ← line.qty`（出貨 `-{shipment-line.qty}`）、`move.unitRatio ← line.unitRatio`、`move.kind` 依序 `opt_receipt`、`opt_shipment`、`opt_count`。盤點拆兩個事件：既有 `inv-adjust-post` 加 `when: reason ne opt_opening`；新事件 `inv-adjust-opening-post`（同觸發，`when: reason eq opt_opening`，效果代號 `post`，`kind` `opt_opening`）；`inv-adjust-cancel` 加第二個效果 `undo-opening`（`reverse` `ofEvent: inv-adjust-opening-post`、`ofEffect: post`）。既有效果代號不改。
  - 盤點原因刪 `damage`（U-07）。`invFlowMonthly` 已依 `kind` 分組，不改定義。
  - `inv-no-negative-stock` 不改（批號在 s2g5）。

- [ ] **Step 1: 改套件前 grep**：`grep -rn "workorder.unit\|prod-receipt\|\"pcs\"" backend/tests --include=*.cs` 與 `grep -rn "inv-move\|opt_in\|opt_out\|opt_adjust\|入庫\|出庫\|\"調整\"\|damage\|損耗\|2\.2\.0" backend/tests --include=*.cs`，加上 `InventoryConcurrencyTests`、`ShipmentScenarioTests`、`MesInventoryScenarioTests`、`InventoryScenario` 相關；記下清單。
- [ ] **Step 2: 寫失敗測試** `BuiltinStockMoveTests`（開銷售＋採購＋庫存）：
  - `Shipment2Boxes_MoveFields`（T-G6 第 1 步）：出貨 2 箱過帳 → 異動 `qty` −48、`docUnit` 箱、`docQty` −2、`unitRatio` 24、`kind` 銷貨。
  - `ShipmentCancel_MirrorNegatesDocQty_CopiesUnitAndRatio`（T-G6 第 2 步、Review Focus 5）：沖銷異動 `qty` 48、`docQty` 2、`docUnit` 箱、`unitRatio` 24。
  - `Receipt_KindProductionReceipt_DocUnitBottle`（T-G7 第 1 步的完工入庫，開生產＋庫存）。
  - `MonthlyFlow_ProductionReceiptSeparateFromReceipt`（T-G7 第 2 步：`invFlowMonthly` 同月有 `receipt` 與 `production-receipt` 兩列，各自加總）。
  - `Kinds_ReceiptCountOpening`（T-G7 第 1 步）：進貨 → `receipt`；盤點原因盤點 → `count`；原因期初 → `opening`；期初盤點取消 → 沖銷（`undo-opening`）。
  - `AdjustReasons_NoDamage`。
  - `Origin_ShipmentMove`（T-G8 內建版）：異動 `origin` 是出貨單與明細列；`?origin=<出貨單>` 篩選。
  - `StockUnit_AfterMove_409`、`UsedUom_Delete409_Deactivate200`（T-G5 第 2～4 步內建版：異動後改品項庫存單位 409；被訂單明細用過的換算列刪除 409、停用 200）。
  - `InventoryOnly_ManualReceiptAndShipment`（§14.1「只開庫存」）。
- [ ] **Step 3: 改 `inventory.app.json`、`production.app.json`、`MesProductionScenario.cs`** 與斷言。
- [ ] **Step 4: 跑測試**：`BuiltinStockMoveTests`、Step 1 清單類別、`MesPackageTests`、`InventoryConcurrencyTests`（兩個 provider）、`AppCatalogChecksTests`、`AppSchemaTests`、`BuiltinAutoUpgradeTests`、`Demo` 命名空間，全綠。
- [ ] **Step 5: Commit** `feat(s2g1): 庫存異動以庫存單位入帳並存單據單位快照、14 種異動類型；生產完工入庫改用新類型、工令單位改參照`

### Task 15: 生產工令依訂單庫存單位數量建立、訂單單位完工量；刪品項 `unit`（T-G9）

**Files:**
- Modify: `backend/apps/production.app.json`、`backend/apps/item.app.json`（刪 `item.unit` 文字欄位；`manifest.version` 維持 Task 11 的 2.0.0，同段內不再升）
- Modify: `backend/src/DynamicModules.Application/Dynamic/DemoService/Scenarios/MasterScenario.cs:377`（拿掉 `("unit", spec.Unit)`）
- Modify（受影響斷言）：`BuiltInMasterPackagesTests.cs:85-86,124,172-179`（品項欄位清單少了 `unit`）、`ProductionPackageTests`、`OrderToWorkorderTests`、`BuiltinAmendToleranceTests`（以 Step 1 為準）
- Test: `backend/tests/DynamicModules.WebAPITests/Dynamic/BuiltinWorkorderUnitTests.cs`（新）

**Interfaces:**
- Consumes: Task 12 `order-line.stockQty`、`unitRatio`；Task 14 的 `workorder.unit` 參照。
- Produces:
  - `workorder` 新增 `orderUnitRatio`「訂單換算率」（小數 6 位、唯讀、不列表）與 `orderUnitCompleted`「訂單單位完工量」（公式 `ROUND({completedQty} / {orderUnitRatio}, 3)`、3 位、不列表）——放在模組欄位，不是整合欄位（整合欄位不收公式，`IntegrationConfigKeys`；沒有訂單的工令兩欄為空，決策 P-12）。
  - `fromSales` 整合：`workorder.orderLine.derive` 加 `{ from: "sales/order-line.unitRatio", to: "workorder.orderUnitRatio" }`；`traceTotals` 的 `sum` 改 `workorder.orderUnitCompleted`；事件 `prod-order-to-workorder` 的 `workorder.qty ← sales/order-line.stockQty`（`amend.set` 不變，重套同一個映射；`cancelWhenZero` 仍看 `qty`）。
  - 品項 `item.unit` 刪除（決策 P-16）：此時已沒有任何套件讀它。

- [ ] **Step 1: 改套件前 grep**：`grep -rn "workorder\|prod-receipt\|producedQty\|2\.5\.0\|\"pcs\"" backend/tests --include=*.cs`，以及 `grep -rn "item\.unit\|\"unit\"" backend/tests --include=*.cs` 中屬於品項主檔的斷言（`BuiltInMasterPackagesTests`、`MesItemMasterTests`、`ItemMasterTests`）；記下清單。
- [ ] **Step 2: 寫失敗測試** `BuiltinWorkorderUnitTests`（開銷售＋生產＋庫存）：
  - `OrderLine2Boxes_WorkorderQty48_UnitBottle`（T-G9 第 1 步）。
  - `Complete24_OrderLineProduced1Box`（T-G9 第 2 步）。
  - `AmendOrderQty_WorkorderQtyFollowsStockQty`（s2f 調和改讀 `stockQty`：訂單 2 箱改 3 箱再確認 → 草稿工令 72）。
  - `ItemUnitPackageTests.ItemFields_InOrder`（加在 Task 11 的測試檔）：`no, name, itemType, category, stockUnit, purchaseUnit, salesUnit, price, cost, supplyType, style, active`（原順序把 `unit` 換成三個單位欄位）。
  - `ManualWorkorder_NoOrder_RatioEmpty`、`SalesAndProductionWithoutInventory_WorkorderInStockUnit`（§14.1「銷售＋生產」）。
- [ ] **Step 3: 改 `production.app.json`** 與斷言。
- [ ] **Step 4: 跑測試**：`BuiltinWorkorderUnitTests`、Step 1 清單類別、`ItemUnitPackageTests`、`AppCatalogChecksTests`（`grep -n '"item/item.unit"\|"item.unit"' backend/apps/*.json` 無結果）、`AppSchemaTests`、`Demo` 命名空間，全綠。
- [ ] **Step 5: Commit** `feat(s2g1): 工令依訂單庫存單位數量建立、訂單單位完工量；品項主檔刪除舊的文字單位欄位`

---

## g1-3 Demo、前端、文件、整合（Task 16～21）

### Task 16: 前端——單位候選、逐列預覽與位數、轉單鎖單位（T-G54）

**Files:**
- Modify: `frontend/src/domain/dynamic/types.ts`（`FieldConfig` 加 `lookup?`、`scaleFrom?`、`perUnitOfFieldId?`、`lockWhenReferenced?`；`SchemaReference` 加 `parentOptional?`、`lookupSelf?`；`DynamicRecord` 加 `origin?`、`lockedByReference?`）
- Modify: `frontend/src/presentation/dynamic/field-type-registry.ts:235-242`（`parentPickerProps`：`parentOptional` 且上層空白時回 `{ lightUrl: pickUrl }`、不回 `blocked`；`lookupSelf` 時以表單明細列算出 `ids` 接在 URL）
- Modify: `frontend/src/presentation/dynamic/details/DetailGrid.vue:55-100,139,179`（`cellProps`：逐列 `scale` 取預覽回來的 `Scales`；`derivedLocks` 套到明細列——追溯欄位有值時 `derive.to` 唯讀並顯示 `dynamic.derivedFrom` 提示；品項、單位、數量、單價改變時呼叫列預覽、套 `Patch` 到使用者沒改過的格）、`details/detail-rows.ts`（`validateRows` 收逐列位數）
- Create: `frontend/src/presentation/dynamic/details/use-row-preview.ts`；Modify: `frontend/src/services/api/dynamic-api.ts`（`previewRow(moduleKey, body)`）
- Modify: `frontend/src/presentation/dynamic/components/DynamicForm.vue:113,222`（`lockedByReference` 的欄位唯讀，提示 `dynamic.lockedByReference`）
- Modify: `frontend/src/presentation/dynamic/designer/FieldEditorDialog.vue`（新的唯讀區塊「積木包設定」：列出這個欄位有的 `lookup`、`scaleFrom`、`perUnitOf`、`lockWhenReferenced`、`derive` 的一行說明；存檔不送這些鍵，伺服器保留）
- Modify: `shared/i18n/{zh-TW,en-US,th,vi}/ui.json`
- Test: `frontend/src/presentation/dynamic/field-type-registry.vitest.spec.ts`（續）、`details/DetailGrid.unit.vitest.spec.ts`（新）、`details/use-row-preview.vitest.spec.ts`（新）、`designer/FieldEditorDialog.package.vitest.spec.ts`（新）

**Interfaces:**
- Consumes: Task 5 schema（`pickUrl`、`parent`、`parentOptional`、`lookupSelf`）、Task 10 `POST modules/{key}/rows/preview`、Task 3 `lockedByReference`、Task 8 schema `config.derive`。
- Produces（i18n 鍵，繁中）：`dynamic.lockedByReference`「已有其他記錄使用，不能修改」、`designer.packageSettings.title`「積木包設定（唯讀）」、`designer.packageSettings.hint`「這些設定由積木包宣告，要修改請匯出後改檔再匯入」、`designer.packageSettings.lookup`「查表帶值或候選：{module}」、`designer.packageSettings.scaleFrom`「小數位依：{field}」、`designer.packageSettings.perUnitOf`「單價依比例換算：{field}」、`designer.packageSettings.lockWhenReferenced`「被引用後不能修改」、`designer.packageSettings.derive`「由追溯列帶入並鎖定：{fields}」。英泰越由實作者翻。
- `use-row-preview.ts`：`useRowPreview(moduleKey: Ref<string>, headerValues: Ref<Record<string, unknown>>) : { preview(row: DetailRowState): void; scales: Ref<Map<string, Record<string, number>>> }`；同一列 300 ms 防抖、只套最後一次回應；請求 `Values` 是 `row.values` 中非自動的值、`Previous` 是 `row.original`；回應的 `Patch` 只寫使用者沒動過的格（`touched` 集合），寫入的同時登記進 `row.chained`（與 `defaultChain` 帶值同一個機制，`detail-rows.ts` 的 `isAutoValue` 據此在送出時省略）；Task 3 的 `lockedByReference` 欄位在表頭表單唯讀。

- [ ] **Step 1: 寫失敗測試**：
  - `field-type-registry`：`unitPicker_NoItem_NotBlocked`（Review Focus 3：`parentOptional` 且品項空白 → 不 blocked、用不帶 `parentValue` 的 URL）、`unitPicker_WithItem_AppendsParentValue`、`lookupSelf_AppendsIdsFromRows`、`lookupSelfExcept_AppendsExcludeIds`（庫存單位挑選器：明細有箱 → URL 帶 `excludeIds=<箱>`，瓶可選）。
  - `DetailGrid.unit`：`changeItem_ClearsUnit_NotifiesParentCleared`（沿用 `clearChildren`）、`scaleFromPreview_AppliedToQtyInput`、`derivedTrace_UnitReadonly_ShowsHint`、`manualRow_UnitEditable`。
  - `use-row-preview`：`debounce_LastResponseWins`、`patch_SkipsTouchedCells`、`patch_RegisteredAsChained_OmittedFromPayload`（套用的 Patch 值登記進 `r.chained`，`buildDetailPayload` 不送）、`boxDozenBottleSave_SendsUnitOnly`（已存 480／箱，依序改打、瓶：第二次預覽請求不含 `price`、`Previous.price` 是 480；存檔 payload 只有 `unit`）、`manualPriceMidway_KeptAndSent`（改打後手改 250 再改瓶：`price` 250 是手動值，預覽與存檔都送 250，伺服器不換算）。
  - `FieldEditorDialog.package`：有 `lookup` 的欄位顯示唯讀區塊、存檔請求不含 `lookup`。
- [ ] **Step 2: 跑** `cd frontend && bunx vitest run src/presentation/dynamic/field-type-registry.vitest.spec.ts src/presentation/dynamic/details src/presentation/dynamic/designer/FieldEditorDialog.package.vitest.spec.ts --maxWorkers=2` 確認失敗。
- [ ] **Step 3: 實作**（輸入框要有 `label` 或 `aria-label`；可捲動 `column` 加 `no-wrap`；390 寬度明細用卡片）。
- [ ] **Step 4: 跑** 上列 spec、`src/i18n/locales.vitest.spec.ts`、`bun run typecheck`，全綠。
- [ ] **Step 5: 本機走查**（T-G54）：Task 17 的 Demo 起來後（或先用手動建的品項），用 `formwright-demo-verify` skill：單位主檔、品項換算明細、訂單明細選單位（只列瓶、箱）、改單位時單價即時變、數量小數超過即時提示、出貨明細（由訂單轉）單位唯讀、設計器欄位對話框的唯讀區塊；四寬、兩主題、`rwd-check.js` 無橫捲。截圖存 `.tmp/implement/s2g1/rwd/`。
- [ ] **Step 6: Commit** `feat(s2g1): 前端單位候選、逐列換算預覽與小數位、轉單鎖單位、設計器唯讀顯示積木包設定`

### Task 17: 前端——庫存異動的來源連結（T-G8 畫面）

**Files:**
- Create: `frontend/src/presentation/dynamic/origin/RecordOrigin.vue`（照 `history/RecordHistory.vue:44-51` 的 `triggerLink` 寫法）
- Modify: `frontend/src/pages/dynamic/DetailPage.vue`（`origin` 有值時在標題下方顯示「來源：{模組} {標題} #{項次}」連結；`readable: false` 顯示 `dynamic.origin.hidden`）
- Modify: `shared/i18n/*/ui.json`：`dynamic.origin.label`「來源」、`dynamic.origin.line`「第 {n} 列」、`dynamic.origin.hidden`「來源單據（無權限檢視）」
- Test: `frontend/src/presentation/dynamic/origin/RecordOrigin.vitest.spec.ts`

- [ ] **Step 1: 寫失敗測試**：`readable_ShowsLinkWithLineSeq`、`unreadable_ShowsHiddenText`、`noOrigin_RendersNothing`。
- [ ] **Step 2: 跑確認失敗**，實作，跑 spec、`locales.vitest.spec.ts`、`bun run typecheck` 全綠。
- [ ] **Step 3: 本機走查**：異動記錄頁四寬、兩主題，截圖存 `.tmp/implement/s2g1/rwd/`。
- [ ] **Step 4: Commit** `feat(s2g1): 記錄頁顯示來源單據連結（庫存異動等事件建立的記錄）`

### Task 18: Demo 種子與夾具（§17 第 1 項、s2g1 的成功與失敗路徑）

**Files:**
- Modify: `backend/src/DynamicModules.Application/Dynamic/DemoService/Scenarios/MasterScenario.cs`（單位對應已在 Task 11、15 做完；本 task 新增虛構品項「氣泡水 330ml」庫存單位瓶、換算箱 24、打 12、棧板 1440、預設銷售箱、採購棧板、售價 480、進價 25920；「清潔劑 4L」庫存單位瓶、換算箱 4）
- Modify: `OrderScenario.cs`（加一張以「箱」下單的訂單、一列以「打」）、`PurchaseScenario.cs:113,204`（一張以「棧板」採購的單）、`InventoryScenario.cs:101-106`（由那張採購轉進貨，異動 1440 瓶）
- Modify: `backend/tests/Fixtures/templates/order.json`（範本夾具的 `unit` 仍是範本自己的下拉，不受套件影響；只在 `TemplateValidatorTests` 等因格式 19 失敗時改，否則不動，於 commit 訊息註明）
- Test: `backend/tests/DynamicModules.ApplicationTests/Dynamic/Demo/UnitScenarioTests.cs`（新）

- [ ] **Step 1: 改種子前 grep 既有斷言**：`grep -rn "pcs\|\"kg\"\|\"set\"\|單位\|unit" backend/tests/DynamicModules.ApplicationTests/Dynamic/Demo`，以及 `DemoStructureTests`、`MesInventoryScenarioTests`、`ShipmentScenarioTests`、`InventoryPoApprovalScenarioTests` 的庫存餘額與張數斷言；列出受影響項。
- [ ] **Step 2: 寫失敗測試** `UnitScenarioTests`：`SparklingWater_HasFourUnitsAndDefaults`、`BoxOrder_StockQtyInBottles`、`PalletPoToReceipt_Move1440BottlesDocUnitPallet`、`Workorder_UnitIsStockUnit`、`Moves_HaveOriginAndNewKinds`（沒有任何 `in`／`out`／`adjust` 殘留）。
- [ ] **Step 3: 實作種子**（日期用相對天數），修 Step 1 清單的斷言（庫存餘額依新劇本重算，不寫死新數字以外的推論）。
- [ ] **Step 4: 跑** `Demo` 命名空間、`SeedDataTests`、`UnitScenarioTests`，全綠；本機 Demo 起一次確認 `READY`。
- [ ] **Step 5: Commit** `feat(s2g1): Demo 示範單位換算——箱、打、棧板下單與進貨，異動以瓶入帳`

### Task 19: 手冊與官網

**Files:**
- Modify: `docs/manual.md`（新增「單位與換算」一節：單位主檔與出廠單位、停用、小數位；品項的庫存單位、換算明細、預設採購與銷售單位；單據選單位、換算率快照、庫存單位數量；單價依單位換算；改不了的情況（有異動後的庫存單位、被使用過的單位小數位、用過的換算列只能停用、轉單建出的明細單位）；庫存異動新欄位與 14 種類型、來源連結；盤點原因不再有「損耗」，損耗與報廢改開雜項出入庫單（s2g3 上線前手冊寫「規劃中」）。文案以畫面實際文字為準）
- Modify: `site/index.html`（庫存積木包能力清單加「單位換算」；只寫已上線的 s2g1 部分；先 `grep -n "庫存" site/index.html` 找到能力清單位置，沒有對應清單就不改並在 commit 訊息註明）
- [ ] **Step 1:** 寫手冊（站內連結用相對路徑）；改官網。
- [ ] **Step 2:** 官網有改時本機開 `site/index.html` 四寬、淺深兩主題看一次。
- [ ] **Step 3: Commit** `docs(s2g1): 手冊單位與換算、庫存異動類型；官網庫存能力加單位換算`

### Task 20: 整合驗收

- [ ] **Step 1: 開關組合（§14.1 屬 s2g1 的列）**：確認 `BuiltinUnitSalesTests.SalesOnly_*`、`BuiltinUnitPurchaseTests.PurchaseOnly_Works`、`BuiltinStockMoveTests.InventoryOnly_ManualReceiptAndShipment`、`BuiltinWorkorderUnitTests.SalesAndProductionWithoutInventory_*` 都在、都綠；空系統（T-G60 的查表部分）由 Task 1～10 的測試套件 `test-lk*` 承擔（不開任何內建積木包），對照表列出。
- [ ] **Step 1b: 空系統（T-G60 查表部分，審查必修 13）**：寫 `backend/tests/DynamicModules.WebAPITests/Dynamic/EmptySystemCoreCapabilityTests.cs`：不開任何積木包（先斷言 `GET apps` 沒有已開啟的套件），以模組範本匯入（`TemplatePackage`，走 `TemplateInstantiator`，與 Task 4～7 同一組 config 轉換）建三個臨時模組：度量（`places`、`active`，`places` 宣告 `lockWhenReferenced: true`）、物件（參照度量）＋明細換算、單據（參照物件與度量、`lookup` 候選與取值、`scaleFrom`、`perUnitOf`）。成功案例：選基準與換算度量各一次，比例、位數、單價換算正確；失敗案例：非候選 400 `LookupNotCandidate`、超位數 400 `ScaleExceeded`、被引用後改 `places` 409。範本驗證（`TemplateValidator.cs:209 ValidateFieldConfig`）若不收這些鍵，本步一併接上 Task 4～7 的同一組 V19 驗證函式（範本沒有格式 18 的閘）。跑 `--filter "FullyQualifiedName~EmptySystemCoreCapabilityTests"` 通過。
- [ ] **Step 2: 格式往返（T-G11 第 2 步）**：寫 `backend/tests/DynamicModules.WebAPITests/Dynamic/BuiltinFormat19RoundTripTests.cs`：`item`、`sales`、`purchase`、`inventory`、`production` 匯入再匯出，`lookup`、`scaleFrom`、`perUnitOf`、`lockWhenReferenced`、`derive`、`checks`、`seedRecords`（主檔匯出含 `seedRecords` 原文）一致；跑通過。
- [ ] **Step 3: 雙跑**：所有本段標 `Category=Postgres` 的類別以 `FORMWRIGHT_TEST_DB=postgres` 各跑一次（`LockWhenReferencedTests`、`LookupCandidatesTests`、`RecordOriginTests`、`InventoryConcurrencyTests`）。
- [ ] **Step 4: 宗旨檢查**：叫用 `formwright-purpose-check` skill 對本段 diff 跑寫死掃描與六條鐵則，結果寫 `.tmp/implement/s2g1/purpose-check.md`；有違反就回對應 task 修。
- [ ] **Step 5: 全畫面走查**：本機 Demo 走 T-G54 與 §17 第 1 項、第 7 項中屬 s2g1 的失敗分支（有異動後改庫存單位被擋、單位停用後新單據選不到），四寬、兩主題，截圖存 `.tmp/implement/s2g1/rwd/`。
- [ ] **Step 6: Commit**（Step 1b、Step 2 的新測試與範本驗證接線）`test(s2g1): 空系統以範本使用查表能力、內建積木包格式 19 匯入匯出往返`

### Task 21: 後段——對照驗收與回填

照 `<lifecycle 根>/skills/implement/references/after.md` 做（`<lifecycle 根>` 是已安裝的 lifecycle plugin 目錄，本計畫撰寫時為 4.3.8；Spec 欄的設計文件；`<feature>` 用 `s2g1`）。

- [ ] **Step 1:** `python3 <lifecycle 根>/skills/qa-verify/scripts/spec_to_cases.py docs/superpowers/specs/2026-12-03-inventory-enhancement-design.md .tmp/implement/s2g1/cases.md`，exit 非 0 就回報 stderr、停止。
- [ ] **Step 2:** 只對 s2g1 的案例（T-G1～T-G11、T-G54、T-G60 的查表部分）逐案對到證據（測試名或走查截圖），寫 `.tmp/implement/s2g1/acceptance-trace.md`，用下方對照表起底；其餘 T-G 標「屬 s2g2～s2g5，本段不驗」。`[ui]` 案例（T-G54）建議收尾後跑 `lifecycle:qa-verify`。有 s2g1 案例沒證據 → 本 task 不算完成，回報主控補做。
- [ ] **Step 3:** `docs/feature.md` 的「單位換算（段 s2g）」：s2g 還有後續子段，這一項**不打勾**，改成 `[ ] 🚧` 並在描述補「s2g1 已完成單位主檔、換算、異動結構」；依設計 §20 補「單位換算」的單位主檔與換算明細結構描述。跑 `python3 <lifecycle 根>/scripts/feature_checklist.py docs/feature.md --write`。
- [ ] **Step 4:** `ticket.tool` 照 after.md 與 `<lifecycle 根>/references/feature-checklist.md`「同步票」判定，有對應票就叫 `tickets:ticket-ops` 同步，沒有就回報「無對應票」。roadmap s2g 列的狀態欄不在本 task 改（由 `formwright-ship` 收尾），回報寫明。
- [ ] **Step 5:** 逐檔 `git add docs/feature.md`，commit `docs(s2g1): 功能清單更新單位換算進度並重算`；`.tmp/` 不進 git。回報驗收對照、清單、同步票分開宣稱。push、合併交給 `formwright-ship`。

---

## 驗收案例對照表

| 案例 | Task | 測試或證據 |
|---|---|---|
| T-G1 | 5、12 | `LookupCandidatesTests.Picker_*`、`Save_NotCandidate_400_Message`、`ChangeThing_MeasureRedefaulted`；`BuiltinUnitSalesTests.OrderLine_UnitCandidates_BottleBoxOnly`、`OrderLine_SendDozen_400LookupNotCandidate`、`OrderLine_ChangeItem_UnitClearedAndRedefaulted` |
| T-G2 | 4、12 | `LookupValueTests.NewLine_AltMeasure_FactorFromRow`；`BuiltinUnitSalesTests.OrderLine_Box_RatioAndStockQty`、`ItemRatioChanged_ExistingKept_NewLine20` |
| T-G3 | 6、12 | `ScaleFromTests.*`；`BuiltinUnitSalesTests.Bottle0_Qty1_5_400`、`Box_Qty0_5_StockQty12_Ok`、`Box_Qty0_3_400_NamesBottle` |
| T-G4 | 7、12 | `PerUnitPriceTests.*`；`BuiltinUnitSalesTests.Box480_ToDozen240`、`ChangeUnitAndPrice_Keeps250`、`ChangeItem_RefillsPrice` |
| T-G5 | 3、5、11、14 | `LockWhenReferencedTests.List_*`、`LookupCandidatesTests.UsedAltRow_Delete409_Deactivate200`；`ItemUnitPackageTests.StockUnit_NoMoves_CanChange`；`BuiltinStockMoveTests.StockUnit_AfterMove_409`、`UsedUom_Delete409_Deactivate200` |
| T-G6 | 14 | `BuiltinStockMoveTests.Shipment2Boxes_MoveFields`、`ShipmentCancel_MirrorNegatesDocQty_CopiesUnitAndRatio` |
| T-G7 | 14 | `BuiltinStockMoveTests.Kinds_ReceiptCountOpening`、`Receipt_KindProductionReceipt_DocUnitBottle`、`MonthlyFlow_ProductionReceiptSeparateFromReceipt` |
| T-G8 | 9、14、17 | `RecordOriginTests.*`；`BuiltinStockMoveTests.Origin_ShipmentMove`；`RecordOrigin.vitest.spec.ts` |
| T-G9 | 15 | `BuiltinWorkorderUnitTests.OrderLine2Boxes_WorkorderQty48_UnitBottle`、`Complete24_OrderLineProduced1Box` |
| T-G10 | 8、12、13 | `ReadOnlyTraceDeriveTests.*`；`BuiltinUnitSalesTests.OrderToShipment_CopiesUnitAndRatio_ChangeUnit400_ManualShipmentOk`；`BuiltinUnitPurchaseTests.PoToReceipt_ChangeUnit_400` |
| T-G11 | 1～8、20 | 各 task 的 `Format18_*_Rejected`；`BuiltinFormat19RoundTripTests` |
| T-G54 | 16、20 | vitest（`DetailGrid.unit`、`use-row-preview`、`field-type-registry`）＋四寬走查截圖 |
| T-G60（查表部分） | 20 | `EmptySystemCoreCapabilityTests`（不開任何積木包、以範本建臨時模組的成功與失敗案例）；輔證：Task 1～10 的 `test-lk` 測試套件不依賴內建積木包 |

## 決策紀錄（技術題，主控裁決）

- **P-01** 格式 19 的常數名 `UnitFormatVersion`，一版一檔 `AppPackageValidator.V19.cs`（照 V12～V18 慣例）。
- **P-02** 主檔檢查限 `count`，只能檢查本主檔模組（設計 C-16「限 count」的落實；跨模組會讓主檔依賴別人）。
- **P-03** C-17 不加 migration：「第一次開啟」＝App 表沒有該主檔的列（`OpenApp.cs:94-111` 的 `master is null` 分支）；主檔被刪除後再開會再建，視為新的第一次。
- **P-04** `lockWhenReferenced` 的清單項跨 app 時以套件代號存、執行時經 App 綁定解析；夥伴沒開就略過該項。理由：主檔套件不能 requires 一般應用程式，安裝時拿不到對方欄位 Id。內建套件之間在 `AppCatalogChecks` 對帳，打錯字會在啟動時被擋。
- **P-05** 查表的 `eq` 來源空白（例：沒選品項的列）＝「沒有查表條件」：候選不限制（只套 `activeField`）、取值回 `baseline.value`（換算率 1），對應設計 §5.3 最後一點。
- **P-06** `scaleFrom` 的語意：值欄位超過擋下；公式與彙總依來源位數取位（設計 C-02 原文）；公式欄位另可宣告 `reject: true` 改成超過就擋、不取位，給「庫存單位數量」用（T-G3 第 3 步、D-04 要 400，取位會把 7.2 瓶變 7 瓶而不報錯）。`reject` 是 `scaleFrom` 的子鍵，設計沒寫，列為設計疑點。
- **P-07** `ScaleExceeded` 的擴充用新的文字鍵 `ScaleExceededFrom`：一則訊息鍵無法「有第二參數才加括號」，錯誤類別仍是 `ScaleExceeded`。
- **P-08** 用過的查表列刪除回新鍵 `LookupRowInUse`（409）：`FieldLockedByReference` 的「不能改「欄位」」不適合刪除情境。
- **P-09** 即時預覽走伺服器的列預覽 API（Task 10），前端不另寫查表、換算、位數邏輯（單一來源、前端沒有公式引擎）。
- **P-10** 「換算單位不能是庫存單位」不用明細規則（規則引擎讀不到表頭值；改表頭時沒送出的明細列也不會重驗，審查必修 9 的反例），改在表頭 `stockUnit` 宣告 `$self` 查表的 `except` 候選：候選＝啟用中的單位扣掉本品項換算明細的單位；表頭改庫存單位、或明細新增改刪時都以存檔後的完整明細集合判斷，錯誤掛在 `stockUnit`。`except` 是 C-01 `lookup` 的新子鍵，列為設計疑點。
- **P-11** 工令 `unit` 改成參照單位、唯讀，由品項庫存單位帶入（設計沒寫；品項 `unit` 文字欄位刪除後，原本的 `fill` 來源不存在）。
- **P-12** `orderUnitRatio`、`orderUnitCompleted` 放工令模組欄位，不放整合欄位（整合欄位不收公式）；只開生產時兩欄為空、不列表。
- **P-13** `$self` 查表（品項的預設銷售、採購單位）的候選：存檔時伺服器以這次存檔後的明細列判斷；挑選器由前端依表單上的明細列算出 Id 集合帶給 `light` API（伺服器只再套啟用條件，存檔照驗）。
- **P-14** 庫存單據（進貨、出貨、盤點）的單價不加 `perUnitOf`（照設計 §5.5、§13.2 只列銷售、採購）。
- **P-15** `scaleFrom.via` 一律寫成陣列（1～2 項）；設計 §5.4 的例子 `via: "unit"` 是字串、兩層寫成 `item/item.stockUnit → unit.decimals`，計畫統一成 `via: ["item", "item/item.stockUnit"]`＋`field`，可機器驗證。
- **P-18** `ReferenceLockStage` 放 Order 9（事件之後）：事件效果經 `EffectWriter` 直接呼叫 handler、不進 MediatR 階段，放 Order 7 會漏掉事件 `set` 與鏡像沖銷改到鎖定欄位的情況（審查必修 2）。
- **P-19** 內建積木包的 task 依「轉換兩端、選項與引用方」切：訂單與出貨明細同一個 task（12）、採購與進貨明細同一個（13）、異動類型與生產完工入庫同一個（14），每個 task 結束目錄都能載入（審查必修 7）。
- **P-20** `seedRecords` 寫完直接呼叫 `CheckStage.RunAsync`：開啟主檔不是記錄寫入請求，`RecordEffectsBehavior` 不會跑檢查（審查必修 1）。
- **P-17** 報表依來源分組延後到 s2g5（顧問建議，使用者 2026-12-04 確認），見 Task 9。
- **P-16** 品項 `unit` 文字欄位在 Task 11 暫留、Task 15 才刪：中間的 Task 12～14 才能各自全綠（目錄載入時會驗所有 `fill` 來源存在）。

## 平行與共用檔

- 依賴順序：1 → 2 → 3 → 4 → 5 → 6 → 7 → 10；8、9 只依賴 1（可在 3～7 進行時平行）；11 → 12 → 13 → 14 → 15（全部依賴 1～9）；16 依賴 3、5、8、10、12；17 依賴 9、14；18 依賴 15；19、20 依賴 16～18；21 最後。
- **可平行群組**：
  - 群組 A：Task 8（`LinePickStep`、`FieldRules.cs`、V13、V15、`IntegrationReconciler`）與 Task 9（`EventService/`、`RecordQuery`、`DynamicQueryBuilder`、`GetRecordHandler`）可以和 Task 3～7 平行（另開 worktree）。共用檔：`AppPackageValidator.V19.cs`、`AppJson.cs`、`app.schema.json`、`AppTestPackagesLookup.cs`、`FieldConfig.cs`（Task 8 不動 `FieldConfig`）、`MessageText.cs`、`ui.json`，以及 Task 3 與 Task 9 都改 `RecordResponses.cs`、`GetRecordHandler.cs`（各加一個 init 屬性）——合併時注意，各自只追加；`AppTestPackagesLookup.cs` 的 `log` 分錄宣告與取消沖銷事件由 Task 5 與 Task 9 中先做的那個加，後做的沿用、不重複宣告。
  - 群組 B：Task 17（前端來源連結）可以和 Task 18（後端種子）平行。
  - Task 16 與 17 都改 `types.ts`、`ui.json`、`DetailPage.vue` 附近，同一個 worktree 依序做。
- **不可平行**：Task 3～7 都改三條寫入路徑（`RecordCreator.cs`、`UpdateRecordHandler.cs`、`DetailWriter.cs`）與 `FieldRules.Lock.cs`、`TemplateInstantiator.cs`／`TemplateExporter.cs`，依序做；動 `backend/apps/*.app.json` 的 Task 11～15 依序做；本段沒有 migration。

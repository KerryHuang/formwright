# pb1 轉換核心 Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** 轉換加上取消類狀態釋放已轉量、每次寫入重驗數量上限、`lineTrace` 明細追溯、明細條件過濾、整合宣告轉換，並讓內建積木包改用。

**Architecture:** 狀態機狀態多一個 `Cancelled` 旗標；`ConversionLedger` 依目標狀態機排除取消類；新的寫入後階段 `ConversionQuantityStage`（Order 9）讀寫入日誌重驗受影響的來源列；參照關係多一個 `LineTrace`；`ConversionLines` 多一個 `Where`；整合宣告 `conversions[]` 由 `IntegrationReconciler` 建立並登記，執行時另驗整合推導狀態。全部存在既有 JSON 欄位，不加 migration。

**Tech Stack:** .NET 8、EF Core（SQLite／PostgreSQL）、MediatR、xUnit；Vue 3＋Quasar、vitest。

**Spec:** `docs/superpowers/specs/2026-11-29-pb1-conversion-core-design.md`（以下「設計」；決定編號 D-xx、TD-xx、驗收 PB1-xx 都指這份）

## Global Constraints

- 套件格式版本升到 **13**（`AppPackageData.CurrentFormatVersion = 13`）；新鍵 `workflows[].states[].cancelled`、參照 `config.relation: "lineTrace"`、`conversions[].lines.where`、`integrations[].conversions[]`、整合欄位 `config.relation` 只在格式 ≥ 13 接受，舊格式檔案帶新鍵整份 400。
- 不加 migration（設計「留給 builder」末行）。
- 新訊息走 `IMessageCatalog`，四語（zh-TW、en-US、th、vi）；繁中原文照設計逐字：
  - 「取消類狀態必須同時是唯讀狀態」「起始狀態不能是取消類狀態」（D-04）
  - 「這個狀態已有記錄，不能變更取消類設定；請先把記錄移出這個狀態」（D-05）
  - 「數量不能小於已轉出的 {n}」（D-02）
  - 「超過來源明細的數量：{來源標題} 第 {列次} 列共 {來源數量}，轉出合計會是 {寫入後已轉量}」「超過來源明細的數量（你無權檢視該單據）」（D-08）
  - 「這一列不符合轉換條件」（D-10）
  - 既有「這張單據已經轉換過了」「轉換定義不存在或已停用」「轉換定義已失效，請聯絡管理者檢查設定」沿用。
- 後端照 `.claude/rules/backend.md`：PostgreSQL 相容（列舉結果先 `ToListAsync`、raw SQL 走 `ISqlDialect`）、交易內不自開交易、權限 fail closed；動 repository／並行的測試加 `[Trait("Category", "Postgres")]`。
- 前端照 `.claude/rules/frontend.md`：四語 `shared/i18n/<code>/ui.json` 鍵集合一致、單行 JSON；不寫 `moduleKey === '...'`。
- 改 `backend/apps/*.app.json` 要升 `manifest.version` 與 `formatVersion: 13`；改套件或種子前 grep 既有斷言（`AppCatalogChecks`、`SeedDataTests`、情境測試）。
- 測試只跑窄範圍：`dotnet test <專案> --filter "FullyQualifiedName~<類名>"`；前端 `bunx vitest run <路徑> --maxWorkers=2`、`bun run typecheck`。WebAPI 全套、gate 只由主控跑。
- git：逐檔 `git add`，不用 `-A`／`.`、不 `--no-verify`；commit 訊息 Conventional Commits（繁中描述），結尾附主控給的 attribution 兩行。
- 平行的別班：`../formwright-pb2-early`（#160）改了 `ConvertRecordHandler.cs`、`ConversionModels.cs`，推上 main 後本分支要 rebase；本計畫改這兩檔時只動必要行，方便合。

## Review Focus

1. 同一請求內同時有多筆目標明細指到同一來源列（轉換一次帶兩列、或一張進貨單兩列都來自採購第 1 列）：已轉量要合併計算，加總剛好等於來源數量時放行。→ Task 3 `QuantityStage_SameSourceTwoRowsInOneRequest_SumsBeforeChecking`
2. 轉換本身（`ConvertRecordHandler`）轉到剩餘量剛好 0 時，新階段不得再擋一次（雙重扣量）。→ Task 3 `QuantityStage_ConvertExactlyRemaining_Passes`
3. 目標明細數量清空（null）或來源整列刪除：當成 0 或不在 D-06 範圍，不得報超量。→ Task 3 `QuantityStage_TargetQtyCleared_Passes`、`QuantityStage_SourceLineDeleted_NotChecked`
4. 使用者直接在 API 送 `lineTrace` 欄位值（新增或修改目標明細）：照唯讀規則丟掉，不能拿它把別張單的量掛到自己身上。→ Task 4 `LineTrace_UserSuppliedValue_Ignored`
5. 夥伴剛關閉、調和還沒跑、`Conversion.Active` 仍是 true：轉換必須已經不能用（TD-02 陷阱）。→ Task 6 `IntegrationConversion_PartnerClosedBeforeReconcile_NotFound`

---

### Task 1: 取消類狀態（D-04、D-05、TD-01 的狀態部分）

**Files:**
- Modify: `backend/src/DynamicModules.Domain/Entities/Dynamic/Workflow.cs`（`WorkflowState` 加 `bool Cancelled = false`；`Workflow.IsCancelledState(long? optionId)`、`IsCancelled(IReadOnlyDictionary<string, JsonElement?> values)`）
- Modify: `backend/src/DynamicModules.Application/Dynamic/WorkflowService/WorkflowSaveValidator.cs`（D-04 結構檢查、D-05 已有記錄不能改）＋ `WorkflowMessages.cs`（新訊息）
- Modify: 狀態機存檔的 request／輸入模型（`WorkflowInput` 的狀態列加 `Cancelled`）與讀取回應（回傳 `cancelled`）
- Modify: `backend/src/DynamicModules.Application/Dynamic/AppService/Data/AppPackageData.cs`（`CurrentFormatVersion = 13`；`AppWorkflowState` 加 `bool? Cancelled = null`）
- Modify: `AppPackageValidator*.cs`（新增 `AppPackageValidator.V13.cs`：格式 < 13 帶 `cancelled` 整份拒絕；D-04 兩條規則）、`AppFlowInstaller`（安裝時帶進 `WorkflowState.Cancelled`）
- Modify: `backend/src/DynamicModules.Application/Dynamic/AppService/Upgrade/UpgradeItems.cs`（狀態項目比 `cancelled`）、`Upgrade/UpgradeFlowGuards.cs`（D-05：狀態已有記錄且 `cancelled` 改變 → 歸「會影響既有資料」、不能勾，比照 `unlocksRecords`）
- Modify（`Cancelled` 有預設值，漏改的建構點會靜默丟值，逐一帶上）：`AppService/AppExporter.cs:564` 附近（匯出狀態）、`Upgrade/AppFlowUpgrader.cs:259-262` 附近（新增狀態與逐屬性套用）、`Upgrade/UpgradeFlowGuards.cs:193、213` 附近（候選狀態機）、`AppPackageValidator.V8.cs:296` 附近；實作者再 `grep -rn "new WorkflowState(\|new AppWorkflowState(" backend/src` 確認沒有其他建構點。
- Modify（D-05 若用新的升級原因碼）：`Upgrade/UpgradeClassifier` 加原因碼常數、四語 `shared/i18n/<code>/ui.json` 的 `apps.upgrade.reason.*` 加文字（繁中：「這個狀態已有記錄，不能變更取消類設定」）。
- Modify: `backend/apps/app.schema.json`（`states[].cancelled`；`formatVersion` 的 enum 加 13）
- Test: `backend/tests/DynamicModules.DomainTests/…/WorkflowCancelledTests.cs`、`backend/tests/DynamicModules.WebAPITests/Dynamic/WorkflowCancelledApiTests.cs`、`backend/tests/DynamicModules.WebAPITests/Dynamic/AppFormat13Tests.cs`

**Interfaces:**
- Produces: `WorkflowState(long OptionId, bool ReadOnly = false, bool Editable = false, bool Cancelled = false)`；`Workflow.IsCancelledState(long? optionId) : bool`；`Workflow.IsCancelled(values) : bool`；API 狀態機 JSON 的狀態物件多 `cancelled: boolean`；`AppWorkflowState.Cancelled : bool?`；`AppPackageData.CurrentFormatVersion == 13`；`AppPackageValidator.V13.cs` 作為後續 task 加格式 13 規則的落點。

- [ ] **Step 1: 寫失敗測試**
  - Domain：`IsCancelledState_ReturnsTrueOnlyForFlaggedState`；null／不在狀態列回 false。
  - WebAPI：`SaveWorkflow_CancelledWithoutReadOnly_Returns400`（訊息「取消類狀態必須同時是唯讀狀態」）；`SaveWorkflow_InitialStateCancelled_Returns400`（「起始狀態不能是取消類狀態」）；`SaveWorkflow_ToggleCancelledWithRecords_Returns400`（PB1-18，訊息照 D-05）；`SaveWorkflow_ToggleCancelledNoRecords_Persists`（PB1-19，回 200 後重讀為 `cancelled: true`）；已刪除的記錄不算「已有記錄」。
  - 格式：`Format12_WithCancelled_Rejected`（PB1-17，400 整份拒絕）；`Format13_CancelledNotReadOnly_Rejected`（PB1-16，訊息含 D-04 句）；`Format13_CancelledReadOnly_Installs`；升級：`Upgrade_CancelledChangedWithRecords_IsDataAffectingAndUncheckable`、`Upgrade_CancelledChangedNoRecords_Applies`；匯出：`Export_Cancelled_RoundTrip`（匯出再匯入 `cancelled` 仍在）。
- [ ] **Step 2: 跑測試確認失敗**：`dotnet test backend/tests/DynamicModules.WebAPITests --filter "FullyQualifiedName~WorkflowCancelled|FullyQualifiedName~AppFormat13"`，預期 FAIL（屬性不存在／沒擋）。
- [ ] **Step 3: 實作**：設計器存檔與套件驗證共用同一個判斷函式（放在 `WorkflowSaveValidator` 或 Domain 靜態方法，套件驗證呼叫它），不寫兩份。D-05「已有記錄」用既有 repository 依狀態欄位值計數未刪除記錄（列舉前 `ToListAsync` 或資料庫端計數）。`UpgradeItems` 覆蓋率測試要過。
- [ ] **Step 4: 跑測試確認通過**：同 Step 2 指令＋`--filter "FullyQualifiedName~UpgradeItems|FullyQualifiedName~AppPackageValidator"`＋DomainTests 對應類；預期 PASS。
- [ ] **Step 5: Commit**：`feat(狀態機): 取消類狀態旗標與格式 13`

### Task 2: 已轉量排除取消類、表頭轉換可重轉（D-07、PB1-01、02、28 的轉換端）

**Files:**
- Modify: `backend/src/DynamicModules.Application/Dynamic/ConversionService/ConversionLedger.cs`
- Modify: `ConversionService/Commands/ConvertRecord/ConvertRecordHandler.cs`（只改表頭轉換的「已轉過」判斷那幾行）
- Modify: `ConversionService/Queries/GetRecordConversions/GetRecordConversions.cs`（剩餘量用新帳本；`:53` 表頭轉換的「這張單據已經轉換過了」判斷與 `:59` 已轉目標清單都改用 active 目標；剩餘量下限 0 不改，現況保留）
- Test: `backend/tests/DynamicModules.ApplicationTests/Dynamic/ConversionCancelledTests.cs`

**Interfaces:**
- Consumes: Task 1 `Workflow.IsCancelled(values)`。
- Produces（`ConversionLedger` 維持只注入 `IRecordRepository`，模組由呼叫端傳入）：
  - `ActiveTargetsOfAsync(Conversion conversion, Module targetModule, long sourceId, CancellationToken ct) : Task<IReadOnlyList<Record>>`（未刪除且不在 `targetModule.Workflow` 的取消類狀態；目標模組沒有狀態機時等於 `TargetsOfAsync`）。
  - `ConvertedAsync(Conversion conversion, Module targetModule, Module targetLineModule, long sourceId, CancellationToken ct)`：改為只算 active 目標（多一個 `targetModule` 參數，呼叫端一起改）。
  - `ConvertedForLinesAsync(Conversion conversion, Module targetModule, Module targetLineModule, IReadOnlyCollection<long> sourceLineIds, CancellationToken ct) : Task<Dictionary<long, decimal>>`（供 Task 3）。**與 `ConvertedAsync` 共用同一條路徑**（剩餘量單一來源）：整數追溯欄位走「來源列 → 它的來源表頭（明細的表頭參照）→ `ConvertedAsync` 的路徑 → 只取要的列」；Task 4 加 `lineTrace` 後兩個方法都改走參照索引。不另寫一條不經來源表頭的路徑。
  - `TargetsOfAsync` 保留給既有呼叫端（升級計數等）。

- [ ] **Step 1: 寫失敗測試**：`Converted_ExcludesCancelledTargets`（PB1-01：採購 10、進貨 10 取消後剩餘 10）；`Converted_DraftTargetStillCounts`（PB1-02：草稿 8 佔量、再轉 3 回「轉換數量超過剩餘量」）；`HeaderConversion_AllTargetsCancelled_CanReconvert`（PB1-28 步驟 2）；`RecordConversions_HeaderAllCancelled_Available`（記錄頁表頭轉換的 reason 不再是已轉換）；`ConvertedForLines_MatchesConvertedAsync`（同資料兩個方法結果一致）。測試用 ApplicationTests 既有轉換夾具（參考 `ConversionTests.cs`），目標模組狀態機要有取消類狀態。
- [ ] **Step 2: 跑測試確認失敗**：`dotnet test backend/tests/DynamicModules.ApplicationTests --filter "FullyQualifiedName~ConversionCancelled"`。
- [ ] **Step 3: 實作**：目標模組的狀態機從 `Module.Workflow` 取（已隨 `includeChildren` 載入）；沒有狀態機的目標模組一律不排除。
- [ ] **Step 4: 跑測試確認通過**：同指令＋`FullyQualifiedName~ConversionTests|FullyQualifiedName~ConversionHardening`，預期 PASS。
- [ ] **Step 5: Commit**：`feat(轉換): 取消類目標不計已轉量、表頭轉換取消後可重轉`

### Task 3: 轉換數量階段（D-02、D-06、D-07 的狀態轉回、D-08、TD-03、TD-04）

**Files:**
- Create: `backend/src/DynamicModules.Application/Dynamic/ConversionService/ConversionQuantityStage.cs`（`IWriteStage`，`Order => 9`：事件 8 之後、檢查 10 之前）
- Create: `ConversionService/ConversionMessages.cs`（D-02、D-08 訊息；經 `IMessageCatalog`）＋ `Common/Localization` 的 `MessageText` 四語表
- Modify: `backend/src/DynamicModules.Application/DependencyInjection.cs`（寫入階段那段註冊）
- Modify（視 TD-04 調查結果）：`backend/src/DynamicModules.Persistence.Postgres/…`
- Test: `backend/tests/DynamicModules.WebAPITests/Dynamic/ConversionQuantityStageTests.cs`（`[Trait("Category", "Postgres")]`）、PG 併發 `ConversionQuantityConcurrencyTests.cs`（`[PostgresFact]`，`WithoutWriteSerialization` 視調查結果）

**Interfaces:**
- Consumes: Task 2 `ConversionLedger.ConvertedForLinesAsync`、Task 1 `Workflow.IsCancelled`。
- Produces: `ConversionQuantityStage : IWriteStage`；失敗回 `ServiceResult.Conflict(message)`（409）。

**演算法（設計 D-06，實作者不能自己定的部分）：**
1. `JournalView.Merge(journal.Entries)`；列出**所有**轉換（含停用、整合暫停的，`IConversionRepository.ListAsync`，同請求只查一次），明細轉換與表頭轉換都算。本次寫入沒碰到任何轉換的目標表頭、目標明細、來源明細模組 → 立刻回 null。
2. 收集受影響來源列 Id：目標明細項目的寫入前與寫入後追溯值（新增、刪除、還原、改量、改追溯值）；目標表頭項目若取消類狀態有變化、或刪除／還原 → 展開它的所有明細（讀資料庫目前的明細）；來源明細項目且數量欄位變小。
3. **貢獻**：一列目標明細對來源列 L 的貢獻 ＝「列未刪除、追溯值＝L」且「它的表頭未刪除、不在取消類」（整數追溯另要求「表頭的來源追溯欄位等於 L 的來源表頭」，和 `ConvertedForLinesAsync` 同條件）時的數量（null 當 0）。寫入前貢獻用列的寫入前值＋表頭的寫入前值；寫入後貢獻用兩者的寫入後值。列或表頭不在日誌裡時，寫入前＝寫入後＝資料庫目前值。日誌列與表頭展開的列依列 Id 去重。
   - `after` ＝ `ConvertedForLinesAsync`（先 `uow.CommitAsync` 讓查詢看得到本次寫入，比照 `CheckStage`）。
   - `before` ＝ `after` − Σ(受影響目標列的寫入後貢獻) ＋ Σ(同一批列的寫入前貢獻)。只用日誌與上述展開，不另查歷史。
   - 來源數量 `qtyBefore`／`qtyAfter`：來源列在日誌裡取寫入前後值，否則兩者＝目前值；null 當 0。
   - 反例自檢（PB1-29）：來源 10，A（已取消）10、B 10；A 轉回草稿 → A 列寫入前貢獻 0（表頭取消）、寫入後 10；after＝20、before＝10，`after > before` 成立 → 擋。
4. 擋下條件：`after > qtyAfter` 且（`after > before` 或 `qtyAfter < qtyBefore`）。來源列被刪除（`AfterDeleted`）不檢查。來源數量清空（null）當 0，照 D-02 擋。
5. 訊息（數字一律 invariant 格式、去掉尾零，例 `10`、`2.5`）：本請求讓來源數量變小而觸發 → D-02「數量不能小於已轉出的 {after}」；否則 D-08。D-08「看得到」＝ `RecordReadGate.ReadAsync` 讀得到來源表頭（Read＋資料範圍）**且** `AuthorizeDetailAsync(來源表頭模組, 來源明細模組, Read)` 通過 **且** 看得到來源數量欄位；三者都成立才帶來源標題、列次（明細模組依表頭編號的自動編號欄位值，沒有時列 Id）、`qtyAfter`、`after`，否則無權版本（主控裁決 fail closed：數量欄位隱藏時不能從訊息洩漏數量，寫回設計 D-08）。
6. 表頭轉換（D-07）：表頭轉換的目標表頭從取消類轉回非取消、或還原，且同一來源已有另一張非取消、未刪除目標 → 409「這張單據已經轉換過了」。
7. 註冊：`Order => 9`，在 `DependencyInjection.cs` 寫入階段那段註冊在既有 Order 9 後盾階段之後。它只讀不寫、不依賴同層其他階段的結果，同值順序不影響結果；在 commit 說明寫明。
- TD-04：先讀 `Persistence.Postgres` 的寫入序列化（CONTRIBUTING：寫入在程序內排隊、再取全庫 advisory lock）。若全庫鎖已序列化所有寫入交易，只寫併發測試證明不超轉、不加鎖，並在交付說明寫明；不夠才對受影響來源表頭做 `RowVersion` 條件更新。

- [ ] **Step 1: 寫失敗測試**（WebAPI，用 Demo 等價的自建採購／進貨模組或 inventory 套件；有狀態機與取消類）：
  - `QuantityStage_TargetIncreaseOverSource_409WithSourceDetail`（PB1-03：訊息完全等於「超過來源明細的數量：PO-0103 第 1 列共 10，轉出合計會是 11」，重讀數量仍 8）
  - `QuantityStage_TargetIncreaseWithinSource_Passes`（PB1-04：改 10 成功，剩餘 0）
  - `QuantityStage_ReaderCannotSeeSource_409WithoutDetail`（PB1-05：訊息等於無權版本，不含「PO-0103」「10」）
  - `QuantityStage_ReaderCannotSeeSourceQty_409WithoutDetail`（能讀來源表頭但數量欄位被欄位權限隱藏 → 無權版本）
  - `QuantityStage_SourceQtyCleared_409`（來源數量改成 null、已轉 8 → 「數量不能小於已轉出的 8」）
  - `QuantityStage_DecimalQty_MessageTrimsZeros`（來源 2.5、轉出合計 3 → 訊息「共 2.5，轉出合計會是 3」）
  - `QuantityStage_SourceDecreaseBelowConverted_409`（PB1-06：「數量不能小於已轉出的 8」，重讀仍 10）
  - `QuantityStage_SourceDecreaseToConverted_Passes`（PB1-07）
  - `QuantityStage_SourceDecreaseWithCancelledTarget_Passes`（PB1-08）
  - `QuantityStage_TargetLeavesCancelled_409`（PB1-29：A 轉回草稿 409，A 仍是取消類）
  - `HeaderConversion_RevertCancelledWhenAnotherActive_409`（PB1-28 步驟 3）
  - `QuantityStage_PreExistingOverage_UntouchedNotBlocked`（已知限制 6：舊超量資料改別的欄位照存）
  - Review Focus 1–3 的四個測試（名稱見上）
  - `QuantityStage_NoConversionModulesTouched_SingleQuery`（風險緩解：寫無關模組時直接結束；以結果正確＋不呼叫帳本驗證即可）
  - PG：`ConcurrentTargetEdits_SameSourceLine_NoOverConvert`
- [ ] **Step 2: 跑測試確認失敗**：`dotnet test backend/tests/DynamicModules.WebAPITests --filter "FullyQualifiedName~ConversionQuantity"`。
- [ ] **Step 3: 實作** `ConversionQuantityStage`（照上面演算法）、訊息、DI 註冊。
- [ ] **Step 4: 跑測試確認通過**：同指令；再跑 `FullyQualifiedName~ConversionApiTests|FullyQualifiedName~ConversionFixedValue` 確認既有轉換沒壞；PG：`FORMWRIGHT_TEST_DB=postgres dotnet test backend/tests/DynamicModules.WebAPITests --filter "FullyQualifiedName~ConversionQuantity"`。
- [ ] **Step 5: Commit**：`feat(轉換): 寫入時重驗轉換數量上限`

### Task 4: `lineTrace` 明細追溯（D-16 的關係值、D-17、TD-05）

**Files:**
- Modify: `backend/src/DynamicModules.Domain/Entities/Dynamic/ReferenceRelation.cs`（`LineTrace`，JSON `lineTrace`）
- Modify: `backend/src/DynamicModules.Application/Dynamic/FieldService/Data/FieldRules.cs`（只有 `lineTrace` 可指向明細模組、必須唯讀；設計器新增或改目標 → 400）
- Modify: `ConversionService/ConversionValidator.cs`（明細追溯欄位：唯讀整數，或指向來源明細模組的 `lineTrace`）
- Modify: `ConversionService/ConversionLedger.cs`（`lineTrace` 走參照索引 `ListByRefAsync` 查目標明細，`ConvertedAsync` 與 `ConvertedForLinesAsync` 同時改走它；整數維持原路徑）
- Modify: `backend/src/DynamicModules.Application/Dynamic/References/ReferenceValidator.cs:96-132`（`ValidKeysAsync`：`lineTrace` 指向明細模組，不能直接對明細模組 `AuthorizeAsync`；`lineTrace` 只接受系統鍵寫入（轉換），合法鍵判斷改成「該列存在、屬於目標明細模組、表頭未刪除」，權限由轉換 handler 已驗的來源 Read 負責）
- Modify: `backend/src/DynamicModules.Application/Dynamic/References/ReferenceResolver.cs`（顯示「來源表頭標題 #列次 · 列標題」；隱藏判斷：讀者對來源表頭 `RecordReadGate` 讀不到（Read 或資料範圍）、或 `AuthorizeDetailAsync(來源表頭模組, 明細模組, Read)` 不過 → 照既有參照隱藏規則）
- Modify: 套件驗證（`AppPackageValidator.V13.cs`：`config.relation: "lineTrace"` 只在格式 ≥ 13、只限參照欄位、目標是明細模組、必須唯讀）、安裝器帶入關係
- Modify: `backend/apps/app.schema.json`
- Test: `backend/tests/DynamicModules.WebAPITests/Dynamic/LineTraceTests.cs`

**Interfaces:**
- Produces: `ReferenceRelation.LineTrace`；參照欄位 config `relation: "lineTrace"`；記錄回應中 `lineTrace` 欄位的顯示文字格式 `"{表頭標題} #{列次} · {列標題}"`（前端 Task 8 直接顯示，不另組）。

- [ ] **Step 1: 寫失敗測試**：`LineTrace_DisplayShowsHeaderSeqAndTitle`（PB1-12：「PO-0107 #1 · 六角螺絲」，且欄位唯讀）；`LineTrace_ReaderWithoutSourceRead_Hidden`（PB1-13：回應不含「PO-0107」「六角螺絲」）；`LineTrace_UserSuppliedValue_Ignored`（Review Focus 4）；`Designer_AddLineTraceField_Rejected`；`Designer_ChangeFieldToLineTrace_Rejected`；`Designer_ChangeLineTraceTarget_Rejected`；`Convert_WritesLineTrace_Succeeds`（轉換寫入 `lineTrace` 不被 `ReferenceValidator` 400）；`Reference_ToDetailModuleWithoutLineTrace_StillRejected`；`Format12_WithLineTrace_Rejected`；`Format13_LineTraceNotReadOnly_Rejected`；`Conversion_LineTraceSourceLineField_Valid`；`Ledger_LineTracePath_EqualsIntegerPath`。
- [ ] **Step 2: 跑測試確認失敗**：`dotnet test backend/tests/DynamicModules.WebAPITests --filter "FullyQualifiedName~LineTrace"`。
- [ ] **Step 3: 實作**：關係值 `lineTrace` 只在 `FieldRules` 放行「參照目標是明細模組」，其他規則照一般參照；唯讀欄位的使用者值照既有唯讀規則丟掉（不新增一套）。列次：明細模組上以表頭為範圍的自動編號欄位（`seq`），用既有欄位型別判斷，不寫死欄位代碼；同一請求解析多列時，來源表頭一次批次讀。
- [ ] **Step 4: 跑測試確認通過**：同指令＋`FullyQualifiedName~ReferenceResolver|FullyQualifiedName~FieldRules|FullyQualifiedName~ConversionCancelled|FullyQualifiedName~ConversionQuantity`。
- [ ] **Step 5: Commit**：`feat(參照): lineTrace 明細追溯關係`

### Task 5: 明細條件 `lines.where`（D-09～D-13、TD-06 的刪除部分；後端）

**Files:**
- Modify: `backend/src/DynamicModules.Domain/Entities/Dynamic/Conversion.cs`（`ConversionLines` 加 `ConversionLineWhere? Where = null`；新 record `ConversionLineWhere(long? ViaFieldId, long FieldId, List<long> OptionIds)`）
- Create: `ConversionService/ConversionLineFilter.cs`（判斷單列是否符合；系統讀取 `via` 目標，同 `refGuard`）
- Modify: `ConversionValidator.cs`（D-09 規則；執行前重驗）、`GetRecordConversions.cs`（不符合的列不列、不計未轉量）、`GetConversionInputs.cs`（回傳條件可選的欄位與選項，供設計器）、`ConvertRecordHandler.cs`（`BuildLinesAsync` 內不符合 → `lines[i].sourceLineId`「這一列不符合轉換條件」400）
- Modify: `ConversionService/Commands/SaveConversion/*`（設計器存取 `where`，可清除）、`ConversionService/Data/ConversionModels.cs`（API 模型）
- Modify: `AppPackageData.cs`（`AppConversionLines` 加 `AppConversionWhere? Where`，`record AppConversionWhere(string? Via, string Field, List<string> In)`）、`AppPackageValidator.V13.cs`、`AppFlowInstaller.ConversionInputOf`、`AppExporter.cs`、`Upgrade/UpgradeItems.cs`（轉換項目比 `where`）
- Modify: `backend/src/DynamicModules.Application/Dynamic/DeleteService/DeletePlanner.cs`（`where` 引用的欄位與選項列為阻擋）
- Modify: `backend/apps/app.schema.json`
- Test: `backend/tests/DynamicModules.DomainTests/…`（無；判斷在 Application）→ `backend/tests/DynamicModules.ApplicationTests/Dynamic/ConversionLineFilterTests.cs`、`backend/tests/DynamicModules.WebAPITests/Dynamic/ConversionWhereTests.cs`

**Interfaces:**
- Consumes: pb0 的 `item/item.itemType`（選項 `goods`、`service`）。
- Produces: `ConversionLineWhere(long? ViaFieldId, long FieldId, List<long> OptionIds)`；轉換 API JSON `lines.where: { viaFieldId?: number, fieldId: number, optionIds: number[] } | null`（設計器讀寫）；`GetConversionInputs` 對每個明細轉換多回傳 `whereOptions: [{ viaFieldId: number | null, label: string, fields: [{ fieldId: number, label: string, options: [{ optionId: number, label: string }] }] }]`（第一項 `viaFieldId: null` 是「明細本身」的下拉欄位；其餘每個來源明細啟用中的參照欄位一項，`fields` 是它指向模組的啟用中下拉欄位；只列啟用中的選項）。

- [ ] **Step 1: 寫失敗測試**：Filter 單元：`Where_ViaEmpty_NotMatch`、`Where_ViaDeleted_NotMatch`、`Where_FieldNoValue_NotMatch`、`Where_OptionNotIn_NotMatch`、`Where_OptionIn_Match`、`Where_NoVia_UsesLineField`；WebAPI：`RecordConversions_ServiceLineHidden`（PB1-09：只有 A-100 剩餘 5）；`Convert_ServiceLineDirect_400`（PB1-10：`lines[0].sourceLineId` 訊息照 D-10，進貨單筆數不變）；`RecordConversions_ItemCleared_LineHidden`（PB1-11）；`Where_ReaderWithoutItemRead_StillFilters`（D-11）；`Where_LineConvertedThenTypeChanged_StillCounts`（D-13）；`SaveConversion_WhereBothOptions_ShowsBoth`（PB1-20 後端：存兩個選項後兩列都列）；`SaveConversion_ClearWhere`；`Where_InvalidOption_DefinitionInvalid`；`Format12_WithWhere_Rejected`；`Delete_FieldUsedByWhere_Blocked`；`Upgrade_WhereChanged_Detected`。
- [ ] **Step 2: 跑測試確認失敗**：`--filter "FullyQualifiedName~ConversionLineFilter"`（Application）與 `"FullyQualifiedName~ConversionWhere"`（WebAPI）。
- [ ] **Step 3: 實作**：`ConversionLineFilter.MatchesAsync(ConversionLineWhere where, Module sourceLineModule, IReadOnlyDictionary<string, JsonElement?> lineValues, CancellationToken ct) : Task<bool>`；有 `via` 時用系統讀取（`IRecordRepository.GetAsync`，不經 guard，同 `refGuard`）取指向記錄，已刪除、空白、無值、不在選項都回 false。同一請求多列指向同一品項時快取。套件端 `via`、`field` 用符號（`po-line.item`、`item/item.itemType`）經安裝器解析成 Id，選項代號解析成選項 Id；解析不到 → 套件驗證 400。
- [ ] **Step 4: 跑測試確認通過**：同指令＋`FullyQualifiedName~ConversionTests|FullyQualifiedName~ConversionApiTests|FullyQualifiedName~DeletePlanner|FullyQualifiedName~UpgradeItems`。
- [ ] **Step 5: Commit**：`feat(轉換): 明細依條件過濾`

### Task 6: 整合轉換（D-03、D-14、D-15、D-16、TD-02、TD-06 的匯出與升級）

**Files:**
- Modify: `AppPackageData.cs`（`AppIntegrationDecl` 加 `List<AppConversion>? Conversions`）
- Modify: `AppPackageValidator.V5.cs`（`IntegrationConfigKeys` 加 `relation`，整合欄位只收 `lineTrace`、目標是夥伴明細模組）、`AppPackageValidator.V13.cs`（D-15 全部符號規則、代碼與套件內及所有整合轉換一起比重複；格式 < 13 帶 `conversions` 拒絕）
- Modify: `Integrations/IntegrationModels.cs`（`IntegrationItems.Conversions : List<string>`、`IntegrationSuspendedItems.Conversions`）
- Modify: `Integrations/IntegrationReconciler.cs`（建立、登記、暫停時記下原本啟用的再停用、恢復只還原那些、定義被改 → `itemConflict`／`Blocked`）
- Create: `ConversionService/IntegrationConversionGate.cs`（TD-02：給轉換 key 判斷是否登記在某整合、該整合目前推導為 `Active`；比照 `IntegrationGuardStage` 的推導，不信任儲存狀態）
- Modify: `ConvertRecordHandler.cs`、`GetRecordConversions.cs`、`GetConversionInputs.cs`（套用 gate；不是 Active 當不存在 → 404「轉換定義不存在或已停用」）
- Modify: `AppExporter.cs`（整合轉換不進一般 `conversions[]`，以整合宣告匯出）、`Upgrade/UpgradeItems.cs`（整合項目比 `conversions`）、`UpgradeInstalledAsync`、`ConflictAsync`、`CheckIntegrityAsync`（加轉換項）
- Modify: `backend/apps/app.schema.json`
- Test: `backend/tests/DynamicModules.WebAPITests/Dynamic/AppTestPackagesConversion.cs`（測試專用 `test-owner`、`test-partner`，照 `AppTestPackagesTemplate.cs` 慣例）、`IntegrationConversionTests.cs`

**Interfaces:**
- Consumes: Task 4 `lineTrace`、Task 3 數量階段（PB1-24）、Task 1 取消類（`void`）。
- Produces: `IntegrationItems.Conversions`；`IntegrationConversionGate.IsUsableAsync(Conversion conversion, CancellationToken ct) : Task<bool>`。

- [ ] **Step 1: 寫失敗測試**：`IntegrationConversion_PartnerOpen_Converts`（PB1-21：可用轉換有 `t-p-to-doc`、剩餘 6；轉 4 後表頭與明細追溯正確、剩餘 2）；`IntegrationConversion_PartnerClosed_HiddenAndTraceKept`（PB1-22：整合 `Suspended`、追溯值仍在、轉換 404）；`IntegrationConversion_PartnerReopened_Resumes`（PB1-23：`Active`、已轉 4 剩餘 2）；`IntegrationConversion_SuspendedTargetEditStillChecked`（PB1-24：409 以「超過來源明細的數量」開頭）；`IntegrationConversion_NoSourceRead_404`（PB1-25：`t-doc` 筆數不變）；`IntegrationConversion_TargetIsPartner_Rejected`（PB1-26：錯誤鍵指向 `integrations[0].conversions[…].target`）；`IntegrationConversion_SourceFieldNotIntegrationField_Rejected`（PB1-27：錯誤鍵指向 `header.sourceField`）；`IntegrationConversion_CustomerDisabled_NotReenabledOnResume`；`IntegrationConversion_DesignerEdited_Blocked`；`IntegrationConversion_DuplicateCode_Rejected`；`IntegrationConversion_Export_InIntegrationOnly`；`IntegrationConversion_SourceStatesNotPartnerOption_Rejected`；`IntegrationConversion_CopyFromNotPartnerField_Rejected`；`IntegrationField_RelationDetail_Rejected`（D-16 只收 `lineTrace`）；`Format12_IntegrationConversions_Rejected`；`Format12_IntegrationFieldRelation_Rejected`；Review Focus 5 `IntegrationConversion_PartnerClosedBeforeReconcile_NotFound`。
- [ ] **Step 2: 跑測試確認失敗**：`--filter "FullyQualifiedName~IntegrationConversion|FullyQualifiedName~IntegrationField_Relation"`。
- [ ] **Step 3: 實作**（三件事寫死在這裡，其餘比照事件與檢查的既有寫法）：
  - 符號解析：整合轉換的夥伴符號（`<夥伴 id>/<模組>`、`<夥伴 id>/<模組>.<欄位>`）經既有 `AppFlowInstaller.ConversionInputOf(c, TemplateIdMap)` 的同一套解析（比照整合欄位、事件解析夥伴符號的地方），不另寫解析器。
  - 暫停（Suspended、Disabled 等非 Active）：把當下 `Active == true` 的整合轉換 key 記進 `IntegrationSuspendedItems.Conversions`，再全部 `Active = false`；恢復為 Active 時只把 `SuspendedActive.Conversions` 裡的打開，客戶自己停用的不動。
  - 衝突：調和時整合轉換的存檔定義和宣告不同 → `itemConflict`、整合 `Blocked`（同事件的比對點）。
  - TD-02 gate：轉換 key 在任何整合的 `ItemsJson.Conversions` 裡 → 用 `IntegrationGuardStage` 同一個推導函式算該整合現在的目標狀態，不是 Active 就回 false；不在任何整合裡 → true。同請求快取。
- [ ] **Step 4: 跑測試確認通過**：同指令＋`FullyQualifiedName~AppUpgradeIntegration|FullyQualifiedName~MesInventoryIntegration|FullyQualifiedName~AppsApiTests|FullyQualifiedName~AppFormat6`。
- [ ] **Step 5: Commit**：`feat(整合): 整合宣告轉換`

### Task 7: 內建積木包與 Demo 種子（D-18、D-19）

**Files:**
- Modify: `backend/apps/crm-sales.app.json`（訂單 `cancelled` 標取消類；`order-line.fromLine` 改 `lineTrace` 指向 `quote-line`、`showInList`、標籤「來源明細」）、`backend/apps/inventory.app.json`（採購、進貨、出貨、調整單 `cancelled`；`receipt-line.sourceLine` 改 `lineTrace` 指向 `po-line`、`showInList`、「來源明細」；`inv-po-to-receipt` 加 `lines.where: { "via": "po-line.item", "field": "item/item.itemType", "in": ["goods"] }`）、`backend/apps/mes.app.json`（訂單 `cancel`、工令 `cancelled`、出貨單 `cancelled` 標取消類；`line.sourceLine` 不改）；設計案模組 `cancelled`（在哪個套件由實作者 grep 確認）。三個（含設計案所在）套件 `formatVersion: 13`、`manifest.version` 升一號。
- Modify: Demo 種子（`backend/src/DynamicModules.Application/Dynamic/DemoService/**` 或 `Persistence/Seed/**`，實作者 grep）
- Test: `AppCatalogChecksTests`、`SeedDataTests`、既有情境測試的斷言更新；新增 `backend/tests/DynamicModules.WebAPITests/Dynamic/Pb1DemoSeedTests.cs`

**Interfaces:**
- Consumes: Task 1、4、5 的格式鍵。
- Produces: Demo 資料可示範 PB1-01、03、06、09、12、14 的成功與失敗分支。Demo 種子單號由實作者定，寫進結果檔，供主控走查。

- 升級路徑：`fromLine`、`sourceLine` 由整數改參照，套件升級會判 `typeChanged` 不套用。沒有客戶、Demo 每次部署重建（`.claude/rules/app-packages.md`），接受；在 commit 說明與結果檔寫明，並 grep 內建套件舊版升新版的測試（`AppUpgrade*`、`AppBaseline*`）斷言，壞掉的照新行為更新、不加搬遷。

- [ ] **Step 1: grep 既有斷言**：`grep -rn "fromLine\|sourceLine\|inv-po-to-receipt\|cancelled" backend/tests` 與種子筆數斷言，列在結果檔。
- [ ] **Step 2: 寫失敗測試** `Pb1DemoSeedTests`：Demo 有一張已確認採購單含實物與服務各一列，`GetRecordConversions` 只列實物列；有一張已取消進貨單，其來源採購列剩餘量含被取消那份；有一張進貨草稿可改量示範超量被擋；進貨明細與訂單明細的「來源明細」顯示文字符合 `"{單號} #{列次} · {品名}"`。
- [ ] **Step 3: 改套件與種子**（種子日期用相對天數）。
- [ ] **Step 4: 跑測試確認通過**：`--filter "FullyQualifiedName~Pb1DemoSeed|FullyQualifiedName~AppCatalogChecks|FullyQualifiedName~SeedData"`（兩個專案各跑對應類）＋ inventory／crm／mes 情境測試類。
- [ ] **Step 5: Commit**：`feat(積木包): 取消類、來源明細與服務不轉進貨`

### Task 8: 前端（D-04 的設計器、D-12、D-17 顯示）

**Files:**
- Modify: `frontend/src/presentation/dynamic/workflow/WorkflowTab.vue`（狀態表加「取消類」欄：「唯讀」未勾時停用並顯示「取消類狀態必須同時是唯讀狀態」；起始狀態不能勾；存檔帶 `cancelled`）
- Modify: `frontend/src/presentation/dynamic/conversions/ConversionEditorDialog.vue`（「只轉符合條件的明細（選填）」段：選「明細本身」或來源明細的參照欄位 → 該模組的下拉欄位 → 勾選項；可清除）
- Modify: 明細表格的參照欄位顯示（`lineTrace` 唯讀、顯示後端給的文字；找現有參照欄位顯示元件）、`frontend/src/domain/dynamic/types.ts`（型別）、API 服務層
- Modify: `shared/i18n/{zh-TW,en-US,th,vi}/ui.json`
- Test: `WorkflowTab.vitest.spec.ts`、`ConversionEditorDialog.vitest.spec.ts` 新增案例

**Interfaces:**
- Consumes: Task 1 狀態 `cancelled`、Task 4 顯示文字、Task 5 `lines.where` 與 `GetConversionInputs` 形狀（讀 Task 5 commit 說明）。

- [ ] **Step 1: 寫失敗測試**：`WorkflowTab: 唯讀未勾時取消類停用並顯示原因`（PB1-15）；`ConversionEditorDialog: 依 whereOptions 列出明細本身與參照欄位`；`WorkflowTab: 存檔帶 cancelled`；`ConversionEditorDialog: 選參照欄位與選項後送出 where`；`ConversionEditorDialog: 清除條件送出 null`；`ConversionEditorDialog: 既有 where 讀回`。
- [ ] **Step 2: 跑測試確認失敗**：`cd frontend && bunx vitest run src/presentation/dynamic/workflow src/presentation/dynamic/conversions --maxWorkers=2`。
- [ ] **Step 3: 實作**（390 寬條件段不橫捲；輸入框有 label）。
- [ ] **Step 4: 跑測試確認通過**：同指令＋`bunx vitest run src/i18n --maxWorkers=2`（`locales.vitest.spec.ts`）＋`bun run typecheck`。
- [ ] **Step 5: Commit**：`feat(設計器): 取消類狀態與轉換明細條件`

### Task 9: 手冊（設計「留給 builder」手冊項）

**Files:**
- Modify: `docs/manual.md`（取消後剩餘量釋放、改量超過被擋、服務列不轉進貨、來源明細欄、設計器的取消類與明細條件；文案以畫面實際文字為準）

- [ ] **Step 1: 寫**：找手冊既有「單據轉換」「狀態機」章節補寫，不新開重複章節。
- [ ] **Step 2: 驗**：`grep -n "取消類\|來源明細\|只轉符合條件" docs/manual.md` 各至少一處；站內連結相對路徑。
- [ ] **Step 3: Commit**：`docs(manual): pb1 轉換核心`

### Task 10: 後段：對照驗收與回填

照 `lifecycle:implement` 的 `references/after.md` 做（feature：`pb1-conversion-core`）。`[ui]` 案例（PB1-01、03、06、09、12、14、15、20）由主控以 `formwright-demo-verify` 在本機 Demo 四種寬度走查，走查紀錄當證據；PB1-02 的畫面文字（設計寫「超過剩餘數量」，前端現況顯示後端訊息）以實際畫面為準記錄。

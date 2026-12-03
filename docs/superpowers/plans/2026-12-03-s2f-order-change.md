# s2f 訂單變更與可設定的超交容許量 Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** 已確認的單據能進入「變更中」在原單上改、再確認時記序號與差異並讓宣告了 `amend` 的事件調和下游（草稿工令跟著改、新列補建、已投產通知）；超交、超收容許比例可依往來對象 → 品項帶入明細，守衛逐列讀明細的值。銷售訂單與採購單共用。

**Architecture:** 平台加四個宣告（狀態旗標 `amending`、事件 `amend`、欄位設定 `toleranceField`、`defaultChain`，格式 18）、一張變更紀錄表（`Dynamic_RecordAmendment`）與歷程的 `AmendmentId`。進入與離開變更狀態由新的寫入階段 `AmendmentStage`（Order 6）看寫入日誌處理，所以一般存檔、簽核同意兩條路徑都走同一段；事實鎖的讀取點改經 `AmendGate`。下游調和掛在 `EventStage`（Order 8）事件觸發之後。容許比例由單一函式 `TolerancePercent.Of` 決定，轉換與履約兩個守衛改呼叫它、前後各用自己的比例。

**Tech Stack:** .NET 8、EF Core（SQLite／PostgreSQL）、MediatR、xUnit；Vue 3＋Quasar、vitest；靜態官網 `site/`。

**Spec:** `docs/superpowers/specs/2026-12-03-order-change-design.md`（以下「設計」；§、T-F 都指這份）。已拍板不重問：設計 §11.1 使用者裁決 1～6、§11.2 主控判斷 1～13。

## Global Constraints

- 格式：`AppPackageData.CurrentFormatVersion` 17 → **18**；新鍵在格式 17 以下一律整份拒絕，錯誤文字照既有格式「formatVersion 18 才支援 `<鍵>`」。新常數 `AppPackageValidator.AmendFormatVersion = 18`（新檔 `AppPackageValidator.V18.cs`）。`app.schema.json` 的 `formatVersion` enum 加 18，`states[]` 補 `readOnly`、`editable`、`cancelled`、`amending` 明文定義（設計 §9.1）。
- 套件版號與格式：`sales` 1.5.0 → 1.6.0、格式 16 → 18；`purchase` 1.0.0 → 1.1.0、格式 13 → 18；`production` 2.4.0 → 2.5.0、格式 17 → 18。`inventory` 不改。版號各升一次（第一個動到該檔的 task 升）。狀態選項代號、效果代號不改名（`.claude/rules/app-packages.md`）。
- 新狀態代號：銷售、採購都是 `changing`，標籤「變更中」／Amending／กำลังแก้ไข／Đang điều chỉnh，旗標 `editable: true`、`amending: { "reasonRequired": true }`。
- 新明細欄位：訂單明細 `overDeliveryPercent`「超交容許 %」（Over-delivery tolerance % ／ ค่าเผื่อส่งเกิน % ／ Dung sai giao vượt %）；採購明細 `overReceiptPercent`「超收容許 %」（Over-receipt tolerance % ／ ค่าเผื่อรับเกิน % ／ Dung sai nhận vượt %）；型別 `percent`、`scale: 2`、選填。往來對象、品項的貢獻欄位同代號同標籤（銷售加 `overDeliveryPercent`、採購加 `overReceiptPercent`）。
- 錯誤碼與繁中訊息逐字照設計 §9.4：`AmendNotSupported` 409「這筆記錄已經有「{0}」的連動，連動不支援變更，只能取消重開」；`AmendReasonRequired` 400「請填寫變更原因」；`AmendEditWithTransition` 400「進入變更時不能同時修改內容，請先進入變更再修改」；`TracedLineFieldLocked` 409「#{0} 已經有下游「{1}」，不能改「{2}」；要換品項請把這一列數量改成 0 或取消下游，再新增一列」。`{0}` 的多個事件名以 `ListSeparator` 串接。錯誤碼字串＝`MessageText` 鍵名（照 `EventEachValueMissing` 的 `ServiceResult.Conflict(MessageRef, code)` 寫法）。
- 通知文字（設計 §6.3）：標題「{來源標題} 第 {N} 次變更已確認，以下{目標模組名稱}需要人工確認：」、每筆「{目標標題}（{目標狀態}）：{欄位} {舊值} → {新值}」、歸零又加回「#{項次} 原{目標模組名稱} {目標標題} 已取消，需重新開立」，超過 20 筆接 `TraceListMore`。寫進資料的文字用系統「預設語系」（`.claude/rules/backend.md`）。
- 容許比例範圍 0～100、小數最多兩位，沿用 `ConversionTolerance.IsValid`；上限不捨入（超轉容許設計 D-03、D-04）。
- 後端訊息一律進 `Common/MessageText.cs` 四語表（常數＋`Table` 條目），功能包裝放 `Dynamic/AmendService/AmendMessages.cs`；前端文字進 `shared/i18n/{zh-TW,en-US,th,vi}/ui.json` 四語、鍵集合一致。
- 業務政策不寫死：原因必填、誰能變更、通知群組、自動調整的狀態都在套件資料；可寫死清單只限設計 §10.4 第 2 項列的那六條，加上本計畫的「容許比例欄位範圍 0～100」（同 D-03）。
- migration 全段只有一組：名稱 `RecordAmendment`，`scripts/db/add-migration.sh RecordAmendment` 一次產兩份，只在 Task 2。
- 測試只跑窄範圍：`dotnet test backend/tests/<專案> --filter "FullyQualifiedName~<類名>"`；改到套件或種子再加 `AppCatalogChecks`、`SeedDataTests`、`Demo` 命名空間。新增或改 repository、並行、migration 相關測試的類別標 `[Trait("Category", "Postgres")]`，並用 `FORMWRIGHT_TEST_DB=postgres` 跑一次。前端 `cd frontend && bunx vitest run <路徑> --maxWorkers=2`、`bun run typecheck`。WebAPI 全套與 gate 只由主控跑。
- 有畫面的 task 用 `scripts/unattended/local-demo.sh` 起本機 Demo，以 390、820、1366、1920 四寬、淺深兩主題驗過，不得橫向捲動（`scripts/unattended/rwd-check.js`）。
- 公開 repo：Demo 資料虛構、不寫公司名稱與個人絕對路徑；不出現單一產業專屬內容。
- git：逐檔 `git add`，不用 `-A`／`.`、不 `--no-verify`；commit 訊息 Conventional Commits、繁中描述、scope 用 `s2f-1`～`s2f-4`（小段），結尾附主控給的 attribution。

## Review Focus

1. **再確認的同一個請求又改了內容**（轉回已確認時順手改數量）：差異要含這次改動，調和依改後的值。→ Task 6 `Reconfirm_WithEditsInSameRequest_DiffIncludesThem`。
2. **變更中出貨單照常過帳**：已出貨量回寫不被 `AmendGate` 或事實鎖擋，減量下限隨之提高（設計 §4.4）。→ Task 10 `Amending_ShipmentPostedMeanwhile_DeliveredWrites_LowerBoundRises`。
3. **第二次變更**：序號 2、快照取第二次進入時的值，第一次的差異不被覆寫。→ Task 6 `SecondAmendment_SeqTwo_SnapshotFromReentry`。
4. **變更中轉取消**：變更紀錄以取消結束、差異照算；有未取消工令時照取消守衛擋下，變更紀錄維持未結束。→ Task 6 `Amending_ToCancelled_ClosesAsCancelled`、Task 10 `Amending_CancelWithWorkorder_Blocked_AmendmentStaysOpen`。
5. **採購再確認被駁回、留在變更中**：駁回後可再改、再送，同一筆變更紀錄在最終同意時才結束。→ Task 14 `PoAmend_RejectedStaysChanging_EditAndResubmit_ClosesOnce`。

---

## f-1 平台：變更狀態（Task 1～7）

### Task 1: 狀態旗標 `amending` 與格式 18（T-F1、T-F27a 的 `amending` 部分）

**Files:**
- Modify: `backend/src/DynamicModules.Domain/Entities/Dynamic/Workflow.cs`（`WorkflowState` 加參數、`Workflow` 加兩個查詢方法、新 record 與 converter）
- Modify: `backend/src/DynamicModules.Application/Dynamic/WorkflowService/WorkflowSaveValidator.cs`（新增 `AmendingRuleErrors`，`StructureErrorsAsync` 呼叫）
- Modify: `backend/src/DynamicModules.Application/Common/MessageText.cs`（六個狀態機鍵）
- Modify: `backend/src/DynamicModules.Application/Dynamic/AppService/Data/AppPackageData.cs`（`CurrentFormatVersion = 18`、doc comment 補 18、`AppWorkflowState` 加 `JsonElement? Amending`）
- Create: `backend/src/DynamicModules.Application/Dynamic/AppService/AppPackageValidator.V18.cs`（`Format18Structure`）；Modify: `AppPackageValidator.cs`（在 `Format17Structure` 之後呼叫）、`AppPackageValidator.V8.cs:296`（轉 `WorkflowState` 帶 `Amending`）
- Modify: `AppExporter.cs:615`、`AppFlowInstaller.cs:124-129`、`Upgrade/AppFlowUpgrader.cs:273-279`、`Upgrade/UpgradeFlowGuards.cs:219-245`、`Upgrade/UpgradeItems.cs:210-216`（照 `locksDownstream` 的寫法處理 `amending`）
- Modify: `backend/src/DynamicModules.Application/Dynamic/SchemaService/Data/SchemaResponses.cs`（`SchemaWorkflowState` 加 `bool Amending`、`bool AmendReasonRequired`）、`SchemaService/Queries/GetModuleSchema/ModuleSchemaBuilder.cs:65`
- Modify: `backend/apps/app.schema.json`
- Modify（17 → 18）：`tests/DynamicModules.WebAPITests/Dynamic/` 的 `InventoryAppTests.cs:353`、`AppMeasureLabelPackageTests.cs:76`、`AppV3Tests.cs:170`、`InventoryApprovalTests.cs:311`、`AppFormat10ApiTests.cs:171`、`RefGuardTests.cs:278`、`AppFormat8Tests.cs:554,784`、`ParentFilterPackageTests.cs:99`、`ConversionToleranceTests.cs:571`、`SharedMasterMergeTests.cs:238`、`AppTaskToggleTests.cs:115`、`AppFormat13Tests.cs:118`、`IntegrationEventLifecycleTests.cs:678`、`AppV4Tests.cs:134`、`AppFormat7Tests.cs:196`；`tests/DynamicModules.ApplicationTests/Dynamic/AppFormat10PackageTests.cs:62`。斷言理由字串改成「格式 18：s2f 變更狀態、事件變更調和、容許比例欄位」。`MesPackageTests.cs:20` 與 `AppTestPackagesPartnerEvent.cs` 的 17 是套件自己的格式，不改。
- Test: `tests/DynamicModules.ApplicationTests/Dynamic/WorkflowAmendingRuleTests.cs`（新）、`tests/DynamicModules.WebAPITests/Dynamic/AppFormat18Tests.cs`（新）

**Interfaces:**
- Produces:
  - `public sealed record AmendingFlag(bool ReasonRequired = false)`，掛 `[JsonConverter(typeof(AmendingFlagJsonConverter))]`：讀 `true` → `new(false)`、`false`／`null` → null、物件 `{ "reasonRequired": bool }`；寫 `ReasonRequired == false` 寫 `true`，否則寫物件。DB（`HasJsonConversion`）、設計器 API、套件三處共用這一份。
  - `WorkflowState(..., bool LocksDownstream = false, AmendingFlag? Amending = null)`。
  - `Workflow.IsAmendingState(long? optionId) : bool`、`Workflow.AmendingOf(long? optionId) : AmendingFlag?`。
  - `WorkflowSaveValidator.AmendingRuleErrors(IReadOnlyList<WorkflowState> states, IReadOnlyList<WorkflowTransition> transitions, long initialOptionId) : List<(string MessageKey, long OptionId)>`（設計器與套件共用的單一來源，照 `CancelledRuleErrors` 的形狀）。
  - `MessageText` 鍵（`{0}` 是狀態標籤）：`WorkflowAmendingNotEditable`「變更狀態「{0}」必須同時標成可編輯」、`WorkflowAmendingInitial`「變更狀態「{0}」不能是起始狀態」、`WorkflowAmendingFlagConflict`「變更狀態「{0}」不能是唯讀、取消類或鎖定下游的狀態」、`WorkflowAmendingAuto`「變更狀態「{0}」不能用在自動轉移」、`WorkflowAmendingNoEntry`「變更狀態「{0}」至少要有一條從一般狀態進入的轉移」、`WorkflowAmendingNoExit`「變更狀態「{0}」至少要有一條回到一般狀態的轉移」。英泰越由實作者翻，語氣照同表既有 Workflow 鍵。
  - `SchemaWorkflowState(..., bool Amending, bool AmendReasonRequired)`（前端 Task 15 用）。
  - `AppPackageValidator.Format18Structure(AppPackageData p, Dictionary<string, TemplateField> fields, List<string> errors)`：本 task 只放 `amending`，Task 3、11 往裡加。

- [ ] **Step 1: 寫失敗測試** `WorkflowAmendingRuleTests`（T-F1，`[Theory]` 參數只放編號，資料在靜態陣列）：
  - `NotEditable_Rejected`：變更狀態沒標 `editable` → 含 `(WorkflowAmendingNotEditable, 該狀態)`。
  - `Initial_Rejected`、`ReadOnly_Rejected`（→ `WorkflowAmendingFlagConflict`）、`InAutoTransition_Rejected`（from 或 to 各一筆）、`NoEntry_Rejected`、`NoExit_Rejected`（只有到取消類的轉移也算沒有出口）。
  - `ValidAmending_NoErrors`：draft→confirmed、confirmed→changing、changing→confirmed、changing→cancelled。
  - `TwoAmendingStates_Independent`：兩個變更狀態各自合法 → 無錯誤（設計 §4.1 第 5 條）。
  - `EntryFromAmendingState_DoesNotCount`：只有「變更中 A → 變更中 B」進入 B → `WorkflowAmendingNoEntry`。
- [ ] **Step 2: 跑測試確認失敗**：`dotnet test backend/tests/DynamicModules.ApplicationTests --filter "FullyQualifiedName~WorkflowAmendingRuleTests"`，預期編譯失敗（`AmendingRuleErrors` 不存在）。
- [ ] **Step 3: 實作** Domain 型別與 converter、`AmendingRuleErrors`、`StructureErrorsAsync` 對每條錯誤加 `Err($"states[{id}]", MessageRef.Of(key, label))`（照取消類規則的掛法）。
- [ ] **Step 4: 寫 API 失敗測試** `AppFormat18Tests`：
  - `DesignerSave_AmendingNotEditable_400_NamesState`：設計器保存回 400，訊息含狀態名稱。
  - `DesignerSave_ValidAmending_RoundTrips`：保存後 `GET` 工作流回 `amending: { reasonRequired: true }`；`amending: true` 存回讀出是 `true`。
  - `DesignerSave_EntryNeedsApproval_400`：進入變更狀態的轉移掛簽核 → 400（既有 `ApprovalLockedMarkedEditable`；固定「進入變更不能簽核」這個現況，見回報設計問題）。
  - `Format17_WithAmending_Rejected`：格式 17 套件帶 `amending` → 整份拒絕，訊息含「formatVersion 18 才支援 amending」。
  - `Format18_Amending_ImportExportRoundTrip`：匯入再匯出，`amending` 原樣保留（`true` 與物件兩種）。
  - `Schema_ExposesAmendingState`：`GET` 模組 schema 的 `workflow.states` 有 `amending: true`、`amendReasonRequired: true`。
- [ ] **Step 5: 實作** 套件 DTO、V18 驗證（版本與 `AmendingRuleErrors` 轉訊息鍵，照 `V13.cs:56` 的 `Keyed`）、轉換、匯出、安裝、升級比對、schema；`app.schema.json` 加 `formatVersion` 18、states 四個旗標定義（`amending`：`boolean` 或 `{ reasonRequired: boolean }`）、`allOf` 加「17 以下 states 不得有 amending」。改上列 17 個測試檔的 17 → 18。
- [ ] **Step 6: 跑測試**：`WorkflowAmendingRuleTests`、`AppFormat18Tests`、`AppSchemaTests`、`AppFormat10PackageTests`、`AppCatalogChecks`、`ConversionToleranceTests`、`IntegrationEventLifecycleTests`（後三個只確認格式改動），全綠。
- [ ] **Step 7: Commit** `feat(s2f-1): 狀態旗標 amending（變更狀態）與套件格式 18`

### Task 2: 變更紀錄表、歷程 `AmendmentId` 與 migration（T-F7 的資料庫部分）

**Files:**
- Create: `backend/src/DynamicModules.Domain/Entities/Dynamic/RecordAmendment.cs`、`backend/src/DynamicModules.Domain/Data/Configurations/RecordAmendmentConfiguration.cs`、`backend/src/DynamicModules.Domain/Repositories/Dynamic/IRecordAmendmentRepository.cs`、`backend/src/DynamicModules.Persistence/Repositories/Dynamic/RecordAmendmentRepository.cs`
- Modify: `RecordHistory.cs`（加 `long? AmendmentId`）、`RecordHistoryConfiguration.cs`（索引 `AmendmentId`）、Persistence 的 repository DI 註冊（照 `RecordHistoryRepository` 的註冊位置）
- Create（產生）：`backend/src/DynamicModules.Persistence/Migrations/*_RecordAmendment.cs`、`backend/src/DynamicModules.Persistence.Postgres/Migrations/*_RecordAmendment.cs`（含 Designer 與兩邊 snapshot）
- Test: `tests/DynamicModules.ApplicationTests/Persistence/RecordAmendmentRepositoryTests.cs`（新，`[Trait("Category", "Postgres")]`）

**Interfaces:**
- Produces:
  - `RecordAmendment`：`long Id`、`long RecordId`、`long ModuleId`、`int Seq`、`long StateOptionId`、`string? Reason`（最長 500）、`string OpenedUserId`、`DateTime OpenedTime`、`string? ClosedUserId`、`DateTime? ClosedTime`、`long? ClosedToOptionId`、`bool ClosedByCancel`、`string SnapshotJson`、`string? DiffJson`。時間用 `IBusinessTime.Now`（牆上時間，同 `RecordHistory.ChangedTime`）。
  - 表 `Dynamic_RecordAmendment`；唯一索引 `(RecordId, Seq)`；部分唯一索引 `RecordId` `.HasFilter("\"ClosedTime\" IS NULL")`（識別字加雙引號，照 `ReportConfiguration.cs:16`）。
  - `IRecordAmendmentRepository`：`Task<RecordAmendment?> GetOpenAsync(long recordId, CancellationToken ct)`、`Task<int> CountAsync(long recordId, CancellationToken ct)`、`Task<List<RecordAmendment>> ListAsync(long recordId, CancellationToken ct)`（依 `Seq` 遞增）、`Task<Dictionary<long, int>> SeqByIdsAsync(IReadOnlyCollection<long> amendmentIds, CancellationToken ct)`、`void Add(RecordAmendment a)`。唯讀查詢 `AsNoTracking()`，但 `GetOpenAsync` 要追蹤（Task 6 要改它）。
  - `RecordHistory.AmendmentId`（`long?`）。

- [ ] **Step 1: 寫失敗測試** `RecordAmendmentRepositoryTests`：
  - `TwoOpenAmendments_SameRecord_UniqueViolation`：同一 `RecordId` 加兩筆 `ClosedTime = null` → 第二次 `CommitAsync` 丟 `DbUpdateException`，`IDatabaseErrors` 判為唯一違反。
  - `ClosedThenOpen_Allowed`：第一筆填 `ClosedTime` 後再加一筆未結束 → 成功。
  - `SameSeq_UniqueViolation`、`ListAsync_OrderedBySeq`、`CountAsync_CountsAll`。
- [ ] **Step 2: 跑測試確認失敗**（型別不存在）。
- [ ] **Step 3: 實作** entity、configuration、repository、DI；`RecordHistory.AmendmentId`。跑 `scripts/db/add-migration.sh RecordAmendment`，不手改產出。
- [ ] **Step 4: 跑測試**：`RecordAmendmentRepositoryTests`、`MigrationConsistencyTests`（SQLite），再以 `FORMWRIGHT_TEST_DB=postgres` 跑 `RecordAmendmentRepositoryTests`，全綠。
- [ ] **Step 5: Commit** `feat(s2f-1): 變更紀錄表與歷程 AmendmentId（migration RecordAmendment）`

### Task 3: 事件 `amend` 宣告——模型、驗證、套件讀寫、設計器保存保留（T-F27b 第 3 步、§6.1 驗證）

設計把 `amend` 放在 f-2；移到這裡是因為 Task 4～6 的「有事實的記錄進變更」需要有宣告的事件（見回報代做待確認）。本 task 只做宣告，調和行為在 Task 9。

**Files:**
- Modify: `backend/src/DynamicModules.Domain/Entities/Dynamic/ModuleEvent.cs`（`EventDefinition` 加 init 屬性 `Amend`，`[JsonIgnore(WhenWritingNull)]`，照 `CatchUp`）
- Modify: `backend/src/DynamicModules.Application/Dynamic/EventService/EventValidator.cs`（新 `CheckAmendAsync`，在 `CheckCatchUp` 之後呼叫）、`EventPackageKeys.cs`（`Amend` 沒帶保留舊值、不同算 locked，照 `CatchUp`）
- Modify: `AppService/Data/AppPackageData.cs`（`AppEvent` 加 init `AppAmend? Amend`）、`AppService/AppEffectsCodec.cs`（`ToPackage` 76-79、`ToInput` 205-208 旁各加 amend 對應）、`AppService/AppPackageValidator.V18.cs`（版本檢查與套件層形狀）、`AppService/Upgrade/UpgradeItems.cs`（事件項目比 `amend`）、`backend/apps/app.schema.json`（事件 `amend`）
- Modify: `Common/MessageText.cs`（`amend` 驗證鍵）
- Test: `tests/DynamicModules.WebAPITests/Dynamic/EventAmendDeclarationTests.cs`（新）；測試套件 `tests/DynamicModules.WebAPITests/Dynamic/AppTestPackagesAmend.cs`（新，Task 4～9 共用）

**Interfaces:**
- Produces:
  - Domain：`public record EventAmend(List<long> UpdateWhenStates, List<long> SetFieldIds, EventAmendCancel? CancelWhenZero, List<long>? NotifyGroupIds)`、`public record EventAmendCancel(long FieldId, long ToState)`；`EventDefinition.Amend : EventAmend?`。`SetFieldIds` 是目標欄位 Id（`set[].to` 的子集合）；`CancelWhenZero.FieldId` 是來源明細的數量欄位 Id；`NotifyGroupIds` 是權限群組 Id。
  - 套件：`AppAmend(AppAmendWhen UpdateWhen, List<string> Set, AppAmendCancel? CancelWhenZero, AppAmendNotify? Notify)`、`AppAmendWhen(List<string> States)`、`AppAmendCancel(string Field, string To)`、`AppAmendNotify(List<string> Groups)`；JSON 形狀照設計 §6.1。群組代碼對照方式同轉移 `groups`（套件群組代碼 → 開啟時對應的群組 Id）。
  - 驗證（設計器與套件同一套，違反 400，鍵掛 `definition.amend`）：`EventAmendEffectShape`「變更調和只能用在只有一個逐列新增（create＋each）效果的事件」、`EventAmendUpdateWhen`「自動調整的狀態必須是目標狀態流程的一般狀態（不是唯讀、不是取消類）」、`EventAmendSet`「要重新套用的欄位「{0}」不在這個效果的設定裡，或是追溯、狀態欄位」、`EventAmendCancelField`「歸零取消依據的欄位必須是來源明細的數字欄位」、`EventAmendCancelTo`「歸零取消的目標狀態必須是取消類狀態，且每個自動調整的狀態都能轉移過去」、`EventAmendNotifyGroup`「通知群組「{0}」不存在」。
  - 測試套件 `AppTestPackagesAmend.Package(bool withAmend = true, string version = "1.0.0", int formatVersion = 18, bool reasonRequired = true, bool withSecondAmending = false, bool withStatusEvent = false)`（後三個參數給 Task 4、6 的變體用，本 task 一併做進夾具）（單一積木包 `test-amend`，用字不用業務詞，照 `NoBusinessWordsTests` 精神）：
    - `am-doc`（表頭：`no` 文字、`note` 文字、`status`、`total` 彙總 `am-line.amount` 加總）；狀態 `draft`（起始）、`confirmed`、`changing`（`editable`、`amending: { reasonRequired: true }`）、`cancelled`（唯讀、取消類）；轉移 draft→confirmed、confirmed→changing、changing→confirmed、changing→cancelled、confirmed→cancelled、draft→cancelled，群組皆空。
    - `am-ref`（兩欄的參照目標：`name`）。
    - `am-line`（明細：`name` 文字、`ref` 參照 `am-ref`、`kind` 下拉 `a`／`b`、`qty` decimal scale 2、`due` 日期、`price` 貨幣、`amount` 公式 `qty*price`）。
    - `am-job`（目標：`name`、`qty`、`due`、`docLine` lineTrace → `am-line`、`status`）；狀態 `draft`、`released`、`cancelled`（唯讀、取消類）；轉移 draft→released、draft→cancelled、released→cancelled。
    - `am-ship`（下游表頭：`no` 文字、`fromDoc` 參照 `am-doc`）；`am-ship-line`（下游明細：`ship` 明細關係指向 `am-ship`、`sourceLine` lineTrace → `am-line`（唯讀）、`name` 文字、`ref` 參照 `am-ref`、`qty` decimal scale 2）。轉換 `am-doc-to-ship`：`source: "am-doc"`、`target: "am-ship"`、`sourceStates: ["confirmed"]`、表頭 `sourceField: "am-ship.fromDoc"`、`lines: { sourceModule: "am-line", targetModule: "am-ship-line", sourceLineField: "am-ship-line.sourceLine", quantity: { from: "am-line.qty", to: "am-ship-line.qty" }, copy: [{ from: "am-line.name", to: "am-ship-line.name" }, { from: "am-line.ref", to: "am-ship-line.ref" }] }`（寫法照 `AppTestPackagesConversion.ConversionJson`）。Task 7 用：`ref` 因此成為被追溯列的鎖定參照欄位。
    - 群組 `a-planner`。
    - `reasonRequired` 決定 `changing` 的 `amending.reasonRequired`；`withSecondAmending` 時 `am-doc` 多一個 `changing2`（`editable`、`amending`），轉移 confirmed→changing2、changing2→confirmed、changing→changing2；`withStatusEvent` 時 `am-ref` 多 `doc`（參照 `am-doc`）與 `action`（文字）兩欄，並加三個事件 `am-ref-to-changing`／`am-ref-to-confirmed`／`am-ref-to-cancelled`（`am-ref` 存檔觸發，`when` 分別是 `action` 等於 `changing`／`confirmed`／`cancelled`；效果 `{ code: "touch", kind: "update", target: "am-doc", via: "am-ref.doc", set: [{ to: "am-doc.status", const: "opt_<狀態>" }] }`，寫法照 `production.app.json` 的報工 `touch` 效果）。
    - 事件 `am-confirm-job`：`trigger: { on: "transition", from: ["draft", "changing"], to: "confirmed" }`、效果 `create` each `am-line` → `am-job`，`eachWhere` 只收 `kind = a`，`set`：`docLine ← $row`、`qty ← line.qty`、`due ← line.due`、`status ← opt_draft`；`withAmend` 時 `amend: { updateWhen: { states: ["draft"] }, set: ["am-job.qty", "am-job.due"], cancelWhenZero: { field: "am-line.qty", to: "cancelled" }, notify: { groups: ["a-planner"] } }`。

- [ ] **Step 1: 寫失敗測試** `EventAmendDeclarationTests`：
  - `Package_WithAmend_InstallsAndExportsSame`：匯入 `Package()` 再匯出，`amend` 往返一致。
  - `Format17_WithAmend_Rejected`：格式 17 帶 `amend` → 「formatVersion 18 才支援 amend」。
  - `Amend_OnUpdateEffect_400`、`Amend_SetNotInEffect_400`、`Amend_SetIsRowField_400`、`Amend_UpdateWhenCancelledState_400`、`Amend_CancelToNotReachable_400`、`Amend_UnknownGroup_400`：設計器保存（`PUT` 事件）各回 400，訊息為上列對應那一則。
  - `EditorSave_WithoutAmend_KeepsStored`（T-F27b 第 3 步）：事件編輯器送不含 `amend` 的定義 → 保存後 `amend` 仍在；送不同的 `amend` → 400 `LockedMessage`（照 s2e T-42）。
- [ ] **Step 2: 跑測試確認失敗**：`dotnet test backend/tests/DynamicModules.WebAPITests --filter "FullyQualifiedName~EventAmendDeclarationTests"`。
- [ ] **Step 3: 實作** Domain 型別、`CheckAmendAsync`、`EventPackageKeys.Keep`、codec、V18、`UpgradeItems`、schema、訊息鍵。
- [ ] **Step 4: 跑測試**：`EventAmendDeclarationTests`、`PartnerEventTests`、`AppSchemaTests`、`UpgradeItems` 的覆蓋率測試（grep `UpgradeItems` 的 coverage 測試類別），全綠。
- [ ] **Step 5: Commit** `feat(s2f-1): 事件 amend 宣告（驗證、套件讀寫、設計器保存保留）`

### Task 4: 進入變更狀態（T-F2 第 1 步、T-F3、T-F4、T-F5、T-F7、T-F28）

**Files:**
- Create: `backend/src/DynamicModules.Application/Dynamic/AmendService/AmendGate.cs`、`AmendRequestContext.cs`、`AmendmentScope.cs`、`AmendmentStage.cs`、`AmendmentRecorder.cs`、`AmendMessages.cs`
- Create: `backend/src/DynamicModules.Domain/Amendments/AmendmentSnapshot.cs`
- Modify: `EventService/EventStage.cs`（第 1 輪起呼叫 `AmendmentStage.ProcessAsync`）
- Modify: `RecordService/Commands/UpdateRecord/UpdateRecordRequest.cs`（init 屬性 `string? AmendReason`）、`UpdateRecordHandler.cs`（設 `AmendRequestContext.Reason`；`AmendEditWithTransition` 檢查）、`backend/src/DynamicModules.WebAPI/Controllers/v3/Dynamic/RecordsController.cs:68`（body 加 `AmendReason` 轉接）、`DependencyInjection.cs`（註冊 stage，照 `:103-127`）、`Common/MessageText.cs`
- Test: `tests/DynamicModules.WebAPITests/Dynamic/AmendmentTests.cs`（新，`[Trait("Category", "Postgres")]`，Task 5、6 續加）

**Interfaces:**
- Consumes: Task 1 `Workflow.IsAmendingState`、`AmendingOf`；Task 2 `IRecordAmendmentRepository`；Task 3 `EventDefinition.Amend`、`AppTestPackagesAmend`。
- Produces:
  - `AmendGate.IsAmending(Workflow? wf, IReadOnlyDictionary<string, JsonElement?>? values) : bool`（static；以「傳入的值所在狀態」判定，呼叫端一律傳**請求開始前**的值）。
  - `AmendRequestContext`（scoped）：`string? Reason { get; set; }`。
  - `AmendmentSnapshot(Dictionary<string, JsonElement?> Header, Dictionary<string, List<AmendmentRow>> Details)`、`AmendmentRow(long Id, Dictionary<string, JsonElement?> Values)`；`static string Serialize(AmendmentSnapshot)`、`static AmendmentSnapshot Parse(string json)`。明細依列 Id 遞增排序。
  - `AmendmentRecorder.OpenAsync(Module module, JournalEntry entry, CancellationToken ct) : Task<ServiceResult?>`，依序：(1) `GetOpenAsync` 已有 → 409 `AmendAlreadyOpen`「這筆記錄已經在變更中」；(2) 有事實：逐事件 key 取定義（含停用的；定義不存在用 key 當名稱），沒宣告 `Amend` 的收集名稱 → 409 `AmendNotSupported`；(3) `AmendingFlag.ReasonRequired` 且 `Reason` 空白 → 400 `AmendReasonRequired`（鍵掛狀態欄位），原因超過 500 → 400 `AmendReasonTooLong`「變更原因最多 500 字」；(4) 新增 `RecordAmendment`（`Seq = CountAsync + 1`、快照＝`entry.AfterValues` 表頭＋各明細模組目前未刪除列）並 `CommitAsync`，唯一違反（`IDatabaseErrors`）→ 409 `AmendAlreadyOpen`。
  - `AmendmentStage : IWriteStage`，`Order => 6`；`RunAsync` 呼叫 `public Task<ServiceResult?> ProcessAsync(IReadOnlyList<JournalEntry> merged, CancellationToken ct)`，對 `JournalView.Merge(journal.Entries)` 處理一次（第 0 輪）。`ProcessAsync` 對 `Kind == Modified` 且模組狀態機有變更狀態的項目：「前不是變更狀態、後是」→ `OpenAsync`；「前是、後是**另一個**變更狀態」→ 409 `AmendAlreadyOpen`（設計 §4.2 第 1 條防呆，整筆回滾）；「前是、後不是」→ Task 6 的 `CloseAsync`（本 task 先留 `return null`）。
  - `EventStage.RunAsync`：第 1 輪起、在 `integrationGuard.CheckAsync(merged)` 之後先呼叫 `amendmentStage.ProcessAsync(merged, ct)`，有結果就回傳——事件效果造成的進出變更狀態走同一套生命週期，每段日誌只處理一次（第 0 輪已由 Order 6 處理，`EventStage` 不重做）。事件效果進入的變更狀態沒有使用者原因，`reasonRequired` 時照樣 400（fail closed）。
  - `AmendmentScope`（scoped）：`void Opened(long recordId, RecordAmendment a)`、`RecordAmendment? OpenedFor(long recordId)`（Task 6 再加 Closed）。

- [ ] **Step 1: 寫失敗測試**（`AmendmentTests`，夾具照 `PartnerEventTestKit` 的 `ImportAsync`、`CreateAsync`、`SetStatusAsync`）：
  - `Enter_WithReason_SeqOneSnapshotAllLines`（T-F2 第 1 步）：已確認、有 `am-job` 事實的單轉 `changing` 帶原因 → 200；`Dynamic_RecordAmendment` 一筆，`Seq = 1`、`Reason` 相符，快照明細列數＝目前列數，快照含 `amount` 公式值與 `no`。
  - `Enter_ReasonRequired_Blank_400`（T-F3 第 1 步）：原因空白 → 400，錯誤碼 `AmendReasonRequired`、文字「請填寫變更原因」。
  - `Enter_AmendingTrue_BlankReason_Ok`（T-F3 第 2 步）：用 `amending: true` 的套件變體 → 成功、`Reason` 為 null。
  - `Enter_WithOtherFieldChange_400`（T-F4）：同請求改 `note` → 400 `AmendEditWithTransition`、文字逐字；送回與保存值相同的 `note` 不算改動 → 成功。
  - `Enter_WithFactsOfEventWithoutAmend_409`（T-F5）：`Package(withAmend: false)` 確認後轉 `changing` → 409 `AmendNotSupported`，訊息含事件名稱；狀態仍是 `confirmed`、沒有變更紀錄。
  - `AmendingToAnotherAmending_409_StateUnchanged`：`Package(withSecondAmending: true)` → 從 `changing` 轉 `changing2` 回 409 `AmendAlreadyOpen`，狀態仍是 `changing`、未結束紀錄仍是原本那筆、原因不變。
  - `EventEffectEntersAmending_ReasonRequired_400`：`Package(withStatusEvent: true)`（`EffectApplier.UpdateAsync` 只沿來源記錄自己的 `via` 參照更新單一目標，所以由 `am-ref.doc` 指向 `am-doc`）。已確認的 `am-doc`，存 `am-ref`（`doc` 指向它、`action = "changing"`） → `reasonRequired: true` 時 400 `AmendReasonRequired`、`am-ref` 與 `am-doc` 都回滾；`reasonRequired: false` 的變體成功、`am-doc` 有 1 筆未結束變更紀錄（驗證第 1 輪起也經 `ProcessAsync`）。
  - `Enter_Concurrent_OneWins`（T-F7）：同一 `rowVersion` 平行送兩個進入請求 → 一個 200、另一個 409；未結束變更只有 1 筆。SQLite 與 PostgreSQL 各跑（類別已在雙跑集）。
  - `EmptySystem_TempModule_EnterAndReconfirm`（T-F28）：不開任何積木包，用 `ApiTestKit.CreateModule`、`AddField`、設計器保存含變更狀態的工作流，建一筆 → 確認 → 進變更 → 再確認，兩次都 200（再確認的斷言在 Task 6 補上變更紀錄結束）。
- [ ] **Step 2: 跑測試確認失敗**：`dotnet test backend/tests/DynamicModules.WebAPITests --filter "FullyQualifiedName~AmendmentTests"`。
- [ ] **Step 3: 實作** `AmendGate.IsAmending`、context、snapshot、recorder 的 `OpenAsync`、stage、request／controller、handler 的 `AmendEditWithTransition`（目標狀態是變更狀態且與保存值不同時：`request.Values` 有狀態欄位以外、值與保存值不同的鍵，或 `request.Details` 有任何列 → 400，鍵 `RecordValueProcessor.RecordErrorKey`）。
- [ ] **Step 4: 跑測試**：`AmendmentTests`（SQLite 與 `FORMWRIGHT_TEST_DB=postgres` 各一次）、`OrderToWorkorderTests`、`PartnerEventTests`，全綠。
- [ ] **Step 5: Commit** `feat(s2f-1): 進入變更狀態——變更原因、快照、不支援變更的連動擋下`

### Task 5: 事實鎖豁免經 `AmendGate`、變更中的歷程（T-F6、T-F8b、T-F11、T-F2 第 2 步）

**Files:**
- Modify（讀事實鎖的點，判準「保護內容放行、保護刪除不放行」，設計 §4.3）：
  - `RecordService/Commands/UpdateRecord/UpdateRecordHandler.cs:39`：`frozen = IsFrozenAsync && !AmendGate.IsAmending(wf, previous)`；連帶 `RecordValueProcessor` 的 `frozen`（公式重算）。
  - `EventService/FactBackstopStage.cs`：項目本身的 `BeforeValues` 在變更狀態 → 略過；明細項目的表頭若在變更狀態（表頭在日誌就看它的 `BeforeValues`，否則讀表頭目前的值）→ 略過。
  - `RecordService/Queries/GetRecord/GetRecordHandler.cs:51`：`FrozenByEffects` 在變更中回 false。
  - `ModuleService/TitleRewriteGuard.cs:25,35`：事實來源 Id 扣掉目前在變更狀態的記錄。
  - `References/LinePickStep.cs:103`：`FrozenAsync` 改收 `previous`，變更中的記錄不算有事實。
  - `Rollups/RollupRecalc.cs:143`：變更中的表頭公式照常重算。
  - `Rollups/FrozenRecordsLoader.cs:19,26`：變更中的記錄不列入事實凍結。
  - `AttachmentService/AttachmentHandlers.cs:74`：事實那一項在變更中放行；`ledgerGate`、簽核中、簽核鎖定照擋。
  - 不改：`RecordService/Commands/DeleteRecord/DeleteRecordChecks.cs:42,98,108`。
- Create: `backend/src/DynamicModules.Application/Dynamic/AmendService/AmendmentHistoryScope.cs`
- Modify: `RecordService/RecordHistoryWriter.cs`（`Add` 寫 `AmendmentId = scope.Current`）、`UpdateRecordHandler.cs`（`previous` 在變更狀態時 `GetOpenAsync` 並 `using scope.Enter(id)` 包住其餘處理）
- Test: `AmendmentTests.cs`（續）

**Interfaces:**
- Consumes: Task 4 `AmendGate.IsAmending`。
- Produces: `AmendmentHistoryScope`（scoped）：`long? Current`、`IDisposable Enter(long amendmentId)`（巢狀還原，照 `HistoryCause`）。

- [ ] **Step 1: 寫失敗測試**：
  - `Confirmed_WithFacts_EditNote_409`（T-F6 第 1 步）：已確認有事實改 `note` → 409（照舊）。
  - `Amending_EditHeaderLinesAddRow_Ok`（T-F2 第 2 步、T-F6 第 2 步）：變更中改 `note`、改一列 `qty` 與 `due`、加一列 → 200；不被 `FactBackstopStage` 擋。
  - `Amending_QtyChange_RecomputesAmountAndTotal`（T-F6 第 3 步）：改 `qty` 後該列 `amount` 與表頭 `total` 依新值重算。
  - `Amending_GetRecord_NotFrozen`：`frozenByEffects` 為 false；回到已確認後為 true。
  - `Amending_Attachment_UploadAndDelete_Ok_ThenConfirmed_409`（T-F8b 第 1、2 步）：變更中上傳、刪除附件都成功；再確認後上傳 → 409 `AttachmentPosted`。
  - `LedgerModuleRecord_Attachment_StillBlocked`（T-F8b 第 3 步）：記帳類模組（`ledgerGate`）的記錄上傳 → 409 照舊。記帳類模組本來就整筆不能改、進不了變更狀態，所以這條驗的是豁免沒有放寬 `ledgerGate`（夾具照 `EffectsRuntimeApiTests` 的記帳模組）。為保留「在變更中」的前提，用受控夾具：以 `Db<T>` 直接把記帳模組狀態流程的某狀態寫成 `amending: true`（繞過存檔驗證）並把記錄放進該狀態，再上傳 → 仍 409（防止附件程式寫成「在變更中就放行」）。
  - `Amending_DeleteLines`（T-F11）：刪有 `am-job` 的列 → 409；刪 `am-job` 已取消的列 → 409；刪沒有下游的列 → 200。
  - `Amending_DeleteWholeRecord_409`：整筆刪除照 `DeleteRecordChecks` 擋。
  - `Amending_HistoryRowsCarryAmendmentId`：變更中存檔寫的歷程列（含明細列）`AmendmentId` 等於未結束變更的 Id；進入那次的狀態變更列為 null。
- [ ] **Step 2: 跑測試確認失敗**。
- [ ] **Step 3: 實作** 上列每個讀取點與歷程 scope。
- [ ] **Step 4: 跑測試**：`AmendmentTests`、`OrderToWorkorderTests`、`BuiltinTraceTotalTests`、`EffectsRuntimeApiTests`、`TitleRewrite`（grep 測試類別名）、`LinePick`（grep）、`RollupRecalc`（grep），全綠。
- [ ] **Step 5: Commit** `feat(s2f-1): 變更中豁免事實鎖（保護內容放行、整筆刪除照擋），歷程記變更紀錄 Id`

### Task 6: 再確認、差異與變更紀錄 API（T-F2 第 3 步、T-F8、T-F28 收尾、§4.7 API）

**Files:**
- Create: `backend/src/DynamicModules.Domain/Amendments/AmendmentDiff.cs`、`tests/DynamicModules.DomainTests/Amendments/AmendmentDiffTests.cs`
- Modify: `AmendService/AmendmentRecorder.cs`（`CloseAsync`）、`AmendmentStage.cs`、`AmendmentScope.cs`
- Create: `AmendService/Queries/GetRecordAmendments/GetRecordAmendmentsRequest.cs`、`GetRecordAmendmentsHandler.cs`、`AmendService/Data/AmendmentResponses.cs`；`RecordService/Queries/GetRecordHistory/HistoryValueText.cs`（從 `GetRecordHistoryHandler.cs:100-120` 抽出值轉文字，兩邊共用）
- Modify: `RecordService/Data/RecordResponses.cs`（init `Amendment`、`AmendmentCount`）、`GetRecordHandler.cs`、`RecordService/Data/HistoryResponses.cs`（`RecordHistoryResponse` 加 `int? AmendmentSeq`）、`GetRecordHistoryHandler.cs`、`RecordsController.cs`（`[HttpGet("records/{id:long}/amendments")]`，參數 `locale`）
- Test: `AmendmentTests.cs`（續）

**Interfaces:**
- Consumes: Task 4 snapshot 與 recorder；Task 5 `AmendmentHistoryScope`。
- Produces:
  - `AmendmentDiff.Compute(AmendmentSnapshot before, AmendmentSnapshot after, IReadOnlySet<string> ignoredHeaderKeys, IReadOnlyDictionary<string, IReadOnlySet<string>> ignoredLineKeys) : AmendmentDiffData`。忽略：狀態欄位、彙總、履約欄位（`TraceTotal` 不為 null）——它們由系統或下游改動，不是這次變更的內容；公式欄位照列（金額變化要看得到）。
  - `AmendmentDiffData(List<FieldChange> Header, Dictionary<string, AmendmentLinesDiff> Details)`，init `bool NotifyGroupsEmpty`；`FieldChange(string Key, JsonElement? Old, JsonElement? New)`；`AmendmentLinesDiff(List<AmendmentLineRef> Added, List<AmendmentLineRef> Removed, List<AmendmentLineChange> Modified)`；`AmendmentLineRef(long RowId, int Seq)`；`AmendmentLineChange(long RowId, int Seq, List<FieldChange> Fields)`。`Seq` 是列在「列所在那份快照」依 Id 排序的 1 起序號；新增列用變更後、刪除列用變更前。值比較數字以 decimal（`1` 與 `1.0` 相同）。
  - `AmendmentRecorder.CloseAsync(Module module, JournalEntry entry, CancellationToken ct) : Task<ServiceResult?>`：取未結束紀錄（沒有 → 409 `AmendmentMissing`「這筆記錄在變更狀態，卻找不到未結束的變更紀錄，無法確認變更；請聯絡系統管理員」，整筆回滾，不當成「不必調和」放行）、以目前表頭與明細組「變更後快照」、算差異、填 `ClosedUserId`、`ClosedTime`、`ClosedToOptionId`、`ClosedByCancel = wf.IsCancelledState(to)`、`DiffJson`，記進 `AmendmentScope.Closed(recordId, amendment, before, diff)`。
  - `AmendmentScope.ClosedFor(long recordId) : ClosedAmendment?`，`ClosedAmendment(RecordAmendment Row, AmendmentSnapshot Before, AmendmentDiffData Diff)`；`void MarkNotifyGroupsEmpty(long recordId)`（Task 9 用，改寫 `DiffJson`）。
  - `DynamicRecordResponse` init：`AmendmentSummary? Amendment`（`int Seq, string? Reason, string OpenedUserId, string OpenedUserName, DateTime OpenedTime`）、`int AmendmentCount`。
  - `GetRecordAmendmentsRequest(long Id, string? Locale) : IRequest<ServiceResult>` → `List<RecordAmendmentResponse>`：`RecordAmendmentResponse(int Seq, string? Reason, string OpenedUserId, string OpenedUserName, DateTime OpenedTime, string? ClosedUserId, string? ClosedUserName, DateTime? ClosedTime, string? ClosedTo, bool ClosedByCancel, AmendmentDiffResponse? Diff)`；`AmendmentDiffResponse(List<AmendmentFieldText> Header, List<AmendmentLineText> Lines, bool NotifyGroupsEmpty)`；`AmendmentFieldText(string FieldKey, string FieldLabel, string? OldText, string? NewText, bool Masked)`；`AmendmentLineText(string ModuleKey, long RowId, int Seq, string? Title, string Kind /* added|removed|modified */, List<AmendmentFieldText> Fields)`。
  - 列表的「變更次數」欄（設計 §4.7、§11.2 第 8 項由實作者評估）：本段不做——要在記錄上多存一個系統欄位並進列表索引，成本與 migration 都超出這段；`amendmentCount` 只在單筆回應。Task 17 手冊列已知限制。
  - 權限：讀取權照記錄（`RecordReadGate`，看不到 → 404）；`!CanSee(f)` 的欄位整筆不出現；`pricing` 保護、使用者沒有 `Pricing` 的欄位 `Masked = true`、兩個文字為 null（判斷沿用 `EffectivePermissions` 對價格欄位的既有判定，與歷程同源）。

- [ ] **Step 1: 寫 Domain 失敗測試** `AmendmentDiffTests`：`HeaderFieldChanged_Listed`、`LineAdded_Removed_Modified_WithSeq`、`StatusAndRollupIgnored`、`DecimalScaleDifference_NotAChange`、`NoChanges_EmptyDiff`。
- [ ] **Step 2: 跑** `dotnet test backend/tests/DynamicModules.DomainTests --filter "FullyQualifiedName~AmendmentDiffTests"` 確認失敗，實作 `AmendmentDiff`，再跑通過。
- [ ] **Step 3: 寫 API 失敗測試**（`AmendmentTests` 續）：
  - `Reconfirm_DiffHasHeaderModifiedAdded_CountOne`（T-F2 第 3 步）：差異含表頭 `note`、修改列（`qty`、`due`）、新增列；紀錄 `ClosedTime`、`ClosedToOptionId = confirmed`；`GET records/{id}` 的 `amendmentCount = 1`、`amendment = null`。
  - `Reconfirm_WithEditsInSameRequest_DiffIncludesThem`（Review Focus 1）。
  - `Reconfirm_NoChanges_ClosesWithEmptyDiff`（設計 §4.5 第 2 條）。
  - `SecondAmendment_SeqTwo_SnapshotFromReentry`（Review Focus 3）。
  - `Amending_ToCancelled_ClosesAsCancelled`（Review Focus 4 前半）：沒有下游的單從變更中轉取消 → `ClosedByCancel = true`、差異照算。
  - `Amending_MissingAmendmentRow_Reconfirm409_NothingChanges`：以 `Db<T>` 刪掉未結束的變更紀錄後再確認 → 409 `AmendmentMissing`；狀態仍是 `changing`、`am-job` 不變、沒有新歷程列。
  - `EventEffectReconfirms_ClosesAmendment` 與 `EventEffectCancels_ClosesAmendmentByCancel`：用 Task 4 的 `Package(withStatusEvent: true, reasonRequired: false)`，`am-doc` 先由使用者進入變更並改列數量，再存 `am-ref`（`action = "confirmed"`／`"cancelled"`）→ 該筆變更紀錄 `ClosedTime` 有值、`ClosedToOptionId` 是目標狀態、`ClosedByCancel` 分別為 false／true；再確認那案 `am-job` 已依 Task 9 調和（Task 9 完成前先只斷言紀錄結束）；再確認那案之後使用者可再次進入變更（不被舊的未結束紀錄擋住），取消那案沒有重入轉移、不測。
  - `Amending_GetRecord_ShowsOpenAmendment`：變更中 `amendment.seq`、`reason`、`openedUserName` 有值。
  - `Amendments_PricingHidden_Masked`（T-F8）：差異含 `price` 改動；以沒有 `Pricing` 權限的群組讀 `GET records/{id}/amendments` → 該欄 `masked: true`、文字 null，其餘差異可讀。
  - `Amendments_UnreadableRecord_404`。
  - `History_RowsInAmendment_HaveAmendmentSeq`：歷程回應 `amendmentSeq = 1`。
  - `EmptySystem_TempModule_EnterAndReconfirm`（T-F28）補斷言：變更紀錄已結束、差異為空或含改動。
- [ ] **Step 4: 實作** `CloseAsync`、stage 接上、scope、查詢 handler 與 controller、`HistoryValueText` 抽出、記錄與歷程回應欄位。
- [ ] **Step 5: 跑測試**：`AmendmentTests`、`AmendmentDiffTests`、歷程既有測試（grep `GetRecordHistory` 的測試類別），全綠。
- [ ] **Step 6: Commit** `feat(s2f-1): 再確認算差異、變更紀錄 API 與記錄回應的變更摘要`

### Task 7: 被追溯列的參照欄位鎖 `TracedLineFieldLocked`（T-F9a、T-F9b）

**Files:**
- Modify: `backend/src/DynamicModules.Application/Dynamic/TraceService/TraceGuardStage.cs`（新增 `LineFieldLockedAsync`，在 `RunAsync` 對每個 Modified 項目呼叫；另把 `RunAsync` 的逐項目檢查抽成 `public Task<ServiceResult?> CheckAsync(IReadOnlyList<JournalEntry> merged, CancellationToken ct)`，Task 9 會重用）
- Modify: `TraceService/TraceGraph.cs`（新增 `LockedLineFieldIdsAsync`）、`TraceService/TraceMessages.cs`（新增 `LineFieldLockedAsync`）、`Common/MessageText.cs`
- Test: `tests/DynamicModules.WebAPITests/Dynamic/TracedLineFieldLockTests.cs`（新）

**Interfaces:**
- Consumes: Task 3 測試套件（`am-ship`、`am-doc-to-ship`）；Task 4、5 的變更狀態。
- Produces:
  - `TraceGraph.LockedLineFieldIdsAsync(Module lineModule, CancellationToken ct) : Task<IReadOnlySet<long>>`：本明細模組被別的模組以 `lineTrace` 追溯時，下游「由它推得或複製」的參照欄位——`derive` 的 `From` 指向本模組的欄位，以及來源明細是本模組的轉換 `Lines.Copy` 的 `From`。只收 `Type == Reference` 的欄位（設計 §5 第 3 條「判斷只看參照欄位」）。
  - `TraceMessages.LineFieldLockedAsync(int seq, IReadOnlyList<TraceDoc> downstream, I18nText fieldLabel, CancellationToken ct) : Task<MessageRef>` → `MessageText.TracedLineFieldLocked`，下游清單照 `BuildAsync`（只列可讀、最多 20、`TraceListMore`、`TraceDownstreamHidden`）。
  - 判斷：明細列 Modified、某個鎖定欄位前後值不同、`graph.DownstreamAsync(row)` 有**未取消**的下游 → 409，錯誤碼 `TracedLineFieldLocked`。`#{0}` 是該列在表頭明細依 Id 排序的序號。不分狀態：變更中、沒鎖的已確認都生效。

- [ ] **Step 1: 寫失敗測試** `TracedLineFieldLockTests`：
  - `Amending_LineWithJob_ChangeRef_409`（T-F9a 第 1 步，測試套件：列有未取消的 `am-job`，改該列 `ref`；`ref` 是 `am-doc-to-ship` 複製的參照欄位，所以被鎖；鎖定欄位集合以模組為單位，下游存在與否看任何未取消的追溯下游）→ 409，訊息逐字「#1 已經有下游「…」，不能改「…」；要換品項請把這一列數量改成 0 或取消下游，再新增一列」，下游清單是下游記錄標題（照 s2e §4.7 格式）。
  - `Amending_JobCancelled_ChangeRef_Ok`（T-F9a 第 2 步）。
  - `Amending_LineWithJob_ChangeQtyAndDue_Ok`（T-F9a 第 3 步）。
  - `BuiltIn_ConfirmedOrder_ShippedLine_ChangeItem_409`（T-F9b，開內建銷售＋庫存：`SalesRig`、`InventoryRig`，已確認訂單沒有工令、一列轉出貨單；改該列 `item` → 409；改 `qty`、`dueDate` → 200）。
  - `DownstreamNotReadable_CountedHidden`：讀不到下游的使用者看到 `TraceDownstreamHidden` 的筆數句。
- [ ] **Step 2: 跑測試確認失敗**。
- [ ] **Step 3: 實作**。
- [ ] **Step 4: 跑測試**：`TracedLineFieldLockTests`、`BuiltinTraceTotalTests`、`ConversionToleranceTests`、`IntegrationConversionTests`，全綠。
- [ ] **Step 5: Commit** `feat(s2f-1): 被下游追溯的明細列不能改推得或複製的參照欄位（TracedLineFieldLocked）`

---

## f-2 下游調和（Task 8～10）

### Task 8: 內建銷售「變更中」與生產的 `amend` 宣告（套件）

**Files:**
- Modify: `backend/apps/sales.app.json`（`formatVersion` 18、`manifest.version` 1.6.0；`order` 狀態加 `{ "option": "changing", "editable": true, "amending": { "reasonRequired": true } }`，`status` 欄位選項加 `changing` 四語；轉移 `confirmed→changing`、`shipped→changing`（`["sales","manager"]`）、`changing→confirmed`（`["sales","manager"]`）、`changing→cancelled`（`["manager"]`））
- Modify: `backend/apps/production.app.json`（`formatVersion` 18、`manifest.version` 2.5.0；`prod-order-to-workorder` 的 `trigger.from` 改 `["draft", "changing"]`、加設計 §6.4 的 `amend`）
- Test: `tests/DynamicModules.WebAPITests/Dynamic/OrderAmendTests.cs`（新；Task 9、10 續加）

**Interfaces:**
- Consumes: Task 1、3 的格式與宣告。
- Produces: 內建訂單 `changing`；`OrderAmendTests` 夾具 helper `EnterChangingAsync(long order, string reason = "客戶要求")`、`ReconfirmAsync(long order)`，沿用 `OrderToWorkorderTests` 的 `OpenAsync`、`DraftOrderAsync`、`ConfirmAsync`、`Workorders()`、`ItemsAsync()`（搬到共用的 `OrderWorkorderKit.cs`，兩個測試類別都繼承）。

- [ ] **Step 1: 改套件前 grep 既有斷言**：`grep -rn "sales-order\|prod-order-to-workorder\|\"changing\"\|1.5.0\|2.4.0" backend/tests` 與 `AppCatalogChecks`、`SeedDataTests`、`Demo` 命名空間，記下會受影響的斷言（例：升級預覽項數 `DemoStructureTests.cs:148,152`、狀態數）。
- [ ] **Step 2: 寫失敗測試** `OrderAmendTests.ChangingState_Exists_ReasonRequired`（開內建銷售：`changing` 存在、`amending.reasonRequired` 為 true；`confirmed→changing` 以 `sales` 群組可轉）與 `ShippedOrder_EnterChanging_Ok`。
- [ ] **Step 3: 改兩份套件**，跑 `AppCatalogChecks`、`AppSchemaTests`、`MesPackageTests`、`OrderToWorkorderTests`，依 Step 1 清單修正受影響的斷言（只改數字或預期，不改產品程式去配合）。
- [ ] **Step 4: 跑測試** `OrderAmendTests`，全綠。
- [ ] **Step 5: Commit** `feat(s2f-2): 銷售訂單加變更中、生產建工令事件宣告變更調和（格式 18）`

### Task 9: 調和引擎與通知（T-F13、T-F14、T-F15、T-F16a、T-F16b、T-F16c、T-F18）

**Files:**
- Create: `backend/src/DynamicModules.Domain/Events/AmendDecision.cs`、`tests/DynamicModules.DomainTests/Events/AmendDecisionTests.cs`
- Create: `backend/src/DynamicModules.Application/Dynamic/EventService/Amend/AmendReconciler.cs`、`EventService/Amend/AmendNotifier.cs`
- Modify: `EventService/EventStage.cs`（事件觸發並套用效果後，若事件有 `Amend`、`AmendmentScope.ClosedFor(entry.RecordId)` 不為 null、且這次轉移的目標＝`ClosedToOptionId` → `reconciler.ReconcileAsync`）
- Modify: `EventService/EffectApplier.cs`（新增 `internal Task<(Dictionary<string, JsonElement?> Values, ServiceResult? Error)> BuildSetValuesAsync(EffectRun run, EventEffect fx, Module target, Module lineModule, IReadOnlyDictionary<string, JsonElement?> lineValues, long itemKey, CancellationToken ct)`，包既有 `BuildValuesAsync`（`EffectApplier.cs:190-221`，回 `(Values, string? Error)`），`Error` 不是 null 時照 `UpdateAsync` 的寫法轉成 `ServiceResult.Conflict(error)` 回傳；呼叫端自己只留 `amend.set` 的欄位）
- Modify: `backend/src/DynamicModules.Domain/Entities/Dynamic/RecordHistory.cs`（`HistoryCauses.Amend = "amend"`）、`Notification.cs`（`NotificationKinds.IntegrationAmendNotice = "integrationAmendNotice"`）、`Common/MessageText.cs`
- Test: `OrderAmendTests.cs`（續）、`AmendmentTests.cs`（T-F18 用測試套件）

**Interfaces:**
- Consumes: Task 3 `EventAmend`；Task 6 `AmendmentScope.ClosedFor`、`MarkNotifyGroupsEmpty`；Task 7 `TraceGuardStage.CheckAsync`。
- Produces:
  - `AmendDecision.Decide(bool lineChanged, bool targetGoneOrCancelled, decimal? lineQtyAfter, bool hasCancelWhenZero, bool targetInUpdateWhen, bool targetUntouched) : AmendAction`；`enum AmendAction { None, Update, Cancel, NotifyChange, NotifyReopen }`。順序照設計 §6.3：沒變 → None；目標已刪或取消類 → 數量 > 0 為 NotifyReopen、否則 None；數量變 0 且有 `cancelWhenZero` → 在 `updateWhen` 為 Cancel、否則 NotifyChange；其餘 → 在 `updateWhen` 且沒被改過為 Update、否則 NotifyChange。
  - `AmendReconciler.ReconcileAsync(EffectRun run, ClosedAmendment amendment, CancellationToken ct) : Task<ServiceResult?>`：
    1. 取這個事件與效果在來源記錄上的事實（`facts.ListByEffectAsync`），每筆事實的 `ItemKey` 是來源列 Id、`TargetRecordId` 是目標。**只調和 `ItemKey` 在變更前快照裡的事實**；不在快照的（這次再確認才補建、或快照之後新加的列）略過，不更新也不通知。來源列在差異的 `Modified` 才算「列變了」；不在 `Modified` 的一律 None（刪除列因有事實已被 §5 第 2 項擋下）。
    2. 「沒被改過」：以**變更前快照**的那一列（與快照表頭當 `run.Source`）呼叫 `BuildSetValuesAsync` 算 `amend.set` 欄位，與目標目前值逐欄比（數字 decimal 比較）。新值以目前的列與表頭算。前後任一次求值回 `Error` → 原樣回傳、整個再確認回滾，不做部分更新。
    3. Update：`using cause.Enter(new HistoryCauseInfo(HistoryCauses.Amend, operation.OperationId, run.SourceRecordId))`、`using amendHistory.Enter(amendment.Row.Id)`，以 `EffectWriter.UpdateAsync(targetId, values)` 寫 `amend.set` 欄位。Cancel：同樣包裝，寫狀態欄位 `opt_{CancelWhenZero.ToState}`。寫入失敗（目標守衛、轉移不存在）→ 原樣回傳，整個再確認回滾（fail closed）。寫完對這段日誌呼叫 `TraceGuardStage.CheckAsync`（目標的追溯守衛：`TraceGuardStage` 在 Order 7 已跑過，事件寫入要補跑）。
    4. 收集 NotifyChange（目標標題、目前狀態標籤、`amend.set` 中前後算值不同的欄位與舊新值）、NotifyReopen（項次、目標模組名、目標標題）。
    5. 有要通知的 → `AmendNotifier.NotifyAsync`；群組展開後沒有人 → 不發，`amendmentScope.MarkNotifyGroupsEmpty(recordId)`。
  - `AmendNotifier.NotifyAsync(Module source, Record sourceRecord, int seq, Module target, IReadOnlyList<string> lines, IReadOnlyList<long> groupIds, long amendmentId, CancellationToken ct) : Task<bool /* 有人收到 */>`：成員用 `IPermissionRepository.ListMembershipsAsync` 依群組 Id 過濾、去重；每人一則 `Notification`：`Kind = integrationAmendNotice`、`TitleSnapshot` 為標題句、`DataJson = { "lines": [...] }`（最多 20 行，超過加 `TraceListMore` 句）、`Link = $"/dynamic/{source.Key}/{sourceRecord.Id}#amendments"`、`SourceType = "amendment"`、`SourceId = amendmentId`。文字用系統預設語系經 `IMessageCatalog` 解析。
  - `MessageText` 鍵：`AmendNoticeTitle`、`AmendNoticeItem`「{0}（{1}）：{2}」、`AmendNoticeChange`「{0} {1} → {2}」（多欄以 `ListSeparator` 串在 `{2}`）、`AmendNoticeReopen`，文字照 Global Constraints。

- [ ] **Step 1: 寫 Domain 失敗測試** `AmendDecisionTests`（一列一個 `[InlineData]`，覆蓋五種結果與 §6.3 第 1～4 條的每個分支），跑確認失敗、實作 `AmendDecision`、跑通過。
- [ ] **Step 2: 寫 API 失敗測試**（`OrderAmendTests`，內建銷售＋生產）：
  - `DraftWorkorder_FollowsQtyAndDue_HistoryCauseAmend`（T-F13）：列 10 → 12、交期延後 → 草稿工令 12、交期同步；工令歷程該兩列 `cause = "amend"`、`AmendmentId` 為這次變更。
  - `ZeroQty_DraftCancelled_ReleasedNotified`（T-F14）：一列草稿、一列已發放，兩列都改 0 → 草稿工令轉已取消；已發放不動；生管（`planner` 成員）收到 1 則 `integrationAmendNotice`，`lines` 有已發放那張「數量 10 → 0」。
  - `PlannerEdited_NotOverwritten_Notified`（T-F15）：草稿工令先被改成 6，訂單列 10 → 12 → 工令仍 6；通知行逐字「WO-…（草稿）：數量 10 → 12」（工令編號以實際值組字）。
  - `ReleasedAndRunning_OneNoticeTwoLines`（T-F16a）：兩張都不動，通知 1 則、`lines` 2 行。
  - `ZeroThenBack_NotRecreated_ReopenNotice`（T-F16b）：第 1 次歸零 → 草稿取消；第 2 次加回 5 → 工令張數不變，通知行「#1 原工令 WO-… 已取消，需重新開立」。
  - `NotifyGroupEmpty_NoError_DiffMarked`（T-F16c）：把 `planner` 群組成員清空（`IAccountRepository.SetGroupMembersAsync`），改已發放工令的列再確認 → 200、沒有通知、`GET records/{id}/amendments` 該筆 `diff.notifyGroupsEmpty = true`。
  - `MoreThanTwentyTargets_TraceListMore`：21 張已發放工令 → 通知 20 行加「…共 21 筆」句。
- [ ] **Step 3: 寫 T-F18 失敗測試**（`AmendmentTests`，測試套件）`ReconcileCancelBlocked_WholeReconfirmRollsBack`：建好後以 `Db<T>` 直接把 `am-job` 狀態流程的 `draft→cancelled` 轉移移除，列改 0 再確認 → 失敗（`WorkflowNotAllowed` 的 400 或守衛的 409，斷言非 2xx）；訂單仍在 `changing`、變更紀錄 `ClosedTime` 為 null、工令仍是草稿。另加 `ReconcileEvalError_RollsBack_NoPartialUpdate`：兩列各有草稿 `am-job`，建好後以 `Db<T>` 改寫事件 `am-confirm-job` 的定義 JSON，把 `set` 中寫 `am-job.due` 的那項換成 `formula: { expr: "qty *", side: "line" }`（`BuildValuesAsync` 的 `FormulaParser.Parse` 失敗回 `公式不正確：…`），兩列都改量再確認 → 409、訊息以「公式不正確」開頭（確認是求值錯誤，不是其他守衛）；兩張 `am-job` 的 `qty` 都沒變、變更紀錄未結束。
- [ ] **Step 4: 實作** reconciler、notifier、`EventStage` 掛點、`EffectApplier` 開放方法、常數與訊息。
- [ ] **Step 5: 跑測試**：`AmendDecisionTests`、`OrderAmendTests`、`AmendmentTests`、`OrderToWorkorderTests`、`PartnerEventTests`、`EffectsRuntimeApiTests`，全綠。
- [ ] **Step 6: Commit** `feat(s2f-2): 再確認依差異調和草稿工令、歸零取消、其餘通知生管`

### Task 10: 補建、整合暫停與夥伴版本不符（T-F17a、T-F17b、T-F17c、T-F19、T-F20、Review Focus 2、4）

**Files:**
- Test: `OrderAmendTests.cs`（續）
- Modify: 只在測試失敗揭露缺口時改 `EventStage.cs`、`EffectApplier.cs`、`AmendService/AmendmentStage.cs`（預期多數案例由既有冪等、`eachWhere`、整合調和撐住，見設計 §6.2、§10.1）

**Interfaces:**
- Consumes: Task 8 helper；Task 9 調和。

- [ ] **Step 1: 寫測試**：
  - `AddedMakeLine_CreatesOneDraft_ExistingNotRecreated`（T-F17a）：另斷言新工令的數量、交期等於新列（沒被調和再改一次），既有工令沒動，生管沒有收到通知。
  - `AddedBuyLine_NoWorkorder`（T-F17b）。
  - `AddedGoodsLine_NoSupplyType_409`（T-F17c）：錯誤碼 `EventEachValueMissing`；訂單留在 `changing`。
  - `ProductionSuspended_ReconfirmNoAdjustNoCreate_CatchUpCreatesOnly`（T-F19）：關閉生產（`CloseAsync("production")`，整合 `Suspended`）→ 變更改量並加自製列 → 再確認 200，既有工令不變、沒有新工令；重開生產、跑補連動（`POST records/{id}/catch-up`）→ 只多出新列的工令，既有工令數量仍是舊值。
  - `SalesWithoutChanging_ProductionBlocked`（T-F20）：讀 `backend/apps/sales.app.json`，用 `JsonNode` 拿掉 `changing` 狀態、選項與相關轉移、格式維持 18，照 `PartnerEventTests` 的 Blocked 案例寫法匯入後開生產 → `IntegrationStatusOf("production","fromSales") == "Blocked"`，`Reason` 非空且含 `changing`。
  - `Amending_ShipmentPostedMeanwhile_DeliveredWrites_LowerBoundRises`（Review Focus 2，加開庫存）：確認後轉出貨單（草稿）→ 進變更 → 過帳出貨單成功、訂單明細 `deliveredQty` 更新 → 把該列減到已出貨量以下 → 409。
  - `Amending_CannotConvertToShipment`：變更中 `POST` 轉換 → 被擋（`sourceStates` 只有已確認）。
  - `BuiltIn_Amending_LineWithWorkorder_ChangeItem_409`（T-F9a 內建版）：有工令的列在變更中改 `item` → 409 `TracedLineFieldLocked`（工令的品項由 `derive` 推自訂單明細的品項）；取消工令後再改 → 200。
  - `Amending_CancelWithWorkorder_Blocked_AmendmentStaysOpen`（Review Focus 4 後半）：有未取消工令的訂單從變更中轉取消 → 409（既有取消守衛），變更紀錄未結束。
  - `ReconfirmToConfirmed_AutoTransitionToShipped`（設計 §4.5 第 4 條）：已出貨訂單進變更、數量不變再確認 → 自動回到 `shipped`。
- [ ] **Step 2: 跑** `dotnet test backend/tests/DynamicModules.WebAPITests --filter "FullyQualifiedName~OrderAmendTests"`；失敗的逐一用 `superpowers:systematic-debugging` 找根因，修在上列檔案。
- [ ] **Step 3: 跑測試**：`OrderAmendTests`、`OrderToWorkorderTests`、`BuiltinTraceTotalTests`、`PartnerEventTests`、`IntegrationEventLifecycleTests`，全綠。
- [ ] **Step 4: Commit** `test(s2f-2): 變更再確認的補建、整合暫停、夥伴缺變更狀態與出貨並行`（若有產品修正用 `feat(s2f-2)` 並寫明）

---

## f-3 容許比例（Task 11～13，用測試套件；內建套件在 Task 14）

### Task 11: `toleranceField`、`defaultChain` 宣告、驗證、依賴保護與範圍守衛（T-F26a、T-F27a 的欄位部分）

**Files:**
- Modify: `backend/src/DynamicModules.Domain/ValueObjects/FieldConfig.cs`（`long? ToleranceFieldId`、`List<DefaultChainLink>? DefaultChain`、`record DefaultChainLink(long RefFieldId, bool Parent, long FieldId)`）
- Modify: `FieldService/Data/FieldRules.cs`（`LineTraceValueSettings` 加 `defaultChain`）、新 `FieldService/Data/FieldRules.Tolerance.cs`（`CheckToleranceFieldAsync`、`CheckDefaultChainAsync`、`KeepToleranceSettings`），在 `AddFieldHandler.cs:48-49,67`、`UpdateFieldHandler.cs:52,71,93` 呼叫（照 `FieldRules.LinePick.cs` 的掛法）
- Modify: `AppService/AppPackageValidator.cs`（`ConfigKeys` 加兩鍵；`CheckConfigKeys` 格式 < 18 拒絕）、`AppPackageValidator.V18.cs`（引用層：同模組 percent、`$parent` 只在明細模組、`field` 屬於 `ref` 的目標模組、型別相容）
- Modify: `TemplateService/TemplateInstantiator.cs:424-428,494-503`（延後轉換，照 `traceTotal`）、`TemplateExporter.cs:239-319`、`TemplateGraph.cs:29,74`
- Modify: `FieldService/Commands/SetFieldStatus/SetFieldStatusHandler.cs:71-76`、`DeleteService/DeletePlanner.cs:340-349`、`DeleteService/Data/DeleteResponses.cs:29`（`DeleteBlockerKind.ToleranceField`、`DefaultChain`）、`frontend/src/domain/dynamic/types.ts:680-682` 與四語 blocker 文案
- Create: `ConversionService/TolerancePercentStage.cs`（Order 9）
- Modify: `Common/MessageText.cs`
- Test: `tests/DynamicModules.WebAPITests/Dynamic/LineToleranceTests.cs`（新）；測試套件 `tests/DynamicModules.WebAPITests/Dynamic/AppTestPackagesTolerance.cs`（新）

**Interfaces:**
- Produces:
  - 欄位 config JSON：`toleranceFieldId`、`defaultChain: [{ refFieldId, parent, fieldId }]`；套件：`toleranceField: "<同模組欄位代號>"`、`defaultChain: [{ "ref": "<本模組參照欄位代號>" | "$parent.<表頭參照欄位代號>", "field": "<限定欄位或主檔符號>" }]`。
  - 驗證訊息（400）：`FieldToleranceFieldInvalid`「容許比例欄位必須是同一個模組的百分比欄位」、`FieldDefaultChainParentNotDetail`「「$parent」只能用在明細模組」、`FieldDefaultChainRefInvalid`「帶值來源「{0}」必須是本模組的參照欄位」、`FieldDefaultChainFieldInvalid`「帶值欄位「{0}」必須屬於參照的目標模組」、`FieldDefaultChainTypeMismatch`「帶值欄位「{0}」的型別與本欄位不相容」（相容判斷沿用 `fill` 對應的型別規則）。
  - 依賴保護：被 `ToleranceFieldId` 或 `DefaultChain`（`RefFieldId`、`FieldId`，含跨模組的主檔欄位）引用的欄位不能停用、刪除；訊息 `FieldUsedByTolerance`「這個欄位被「{0}」的容許比例設定引用，不能停用或刪除」。
  - `TolerancePercentStage`：「容許比例欄位」＝任一欄位的 `ToleranceFieldId` 指向的欄位，加上這些欄位的 `DefaultChain` 來源欄位（含主檔貢獻欄位）。寫入後值不符 `ConversionTolerance.IsValid` → 400，鍵掛該欄位，`TolerancePercentOutOfRange`「{0}必須介於 0 到 100，小數最多兩位」。集合每個請求算一次。
  - 測試套件 `AppTestPackagesTolerance`：主檔模組 `tl-party`（`pct` percent）、`tl-thing`（`pct` percent）；表頭 `tl-doc`（`party` 參照 `tl-party`）、明細 `tl-line`（`thing` 參照 `tl-thing`、`qty` decimal 帶 `toleranceField: "pct"`、`pct` percent 帶 `defaultChain: [{ ref: "$parent.party", field: "tl-party.pct" }, { ref: "thing", field: "tl-thing.pct" }]`、`done` 履約欄位 `traceTotal: { manual: "baseline", max: { field: "qty" } }`）；下游 `tl-out`／`tl-out-line` 與轉換 `tl-doc-to-out`（`lines.tolerancePercent` 可參數化、`fulfills: "tl-line.done"`）。函式 `Package(decimal? conversionPercent = 0, bool withTolerance = true, int formatVersion = 18)`。

- [ ] **Step 1: 寫失敗測試**（`LineToleranceTests`）：
  - `ToleranceField_NotPercent_400`、`ToleranceField_OtherModule_400`（T-F26a 第 1 步，設計器加欄位）。
  - `DefaultChain_ParentOnHeaderModule_400`（第 2 步）、`DefaultChain_TypeMismatch_400`（第 3 步）、`DefaultChain_RefNotReference_400`。
  - `DisableOrDelete_ReferencedField_Blocked`（第 4 步）：停用 `tl-line.pct`、刪除 `tl-party.pct` → 都被擋，blocker 種類正確。
  - `Format17_WithToleranceField_Rejected`、`Format17_WithDefaultChain_Rejected`（T-F27a）。
  - `TolerancePercent_OutOfRange_400`：明細 `pct = 100.5`、主檔 `pct = -1`、`pct = 5.555` 各 400；`100`、`0`、`5.25` 通過。
  - `Package_RoundTrip_KeepsToleranceAndChain`。
- [ ] **Step 2: 跑測試確認失敗**。
- [ ] **Step 3: 實作** 上列 Files。
- [ ] **Step 4: 跑測試**：`LineToleranceTests`、`FieldRules` 相關（grep `LinePick` 測試類別）、`DeletePlanner` 相關（grep `DeleteBlocker`）、`AppSchemaTests`、`TemplateInstantiator` 相關（grep），全綠。
- [ ] **Step 5: Commit** `feat(s2f-3): 欄位設定 toleranceField 與 defaultChain（驗證、依賴保護、範圍守衛）`

### Task 12: `defaultChain` 後端求值（T-F21a、T-F21b、T-F21c，用測試套件）

**Files:**
- Create: `backend/src/DynamicModules.Application/Dynamic/References/DefaultChainFill.cs`
- Create: `backend/src/DynamicModules.Domain/ValueObjects/DefaultChain.cs`（純函式）、`shared/default-chain-cases.json`、`tests/DynamicModules.DomainTests/ValueObjects/DefaultChainCasesTests.cs`
- Modify: `RecordService/RecordCreator.cs:46`、`RecordService/DetailWriter.cs:94,196`、`RecordService/Commands/UpdateRecord/UpdateRecordHandler.cs:67`（在 `fill.ApplyAsync` 之後呼叫；系統鍵併入 `systemKeys`）
- Test: `LineToleranceTests.cs`（續）

**Interfaces:**
- Consumes: Task 11 `FieldConfig.DefaultChain`。
- Produces:
  - `DefaultChain.Resolve(IReadOnlyList<JsonElement?> candidates) : JsonElement?`：第一個非空（null、Undefined、空字串都算空）；都空回 null。`shared/default-chain-cases.json`：`[{ "name": "...", "candidates": [5, 10], "expected": 5 }, ...]`，至少含 T-F21a 三案（`[5,10]→5`、`[null,10]→10`、`[null,null]→null`）與空字串案。Task 16 前端跑同一份。
  - `DefaultChainFill.ApplyAsync(Module module, Dictionary<string, JsonElement?> input, IReadOnlyDictionary<string, JsonElement?>? previous, IReadOnlyDictionary<long, IReadOnlySet<string>> validRefKeys, IReadOnlyDictionary<string, JsonElement?>? parentValues, IReadOnlySet<long> changedParentRefIds, Func<Field, bool> userCanWrite, CancellationToken ct) : Task<IReadOnlySet<string>>`（回傳寫入的系統鍵）。求值時機：新增列（`previous` 為 null）；鏈上某個本模組參照在這次請求被設定或改成另一筆；鏈上某個 `$parent` 參照的欄位 Id 在 `changedParentRefIds`。本欄位在請求裡有值且不同於保存值（使用者手改）→ 不覆蓋（「untouched」判斷照 `ReferenceFill.cs:77-85`）。讀來源照 `ReferenceFill.cs:47-71`（來源模組 Read 權限、`CanSee`，看不到當空）。
  - `DetailWriter.PrepareAsync` 增加參數 `IReadOnlySet<long> changedParentRefIds`：明細模組有 `Parent` 連結指向其中一個欄位時，把請求沒帶到的既有列也列為修改列、只寫重新求值的欄位（系統寫入）。`UpdateRecordHandler` 以表頭前後值比出 `changedParentRefIds`。

- [ ] **Step 1: 寫 Domain 失敗測試** `DefaultChainCasesTests`（讀 `shared/default-chain-cases.json`，`[Theory]` 參數用案例名），跑失敗、實作 `Resolve`、跑通過。
- [ ] **Step 2: 寫 API 失敗測試**：
  - `NewLine_PartyFive_ThingTen_TakesFive`、`NewLine_PartyEmpty_TakesThingTen`、`NewLine_BothEmpty_Blank_LimitUsesConversion`（T-F21a；最後一案再轉 `tl-doc-to-out` 驗上限用轉換比例）。
  - `ChangeThing_Reevaluates`、`ChangeThing_WithManualPctSameRequest_KeepsManual`（T-F21b）。
  - `ChangeParty_AllLinesReevaluated`、`ChangeMaster_ExistingLinesUnchanged`（T-F21c）。
  - `ConvertedLine_EvaluatedOnCreate`：轉換建出的目標明細若宣告 `defaultChain` 也求值一次（設計 §8.1「含轉換建出的列」；測試套件的 `tl-out-line` 加同樣的鏈）。
  - `NoReadOnParty_TreatedEmpty`：使用者對 `tl-party` 沒有讀取權 → 跳過第一層、取 `tl-thing`。
- [ ] **Step 3: 實作**。
- [ ] **Step 4: 跑測試**：`LineToleranceTests`、`DefaultChainCasesTests`、`ReferenceFill` 相關（grep `Fill` 測試類別）、`DetailWriter` 相關（grep），全綠。
- [ ] **Step 5: Commit** `feat(s2f-3): defaultChain 依序帶入第一個有值的來源，改參照時重新求值`

### Task 13: 有效容許比例與前後比例守衛（T-F10、T-F22a、T-F22b、T-F23、T-F26b，用測試套件）

**Files:**
- Create: `backend/src/DynamicModules.Application/Dynamic/ConversionService/TolerancePercent.cs`
- Modify: `ConversionService/ConversionQuantityStage.cs:152-171`、`TraceService/TraceTotalStage.cs:47-54`、`ConversionService/Commands/ConvertRecord/ConvertRecordHandler.cs:203-208`、`ConversionService/Queries/GetRecordConversions/GetRecordConversions.cs:96-99`、`ConversionService/Data/ConversionModels.cs:25`（`ConversionLineStatus` 加 `decimal TolerancePercent`）、`ConversionService/ConversionMessages.cs`（`BelowConverted`、`OverLimit` 帶入逐列比例）
- Modify: `SchemaService/Data/SchemaResponses.cs`、`ModuleSchemaBuilder.cs`（被 `toleranceField` 指向的欄位多 `decimal? ToleranceFallbackPercent`：同模組數量欄位作為轉換來源時的轉換比例，與 `fulfills` 指向該列履約欄位的轉換比例，取最大；沒有就 0）
- Modify: `frontend/src/domain/dynamic/types.ts:760-770`（`ConversionLineStatus.tolerancePercent`、schema 欄位 `toleranceFallbackPercent`；只改型別，畫面在 Task 16）
- Test: `LineToleranceTests.cs`（續）、`tests/DynamicModules.DomainTests/Modules/ConversionToleranceTests.cs`（續）

**Interfaces:**
- Produces:
  - `TolerancePercent.Of(Module lineModule, Field qtyField, IReadOnlyDictionary<string, JsonElement?> lineValues, decimal? fallback) : decimal?`：`qtyField.Config.ToleranceFieldId` 指向的欄位在 `lineValues` 有數值 → 用它；否則 `fallback`。所有讀比例的地方只呼叫它。
  - 轉換守衛（`ConversionQuantityStage`）：`pAfter = Of(..., 寫入後的列, lines.TolerancePercent)`、`pBefore = Of(..., 寫入前的列, lines.TolerancePercent)`；`limitAfter = Limit(qtyAfter, pAfter)`、`limitBefore = Limit(qtyBefore, pBefore)`；放行 ⇔ `afterQty <= limitAfter || (beforeQty > limitBefore && afterQty <= beforeQty && limitAfter >= limitBefore)`（設計 §8.4）。擋下時 `limitAfter < limitBefore` 回 `BelowConverted(afterQty, qtyAfter, pAfter)`，否則 `OverSourceMessageAsync`。
  - 履約守衛（`TraceTotalStage`）：`p` 改成前後各自 `Of(module, maxField, after|before, percents.GetValueOrDefault(fieldId))`，其餘條件不變。
  - `ConvertRecordHandler` 剩餘可轉量與訊息、`GetRecordConversions` 的 `MaxQuantity` 都用逐列 `Of`；`ConversionAvailability.TolerancePercent` 維持轉換本身的比例。

- [ ] **Step 1: 寫失敗測試**：
  - `LinePct5_ConversionZero_Convert105_ThenOneMore409`（T-F22a 的平台版：轉 105 成功、過帳後 `done = 105`、再轉 1 → 409）。
  - `LineBlank_ConversionTen_Convert110_Ok`（T-F22b）。
  - `Done105_Pct5_LowerTo3_Blocked_RaiseTo8_Ok`（T-F23）：改明細比例 3 → 409、8 → 200。
  - `Done10_Pct5_Qty9_6_Ok_9_5_409`（T-F10 第 1、2 步）。
  - `ManualDone_NoConversion_LinePct5_105Ok_106Blocked`（T-F26b 的平台版：`done` 手記 baseline、沒有轉換）。
  - `OverBefore_NotWorse_Allowed`：已超量的舊資料，數量與比例都不動、只改備註 → 200（政策調嚴不溯及既有資料）。
  - `Availability_PerLineTolerance`：`GET` 轉換清單每列 `tolerancePercent` 是有效比例、`maxQuantity` 依它算。
  - `Schema_ToleranceFallbackPercent`：明細 `pct` 欄位的 `toleranceFallbackPercent` 等於轉換比例。
  - Domain `ConversionToleranceTests` 加 `Limit_SeparateBeforeAfter`（前後比例不同的上限計算）。
- [ ] **Step 2: 跑測試確認失敗**。
- [ ] **Step 3: 實作**。
- [ ] **Step 4: 跑測試**：`LineToleranceTests`、`ConversionToleranceTests`（Domain 與 WebAPI 兩個）、`BuiltinTraceTotalTests`、`IntegrationConversionTests`，全綠。
- [ ] **Step 5: Commit** `feat(s2f-3): 容許比例改讀明細欄位，轉換與履約守衛前後各用自己的比例`

---

## f-4 套件、簽核、前端、Demo、手冊、官網（Task 14～18）

### Task 14: 內建採購變更與容許欄位（T-F12a、T-F12b、T-F21 內建、T-F22a、T-F24、T-F26b、T-F27b、Review Focus 5）

**Files:**
- Modify: `backend/apps/sales.app.json`（`order-line` 加 `overDeliveryPercent`（`defaultChain`：`$parent.customer` → `partner/partner.overDeliveryPercent`，再 `item` → `item/item.overDeliveryPercent`）、`qty` 加 `toleranceField: "overDeliveryPercent"`；`contributions` 往來對象 `sales` 區塊與品項區塊各加 `overDeliveryPercent`；四語）
- Modify: `backend/apps/purchase.app.json`（格式 18、1.1.0；`po` 狀態加 `changing`（同旗標）、`status` 選項四語；轉移 `confirmed→changing`（`["buyer","manager"]`）、`changing→confirmed`（`["buyer","manager"]`，`approval: { required: true, noMatch: "direct" }`）、`changing→cancelled`（`["manager"]`）；`po-line` 加 `overReceiptPercent`（鏈：`$parent.supplier` → `partner/partner.overReceiptPercent`、`item` → `item/item.overReceiptPercent`，表頭供應商欄位代號以檔內實際代號為準）、`qty` 加 `toleranceField`；`contributions` 往來對象、品項各加 `overReceiptPercent`；四語）
- Test: `tests/DynamicModules.WebAPITests/Dynamic/BuiltinAmendToleranceTests.cs`（新，`[Trait("Category", "Postgres")]`）

**Interfaces:**
- Consumes: Task 1、3、11～13；`InventoryRig` 的採購單送簽輔助（`InventoryPoApprovalScenarioTests`、`InventoryApprovalTests` 的寫法）。

- [ ] **Step 1: 改套件前 grep 既有斷言**：`grep -rn "pur-po\|po-line\|overDelivery\|overReceipt\|purchase.*1.0.0" backend/tests`、`AppCatalogChecks`、`SeedDataTests`、`Demo` 命名空間；記下受影響斷言。
- [ ] **Step 2: 寫失敗測試** `BuiltinAmendToleranceTests`：
  - `PoAmend_DirectReconfirm_NeedsSubmit_ThenApprove`（T-F12a）：總額 50000 的已確認採購單進變更、改交期 → 直接轉已確認 400 `NeedsSubmit` → 送簽、依既有金額流程同意 → 回到已確認、變更紀錄結束（`ClosedUserId` 是觸發同意的使用者）。
  - `PoAmend_BelowThreshold_DirectConfirm`（T-F12b）。
  - `PoAmend_RejectedStaysChanging_EditAndResubmit_ClosesOnce`（Review Focus 5）：內建採購流程沒有設駁回目標（`RejectTo`），駁回時記錄留在送簽來源狀態（`ApprovalActionHandlers.cs:421` 的 `rt != inst.FromOptionId` 判斷）。步驟：變更中改交期 → 送簽（總額 50000）→ 簽核中改內容 409 → 主管駁回 → 記錄仍在 `changing`、未結束變更紀錄仍是同一筆 → 改交期 → 再送簽 → 同意 → 回到已確認；`Dynamic_RecordAmendment` 這筆記錄只有 1 筆、`ClosedTime` 只被寫一次、差異含兩次改動的最終值。撤回另寫一案 `PoAmend_Withdrawn_EditAndResubmit`，不能取代本案。
  - `Order_TolerancePickup_CustomerItemBlank`（T-F21a 內建版：客戶 5／品項 10、客戶空／品項 10、都空）。
  - `OrderToShipment_LinePct5_Over105Blocked`（T-F22a 內建版，開銷售＋庫存）。
  - `PoToReceipt_LinePct3_Receive103`（T-F24，開採購＋庫存）。
  - `SalesOnly_ManualDelivered105Ok_106Blocked`（T-F26b）。
  - `Shipped10_Pct5_ReduceTo9_6_Ok_9_5_409_CompletedLineTo10_Ok`（T-F10 內建版，開銷售＋生產＋庫存）。
  - `BuiltInPackages_ImportExportRoundTrip`（T-F27b 第 1、2 步：匯入 `sales`、`purchase`、`production`、`inventory` 四份，匯出比對 `amending`、`amend`、`toleranceField`、`defaultChain` 一致）。
- [ ] **Step 3: 改兩份套件**，依 Step 1 清單修正受影響斷言。
- [ ] **Step 4: 跑測試**：`BuiltinAmendToleranceTests`、`AppCatalogChecks`、`SeedDataTests`、`InventoryApprovalTests`、`InventoryPoApprovalScenarioTests`、`OrderAmendTests`、`ConversionToleranceTests`、`Demo` 命名空間，全綠。
- [ ] **Step 5: Commit** `feat(s2f-4): 採購單變更中走原簽核、訂單與採購明細的超交超收容許 %`

### Task 15: 前端——變更流程（T-F29）

**Files:**
- Modify: `frontend/src/domain/dynamic/types.ts`（`SchemaWorkflow.states` 加 `amending`、`amendReasonRequired`；`Workflow.states` 加 `amending?: true | { reasonRequired: boolean }`；`DynamicRecord` 加 `amendment`、`amendmentCount`；`RecordHistoryEntry.cause` 加 `'amend'`、加 `amendmentSeq?`；新型別 `RecordAmendment`、`AmendmentDiff`）
- Modify: `frontend/src/domain/dynamic/workflow.ts`（`selectableStates` 排除「目前不在變更狀態時的變更狀態目標」；新 `amendTargets(workflow, state): string[]`；設計器 `setStateAmending(d, optionId, on)`：勾選同時設 `editable`；`setStateEditable` 取消時一併移除 `amending`；`buildWorkflow` 保留 `amending`；髒檢查簽名加 `amending`）
- Modify: `frontend/src/presentation/dynamic/workflow/WorkflowTab.vue`（桌機欄與手機版各一個「變更狀態」勾選，另一個「原因必填」勾選只在變更狀態時出現）
- Create: `frontend/src/presentation/dynamic/amendments/AmendReasonDialog.vue`、`RecordAmendments.vue`、`AmendmentBadge.vue`
- Modify: `frontend/src/pages/dynamic/DetailPage.vue`（`headerActions` 加 `amend-${to}`；`#badge` slot 放 `AmendmentBadge`；變更中的原因橫幅；`RecordHistory` 前放 `<RecordAmendments id="amendments">`）、`frontend/src/presentation/dynamic/history/RecordHistory.vue`（`amendmentSeq` 有值時列加「第 N 次變更」標籤；`cause.amend` 文字）、`frontend/src/services/api/dynamic-api.ts`（`recordAmendments(id, locale)`；更新記錄可帶 `amendReason`）、`frontend/src/application/dynamic/queries/records-queries.ts`（查詢 hook）
- Modify: 通知清單元件（grep `approvalNotify` 找到依種類呈現的位置）：`integrationAmendNotice` 顯示標題與 `DataJson.lines`
- Modify: `shared/i18n/{zh-TW,en-US,th,vi}/ui.json`
- Test: `frontend/src/domain/dynamic/workflow.vitest.spec.ts`（續）、`frontend/src/presentation/dynamic/amendments/AmendReasonDialog.vitest.spec.ts`、`RecordAmendments.vitest.spec.ts`、`frontend/src/pages/dynamic/DetailPage.amend.vitest.spec.ts`

**Interfaces:**
- Consumes: Task 1 schema 欄位、Task 6 API。
- Produces（i18n 鍵，繁中）：`docflow.workflow.amending.column`「變更狀態」、`docflow.workflow.amending.reasonRequired`「原因必填」、`docflow.workflow.amending.hint`「進入這個狀態時開一筆變更紀錄，再確認時記錄差異」、`dynamic.amend.badge`「變更 {n}」、`dynamic.amend.badgeOpen`「變更中（第 {n} 次）」、`dynamic.amend.reasonBanner`「變更原因：{reason}」、`dynamic.amend.dialogTitle`「進入{state}」、`dynamic.amend.reason`「變更原因」、`dynamic.amend.reasonRequired`「請填寫變更原因」、`dynamic.amend.confirm`「確定」、`dynamic.amend.title`「變更紀錄」、`dynamic.amend.card`「第 {n} 次變更」、`dynamic.amend.opened`「{user} 於 {time} 開始」、`dynamic.amend.closed`「{user} 於 {time} 確認」、`dynamic.amend.cancelledEnd`「以取消結束」、`dynamic.amend.added`「新增」、`dynamic.amend.removed`「刪除」、`dynamic.amend.masked`「（無權限）」、`dynamic.amend.noChanges`「沒有改動」、`dynamic.amend.groupsEmpty`「通知對象群組沒有成員」、`dynamic.history.cause.amend`「訂單變更自動調整」、`dynamic.history.inAmendment`「第 {n} 次變更」、`notifications.kind.integrationAmendNotice`「變更需確認」。英泰越由實作者翻。

- [ ] **Step 1: 寫失敗測試**：
  - `workflow.vitest.spec.ts`：`selectableStates_ExcludesAmendingTargets`、`amendTargets_ListsAmendingFromCurrent`、`setStateAmending_SetsEditable`、`clearEditable_ClearsAmending`、`buildWorkflow_KeepsAmendingObject`。
  - `AmendReasonDialog`：必填時空白不能送、送出事件帶原因；非必填可空白送。
  - `RecordAmendments`：兩張卡依序號、新增／刪除列標籤、`masked` 顯示「（無權限）」、`notifyGroupsEmpty` 顯示提示、390 寬度用卡片不用表格（`.claude/rules/frontend.md` 畫面通則）。
  - `DetailPage.amend`：已確認時標題列有「進入變更中」動作，按下開對話框、送出只帶狀態與 `amendReason`；`amendmentCount = 2` 顯示「變更 2」；變更中顯示「變更中（第 3 次）」與原因橫幅。
- [ ] **Step 2: 跑** `cd frontend && bunx vitest run src/domain/dynamic/workflow.vitest.spec.ts src/presentation/dynamic/amendments src/pages/dynamic/DetailPage.amend.vitest.spec.ts --maxWorkers=2` 確認失敗。
- [ ] **Step 3: 實作**（Quasar 可捲動 `column` 加 `no-wrap`；輸入框要有 `label`）。
- [ ] **Step 4: 跑** 上列 spec、`src/i18n/locales.vitest.spec.ts`、`bun run typecheck`，全綠。
- [ ] **Step 5: 本機走查**（T-F29）：`scripts/unattended/local-demo.sh` 起 Demo（Task 17 前用手動建的訂單），用 `formwright-demo-verify` skill 在四寬、兩主題走一次：轉變更中跳原因對話框、標題列標籤、變更紀錄區塊、歷程「第 N 次變更」；`rwd-check.js` 無橫向捲動。截圖存 `.tmp/implement/s2f/rwd/`。
- [ ] **Step 6: Commit** `feat(s2f-4): 前端變更流程——原因對話框、變更標籤、變更紀錄區塊、設計器變更狀態勾選`

### Task 16: 前端——容許欄位（T-F25、T-F30）

**Files:**
- Create: `frontend/src/domain/dynamic/default-chain.ts`、`default-chain.vitest.spec.ts`（跑 `shared/default-chain-cases.json`）
- Modify: `frontend/src/domain/dynamic/types.ts`（`FieldConfig` 加 `toleranceFieldId?`、`defaultChain?`）、`frontend/src/presentation/dynamic/details/DetailGrid.vue`（新增列與本列參照改變時照鏈預覽：讀來源記錄同 `fillRow`；`$parent` 連結從表頭目前值取；空白時欄位提示 `docflow.tolerance.fallbackHint` 帶 schema 的 `toleranceFallbackPercent`）、`frontend/src/presentation/dynamic/conversions/ConvertDialog.vue`（逐列顯示 `l.tolerancePercent`，`exceedsTolerance` 改看逐列比例，移除只看 `conversion.tolerancePercent` 的全域提示條件）
- Modify: `shared/i18n/*/ui.json`：`docflow.tolerance.fallbackHint`「未設定，依轉換設定 {p}%」、`docflow.convert.lineTolerance`「容許 {p}%」
- Test: `default-chain.vitest.spec.ts`、`DetailGrid.vitest.spec.ts`（續）、`ConvertDialog` spec（grep 既有 spec 檔名）

**Interfaces:**
- Produces: `resolveDefaultChain(candidates: unknown[]): unknown | null`（同後端 `DefaultChain.Resolve`）；`defaultChainPatch(field, sources, current, baseline)`（untouched 判斷同 `fillPatch`）。表頭參照改變後的整批重算以後端為準，前端存檔後重讀（見回報代做待確認）。

- [ ] **Step 1: 寫失敗測試**：`default-chain` 跑共用案例（T-F25 第 1 步）；`DetailGrid` `blankPct_ShowsFallbackHintFromSchema`（T-F25 第 2 步，比例來自 schema 假資料、不寫死）、`newRow_PreviewsChain`；`ConvertDialog` `perLineTolerance_Shown`、`exceeds_UsesLineTolerance`。
- [ ] **Step 2: 跑確認失敗**，實作，跑 spec 與 `bun run typecheck` 全綠。
- [ ] **Step 3: 本機走查**（T-F30）：往來對象表單、品項表單有「超交容許 %」「超收容許 %」；訂單、採購明細表格有欄位與空白提示；轉換對話框逐列比例。四寬、兩主題，截圖存 `.tmp/implement/s2f/rwd/`。
- [ ] **Step 4: Commit** `feat(s2f-4): 前端容許比例——明細帶入預覽、未設定提示、轉換對話框逐列比例`

### Task 17: Demo 種子、手冊、官網

**Files:**
- Modify: `backend/src/DynamicModules.Application/Dynamic/DemoService/Scenarios/MasterScenario.cs`（虛構客戶 A 超交 5%、虛構品項「螺絲」超交 10%、某供應商超收 3%，名稱沿用檔內既有虛構主檔，不新造公司名）、`OrderScenario.cs`（變更兩次的訂單：第 1 次延交期、第 2 次 10 → 12；工令已發放後改量的訂單；停在變更中、原因「客戶追加一項」、新加一列自製品未再確認）、`PurchaseScenario.cs`（一張採購單變更交期、走簽核後再確認）、`MesProductionScenario.cs`（第 2、3 項需要的工令狀態安排）
- Modify: `docs/manual.md`（訂單變更、採購變更、超交與超收容許、變更紀錄區塊；設計 §12 的已知限制，加上「列表沒有變更次數欄」；文案以畫面實際文字為準）
- Modify: `site/` 內寫到「訂單確認後不能改」或應用程式能力清單的頁面（先 `grep -rn "確認後\|不能改\|訂單" site/`；沒有就不改並在 commit 訊息註明）
- Test: `tests/DynamicModules.ApplicationTests/Dynamic/Demo/OrderAmendScenarioTests.cs`（新）

**Interfaces:**
- Consumes: Task 8、14 的套件；Demo 透過一般請求建資料，變更紀錄與通知由產品程式自然產生（設計 §13 第 3 項「種子直接寫通知」改成走真實調和，結果相同且不繞過程式；見代做待確認）。

- [ ] **Step 1: 改種子前 grep 既有斷言**：`CrmScenarioTests.cs:62`、`MesInventoryScenarioTests.cs:99,127,137`、`OrderRepairScenarioTests.cs:52`、`ShipmentScenarioTests.cs:124,137,170`、`DemoStructureTests.cs`，加上 `grep -rn "sales-order\|prod-workorder\|pur-po" backend/tests/DynamicModules.ApplicationTests/Dynamic/Demo`；列出受影響的筆數或狀態斷言。
- [ ] **Step 2: 寫失敗測試** `OrderAmendScenarioTests`：`TwiceAmendedOrder_HasTwoClosedAmendments_WorkorderFollowed`、`ReleasedWorkorderOrder_PlannerNotified`、`OrderLeftChanging_ReasonAndNewMakeLine`、`PoAmended_ThroughApproval`、`Masters_TolerancePercents`。
- [ ] **Step 3: 實作種子**（日期用相對天數），跑 `OrderAmendScenarioTests` 與 Step 1 的測試，修正受影響斷言（Demo 不變式改用「至少」或依實際劇本重算，不寫死新張數）。
- [ ] **Step 4: 寫手冊與官網**；`docs/manual.md` 的站內連結用相對路徑。
- [ ] **Step 5: 跑** `Demo` 命名空間、`SeedDataTests`；本機 Demo 走一次第 2～5 項劇本。
- [ ] **Step 6: Commit** `feat(s2f-4): Demo 示範訂單與採購變更、容許比例；手冊與官網`

### Task 18: 後段——對照驗收與回填

照 `<lifecycle 根>/skills/implement/references/after.md` 做（`<lifecycle 根>` 是已安裝的 lifecycle plugin 目錄，本計畫撰寫時為 4.3.7；Spec 欄的設計文件；`<feature>` 用 `s2f`）。

- [ ] **Step 1:** `python3 <lifecycle 根>/skills/qa-verify/scripts/spec_to_cases.py docs/superpowers/specs/2026-12-03-order-change-design.md .tmp/implement/s2f/cases.md`，exit 非 0 就回報 stderr、停止。
- [ ] **Step 2:** 逐案對到證據（測試名或走查截圖），寫 `.tmp/implement/s2f/acceptance-trace.md`；42 案用下方對照表起底。`[ui]` 案例（T-F29、T-F30）建議收尾後跑 `lifecycle:qa-verify`。有案例沒證據 → 本 task 不算完成，回報主控補做。
- [ ] **Step 3:** `docs/feature.md` 把「超交容許量（段 s2f）」「訂單變更（段 s2f）」兩項打勾、行尾加 `` `YYYY/MM/DD` ``，跑 `python3 <lifecycle 根>/scripts/feature_checklist.py docs/feature.md --write`。
- [ ] **Step 4:** `ticket.tool` 是 `github`：照 after.md 與 `<lifecycle 根>/references/feature-checklist.md`「同步票」的判定（看 `feature.md` 兩個項目尾端的票號與腳本 `--tickets` 的結果，不以 roadmap 有沒有票號決定），叫 `tickets:ticket-ops` 同步；判定沒有對應票就回報「無對應票」。roadmap s2f 列的狀態欄不在本 task 改（段上線時由 `formwright-ship` 收尾改成「✅ 已上線」），回報寫明。
- [ ] **Step 5:** 逐檔 `git add` `docs/feature.md`，commit `docs(s2f): 功能清單打勾並重算`；`.tmp/` 不進 git。回報驗收對照、清單、同步票分開宣稱。push、合併交給 `formwright-ship`。

---

## 驗收案例對照表

| 案例 | Task | 測試或證據 |
|---|---|---|
| T-F1 | 1 | `WorkflowAmendingRuleTests`、`AppFormat18Tests.DesignerSave_*` |
| T-F2 | 4、5、6 | `Enter_WithReason_SeqOneSnapshotAllLines`、`Amending_EditHeaderLinesAddRow_Ok`、`Reconfirm_DiffHasHeaderModifiedAdded_CountOne` |
| T-F3 | 4 | `Enter_ReasonRequired_Blank_400`、`Enter_AmendingTrue_BlankReason_Ok` |
| T-F4 | 4 | `Enter_WithOtherFieldChange_400` |
| T-F5 | 4 | `Enter_WithFactsOfEventWithoutAmend_409` |
| T-F6 | 5 | `Confirmed_WithFacts_EditNote_409`、`Amending_EditHeaderLinesAddRow_Ok`、`Amending_QtyChange_RecomputesAmountAndTotal` |
| T-F7 | 2、4 | `RecordAmendmentRepositoryTests`、`Enter_Concurrent_OneWins`（雙跑） |
| T-F8b | 5 | `Amending_Attachment_UploadAndDelete_Ok_ThenConfirmed_409`、`LedgerModuleRecord_Attachment_StillBlocked` |
| T-F8 | 6 | `Amendments_PricingHidden_Masked` |
| T-F9a | 7、10 | `Amending_LineWithJob_ChangeRef_409`、`Amending_JobCancelled_ChangeRef_Ok`、`Amending_LineWithJob_ChangeQtyAndDue_Ok`、`BuiltIn_Amending_LineWithWorkorder_ChangeItem_409` |
| T-F9b | 7 | `BuiltIn_ConfirmedOrder_ShippedLine_ChangeItem_409` |
| T-F10 | 13、14 | `Done10_Pct5_Qty9_6_Ok_9_5_409`、`Shipped10_Pct5_ReduceTo9_6_Ok_9_5_409_CompletedLineTo10_Ok` |
| T-F11 | 5 | `Amending_DeleteLines` |
| T-F12a | 14 | `PoAmend_DirectReconfirm_NeedsSubmit_ThenApprove` |
| T-F12b | 14 | `PoAmend_BelowThreshold_DirectConfirm` |
| T-F13 | 9 | `DraftWorkorder_FollowsQtyAndDue_HistoryCauseAmend` |
| T-F14 | 9 | `ZeroQty_DraftCancelled_ReleasedNotified` |
| T-F15 | 9 | `PlannerEdited_NotOverwritten_Notified` |
| T-F16a | 9 | `ReleasedAndRunning_OneNoticeTwoLines` |
| T-F16c | 9 | `NotifyGroupEmpty_NoError_DiffMarked` |
| T-F16b | 9 | `ZeroThenBack_NotRecreated_ReopenNotice` |
| T-F17a | 10 | `AddedMakeLine_CreatesOneDraft_ExistingNotRecreated` |
| T-F17b | 10 | `AddedBuyLine_NoWorkorder` |
| T-F17c | 10 | `AddedGoodsLine_NoSupplyType_409` |
| T-F18 | 9 | `ReconcileCancelBlocked_WholeReconfirmRollsBack` |
| T-F19 | 10 | `ProductionSuspended_ReconfirmNoAdjustNoCreate_CatchUpCreatesOnly` |
| T-F20 | 10 | `SalesWithoutChanging_ProductionBlocked` |
| T-F21a | 12、14 | `NewLine_*`、`Order_TolerancePickup_CustomerItemBlank` |
| T-F21b | 12 | `ChangeThing_Reevaluates`、`ChangeThing_WithManualPctSameRequest_KeepsManual` |
| T-F21c | 12 | `ChangeParty_AllLinesReevaluated`、`ChangeMaster_ExistingLinesUnchanged` |
| T-F22a | 13、14 | `LinePct5_ConversionZero_Convert105_ThenOneMore409`、`OrderToShipment_LinePct5_Over105Blocked` |
| T-F22b | 13 | `LineBlank_ConversionTen_Convert110_Ok` |
| T-F23 | 13 | `Done105_Pct5_LowerTo3_Blocked_RaiseTo8_Ok` |
| T-F24 | 14 | `PoToReceipt_LinePct3_Receive103` |
| T-F25 | 12、16 | `DefaultChainCasesTests`、`default-chain.vitest.spec.ts`、`blankPct_ShowsFallbackHintFromSchema` |
| T-F26a | 11 | `ToleranceField_*_400`、`DefaultChain_*_400`、`DisableOrDelete_ReferencedField_Blocked` |
| T-F26b | 13、14 | `ManualDone_NoConversion_LinePct5_105Ok_106Blocked`、`SalesOnly_ManualDelivered105Ok_106Blocked` |
| T-F27a | 1、3、11 | `Format17_WithAmending_Rejected`、`Format17_WithAmend_Rejected`、`Format17_WithToleranceField_Rejected`、`Format17_WithDefaultChain_Rejected` |
| T-F27b | 3、14 | `EditorSave_WithoutAmend_KeepsStored`、`BuiltInPackages_ImportExportRoundTrip` |
| T-F28 | 4、6 | `EmptySystem_TempModule_EnterAndReconfirm` |
| T-F29 | 15 | vitest 三份＋四寬走查截圖 |
| T-F30 | 16 | vitest＋四寬走查截圖 |

## 平行與共用檔

- 依賴順序：1 → 2 → 3 → 4 → 5 → 6 → 7；8 → 9 → 10（8 需要 1、3）；11 → 12 → 13（11 需要 1 的 V18 檔）；14 需要 8、11～13；15 需要 6；16 需要 13；17 需要 14～16；18 最後。
- 可平行：f-3（Task 11～13）與 f-1 的 Task 4～7、f-2 的 Task 9～10 程式落點不同，可在另一個 worktree 平行。共用檔（合併時注意）：`Common/MessageText.cs`（兩邊都追加鍵）、`AppService/AppPackageValidator.V18.cs`、`AppPackageValidator.cs`、`backend/apps/app.schema.json`、`UpdateRecordHandler.cs`（Task 4、5 與 Task 12）、`DetailWriter.cs`（Task 12）、`frontend/src/domain/dynamic/types.ts`（Task 13、15、16）、`shared/i18n/*/ui.json`（Task 11、15、16）。
- 不可平行：動 `backend/apps/*.app.json` 的 Task 8、14 依序；migration 只有 Task 2；Task 15、16 都改前端 `types.ts` 與 `ui.json`，同一 worktree 依序做。

# vg1 欄位可見性單一關卡 設計

- 日期：2026-12-29
- 狀態：定稿，2026-12-29 依設計審查修訂（M1～M16、S1～S5 全部成立）
- 票：#540（段），含 #536、#554、#547，最後一個單元含 #258；#539 已合併
- 現況基準：`main` 的 `2960052bb`。#539、fl1、s4p3、#546、#549、#550、#559 都在裡面

## 1. 目的與範圍

同一筆記錄對同一個人，不管從清單、單筆、訊息、挑選框還是事件回應看到，遮蔽結果都要一樣。現在每條路徑各自判斷，漏一條就外洩一次（#525、#539、#546、#549、#550 都是這樣補的）。

**做：**

- 新增讀者關卡，記錄的值與標題要給人看，一律從關卡拿。
- 新增架構測試：新的讀取路徑沒經過關卡，測試就失敗。
- 修掉已知的外洩位置：#536 兩項、#554 四項、#547 四項。
- 把 #539 改過的位置搬進關卡，最後處理 #258（快照欄位跟著來源欄位隱藏）。

**不做：**

- 不改權限模型與 `PermissionResolver` 既有的判斷規則（U6 只加「快照跟來源」這一條）。已關閉的模組照現行規則保留讀取。
- 不重寫報表聚合；報表維持定義層遮蔽，只把逐筆取值搬進關卡。
- 不改稽核紀錄的遮蔽。
- 不動 EF migration、`DbContext` 模型、`backend/apps/*.app.json`、套件格式號。本設計每個單元都不需要。

## 2. 使用者已決定的事

| 編號 | 決定 |
|---|---|
| V1 | 看不到容許比例的人改數量，照真實比例檢查；訊息不寫比例 |
| V2 | 看不到容許比例的人可以轉單，超過上限才擋；訊息不寫比例與上限 |
| V3 | 手選清單的條件用到看不到的欄位：不給清單並說明原因，直接呼叫也擋 |
| V4 | 一般下拉的狀態限制照常列出 |
| Q1 | 「…」只用在單據與數量看得到、只有比例（與其上限）看不到的情況 |
| Q4 | #258 併進本段，放最後一個單元 |
| Q5 | 兩條路徑遮得不一樣時，以權限設定算出的可見性為準 |

補充：

- V1～V4 是使用者 2026-12-24 的答覆；Q1、Q4、Q5 依既有規則與裁決推得，沒有另外問。
- V1 接受有心人用幾次嘗試推出接近的比例。手冊要寫：要完全保密，就連數量的修改權也收回。
- V2 取代 #525 的 403。V3 把 pb1 D-11 的從嚴做法延伸到手選。V4 在手冊寫成已知限制。
- Q1 之外的情況（單據、標題或數量看不到）沿用現有的無權句。
- Q5 有兩個既有例外不變：彙總不看資料範圍、簽核人的臨時讀取。交付說明要逐項列出畫面變化；會讓內建群組做不了事的，單獨提出來問。

## 3. 現況

### 3.1 呼叫點數字

範圍是 `backend/src/DynamicModules.Application` 與 `backend/src/DynamicModules.WebAPI` 的 `.cs`，略過 `//` 開頭的行。指令：

```bash
git grep -nE "<模式>" -- backend/src/DynamicModules.Application backend/src/DynamicModules.WebAPI \
  | grep '\.cs:' | grep -vE '^[^:]+:[0-9]+:\s*//'
```

行數取 `wc -l`，檔數取 `cut -d: -f1 | sort -u | wc -l`。

| 模式 | 行 | 檔 |
|---|---|---|
| `\bIRecordRepository\b` | 163 | 134 |
| `\.ValuesJson\b` | 231 | 94 |
| `\.CanSee\s*\(` | 96 | 54 |
| `\.InScopeAsync\s*\(` | 29 | 20 |
| `\.TitleVisibleTo\(` | 35 | 28 |
| `\bHiddenFieldIds\b` | 33 | 17 |
| `\bAuthorize(Detail)?Async\s*\(` | 135 | 71 |
| `RecordReadGate` | 43 | 24 |
| `StateEditGate` | 15 | 11 |
| `TolerancePercent` | 29 | 17 |
| `RowsScope` | 20 | 14 |

對 repository 介面方法的直接呼叫是 297 行、121 檔，模式為 `\b[rR]ecords\.(<IRecordRepository 的方法名，以 | 連接>)\(`。擴充方法（`InScopeAsync`、`ReadInScopeAsync` 等）不算在內。

這 134 檔全在 Application，WebAPI 沒有。哪些是讀者輸出、哪些是執行端，由 U0 建清單時逐檔判定；第 8 節列出已判定要搬的檔。

### 3.2 已經有的零件

關卡收編它們，不另寫一份。

| 零件 | 用途 |
|---|---|
| `RecordScopeCheck` | 範圍與取值同一次查詢、`RowsScope` |
| `DetailChain` | 根表頭到子表逐層授權與範圍 |
| `IRecordRepository.ListByRefInScopeAsync` | 帶範圍讀明細，回報有沒有列在範圍外 |
| `RecordReadGate` | 以記錄 id 進入的端點守門 |
| `StateEditGate.StatusVisibleAsync`／`RecordVisibleAsync` | 以訊息讀者判斷狀態、記錄看不看得到 |
| `ISystemIdentity.Suspend` | 暫時離開系統身分 |
| `TolerancePercent.VisibleTo` | 容許比例看不看得到 |
| `ConversionLineFilter.ReaderAccessAsync`／`ReaderMatchesAsync` | 以讀者視角判斷明細條件 |
| `MatchDisclosure`、`DeleteSourceDisclosure`、`ApprovalHiddenFields` | 各自的原操作者判斷，U4、U5 併入 |

### 3.3 查證後確認的外洩位置

1. **系統身分下訊息完全不遮。** `ConversionQuantityStage`、`TraceTotalStage`、`TraceMessages`、`AllocationSourceInUseStage` 用注入的 `IDynamicAccessGuard` 判斷讀者。處於系統身分時守衛回完整權限，訊息就帶出全部內容。分三種情境：
   - **handler 內**：事件與簽核的 `system.Enter` 只包住直接呼叫的新增、修改、刪除 handler，裡面組的訊息在系統身分下。
   - **外層寫入階段**：handler 回來後已離開系統身分，`RecordEffectsBehavior` 跑的各階段是原操作者。事件造成的取消、刪除不經過 Order 7 的追溯守衛（只看輸入段）。
   - **資料饋送**：`ApplyFeedRowHandler` 在系統身分內再 `sender.Send`，巢狀請求的全部階段都在系統身分下。
2. **比例直接寫進訊息**（#536-1）。`ConversionMessages.BelowConverted`、`OverSource` 帶比例與上限，`TraceTotalMessages.OverMax`、`HeaderOverMax` 帶由比例算出的上限。
3. **手選與履約條件用系統讀取**（#536-2）。`LinePickSelector` 的 `where`、`headerGuard`；`TraceTotalActivity.LockedAsync`（在 `TraceTotalInputs.cs`）的結果經 `DetailReader` 的 `manualTraceFields`、`editAccess` 與 400 `TraceTotalLocked` 給讀者。
4. **錯誤代碼也會洩漏**（#554）。只換訊息不換 `code`，用戶端照樣讀得到 `TraceUpstreamLocked`、`EventActionNotAllowed`。
5. **`ApprovalBackstopStage` 還有一處同類。** 除了票上的 `EventBlocked`、`TransitionBlocked`，`FieldLocked` 會回另一筆記錄的欄位鍵與名稱。
6. **`RefStateMismatch` 的實際破口。** 使用者手動送範圍外的目標，現在已經回 `RefNotFound`。還會洩漏的是系統身分寫入、轉換複製帶入的值，以及目標看得到但限制用的狀態欄位隱藏。`ConversionGuardFilter` 的留白提示點名單據，屬同類。
7. **手動動作可以探測 id。** `RunRecordActionHandler` 對看不到的記錄回 403、不存在回 404。
8. **`RowsScope` 不檢查根表頭**（#547-2）。範圍是全部或只看建立者時，子表列不回頭確認上層。
9. **沒有身分被當成看得到。** `StateEditGate` 遇到空的使用者代號直接回「看得到」。本意是排程，但遺失身分的呼叫也會走到。
10. **Schema 的 ETag 帶出比例。** `ModuleSchemaBuilder` 對全部比例欄位算退回值，明文接進 ETag，不管讀者看不看得到。
11. **其他狀態訊息。** 來源狀態不能轉換（`SourceStateMessage`，而且早於目標新增權檢查）、自動轉移的 `AutoTransitionApprovalPending`、補連動的拒絕原因。
12. **履約手填可以探測。** 條件看不到的人直接送數值，成立與否的回應不同；`TraceTotalBelowSources` 還會寫出下游合計。
13. **資料饋送的略過原因。** 帶來源鍵值與完整錯誤文字，給所有讀得到目標模組的人看，沒有再驗範圍與欄位。

### 3.4 #547 逐處查證

票上列的六處，入口多半已擋掉明細模組，走不到子表：

| 位置 | 查證結果 |
|---|---|
| `GetLightRecordsHandler`、`GetPagedRecordsHandler`、`ExportRecordsHandler`、`BoardPlanner` | 入口擋明細模組（`RecordQueryBuilder` 只有後三者呼叫） |
| `RelatedTabs`（`GetRelatedPaged`） | 入口擋明細模組 |
| `ImportPlanner` | 匯入模組本身擋明細；但用標題找參照時，明細追溯與手選來源明細的目標就是明細，要修（原先誤判為不會遇到） |
| `LookupReader` | 會遇到明細模組，要修 |
| `DefaultChainFill` | 直接授權、沒有擋明細，要修 |
| `ReportRunner` 系列 | 票上沒列，會遇到明細模組，要修 |

所以修法是改 `RowsScope` 本身，不逐處補。

**刪除會不會留下孤兒子表列**（票上要求確認）：不會。

- 刪中層明細：`DetailWriter.ApplyAsync` 同一交易呼叫 `DeleteSubRowsAsync`，軟刪它的全部子表列。
- 刪整張表頭：`AddFieldHandler`、`UpdateFieldHandler` 把明細關係欄位一律設成連帶刪除，`ReferenceDeletePlanner` 逐層往下展開到子表。上限 5 層，大於明細最多 3 層；超過就拒絕刪除，不會只刪一半。
- 明細關係欄位若沒有設連帶刪除，規劃器當成「擋住刪除」，同樣不會留下孤兒。

因此 U3 的上層檢查是防線，不是在補正常操作會出現的洞。

## 4. 做法

採「讀者關卡＋依賴邊界」：要給人看的走關卡，執行端照舊用 `IRecordRepository`，由架構測試管誰能依賴誰。

比較過的另外兩種：

- **repository 一律回受限型別**：編譯期就擋得住，但 94 檔 231 處取值要一次改完才編得過，無法分批合併。
- **回應送出前統一過濾**：改動最少，但擋不到訊息裡的數字、由隱藏值算出的上限，以及「哪幾列出現」。

代價是 fail-closed 在測試期而不是編譯期。

## 5. 介面

放在 `DynamicModules.Application/Common/Visibility/`。U0 只做第一批用得到的部分；分頁查詢到 U3 才加，指定收件人與簽核臨時讀取到 U5 才加。

### 5.1 誰在看

讀者一律是原操作者，沒有「系統」這個選項。判斷集中在 `ReaderContext`，`StateEditGate` 的訊息判斷改用它（實際寫入授權不動）：

| 情況 | 讀資料 | 組訊息 |
|---|---|---|
| 一般使用者請求 | 以他的權限 | 以他的權限 |
| 事件、簽核、自動轉移（系統身分中） | 離開系統身分，以原操作者 | 同左 |
| 排程的內部執行 | 讀不到 | 帶完整原因 |
| 資料饋送（`feed:…`） | 讀不到 | 不透露 |
| 未知（空字串、缺 Claim、背景工作漏帶身分） | 讀不到 | 不透露 |

- **排程是明確宣告的。** `ScheduledRun` 是每個 scope 一份的內部 context，只有 `EventScheduleJob` 在自己建立的 scope 裡 `Enter()`。沒有任何 DTO、HTTP 或 MCP 參數能指定它；架構測試檢查只有這一處呼叫。
- 排程的訊息只進執行紀錄，照 #550 的既有決定帶完整原因。`EventScheduleJob` 記錄時 `Message` 與欄位錯誤（`Errors`）都要記，長度上限不變。
- 離開系統身分用 `Suspend`，巢狀進入與例外都會還原。

**資料饋送的略過原因**存進資料庫後，讀得到目標模組的人都看得到，所以在**讀取時**依讀者分級（只有一個出口，舊資料也一起涵蓋）：

- 系統管理員：完整原因，和現在一樣。
- 範圍不限，而且看得到目標、查找、換算模組全部用到的欄位：看得到哪一列被略過。寫入被擋的那種只寫「「{0}」沒有寫入」（新增語系鍵 `DataFeedRowSkipped`），不帶內層錯誤文字，因為它可能提到別的模組。
- 其他人：新增語系鍵 `DataFeedSkipHidden`「有資料沒有寫入，你的權限看不到細節」，不帶來源鍵值。

審查建議在存檔前就降級。那樣系統管理員也查不到原因，所以改在讀取出口處理；存的內容只有這個出口會讀。

### 5.2 關卡

```csharp
public interface IRecordGate
{
    /// 給讀者看資料用。模組不可讀、沒有 Read、讀不到權限輸入、身分不是使用者 → null。
    Task<IModuleView?> OpenAsync(Module module, CancellationToken ct);

    /// 組訊息用。和 OpenAsync 只差在排程的內部執行：回完整可見的視圖。
    Task<IModuleView?> OpenForMessageAsync(Module module, CancellationToken ct);

    /// 組訊息用，以手上的記錄定位；範圍外、已刪除、看不到都回 null。明細列一樣適用。
    /// includeDeleted：這次寫入剛軟刪的那筆也算（簽核後盾、佔用守衛要說明的就是這筆刪除），其他地方不傳。
    Task<VisibleRecord?> SeeForMessageAsync(Module module, Record located, CancellationToken ct, bool includeDeleted = false);

    // ── U3 加 ──
    /// 以 id 進入：先定位（存在、未刪除、模組可讀、是表頭），不看權限，只交出定位；FindAsync 是「看得到這筆」。
    Task<LocatedRecord?> LocateAsync(long recordId, CancellationToken ct);
    Task<VisibleRecord?> FindAsync(long recordId, CancellationToken ct);
    /// 呼叫端已取得的表頭權限（要回 403 的讀取、讀取與列印匯出的交集、簽核臨時讀取）建的視圖。
    IModuleView With(Module header, EffectivePermissions perms);
    /// 寫入者剛寫的這筆，組新增、修改的回應；欄位照寫入者的權限遮，不查範圍。
    VisibleRecord Written(Module header, EffectivePermissions perms, Record record);

    // ── U4 加 ──
    /// 同 FindAsync，明細列一樣適用：只知道 id 的一筆，訊息要帶它的標題。
    Task<VisibleRecord?> FindAnyAsync(long recordId, CancellationToken ct);
    /// 只知道 id 的一批：每個模組授權一次、查詢一次。不存在或已刪除的不在結果裡，看不到的是 null。
    Task<IReadOnlyDictionary<long, VisibleRecord?>> FindManyAsync(IReadOnlyCollection<long> recordIds, CancellationToken ct);
    /// 看得到的表頭底下，某一列屬於哪個明細模組、排第幾；只回結構。
    Task<(Module Module, int Seq)?> LineOfAsync(VisibleRecord header, long lineId, CancellationToken ct);
    /// 呼叫端已逐層授權的視圖，明細也可以：匯出、列印、報表匯出的範圍比讀取窄。
    IModuleView With(DetailAccess access);
    /// 別的記錄指向它的那個模組要帶標題時：參照欄位、擋下刪除的來源、事件結果。明細的判準見下方。
    Task<IModuleView?> OpenReferencedAsync(Module target, bool lineTrace, bool forExport, CancellationToken ct);
    /// 明細列連回上層明細的關係欄位：上層鏈沿用讀這些列的視圖已授權的各層，只另外要目標自己的授權。
    Task<IModuleView?> OpenUpperAsync(IModuleView from, Module target, bool forExport, CancellationToken ct);
    /// 同 OpenReferencedAsync，讀取權由呼叫端判斷（簽核臨時讀取、以收件人身分組通知）；明細對每一層上層各問一次。
    Task<IModuleView?> OpenReferencedAsync(Module target, Func<Module, CancellationToken, Task<EffectivePermissions?>> readAccess, CancellationToken ct);
}

public interface IModuleView
{
    Module Module { get; }
    bool CanSee(Field field);
    bool Unrestricted { get; }      // 範圍不限（資料饋送的略過原因用）

    Task<IReadOnlyDictionary<long, RecordLookup>> ByIdsAsync(IReadOnlyCollection<long> ids, CancellationToken ct);
    Task<VisibleRows> ByRefAsync(Field refField, long refId, CancellationToken ct);

    // ── U3 加；查詢一律再套上視圖自己的範圍，呼叫端帶什麼範圍都不會變寬 ──
    Task<VisibleRecord?> ReadAsync(LocatedRecord located, CancellationToken ct);
    Task<VisibleRecord?> SameVersionAsync(LocatedRecord located, CancellationToken ct);            // 簽核臨時讀取
    Task<bool> StillReadableAsync(VisibleRecord output, bool sameVersion, CancellationToken ct);   // 組好之後再確認
    Task<VisibleRecord?> ByHostAsync(string hostKey, CancellationToken ct);
    Task<VisiblePage> PageAsync(RecordQuery query, CancellationToken ct);
    Task<VisiblePage> ByRefPageAsync(Field refField, long refId, int page, int size, CancellationToken ct);
    Task<IReadOnlyList<GroupCount>> GroupCountAsync(RecordQuery query, Field groupBy, CancellationToken ct);
    Task<RecordSetVersion> VersionAsync(RecordQuery query, CancellationToken ct);
    Task<bool> InScopeAsync(LocatedRecord located, CancellationToken ct);
    Task<IReadOnlySet<long>> InScopeIdsAsync(IReadOnlyCollection<long> ids, CancellationToken ct);
    /// 下一層明細：從上層的視圖往下開，範圍跟著連回根表頭。
    IModuleView Child(Module child, EffectivePermissions perms);
    Task<VisibleChildren> ByParentsAsync(IReadOnlyCollection<long> parentIds, CancellationToken ct);

    // ── U4 加 ──
    IModuleView OwnRows { get; }    // 直接以 id 或標題找明細列時用：另外要求列自己的建立者也符合（DetailAccess.Rows）
    IModuleView? Parent { get; }    // 明細的上一層，同一次授權、同一個範圍；明細追溯的標題要用
    /// 參照選擇器與匯入比對用的 id 與標題；標題看不到時是空的。
    Task<LightRows> LightAsync(string? keyword, int page, int size, CancellationToken ct,
        IReadOnlyList<FieldValueIn>? filters = null, IReadOnlyCollection<long>? ids = null, IReadOnlyCollection<long>? excludeIds = null);
}

public enum LookupState { Visible, Restricted, Missing }
public sealed record RecordLookup(LookupState State, VisibleRecord? Record);
public sealed record VisibleRows(IReadOnlyList<VisibleRecord> Rows, bool AnyOutside);
```

- **明細模組由關卡自己往上授權。** `OpenAsync` 以 `DetailChain` 載入到根表頭的各層、逐層授權，範圍取交集，逐層連回未刪除的根表頭。各層模組與權限存在視圖裡，呼叫端讀多筆時重用同一個視圖。還沒搬進關卡的讀取（查表、預設值鏈、報表、參照下拉）用同一份 `DetailChain.AuthorizedAsync`，拿到各層權限與列的範圍（`DetailAccess`）。
- 每個讀取方法用既有的帶範圍查詢，一次拿到範圍與值。
- **`ByRefAsync` 不能拿來探測。** 參照欄位對讀者隱藏、停用或不屬於這個模組時，當成「有列在範圍外」、不回任何列。唯一例外是明細指向表頭的關係欄位，那是結構不是資料。
- **`AnyOutside` 要從嚴處理**：呼叫端當成讀不到，不能當成正常的零筆。
- 模組狀態照現行規則：`Closed` 可讀，新增挑選與轉換另由可寫性限制；`Draft`、`Inactive` 與沒有 Read 都回 null。
- **參照指向明細時，自身授權與完整上層鏈都要成立**（U4）。一般參照、擋下刪除的來源、事件結果與預設值鏈查不到時的說明，目標是明細或子表時要有明細模組自己的讀取授權、列自己的建立者在範圍內，而且到根表頭的每一層都讀得到、未刪除，根表頭在範圍內；缺一邊就是「無權限」。匯出與列印時每一層各取讀取與列印匯出的交集。明細追溯照舊只以根表頭逐層授權。都由 `OpenReferencedAsync` 決定，呼叫端不自己挑；報表有自己的授權快照（`ReportGrants`），用同一個判準，同一個明細模組同時被一般參照與明細追溯指到時分開判（`ReportTargetKey`）。
- **刪除預覽的揭露判斷不要求明細模組自己的授權**：`DeleteSourceDisclosure` 照根表頭授權走完整上層鏈，和打開那張單據時看得到明細的判準相同；它決定的是能不能說出筆數，標題仍走上一點。
- **以表頭權限呼叫的 `With` 不能拿來讀明細。** 直接傳明細模組進去範圍是空的，一筆都讀不到；明細從表頭的視圖用 `Child` 往下開，或傳逐層授權好的 `DetailAccess`（U4）。
- **原始記錄出口 `SourceRow`（U3 的過渡）。** 到期標示與簽核（U5）等元件還收整筆 `Record`；參照標題、匯出、列印的值與金額位數在 U4 已改成收 `VisibleRecord`。`VisibleRecord` 與 `LocatedRecord` 用 internal 的 `SourceRow` 交給它們，能用的檔案列在測試專案的 `record-source-rows.txt`，只減不增；U5 把元件改成收 `VisibleRecord` 之後刪列。

### 5.3 看得到的記錄與值

```csharp
public sealed class VisibleRecord          // 建構子 internal，只有關卡能建
{
    public long Id { get; }
    public long ModuleId { get; }
    public string? Title { get; }          // 標題依賴的欄位看不到時 null
    public bool StatusVisible { get; }     // 根表頭的狀態看得到；沒有流程為 false
    public FieldValue Get(Field field);
    public IReadOnlyDictionary<string, JsonElement?> VisibleValues { get; }   // 只含看得到的啟用中欄位

    /// 由這筆記錄推得的數字要放進訊息或回應時用；dependsOn 列出全部原料欄位。
    public Disclosed Disclose(decimal value, params Field[] dependsOn);
}

public readonly record struct FieldValue
{
    public bool IsHidden { get; }
    public bool TryGet(out JsonElement? value);   // 隱藏回 false
}

public readonly record struct Disclosed           // 只能由 VisibleRecord.Disclose 建立
{
    public bool IsHidden { get; }
    public bool TryGet(out decimal value);        // 隱藏回 false
    public string Text { get; }                   // 數字或「…」
}
```

- U4 另加兩個不是欄位值的公開屬性：`ParentId`（明細所屬上層的 id，只是結構；上層的標題要從上層的視圖讀）與 `Deleted`（只有明說要含已刪除的讀取才會是 true）。
- **數字綁在記錄上。** 揭露只能從已通過範圍檢查的 `VisibleRecord` 發出，拿不到那筆就沒有數字可寫。
- `VisibleValues` 給既有的純函式（條件、分組）使用。呼叫前要先確認依賴的欄位都看得到；看不到的欄位不在裡面。
- 參照標題另有只給 `ReferenceResolver` 的參照欄位投影，含停用但有權看的欄位：停用只是不再填，單筆與清單的 `references` 照舊解析。`VisibleValues` 不因此放寬。
- 容許比例與上限的依賴由 `TolerancePercent.DependsOn` 統一提供，呼叫端不自己列。
- **隱藏和空白是兩件事。** 條件判斷遇到隱藏一律走「看不到」，不可以當空白，否則 `onEmpty` 會變成放行或洩漏。
- `default(FieldValue)`、`default(Disclosed)`、依賴清單是空的、不屬於這個模組的欄位、停用或已刪除的欄位，一律算隱藏。
- 「…」沿用 `CheckEvaluator` 現有的遮蔽字元。

### 5.4 執行端怎麼對人說話

- 成敗用真實值判斷，寫入結果也照真實值；回應內容（訊息、代碼、清單、可不可按）只能用關卡給的值。
- 訊息工廠裡「可能隱藏的數字」參數型別改成 `Disclosed`，傳裸 `decimal` 編不過。
- 給人選的清單（候選列、可轉列、預填值）算讀者輸出。條件欄位看不到時不評估。
- 看不到原因時，**HTTP 狀態、訊息、`code`、`params`、欄位鍵、附加資料一起換成通用的**。做法是重新建一個乾淨的 `ServiceResult`，不沿用內層結果。看得到原因的人契約不變。

通用結果只有這幾種（HTTP 與 MCP 都經 `ServiceResult`，兩邊一致）：

| 情況 | HTTP | 訊息 | code、params、欄位鍵 |
|---|---|---|---|
| 寫入被另一筆的狀態或數量擋下、履約手填無法判斷 | 409 | `RecordReadOnly` | 無 |
| 手動動作目前不能執行 | 409 | `EventActionUnavailable` | 無 |
| 來源狀態不能轉換 | 409 | `ConversionUnavailable` | 無 |
| 手選條件看不到 | 403 | `LinePickConditionHidden` | 無 |
| 記錄看不到 | 404 | 記錄不存在 | 無 |
| 參照不能選 | 400 | `RefNotFound` | 欄位鍵是使用者自己送的欄位 |

- MCP 的 403、404 照既有規則再換成通用句；AI 遮蔽的欄位（`AiMasked`）經同一份權限輸入，關卡自動適用。
- 事件把內層欄位錯誤包成一句時，只補讀者看得到的欄位名稱。
- **系統身分寫入的錯誤給原操作者看**（U4，`ErrorAudience`）：事件效果等寫入照系統身分驗證；錯誤要說出欄位名稱或值之前，改看原操作者對那筆記錄（新增的看模組，新明細列另要看得到表頭）與提到的每個欄位的可見性，有一個看不到或判斷不了就用整筆的通用訊息。真的要組錯誤時才查。沒有操作者時：排程的內部執行帶完整內容（只進執行紀錄），其他一律當成看不到。

## 6. 架構測試

放 `backend/tests/DynamicModules.ApplicationTests/Visibility/`，純反射與原始碼掃描，輕量 gate 就會跑。

- **VG-A1 讀取入口**：起點是「請求不是 `ITransactionalRequest` 的 `IRequestHandler`」、MCP 讀取工具與 Controller。沿建構子往下展開（介面取 Application 內全部實作），走得到 `IRecordRepository` 就要在「待遷移入口」清單上。經 `ISender` 轉送的不往下追，因為被送的請求自己也是起點。展開到下列邊界就停：
  - `IRecordGate`。
  - **安全邊界**：`IDynamicAccessGuard` 等，逐項附理由。邊界型別的公開成員不得回傳 `Record`，由測試檢查。
  - **只回數字或 id 的執行端計算**：`ScaleFromResolver`（金額位數）、`LookupCandidates`（查表候選），U4 列入，同樣附理由。只准狹義的計算：公開方法不回文字、不回欄位值、不組回應、不收可改的錯誤字典，由測試檢查；組回應在 `AmountScaleResponses`，錯誤訊息在 `ScaleFromCheck` 與 `LookupCandidateCheck`，走得到它們的入口照常展開。
  - **`IServiceProvider`**：既有的合法用途（備份、整合判斷）另列精確清單，附理由；清單外的入口走到它就失敗。記錄 repository 與服務定位器分開收集：走到 repository 之後繼續走完整張圖，待遷移清單只豁免 repository，清單外的定位器一律要空。
  - Controller 用原始碼掃描，涵蓋主要建構子、一般建構子、動作參數的 `[FromServices]` 與 `RequestServices`，只准拿轉送用的幾種型別。
- **VG-A2 原始碼清單**：每個提到 `IRecordRepository`，或呼叫 `IDeletionRepository.ListRecordsWithKeysAsync`（同樣交出整筆記錄）的檔案都要在清單上，分類為 `gate`（關卡與安全邊界）、`execute`（執行端）、`pending`（待遷移），附一行理由；`pending` 另寫由哪個單元處理。漏列、多列、理由空白都失敗。另有一條測試列出記錄 repository 以外還有哪些 repository 方法交得出記錄，新增一個就要決定由誰管。
- **VG-A3 只減不增**：U0 凍結一份待遷移基準（入口型別與檔案）。目前的待遷移項目必須是基準的子集合，比對的是項目本身，不是筆數；刪一筆舊的、加一筆新的會失敗。U6 後兩份都是空的。
- **VG-A4 型別**：`VisibleRecord` 沒有公開建構子、沒有 `ValuesJson`、公開成員不回傳 `Record`；第 8 節列出的訊息工廠，指定參數的型別是 `Disclosed`；只有 `EventScheduleJob` 進入 `ScheduledRun`。

VG-A1 的清單單位是入口型別，VG-A2 是檔案，兩份分開管。`execute` 檔案裡新增讀取 handler，仍會被 VG-A1 抓到。執行端的計算元件（例如已轉量帳本）只回數字或 id，U3 起可列為邊界，同樣要附理由並受「不得回傳 `Record`」檢查，所以 U6 能清空待遷移。

清單放測試專案的資料檔，理由的寫法照 `AuditCoverageTests` 的白名單。

擋不到的，靠清單理由與審查自查表：

- 分類為 `execute` 的檔案直接把 `record.Title` 塞進訊息。U6 把執行與組訊息混在一起的檔案拆開，縮小這塊。
- 已經是 `pending` 的檔案再多加一處讀取：清單的單位是檔案，不是呼叫點。
- 標成交易的請求（新增、修改、轉換、簽核動作）不是 VG-A1 的起點，它們回應裡的讀取只由 VG-A2 的檔案分類管。

## 7. 外洩位置的處理規則

### 7.1 數量守衛的訊息（#536-1、V1、Q1）

讀者以 `SeeForMessageAsync` 判斷表頭與明細列，兩筆都看得到才往下看欄位。

| 讀者看得到什麼 | 改小來源數量 | 目標數量超過來源 |
|---|---|---|
| 全部 | 現行句子 | 現行句子 |
| 只有比例看不到 | `ConversionBelowLimit`，比例「…」 | `ConversionOverSourceTolerance`，比例與上限「…」 |
| 單據、標題或數量看不到 | `ConversionOverSourceHidden` | `ConversionOverSourceHidden` |

- 比例看不到時，**不管實際是 5%、0 還是空白，都用同一句**。否則換句子本身就透露有沒有設比例。
- 履約上限 `TraceTotalOverMax`、`TraceTotalHeaderOverMax`：上限由數量欄位與容許比例欄位算出，比例看不到時上限寫「…」；其他看不到的情況沿用 `TraceTotalBoundHidden`。
- 履約欄位的人工輸入低於來源合計（`TraceTotalBelowSources`）：合計也是受保護的數字，履約欄位看不到時沿用 `TraceTotalBoundHidden`。
- 佔用守衛（`AllocationSourceInUseStage`）：明細列看不到、或被改的維度欄位看不到時，回通用的 `RecordReadOnly`，不帶列 id、欄位名稱與代碼。列看得到、只有數量看不到時照現行的無數量句。

### 7.2 轉單（V2）

- **轉換狀況**（`GetRecordConversions`）：比例看不到時照列明細。轉換層多一個 `toleranceHidden: true`；逐列的 `maxQuantity`、`tolerancePercent` 與轉換層的 `tolerancePercent` 省略不輸出。看得到的人沒有 `toleranceHidden`，其他欄位照舊。比例看不看得到獨立判斷：同時有別的欄位看不到、或轉換定義已失效而不列明細時，照樣不輸出比例；讀不到來源明細、找不到數量欄位時當看不到。
- **畫面**：`toleranceHidden` 時不在前端擋上限、不停用輸入、不顯示「允許超轉」提示；預填剩餘量，剩餘是 0 或負數時填 0。負數、非數字照舊在前端擋。409 只在 `code` 是 `stale` 時顯示「資料已過期」，其他照後端訊息。
- **執行轉換**：拿掉容許比例的 403，照真實上限判斷。超過時一律回 400 `errors["lines[i].quantity"]`，內容是 `ConversionOverLimit`「轉換數量超過剩餘量加允許超轉的上限」，不看實際比例是多少，也不加新的 `code`。
- **錯誤的列次**：分組建立目標時，明細錯誤的鍵 `details.{目標明細}[n]…` 的 n 是送出的 `lines` 裡的第幾列，不是組內第幾列；格式不變，子表部分不變。
- **缺欄位詢問**（`GetConversionInputs`）：比例看不到時，用「數量－已轉量大於 0」決定評估哪幾組，不用上限。
- 只拿掉容許比例這一道。數量、分組、表頭彙總、明細條件、`via` 範圍、目標新增權與寫入權的檢查全部保留。
- **範圍漏洞要一起補**（#547-1）：現在比例隱藏時會提早返回，拿掉之後那批讀者就會走到不帶範圍的明細查詢。兩個查詢同時改用關卡的 `ByRefAsync`，`AnyOutside` 時回 404，和看不到記錄相同。
- **Schema 的比例退回值**：只對讀者看得到的比例欄位計算與併進版本字串。看不到的人，本文、ETag 與條件式 GET 都不隨比例改變。

### 7.3 手選來源明細（#536-2、V3）

**條件**指三種：`headerGuard`、`where` 的欄位、`where` 的 `via` 欄位與它指向的模組。

判斷順序固定，前一步不成立就不看下一步，免得短路順序透露隱藏值：

1. **靜態依賴**：三種條件與 `match` 的來源欄位都看得到、有 `via` 目標模組的 Read。
2. **`via` 記錄的範圍**：每個有值的 `via` 都在讀者資料範圍內，不論條件成不成立、目標是否已刪除、`onEmpty` 是什麼。
3. `headerGuard`、`where`、`match` 本身。

- 第 1 步不成立：挑選端點回空清單、`total` 為 0、不給 `columns`，並在 `LineOptionPage` 新增的 `reason` 寫明原因。新增語系鍵 `LinePickConditionHidden`「沒有挑選條件欄位的檢視權限，無法選取來源明細」。
- 第 2 步不成立：那一列不列。
- 直接送 API 挑選：第 1、2 步不成立都回 403，不論那一列符不符合條件。
- **403 要貫穿所有寫入路徑**：表頭新增與修改、明細、子表、匯入都以整個請求的 403 回，不降成欄位錯誤。試算遇到也停止並回 403，不讓候選值進到後面的帶值與公式。
- **沒改的既有值不擋**，比對只採資料庫的保存值；試算請求自己帶來的「先前值」不算數。清空、凍結、沖銷鏡像、欄位可寫性、表頭 `match` 變更的檢查都照舊。
- 看不到來源模組本身（沒有 Read、標題看不到）的處理不變：空清單、不帶原因；直接送回 400。
- 系統寫入（事件、整合代填）照真實值判斷，不受影響。
- **只有系統自己產生的值才照系統身分判斷。** 人送來的值不論經哪個入口，都照送的人的可見性判斷。簽核人同意時改可編輯欄位，寫入本身用系統身分（略過唯讀與鎖定），但挑選條件、參照範圍與帶入的來源值照簽核人判斷：無法判斷條件時整個同意回 403，參照指到範圍外和不存在回同一個 400，看不到的來源值不帶入。「可略過唯讀的鍵」（`SystemKeys`）與「人送的鍵」（`ByOperator`）因此分開記。沒有開放手選的明細追溯只收系統寫的值，簽核人只要送了這個欄位就是 400，清空與送原值也一樣，所以在略過空值與相同值之前檢查。簽核人自己送的唯讀目的欄位值，在來源欄位對他隱藏而不帶入時丟掉，和一般存檔相同。代理人代簽時，用實際按下的人的權限判斷。
- **候選的顯示值沿用同一次查詢**：參照欄位的顯示文字以判斷時讀到的那份列值解析，不再用 id 重讀一次。
- 前端單選挑選框與多選對話框都要顯示 `reason`。單選走的 `toLightPage` 目前會丟掉多出來的欄位，要一起改。多選任一頁收到 `reason` 就清掉先前累積的候選與已選。

候選清單的系統身分路徑在子表時，中層用 `ListByIdsAsync`，沒確認根表頭未刪除（#547-4），同檔一併修：任一上層已刪除就不是候選。

### 7.4 履約欄位能不能手填（#536-2）

`TraceTotalActivity.LockedAsync` 依條件判斷「這一列由系統算，不能手填」。

- 給讀者的 `manualTraceFields`、`editAccess`：條件看不到時，一律列為不能手填。
- **人工輸入，讀者無法判斷條件**：一律拒絕，回通用的 409 `RecordReadOnly`，不論條件是否成立。在判斷條件與算合計之前就擋，資料不寫入。「無法判斷」指條件欄位或 `via` 欄位看不到、沒有 `via` 模組的 Read、或 `via` 記錄在範圍外。這是畫面一律不能手填的後端對應。一次送多列時，先看完全部人工輸入能不能判斷，任一列不能就回通用的 409，之後才算合計與鎖定，結果不隨列的順序改變。
- 人工輸入，讀者能判斷：照現行，鎖住時回 400 `TraceTotalLocked`。
- 讀單據時，每個履約欄位的條件定義與授權只看一次，各列 `via` 指向的記錄一次讀完，再逐列判斷（第 10 節）。
- 系統重算與事件寫入照真實值。是不是系統寫入在收集輸入當下就記下，不等到寫入階段才判斷（那時已離開系統身分）。

### 7.5 事件的逐列條件（#536-2）

`eachWhere` 是系統自動動作，照真實值執行。只改 409 `EventEachValueMissing` 的內容：

- 每一筆缺值都保留列 id、列值與缺的是哪個條件，逐筆判斷能不能揭露：來源單據與那一列都看得到、整組條件的欄位都看得到、`via` 記錄都在範圍內。看整組條件而不只看缺的那個，因為前面的條件成立與否會決定後面哪個被列出。
- **任一筆不能揭露，整組改用通用句**：新增的語系鍵 `EventEachValueMissingHidden`「自動動作「{0}」無法執行：有資料沒有設定，請洽管理員」，不寫單號、列次、筆數、模組與欄位名稱。
- `code` 保留，它只代表自動動作缺資料，不透露值。

### 7.6 狀態類訊息（#554）

| 位置 | 看得到 | 看不到 |
|---|---|---|
| 上游已鎖定（`TraceUpstreamLocked`、`TraceUpstreamLockedReduce`） | 現行句子 | 不提那一筆；都不能提時 `RecordReadOnly` |
| 手動動作（`EventActionNotAllowed`） | 現行句子 | `EventActionUnavailable` |
| 簽核守衛（`ApprovalEventBlocked`、`ApprovalTransitionBlocked`、`ApprovalFieldLocked`） | 現行句子 | `RecordReadOnly` |
| 參照狀態限制（`RefStateMismatch`） | 現行句子 | `RefNotFound` |
| 轉換留白提示（`ConvertGuardDropped`） | 現行句子 | `ConvertReferenceDropped` |
| 來源狀態不能轉換 | 現行句子 | `ConversionUnavailable` |
| 自動轉移等上游簽核（`AutoTransitionApprovalPending`） | 現行句子 | `RecordReadOnly` |

「看得到」指讀者讀得到那筆記錄，而且看得到狀態欄位；訊息提到其他欄位時，那個欄位也要看得到。參照狀態限制看的是 `refGuard` **整組**條件的欄位，不是第一個不成立的那條，因為短路順序也會透露值。

- **上游已鎖定**：只列看得到的上游。看不到的不寫筆數，因為「另有 1 筆」等於說它已結案。一筆都不能列時回通用結果。先濾掉看不到的，再套列出上限（`MaxListed`）與「還有幾筆」。`TraceUpstreamLockedReduce` 會寫出履約欄位名稱，那個欄位看不到時同樣回通用結果。
- **手動動作**：先判斷記錄，再查事件。順序是：
  1. 記錄不存在，或讀者既不能修改也看不到 → 404「記錄不存在」，不論事件代碼對不對。
  2. 沒有這個動作、模組已關閉 → 現行的 404 `EventActionNotFound`。
  3. 沒有修改權 → 403。只有修改權、沒有讀取權的人維持可以執行。
  4. 目前不允許 → 狀態與 `when` 用到的欄位都看得到時現行 409；否則 `EventActionUnavailable`「目前不能執行「{0}」」，不帶代碼。
- **簽核守衛**：看不到時不帶記錄 id、欄位鍵與欄位名稱。明細列以根表頭判斷。`ApprovalFieldLocked` 另要被鎖的欄位（或明細模組）看得到；看不到時由 400 改成通用的 409。
- **來源狀態不能轉換**：記錄頁與執行轉換都先判斷目標新增權，不論狀態看不看得到；有新增權才往下看狀態。狀態看不到時，記錄頁的原因也用同一句；轉換由 400 改成通用的 409。新增語系鍵 `ConversionUnavailable`「目前不能轉換這筆記錄」。
- **轉換留白提示**：內部仍以守衛拒絕辨識要不要留白，和對外訊息分開；留白的結果不變。新增語系鍵 `ConvertReferenceDropped`「有參照資料沒有帶過去，請檢查後自行填寫」，不提狀態、單據與欄位。目標欄位必填時，整筆照舊是 400，錯誤內容用 `RefNotFound`。操作者連那筆都看不到時不經過這裡，照現行由新增驗證以 `RefNotFound` 擋下。
- **補連動**（U5 實作）：契約和手動動作相同。先判記錄（404）再判事件；狀態不適用、條件不符、已沖銷這三種原因，只在狀態與 `when` 的欄位都看得到時區分，否則一律回 409 `EventActionUnavailable`、沒有代碼；預覽端點同樣不列原因。會不會建立照真實值判斷。
- **參照狀態限制**：`RefNotFound` 的文字「參照的資料不存在或無權選取」本來就涵蓋無權，沒有說謊。
- 下游守衛的「另有 {0} 筆你無權檢視的下游單據」不變：它只說有下游，沒說狀態。

### 7.7 子表與根表頭（#547）

- **轉換的兩個查詢**（#547-1）：見 7.2，和開放轉單同在 U1。
- **明細列的範圍**（#547-2）：明細模組一律逐層連回未刪除的根表頭，範圍不限時也一樣。原本的 `RowsScope` 是同步方法、只拿到目標模組，做不到，拆成兩個：`DetailAccess.Rows`（`DetailChain.AuthorizedAsync` 載入各層並逐層授權後的列範圍）給可能遇到明細的查表、預設值鏈、報表；`HeaderScope` 給入口已擋明細的地方，誤傳明細時是空範圍。`ThroughParent` 已刪除。非明細的表頭照舊，範圍不限就不查。任一層上層模組停用或還是草稿時，明細也讀不到，和關卡一致。範圍只看建立者時，`DetailAccess.Rows` 與報表子模組另外要求列自己的建立者也符合：這些路徑原本就比對列自己的建立者，連回表頭不能反而放寬。正式流程產生不出兩者不同的資料：明細寫入時沿用表頭的建立者、之後沒有功能會改它，既有的參照欄位也不能改成明細關係；只有繞過系統直接改資料庫才會不同（存量沒有實查）。從單據往下讀明細照舊只看表頭。
- **一層一層往下讀時的範圍**：單筆與列印讀明細、子表時，每一層都重新授權，範圍取根表頭範圍與這一層授權的交集，再逐層連回根表頭。讀取途中管理員把資料範圍收窄（例如「全部」改成「本人」）時，明細與子表都用新範圍，整份回 404；不會照開表頭時的舊範圍輸出。清單、看板、匯出、反向關聯、擴充模組整條路徑只授權一次，照那一次的範圍回完，和這一段之前相同。
- **報表目錄**（#547-3）：`GetReportCatalogHandler` 對明細目標改用 `ReportModuleLoader` 的授權方式，經根表頭逐層授權。`ReportRunner` 對子模組、帶出目標、條件用到的明細追溯欄位本身都用同一套：取根表頭的授權，不看明細模組自己的授權列；匯出時各層都要有列印匯出權。追溯的顯示標題含上一層的標題，條件用到它時上一層的標題也要看得到，否則整張擋下。同一次執行每個明細模組只授權一次，追溯標題的解析、條件判斷與帶出欄位用同一份結果；匯出時是讀取與列印匯出兩種範圍的交集。存檔不檢查條件直接參照的目標讀不讀得到：允許存檔、執行時擋下，所有參照欄位（不只明細追溯）都是這個既有規則，擋下的報表不會多露出資料。
- **明細追溯欄位的報表條件**：記錄挑選器（`records/light`）與單筆入口都不收明細，維持不放寬，所以目錄以 `refIsDetail` 標示，設計器只給「是空的」「不是空的」。改版前存下、需要挑值的條件照常執行；設計器照樣列出原運算子並顯示選了幾筆，可以改成別的或移除，改掉後不能再選回來。
- **依設計會看到比以前多的兩項**：
  1. 預設值鏈、報表目錄與參照下拉的條件值，原本看明細模組自己的授權列，現在看根表頭的授權。讀得到單據、但明細模組沒有另外授權的人，現在看得到這些值；預設值鏈的求值結果可能因此改變（改採先前被跳過的來源；反過來，失去授權的來源會改採下一順位或清空）。
  2. 根表頭的資料範圍是部門、主體人員或指派時，子表列逐層連回根表頭判斷。原本只往上連一層，拿這些條件比中層明細（中層沒有那些欄位）而一筆都不成立，現在表頭在範圍內的子表列會出現在報表、查表與預設值鏈。
- **手選**（#547-4）：見 7.3。

## 8. 實作單元

第一批是 U0、U1、U2，合起來可以獨立上線，並關掉 #536、#554。單元之間不並行，因為都會改清單檔與 `MessageText.cs`。舊路徑在搬走前原樣保留；任何單元都不放寬既有判斷，V2 除外。

檔案路徑省略 `backend/src/DynamicModules.Application/`；`Dynamic/` 下的也省略 `Dynamic/`。每個單元都會改 `Visibility/` 的清單與對應測試。

### U0 關卡與架構測試（行為不變）

- 新增 `Common/Visibility/*`（關卡、`ReaderContext`、`ScheduledRun`）；測試專案新增 `Visibility/*`、兩份清單與凍結基準。
- 改 `DependencyInjection.cs`、`WorkflowService/StateEditGate.cs`（訊息的讀者判斷改用 `ReaderContext`）、`EventService/Manual/EventScheduleJob.cs`（進入 `ScheduledRun`、記錄欄位錯誤）。
- 「行為不變」有一個例外：未知身分從看得到改成看不到。目前沒有這種入口，是防線。

### U1 守衛訊息（關 #554，#536 第 1 項，#547 第 1 項）

- 數量：`ConversionService/ConversionQuantityStage.cs`、`ConversionMessages.cs`、`TraceService/TraceTotalStage.cs`、`TraceTotalMessages.cs`、`AllocationService/AllocationSourceInUseStage.cs`
- 轉單：`ConversionService/Commands/ConvertRecord/ConvertRecordHandler.cs`、`Queries/GetRecordConversions/GetRecordConversions.cs`、`Queries/GetConversionInputs/GetConversionInputs.cs`、`Data/ConversionModels.cs`、`TolerancePercent.cs`、`SchemaService/Queries/GetModuleSchema/ModuleSchemaBuilder.cs`（退回比例的 ETag）
- 狀態：`TraceService/TraceMessages.cs`、`TraceGuardStage.cs`、`ApprovalService/ApprovalBackstopStage.cs`、`ApprovalMessages.cs`、`EventService/Manual/RecordActions.cs`、`References/ReferenceValidator.cs`、`ConversionService/ConversionGuardFilter.cs`、`WorkflowService/Auto/AutoTransitionExecutor.cs`、`EventService/EffectApplier.cs`（包裝時的欄位名稱）；`Domain/FieldTypes/Handlers/ReferenceHandler.cs`（守衛拒絕分成可說明與不可說明）
- 資料饋送：`DataFeedService/DataFeedQueries.cs`
- 共用：`Common/MessageText.cs`（新增 `EventActionUnavailable`、`ConversionUnavailable`、`ConvertReferenceDropped`、`DataFeedSkipHidden`、`DataFeedRowSkipped` 四語；移除不再使用的 `ConversionToleranceHidden`、`TraceUpstreamHidden`），`ServerTextBaseline` 的 `i525.json`、`s2e-trace.json` 一起改
- 前端：`presentation/dynamic/conversions/ConvertDialog.vue`、`domain/dynamic/conversion.ts`、`domain/dynamic/types.ts`
- 文件：`docs/manual.md`（第 11 節）
- 既有測試（只改被新裁決取代的斷言，管理者與看得到的人照舊）：`ConversionGroupByTests`（比例隱藏時不列明細、轉換 403）、`TraceGuardTests`（無權上游寫筆數）、`StateEditGate` 的空身分案例。`AllocationCoreTests.Manual` 的 `EventActionNotAllowed` 是看得到的情境，不改

### U2 條件與手選（關 #536；#547 第 4 項）

- `References/LinePickSelector.cs`、`LinePickStep.cs`、`RecordService/Queries/GetLineOptions/GetLineOptionsHandler.cs`、`ConversionService/ConversionLineFilter.cs`
- 403 的傳遞：`RecordService/RecordCreator.cs` 與它的呼叫端、`Commands/CreateRecord/CreateRecordHandler.cs`、`DetailWriter.cs`、`Queries/PreviewRow/PreviewRowHandler.cs`（只加這道拒絕，搬進關卡仍在 U4）
- `TraceService/TraceTotalInputs.cs`（`TraceTotalActivity`、輸入來源）、`TraceTotalSnapshot.cs`、`TraceTotalMessages.cs`、`RecordService/DetailReader.cs`（只改手填判斷）
- `EventService/EffectApplier.cs`、`EffectApplier.Lines.cs`（逐列條件缺值）
- `Common/MessageText.cs`（`LinePickConditionHidden`、`EventEachValueMissingHidden` 四語）
- 前端：`domain/dynamic/types.ts`、`services/api/dynamic-api.ts`、`presentation/dynamic/details/LineMultiPickDialog.vue`、單選挑選框元件
- 文件：`docs/manual.md`

### U3 記錄讀取面（關 #547）

- #547：`Common/Security/RecordScopeCheck.cs`（`RowsScope`）、`ReportService/Queries/GetReportCatalog/GetReportCatalogHandler.cs`、`ReportModuleLoader.cs`
- 搬進關卡：`RecordService/Data/RecordReadGate.cs`、`RecordResponses.cs`、`DetailReader.cs`、`RecordEditAccess.cs`、`GetRecordHandler.cs`、`GetPagedRecordsHandler.cs`、`GetRecordByHostHandler.cs`、`CreateRecordHandler.cs` 與 `UpdateRecordHandler.cs` 的回應、`RelationService/Data/RelatedTabs.cs`、`GetRelatedPagedHandler.cs`、`GetRelatedTabsHandler.cs`、`ViewService/Board/BoardPlanner.cs`、`ExportService/Queries/ExportRecords/ExportRecordsHandler.cs`、`PrintService/PrintRecordHandler.cs`、`PrintTemplateHandlers.cs`

### U4 參照與標題

- `References/ReferenceResolver.cs`、`LookupReader.cs`、`LookupHints.cs`、`LookupCandidates.cs`、`DefaultChainFill.cs`、`ScaleFromResolver.cs`
- `RecordService/Queries/GetLightRecords/GetLightRecordsHandler.cs`、`PreviewRow/PreviewRowHandler.cs`、`ImportService/ImportPlanner.cs`
- `EventService/RecordOrigin.cs`、`RecordEffects.cs`、`MatchDisclosure.cs`、`LedgerService/ReverseRecord.cs`、`TaskService/TaskAccess.cs`、`RecordService/Commands/DeleteRecord/DeleteRecordChecks.cs`、`DeleteSourceDisclosure.cs`

一併修的外洩（2026-12-31 實測成立）：讀取全部、列印匯出本人時，記錄匯出、列印、報表匯出的一般參照仍帶出範圍外單據的標題，報表條件用到它時範圍外的列也算進彙總。改成參照標題同樣要在列印匯出的範圍內（T-26）；`ExportRecordsHandler.cs`、`PrintRecordHandler.cs`、`ReportRunner.cs`、`ReportRunner.Cells.cs`。計畫執行紀錄的產出單號在匯出與列印時同樣處理（`PlanOutputText.cs`）。簽核人臨時列印只放行待簽的那一筆，它參照的其他記錄照一般列印的範圍。

- **一次報表匯出只授權一次**：能不能匯出的檢查、取數、標題、位數與前期比較共用一份（`ReportGrants`）。任何涉及的模組沒有列印匯出權就整張拒絕（帶出只走一層，定義檢查已擋下再往下的參照）；T-26 只看讀取的退回不適用報表。
- **試算的保存值**和範圍判斷是同一次帶範圍的查詢：分兩次讀，中間移出範圍又改了值時，成敗會透露範圍外的新值。
- **查表提示**要讀者看得到來源表的比對、日期與取值欄位，以及查到的那一列；以系統身分查的也一樣。取值不受影響。系統查表只用來定位來源列，讀者以自己的範圍重讀同一列、版本相同才提示，不一致就不提示，也不改挑另一筆。
- **查表提示的基準比較**（相等取基準值、不相等才查表）用到的本列欄位、參照與目標欄位都要看得到，目標記錄也要和比較時是同一個版本；少一項就不提示，不論比較結果相不相等。
- **候選與位數的驗證錯誤**照真實值擋，文字只說讀者看得到的：看不到本筆欄位時掛在整筆、用通用訊息；看得到欄位但看不到目標時不帶標題與 id。位數經參照取得時，起點的參照欄位、每一筆中繼記錄與它往下一層的參照欄位、來源記錄的標題都看得到，才附來源標題；看不到只說位數。
- **佔用可用量守衛、佔用不足與結構循環**（`AllocationGuardStage`、`EffectApplier.Allocation`、`StructureStage`）照真實值擋；維度、單位、來源單與循環節點的標題要操作者看得到才帶，看不到的寫「其他記錄」，不帶 id。標題確定要拒絕時才查，同一則訊息的一批查完。排程的內部執行照舊帶完整標題。

搬完後留在執行端的檔案：查表比對與帶值（`LookupReader`、`DefaultChainFill`、`LinePickSelector`）、刪除檢查、沖銷寫入、建任務與套用規則。它們照真實值判斷，訊息與清單的標題都經關卡。

### U5 其他讀者輸出

- `AllocationService/AvailabilityQueries.cs`、`DueMarks.cs`、`SuggestQueries.cs`
- `ReportService/ReportRunner.cs`、`ReportRunner.Cells.cs`、`StructureService/ExplodeStructure.cs`、`PeriodLockService/PeriodLockData.cs`、`LedgerService/LedgerHandlers.cs`
- `ApprovalService/` 的 `ApprovalHandlers.cs`、`ApprovalQueryHandlers.cs`、`ApprovalActionPreview.cs`、`ApprovalPreviewer.cs`、`ApprovalNotifyComposer.cs`、`ApprovalReadGrant.cs`；`Common/Security/ApprovalHiddenFields.cs`
- `AttachmentService/AttachmentHandlers.cs`、`CheckService/CheckEvaluator.cs`、`CheckHandlers.cs`、`EventService/CatchUp/CatchUpRequests.cs`、`CatchUpPlanner.cs`（契約見 7.6）、`EventService/Amend/AmendReconciler.cs`
- `RecordService/Queries/GetRecordHistory/GetRecordHistoryHandler.cs`、`AmendService/Queries/GetRecordAmendments/GetRecordAmendmentsHandler.cs`

U5 開工時盤點歷程、帳本分錄、任務、簽核實例這些「不在記錄表但帶記錄值」的來源，回給讀者的標題與欄位值都要經關卡。

### U6 收尾（關 #540、#258）

- 清空 `pending` 與凍結基準，把執行與組訊息混在一起的檔案拆開。
- #258：`Common/Security/PermissionResolver.cs`、`DynamicAccessGuard.cs`。以 `asSystem` 抄來的快照欄位，在來源欄位對讀者隱藏或讀不到時視為隱藏；過帳檢查與守衛照用真實值。
- **開工前先列影響清單**：每個內建應用程式的 `asSystem` 快照，對每個內建群組會不會變空白。`asSystem` 在會計套件最多（66 處），其次庫存（19）、生產（6）、銷售（2）、採購（1）。
- 清單要一併檢查：手選條件、轉換條件、容許比例有沒有用到這些快照。快照變隱藏後，V3 會讓那個群組整個不能手選。會讓內建群組做不了事的，先問使用者再做。

## 9. 驗收案例

共同前提：讀者 W 屬於群組 G，M 是系統管理員。「回應一致」指兩次回應的狀態碼、`code`、`params`、欄位鍵與本文相同，只扣掉 `traceId`、時間與 `rowVersion`。

### U0

- **VG-01** Given 新增一個讀取 handler 直接或間接注入 `IRecordRepository`（含加在既有 `execute` 檔案裡），When 跑架構測試，Then 失敗並指出型別與檔名；選單、備份查詢、經 MediatR 轉送的 MCP 工具不誤報。實作時真的做一次違規確認會紅，再還原。
- **VG-02** Given 清單上有一個已不使用 `IRecordRepository` 的檔案，或待遷移清單刪一筆又加一筆不在基準的，When 跑測試，Then 失敗。
- **VG-03** Given W 的權限輸入讀不到，When `OpenAsync`，Then 回 null。
- **VG-04** Given 處於事件的系統身分，When W 觸發而呼叫 `OpenAsync`，Then 看得到的欄位和系統身分外相同。
- **VG-05** Given 在 `ScheduledRun` 裡，Then `OpenAsync` 回 null、`OpenForMessageAsync` 回完整可見；Given 身分是空字串而不在 `ScheduledRun` 裡、或是 `feed:x`，Then 兩者都回 null。
- **VG-06** Given W 的範圍只含自己的記錄，When `ByIdsAsync` 查自己的、別人的、不存在的，Then 依序是 `Visible`、`Restricted`、`Missing`，後兩者沒有任何值。
- **VG-07** Given 子表列的根表頭已刪除，When 以關卡讀子表列，Then 讀不到；三層各刪一次。
- **VG-08** Given 巢狀進入系統身分，When 組訊息途中丟例外，Then 系統身分還原成進入前的層數；同一請求換讀者後，視圖不沿用前一位的結果。
- **VG-09** Given 空的依賴清單、別的模組的欄位、停用的欄位、`default` 值，When 揭露數字，Then 都是「…」；以隱藏的參照欄位查列，Then 不回列也不回筆數。
- **VG-10** Given 模組已關閉，When W 開啟視圖，Then 讀得到；草稿與停用的模組讀不到。

### U1：數量與轉單

- **VG-11** Given G 看不到容許比例，來源 100、已轉 100、比例 5%，When W 把來源改成 90，Then 409，訊息的比例是「…」，不含 5 與 94.5。
- **VG-12** Given 同 VG-11，When 比例依序改成 7%、0、空白後各重做一次，Then 四次回應一致。
- **VG-13** Given 同 VG-11，When W 改成 96，Then 存得進去（照真實比例）。
- **VG-14** Given 同 VG-11，When M 改成 90，Then 訊息含 5%（行為不變）。
- **VG-15** Given G 看不到容許比例，When W 把目標數量改成超過上限，Then 409，比例與上限都是「…」；比例改成 7%、0、空白，回應一致。
- **VG-16** Given G 看不到容許比例，When W 的出貨讓履約量超過上限，Then 訊息的上限是「…」；履約欄位在明細、在表頭各測一次。
- **VG-17** Given 事件以系統身分寫入而撞到 VG-11、VG-15、VG-16 與佔用守衛，When 由 W 觸發，Then 訊息和 W 直接寫入時的遮蔽相同。測試要確認擋下的是預期的那道守衛。
- **VG-18** Given G 看不到容許比例，When W 開轉換對話框，Then 列出明細、預填剩餘量、沒有上限與比例；回應本文不含比例與上限。改比例後回應一致。
- **VG-19** Given 同上，剩餘 0、比例 5%、數量 100，When W 轉 5，Then 成功；When 另一份相同的初始資料轉 6，Then 400 `errors["lines[0].quantity"]`、沒有 `code`。比例改成 0 時轉 6，回應一致。
- **VG-20** Given 轉換有分組且目標表頭有必填欄位，G 看不到容許比例，When W 取要補的欄位，Then 只依「還有剩餘量」的組判斷；改比例後回應一致。
- **VG-28** Given G 看不到容許比例，When 另有一項也看不到（數量、分組、表頭彙總、明細條件）或 `via` 在範圍外，Then 照舊拒絕；When 同一列在一次請求出現兩次、合計超過上限，或履約已佔量，或分組中一組失敗，Then 整筆不建立任何目標。分組失敗要走到第二組建立時才失敗，來源的已轉量不變。
- **VG-29** Given 明細比例空白、G 看不到比例欄位，When 只改轉換設定的比例，Then W 的 Schema 本文與 ETag 不變、條件式 GET 回 304；M 的 ETag 會變。
- **VG-44**（#547-1）Given 判斷完表頭之後，單據被移出 W 的範圍，When 取轉換狀況與要補的欄位，Then 不回任何明細值。

### U1：狀態類（#554）

每一案都做「看得到／狀態欄位隱藏／記錄在範圍外」三種參數；後兩種還要把隱藏的狀態換成另一個會被擋的狀態重做，回應一致。

- **VG-21**（#554-1）Given 上游處於鎖定狀態，When W 取消、刪除、改掛、沖銷下游，或寫入會減少上游履約量的單，Then 看得到時列出上游；看不到時是 `RecordReadOnly`，沒有筆數、沒有 `TraceUpstreamLocked`。履約欄位隱藏時也不出現它的名稱。
- **VG-22**（#554-1）Given 兩張上游都鎖定，W 只看得到一張，When W 取消下游，Then 訊息只有看得到的那張，不提另一張；看得到 20 張、看不到 1 張時沒有「還有幾筆」。
- **VG-23**（#554-2）Given 手動動作限定狀態，When W 在不允許的狀態直接呼叫，Then 看得到狀態時是現行句子；狀態隱藏時是 `EventActionUnavailable`、沒有 `EventActionNotAllowed`。
- **VG-24**（#554-2）Given 記錄在 W 的範圍外，When W 以存在與不存在的事件代碼呼叫手動動作，Then 都是 404，和不存在的 id 回應一致；只有修改權沒有讀取權的人仍能執行。
- **VG-25**（#554-3）Given 事件改到另一筆簽核中、需要送簽才能轉移、或鎖定欄位的記錄，When W 觸發，Then 看不到狀態、或看不到被鎖的欄位時是 409 `RecordReadOnly`，不含記錄 id、欄位鍵與名稱。被改的是明細列時以根表頭判斷。
- **VG-26**（#554-4）Given 參照欄位限定目標狀態，When 使用者直接送、或事件以系統身分帶入不符狀態的目標，Then 看得到時是 `RefStateMismatch`；看不到時是 `RefNotFound`，和目標已刪除的回應一致。守衛有多個條件（含布林）時，任一欄位看不到就算看不到，和哪一條先不成立無關。
- **VG-27**（#554-4）Given 轉換因狀態限制留白一個欄位，When W 看得到那筆、看不到它的狀態，Then 仍然留白，提示是 `ConvertReferenceDropped`，不提單據、狀態與欄位；目標欄位必填時整筆 400、內容是 `RefNotFound`。W 連那筆都看不到時照現行不留白，由新增驗證以 `RefNotFound` 擋下，和目標已刪除相同。
- **VG-30**（狀態類的其他入口）Given 來源狀態不能轉換、或自動轉移的上游正在簽核，When W 看不到狀態，Then 是通用的 409、沒有代碼；沒有目標新增權時，不論狀態看不看得到都先回那個原因（VG-87）。
- **VG-48**（資料饋送與排程）Given 饋送寫入被 400、403、409 擋下，When 範圍受限或看不到對應欄位的人讀略過原因，Then 只有 `DataFeedSkipHidden`；看得到全部欄位的非管理員沒有內層文字；系統管理員看得到完整原因。舊資料一樣。Given 排程動作失敗，Then 執行紀錄有完整原因，含欄位錯誤。
- **VG-49**（契約）Given VG-11、VG-15、VG-21 的情境，When 同一人走 HTTP 與 MCP，Then 兩邊都沒有隱藏內容；欄位只對 AI 遮蔽時，HTTP 看得到、MCP 看不到。

### U2

- **VG-31** Given 手選的條件欄位對 G 隱藏（`headerGuard`、`where` 欄位、`via` 欄位、`via` 目標模組沒有 Read，各一），When W 開挑選清單，Then 空清單、`total` 是 0、加原因；把任一列的條件值改掉，回應一致。
- **VG-32** Given 同上，When W 直接送 API 指定一列，Then 403；該列符合與不符合條件，回應一致。表頭新增、表頭修改、明細、子表、試算各一。
- **VG-33** Given `via` 指向的記錄在 W 的範圍外，When W 開清單，Then 沒有那一列；直接送 API 回 403。`headerGuard` 不符合、`onEmpty: match`、`via` 記錄已刪除時結果相同。
- **VG-34** Given 同 VG-31，單據上已有先前挑好的列，When W 只改備註，Then 存得進去；試算請求謊稱「先前值」就是要探測的那一列，Then 403。
- **VG-35** Given 同 VG-31，When 事件以系統身分代填同一欄位，Then 照真實條件判斷，結果和 M 觸發時相同。
- **VG-36** Given 履約欄位的條件對 G 隱藏，When W 開單據，Then 該欄位不在可手填清單；When 條件值改掉，回應一致。
- **VG-37** Given 同 VG-36，When W 直接送 API 手填，Then 不論真實條件成不成立都是 409 `RecordReadOnly`，回應一致，資料沒有寫入；M 手填與系統重算照舊。
- **VG-38** Given 事件的 `eachWhere` 依隱藏欄位，When W 觸發，Then 產生的列和 M 觸發時相同；缺值被擋時，訊息沒有模組、欄位名稱、單號、列次與筆數。多列缺值中只有一列看不到時，整組也是通用句；`code` 都是 `EventEachValueMissing`。
- **VG-39**（#547-4）Given 三層追溯目標的根表頭已刪除、中層還在，When 以系統身分判斷候選，Then 那一列不是候選。
- **VG-75** Given 簽核關卡的可編輯欄位含手選來源明細，條件對簽核人隱藏（`headerGuard`、`where` 欄位、`via` 欄位、`via` 模組沒有 Read），或 `via` 記錄在範圍外，When 簽核人同意（含同意並加簽）時送一列，Then 都是 403，符合與不符合條件的回應一致，單據與簽核進度都沒變；條件看得到而且符合時存得進去。
- **VG-76** Given 同一個入口，When 簽核人送一般參照、或挑選帶出他看不到的來源值，Then 沒有目標模組的讀取權、範圍外與不存在回同一個 400；看不到的來源值不寫進他看得到的欄位；唯讀的可編輯欄位照樣改得到；沒有開放手選的明細追溯一律 400。
- **VG-77** Given 履約欄位的條件經 `via` 判斷，讀者範圍是全部、本人、本部門各一，When 讀 1、2、50 列的單據（每列指向不同記錄，沒有可補連動的事件），Then 授權次數都相同，2 列與 50 列（條件組合相同）的 SQL 次數也相同。
- **VG-78** Given 同一個 scope，When 依序換讀者、進出系統身分，Then 各自重新授權，不沿用前一位的結果。
  同一個請求內授權只做一次；同一個 scope 進到下一個請求前改了授權與 `via` 的值，兩份快取都重來。
- **VG-79** Given 簽核關卡的可編輯欄位含沒有開放手選的明細追溯，When 簽核人清空它、或送原值，Then 都是 400，原值與簽核進度不變。
- **VG-80** Given 手選欄位把來源值帶到唯讀的目的欄位，來源欄位對簽核人隱藏，When 簽核人同時送挑選與目的欄位的值，Then 目的欄位的值丟掉，和一般存檔相同。
- **VG-81** Given 代理人代簽，When 他改可編輯的手選欄位，Then 用代理人自己的權限判斷，不用原簽核人的；兩種方向各測一次。
- **VG-82** Given 同一個請求，When 讀取之後改了 `via` 指向的記錄（值、負責人）再判斷，或回滾後再判斷，Then 都看當下的資料；存檔回應的 `editAccess` 也一樣。
- **VG-83** Given 一張單混合範圍內、範圍外、已刪除與空白的 `via`，When 一次讀完與逐列判斷，Then 結果相同。
- **VG-84** Given 一次手填兩列履約，一列判斷得了、一列判斷不了，When 兩種順序各送一次，Then 都是通用的 409。
- **VG-85** Given G 看不到容許比例，同時看不到數量、分組、表頭彙總、明細條件或 `via`，或轉換定義已失效，When W 取轉換清單，Then 有 `toleranceHidden`、沒有比例；改退回比例後回應一致。
- **VG-86** Given 不連續的分組，When 第二組的明細驗證失敗，Then 錯誤的列次是送出時的位置；對話框略過數量 0 的列時，錯誤仍顯示在正確的列。
- **VG-87** Given 來源狀態不能轉換、又沒有目標新增權，When 狀態看得到或看不到，Then 記錄頁與執行轉換都回沒有新增權。
- **VG-88** Given 2,000 個不同的 `via`，When 一次讀進來，Then 回傳集合正確，只有 1 次查詢。
- **VG-89** Given 轉換送出後、回應前改了某一列的數量，When 後端回那一列的錯誤，Then 不顯示在那一列。
- **VG-90** Given 子表抽屜裡試算被拒，When 關掉抽屜再開，Then 說明還在；下一次試算成功才清掉。
- **VG-40** Given 瀏覽器寬 390、820、1366、1920，When W 開單選與多選挑選框，Then 都看得到原因文字，不橫向捲動。試算回 403 時，後端的說明顯示在那一列，不跳視窗；下一次試算成功就清掉。
- **VG-53** Given 候選讀出之後，那一列被移出 W 的範圍並改了參照，When 清單組顯示文字，Then 用的是判斷當下的值，不出現新的參照標題。

### U3

- **VG-41** Given 欄位 F 對 G 隱藏，When W 走單筆、清單、明細、看板、匯出、列印、新增與修改的回應，Then 都沒有 F 的值。一張表驅動的測試，每條路徑一列。
- **VG-42** Given 查詢進行中記錄被移出 W 的範圍並改值，When 走 VG-41 的各路徑，Then 不回舊值也不回新值（用 `ScopeHookApp`）。
- **VG-43** Given M，When 走同一批請求，Then 回應和改動前一致。
- **VG-45**（#547-2）Given 子表列的根表頭已刪除，範圍為「全部」與「只看建立者」各一，When 經查表參照、預設值鏈、報表明細讀取，Then 都讀不到。
- **VG-46**（#547-3）Given W 有明細模組授權、沒有根表頭的 Read，When 取報表目錄，Then 目錄沒有那個明細目標。
- **VG-47**（#547 刪除確認）Given 三層單據，When 刪中層明細、刪整張表頭，各一次，Then 資料庫裡沒有未刪除的子表列。

### U4

- **VG-51** Given 標題欄位對 G 隱藏，When W 取參照、輕量清單、記錄來源、事件結果、沖銷連結、任務、刪除阻擋訊息，Then 都沒有標題。
- **VG-52** Given 參照目標分別在範圍外、已刪除、不存在，Then 是 `restricted`、`missing`、`missing`，和改動前一致。
- **VG-54** Given 報表的一般參照指向明細、讀者只有表頭授權，When 看欄位、帶出、條件與目錄，Then 都看不到；同一目標的明細追溯照舊；撤掉列印匯出權時整張拒絕。
- **VG-55** Given 事件效果的寫入驗證失敗，When 操作者看不到出錯的欄位、目標模組或那筆記錄，Then 錯誤只有整筆的通用訊息；只有來源看不到時說欄位、不說來源。
- **VG-56** Given 查到的列或基準目標在定位之後被改，When 組提示，Then 不提示。

### U5

- **VG-61** Given F 對 G 隱藏，When W 取可用量、到期標示、建議、結構展開、簽核清單、附件、歷程、變更紀錄、補連動，Then 不含 F 的值，也不含只由 F 推得的標示或原因。
- **VG-62** Given 同一請求先為收件人 A、再為收件人 B 組通知，Then 兩份遮蔽各自正確。

### U6

- **VG-71** Given 清單，Then 待遷移入口、`pending` 檔案與凍結基準都是空的。
- **VG-72** Given 批號效期對 G 隱藏，When W 看分配子表、列印與匯出，Then 效期快照空白；過帳過期批號仍被擋；改效期後回應一致。
- **VG-73** Given 會計套件的一個 `asSystem` 快照，它的來源欄位對 G 隱藏，When W 看同一張單，Then 快照空白，過帳檢查照用真實值。
- **VG-74** Given 內建群組的預設權限，When 比對 U6 前後每個內建應用程式的畫面，Then 變空白的欄位和開工前的影響清單一致，沒有多的。

VG-06、VG-07、VG-39、VG-42、VG-44、VG-45、VG-53、VG-77、VG-78、VG-82、VG-83、VG-88 標 `Category=Postgres`，兩種資料庫都跑。

## 10. 並行與效能

- 範圍判斷與取值同一次查詢。表頭與明細分兩次查時，下層自己再帶完整範圍，不依賴上一步的判斷。
- 範圍不限時沿用現有捷徑，直接用手上那筆，不多查。
- 權限與資料不在同一個快照：權限同時被改時，以讀到的那版為準。這是現況。逐層授權的路徑每一層取上層與這一層的交集，途中收窄時用新的（7.7）。
- 關卡不快取視圖，換讀者就重新判斷。產出單號（`PlanOutputText`）與執行紀錄遮罩（`PlanReadMask`）也每次重新判斷，因為同一個 DI scope 會連送好幾個請求（MCP 先讀再改、複製記錄），中間權限可能變了；`ConversionGrouper` 記住的參照值在任何寫入之後重讀。視圖自己帶著各層模組與權限，同一段程式要讀多筆時重用同一個視圖。`VisibleRecord` 與 `Disclosed` 不跨請求保留。
- **逐列條件的授權每個請求只算一次**：`ConversionLineFilter` 記住目前讀者對 `via` 模組的讀取權，鍵含使用者與是不是系統身分，換讀者或進出系統身分都重新授權；同一個 scope 換到下一個請求時全部清掉。讀過的 `via` 記錄值另外失效：同一請求內任何寫入或 savepoint 回滾之後就重讀，授權不重算。要逐列判斷多列時，先把各列 `via` 記錄以讀者範圍一次讀進來（單據的可手填清單、轉換清單、轉換缺欄位、手選候選、事件缺值訊息）。2,000 個不同 `via` 在 SQLite 與 PostgreSQL 實測都是 1 次查詢、3 個參數，不分批。
- **還是逐列查的**：子表逐列各自授權與查詢、讀單據時補連動選項逐列判斷「補了會不會建出東西」（每列 3 次查詢；這兩項在這一段之前就這樣）、執行轉換時逐列讀來源列、手填履約時逐列查 `via` 記錄的範圍。
- 訊息只在被擋時才組，正常寫入不增加查詢。
- `RowsScope` 改成逐層連回根表頭，會讓範圍不限的明細查詢多出 `EXISTS`。U3 要在 PostgreSQL 印出三層範圍條件與投影查詢的執行計畫，確認沒有對整張表掃描，結果寫進交付說明。
  - **實測**（2026-12-31，`RecordScopePlanTests`，表頭 2 萬、明細 4 萬、子表 8 萬筆）：原本的條件拿索引鍵去比「上層模組全部記錄的 Id 文字」，沒有索引可用，讀 25 個上層的子表要 412 ms、碰 28 萬列。改成先把索引鍵轉成 Id 再走記錄表主鍵，同時保留逐字比對（鍵補零、不是數字時照樣不成立），降到 1.5 ms、碰 401 列，全部走索引。四種讀法、兩種範圍都碰不到 2000 列，寫成測試上限。
  - 報表、清單、看板的 raw SQL（`ScopeSql`）維持原寫法：清單與看板的目標是表頭，沒有上層條件；報表的明細目標本來就要讀整個模組。
  - 記錄 Id 是 64 位元整數，索引鍵轉 Id 接受 19 位、到 `long.MaxValue` 為止；超出上限、不是純數字時不成立，不丟溢位錯誤。兩種資料庫都有測試。
- U3 對單筆（含明細與子表）、清單 50 筆、看板、匯出、列印、反向關聯、新增、修改，記下改動前後的 SQL 次數並寫成測試上限（`RecordSurfaceTests`）。**實測**（2026-12-31）兩種資料庫前後都相同，下表是 SQLite。「全部」是資料庫實際執行的查詢與寫入，含不經 EF 直接送的（Dapper），只在 SQLite 量得到；交易指令不算。PostgreSQL 只算 EF，和下表只差新增、修改：系統管理員 229、156，業務 228、158。

  | 身分 | 算法 | 單筆 | 清單 | 看板 | 看板下一頁 | 匯出 CSV、XLSX | 列印 | 關聯 | 新增 | 修改 |
  |---|---|---|---|---|---|---|---|---|---|---|
  | 系統管理員 | 只算 EF | 114 | 27 | 41 | 40 | 38 | 120 | 42 | 239 | 158 |
  | 系統管理員 | 全部 | 114 | 29 | 48 | 44 | 42 | 120 | 42 | 239 | 159 |
  | 業務 | 只算 EF | 115 | 27 | 41 | 40 | 38 | 120 | 42 | 238 | 160 |
  | 業務 | 全部 | 115 | 29 | 48 | 44 | 42 | 120 | 42 | 238 | 161 |

- U4 沿用上表的上限，另外量參照與標題的路徑（`VisibilityTitleTests`，目標 40 筆、讀者只看得到自己的、只算 EF、SQLite）。**實測**（2027-01-01）沒有一條變多：

  | 時點 | 清單參照 | 輕量清單 | 記錄來源 | 沖銷連結 | 事件結果 | 任務清單 | 匯出 CSV | 報表匯出 |
  |---|---|---|---|---|---|---|---|---|
  | 改動前 | 29 | 16 | 94 | 31 | 161 | 127 | 40 | 90 |
  | 改動後 | 29 | 16 | 94 | 31 | 83 | 49 | 40 | 57 |

  事件結果仍會逐筆查「是不是沖銷」，所以次數隨筆數成長，和之前一樣。

  PostgreSQL 執行計畫（`RecordScopePlanTests`，2027-01-01）：新增的「50 個 id 定位」走主鍵 Index Scan，碰 50 列、0.1 ms；既有各種範圍讀取也都走索引，沒有整表掃描。

## 11. 要同步的文件

設計文件已和本文件同一個 commit 更新：

- [轉換核心](2026-11-29-pb1-conversion-core-design.md) D-08（比例看不到時的訊息）、D-11（手選改為讀者視角）
- [允許超轉比例](2026-11-30-conversion-tolerance-design.md) D-05、D-07
- [訂單變更](2026-12-03-order-change-design.md) §8.2 的 #525 補充
- [訂單、工令與出貨](2026-11-11-order-workorder-shipment-design.md) §4.3 手選條件、§4.4 人工輸入、§4.7 上游守衛、§4.9 簽核中的表頭、§4.10 逐列條件、§5.5 訊息表與 T-A13
- [進銷存補強](2026-12-03-inventory-enhancement-design.md) D-55 手動動作、D-120 快照的排程
- [生產與採購規劃](2026-12-05-s4p-production-purchase-planning-design.md) D-28 缺欄位詢問

手冊 `docs/manual.md` 跟著實作改，因為它寫的是已上線的行為：

| 單元 | 要改的內容 |
|---|---|
| U1 | 改數量重驗、來源減量：補「看不到容許比例時寫…」與「要完全保密就連數量修改權也收回」 |
| U1 | 「看不到容許比例轉不了（403）」改成可以轉、超過才擋 |
| U1 | 「看不到的上游或下游只寫筆數」改成只有下游寫筆數 |
| U1 | 一般下拉的狀態限制（V4）寫成已知限制 |
| U1 | 外部資料來源的略過原因：系統管理員看完整原因，其他人依權限只看到哪一列或通用句 |
| U2 | 手選明細看不到條件欄位時的提示、履約數量看不到條件時不能手填 |
| U4 | 匯出與列印的參照標題受列印匯出範圍限制；手動任務規則的條件看不到時不能套用；報表的一般參照指向明細時要有明細自己的授權；查表提示的基準比較欄位看不到時不提示 |
| U6 | 快照欄位跟著來源欄位隱藏 |

## 12. 技術裁決

| 編號 | 裁決 | 理由 |
|---|---|---|
| T-01 | 採讀者關卡，不改 repository 回傳型別 | 能分批合併 |
| T-02 | 讀者解析集中在 `ReaderContext`，用 `Suspend` 加既有守衛 | 只留一份規則 |
| T-03 | 只有 `ScheduledRun` 帶完整原因；資料饋送與未知身分不透露 | 沿用 #550，但沒有身分不等於排程 |
| T-04 | 比例看不到時句子固定，不看實際值 | 換句子會透露有沒有設比例 |
| T-05 | 遮蔽沿用既有句子加「…」 | 不增加語系鍵，和檢查訊息一致 |
| T-06 | 比例看不到時，前端不擋上限 | 擋了就等於給出上限 |
| T-07 | 缺欄位詢問改看剩餘量 | 不能依隱藏的上限決定問什麼 |
| T-08 | 看不到原因時重建乾淨的結果，狀態碼、代碼、參數、欄位鍵一起通用化 | 任何一項不同都能分辨原因 |
| T-09 | 看不到的上游不寫筆數 | 筆數等於說它已結案 |
| T-10 | 看不到狀態的參照回 `RefNotFound` | 文字已涵蓋無權，且和已刪除分不出來 |
| T-11 | 手動動作先判記錄再查事件，看不到回 404 | 事件代碼不能拿來探測 id |
| T-12 | 讀者無法判斷條件時，人工輸入一律拒絕；系統寫入照真實值 | 成敗差異就能反推條件，V1、V2 沒有涵蓋這裡 |
| T-13 | 手選只檢查和保存值不同的值 | 看不到條件的人仍要能改其他欄位；請求自稱的先前值不可信 |
| T-14 | `RowsScope` 拆成 `DetailAccess.Rows`（明細）與 `HeaderScope`（只給表頭，遇到明細是空範圍），不逐處補條件 | 同步方法找不到根表頭；多數路徑走不到子表，走不到的地方誤用時要擋下而不是放行 |
| T-15 | 讀者與執行端的分類由 U0 逐檔判定 | 草案的分類是人工歸類，已過時 |
| T-16 | #547-1 提前到 U1 | 開放轉單會讓更多人走到那段查詢 |
| T-17 | 揭露數字只能從 `VisibleRecord` 發出 | 欄位看得到不代表那筆記錄看得到 |
| T-18 | 手選的 403 以整個請求回，不降成欄位錯誤 | 各路徑回應要一致 |
| T-19 | 饋送的略過原因在讀取出口分級 | 舊資料一起涵蓋，系統管理員仍查得到原因 |
| T-20 | 待遷移清單比對身分集合 | 只比筆數會讓新增被刪除抵銷 |
| T-21 | 簽核寫入仍用系統身分，只在驗證與帶入人送的值時暫時離開 | 略過唯讀、事件、彙總都靠系統身分；整個改用簽核人身分會讓沒有修改權的簽核人存不了 |
| T-22 | 授權快取放在逐列條件的判斷裡，不放進權限守衛 | 守衛的結果含凍結與鎖定，會隨同一請求內的寫入改變；放在讀取用的判斷裡影響最小 |
| T-23 | 日誌多記一個資料版本，寫入與回滾都加一；記錄值快取看它，授權快取看請求 | 兩份快取失效的時機不同；綁在一起會讓每次寫入後重算授權 |
| T-24 | 轉換送出期間改過數量的列不套用回來的錯誤，不鎖輸入 | 使用者可以繼續改，又不會看到講舊數量的錯誤 |
| T-25 | U3 不改參照標題、到期標示等元件，用列管的 `SourceRow` 出口接上 | 它們分屬 U4、U5，還有別的呼叫端；一起改會讓一個單元跨三段。出口的使用檔只減不增，架構測試擋新的 |
| T-26 | 匯出、列印的參照標題取讀取與列印匯出兩個範圍的交集；對目標模組完全沒有列印匯出權時只看讀取；只用於單據匯出與列印（含簽核臨時列印、產出單號），報表不適用（主控暫定，待使用者確認） | 內建套件的多數群組對品項、幣別、單位只有讀取，全擋會讓單據印不出品項名稱；報表用到完全匯不出去的模組，照舊整張擋下 |
| T-27 | 手動任務規則或它任何一個任務範本的條件用到看不到的欄位時，按鈕停用，直接呼叫套用也拒絕，訊息同「不符合條件」（主控暫定，待使用者確認） | 第 5.4 節「可不可按只能用關卡給的值」與 T-12：成敗差異就能反推條件 |

## 13. 開關組合

| 情況 | 誰負責 |
|---|---|
| 沒開任何應用程式 | 關卡照常運作，對自建模組一樣有效 |
| 來源應用程式關閉、目標開著 | 已關閉的模組保留讀取：歷史單據、標題、列印、匯出照舊；新的挑選與轉換由可寫性擋 |
| 模組是草稿或停用 | 不可讀，`OpenAsync` 回 null，訊息走無權句 |
| 整合暫停 | 守衛照 pb1 D-06 照常重驗，訊息遮蔽相同 |
| 應用程式開著、模組唯讀 | 讀取照常；寫入由既有的唯讀檢查先擋 |
| 依賴的欄位停用或已刪除 | 視為隱藏：數字「…」、清單不給 |
| 宣告了容許欄位、整列空白 | 執行端退回轉換設定的比例；看不到的人仍是同一句 |
| 沒有宣告容許欄位 | 沒有東西可隱藏，照現行句子 |
| 模組沒有流程 | 流程狀態類訊息不會發生；參照的狀態限制可以用一般下拉或布林欄位，照整組條件的欄位判斷 |

## 14. 鐵則對照

| 鐵則 | 本設計 |
|---|---|
| 1 ERP 邏輯不寫死 | 只有平台機制，沒有任何模組或應用程式代碼 |
| 2 政策可設定 | 誰看得到什麼仍由群組的欄位權限與資料範圍決定 |
| 3 兩個不相干的應用程式用得上 | 見下方 |
| 4 空系統合法 | 不依賴任何應用程式，自建模組一樣適用 |
| 5 反目標 | 沒有 DDL；讀不到就隱藏；判斷全在後端；沒有手寫頁面 |
| 6 ERP 慣例 | 見第 15 節 |

各能力的使用者（依 `backend/apps/*.app.json` 查得）：

- 狀態限制的參照：設計案件與 CRM 都有，和庫存、會計無關。
- 手選明細：會計、庫存、生產。
- 容許比例：採購、銷售。
- 手動動作：庫存、生產。

**可寫死清單**（請使用者過目）：

- 遮蔽字元「…」：沿用現有寫法。
- 隱藏時的通用訊息，以及「看不到就不透露」：安全檢查。
- 架構測試的清單、邊界與凍結基準：測試程式碼。
- 只有事件排程能帶完整診斷：安全檢查。

## 15. ERP 對照

| 本設計 | 一般 ERP 的慣例 |
|---|---|
| 欄位權限在單一出口強制 | 欄位權限設在模型或物件上，所有畫面共用，不由各畫面自己遮 |
| 超交檢查照真實容許比例，訊息不寫比例 | 容許比例是主檔或單據條件，檢查不因操作者看不到而改變 |
| 看不到比例的人仍可轉單 | 出貨、收貨人員通常看不到交易條件，但要能作業 |
| 已結案的上游擋下游取消 | 結案單據要先重開才能改相關單據 |
| 批號效期快照跟著批號主檔隱藏 | 同一份資料在主檔與單據上的權限一致 |

右欄是一般認知，本次沒有逐一查各家官方文件。

不新增主檔或單據，[ERP 資料模型](2026-11-10-erp-data-model-design.md) 不變；沒有和既有應用程式重複的主檔。

## 16. 風險與已知限制

- **成敗可以反推隱藏的容許比例**：V1、V2 已接受。只限容許比例，其他隱藏條件不適用。
- **一般下拉的狀態限制**：看不到狀態的人，仍能從清單有沒有某一筆推知狀態（V4）。
- **手動動作的按鈕**：動作只在允許的狀態出現，看不到狀態的人能從按鈕有沒有出現推知。本段維持現況。
- **下游守衛的筆數**：「另有 N 筆你無權檢視的下游單據」仍透露下游存在。本段維持現況。
- **已轉滿的組要再超轉**：看不到比例、而且那一組的目標表頭另缺必填欄位時，不會先問，執行時回 400 指出缺哪一欄。
- **饋送失敗的細節**：非系統管理員看不到寫入被擋的內層原因，要請管理員查。
- **條件看不到就不能手選**：出廠的群組與權限不受影響（已逐一核對）。管理員另外收回品項的讀取權、隱藏條件欄位、縮小資料範圍，或自建群組沒給來源單據的權限時，才會挑不到；補上檢視權限就恢復。
- **簽核人看不到被帶出的來源欄位**：簽核人改參照欄位時，如果看不到會被帶出的來源欄位（例如客戶的幣別），那個值當成空白，簽核會被擋（400 或 409），即使新舊值其實相同。補上那個欄位的檢視權限，或改由看得到的人修改。
- **自動動作的 `via` 目標**：自動動作寫入時（`EffectApplier`）另有一份記錄快取，同一請求中前一個動作改了 `via` 目標，後一個可能沿用舊值。這是既有行為，不影響可見性判斷，本段不改。
- **冪等回放不重新遮蔽**：以使用者隔離，維持現況。
- **測試期才擋得住**：清單分類寫錯時仍可能漏，靠清單理由與審查。
- **U3 到 U5 改動面大**：審查量太大時可以再拆，以清單的分組為界。

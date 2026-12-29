# vg1 欄位可見性單一關卡 設計

- 日期：2026-12-29
- 狀態：定稿，待實作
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

- 不改權限模型與 `PermissionResolver` 既有的判斷規則（U6 只加「快照跟來源」這一條）。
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

1. **系統身分下訊息完全不遮。** `ConversionQuantityStage`、`TraceTotalStage`、`TraceMessages`、`AllocationSourceInUseStage` 用注入的 `IDynamicAccessGuard` 判斷讀者。事件寫入時處於系統身分，守衛回完整權限，訊息就帶出全部內容。
2. **比例直接寫進訊息**（#536-1）。`ConversionMessages.BelowConverted`、`OverSource` 帶比例與上限，`TraceTotalMessages.OverMax`、`HeaderOverMax` 帶由比例算出的上限。
3. **手選與履約條件用系統讀取**（#536-2）。`LinePickSelector` 的 `where`、`headerGuard`；`TraceTotalActivity.LockedAsync`（在 `TraceTotalInputs.cs`）的結果經 `DetailReader` 的 `manualTraceFields`、`editAccess` 與 400 `TraceTotalLocked` 給讀者。
4. **錯誤代碼也會洩漏**（#554）。只換訊息不換 `code`，用戶端照樣讀得到 `TraceUpstreamLocked`、`EventActionNotAllowed`。
5. **`ApprovalBackstopStage` 還有一處同類。** 除了票上的 `EventBlocked`、`TransitionBlocked`，`FieldLocked` 會回另一筆記錄的欄位鍵與名稱。
6. **`RefStateMismatch` 的實際破口。** 使用者手動送範圍外的目標，現在已經回 `RefNotFound`。還會洩漏的是系統身分寫入、轉換複製帶入的值，以及目標看得到但限制用的狀態欄位隱藏。`ConversionGuardFilter` 的留白提示點名單據，屬同類。
7. **手動動作可以探測 id。** `RunRecordActionHandler` 對看不到的記錄回 403、不存在回 404。
8. **`RowsScope` 不檢查根表頭**（#547-2）。範圍是全部或只看建立者時，子表列不回頭確認上層。

### 3.4 #547 逐處查證

票上列的六處，入口多半已擋掉明細模組，走不到子表：

| 位置 | 查證結果 |
|---|---|
| `GetLightRecordsHandler`、`GetPagedRecordsHandler`、`ExportRecordsHandler`、`BoardPlanner` | 入口擋明細模組（`RecordQueryBuilder` 只有後三者呼叫） |
| `RelatedTabs`（`GetRelatedPaged`） | 入口擋明細模組 |
| `ImportPlanner` | 匯入模組本身擋明細；參照目標規則上不能是明細 |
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

讀者一律是原操作者，沒有「系統」這個選項。判斷規則從 `StateEditGate.AsReaderAsync` 搬出來共用，`StateEditGate` 改用共用版，行為不變：

| 情況 | 讀資料 | 組訊息 |
|---|---|---|
| 一般使用者請求 | 以他的權限 | 以他的權限 |
| 事件、簽核、自動轉移（系統身分中） | 離開系統身分，以原操作者 | 同左 |
| 排程（沒有任何身分） | 讀不到 | 帶完整原因 |
| 資料饋送（`feed:…`） | 讀不到 | 不透露 |

排程的訊息只進執行紀錄，照 #550 的既有決定帶完整原因。資料饋送的訊息會存成略過原因，讀得到目標模組的人都看得到，所以不透露。

### 5.2 關卡

```csharp
public interface IRecordGate
{
    /// 給讀者看資料用。模組不可讀、沒有 Read、讀不到權限輸入、沒有身分 → null。
    Task<IModuleView?> OpenAsync(Module module, CancellationToken ct);

    /// 組訊息用。和 OpenAsync 只差在排程：沒有身分時回完整可見的視圖。
    Task<IModuleView?> OpenForMessageAsync(Module module, CancellationToken ct);

    /// 以記錄 id 進入；看不到與不存在都回 null。
    Task<(IModuleView View, VisibleRecord Record)?> FindAsync(long recordId, CancellationToken ct);
    Task<(IModuleView View, VisibleRecord Record)?> FindForMessageAsync(long recordId, CancellationToken ct);
}

public interface IModuleView
{
    Module Module { get; }
    bool CanSee(Field field);
    bool TitleVisible { get; }
    bool StatusVisible { get; }     // 沒有流程的模組為 false

    Task<IReadOnlyDictionary<long, RecordLookup>> ByIdsAsync(IReadOnlyCollection<long> ids, CancellationToken ct);
    Task<VisibleRows> ByRefAsync(Field refField, long refId, CancellationToken ct);

    /// 執行端算出的值要放進訊息或回應時用；dependsOn 列出全部原料欄位。
    Disclosed Disclose(decimal value, params Field[] dependsOn);
}

public enum LookupState { Visible, Restricted, Missing }
public sealed record RecordLookup(LookupState State, VisibleRecord? Record);
public sealed record VisibleRows(IReadOnlyList<VisibleRecord> Rows, bool AnyOutside);
```

- 明細模組的 `OpenAsync` 由 `DetailChain` 往上逐層授權，範圍取各層交集、逐層連回未刪除的根表頭。呼叫端不必自己先開表頭。
- 每個讀取方法用既有的帶範圍查詢，一次拿到範圍與值。
- 狀態看不看得到＝記錄看得到，而且流程的狀態欄位沒被隱藏。明細以根表頭的狀態判斷。

### 5.3 看得到的記錄與值

```csharp
public sealed class VisibleRecord          // 建構子 internal，只有關卡能建
{
    public long Id { get; }
    public long ModuleId { get; }
    public string? Title { get; }          // 標題依賴的欄位看不到時 null
    public FieldValue Get(Field field);
    // 另有建立者、主體、時間、RowVersion；沒有 ValuesJson
}

public readonly record struct FieldValue
{
    public bool IsHidden { get; }
    public bool TryGet(out JsonElement? value);   // 隱藏回 false
}

public readonly record struct Disclosed           // 只能由 IModuleView.Disclose 建立
{
    public bool IsHidden { get; }
    public bool TryGet(out decimal value);        // 隱藏回 false
    public string Text { get; }                   // 數字或「…」
}
```

- **隱藏和空白是兩件事。** 條件判斷遇到隱藏一律走「看不到」，不可以當空白，否則 `onEmpty` 會變成放行或洩漏。
- `default(Disclosed)`、不屬於這個模組的欄位、停用或已刪除的欄位，一律算隱藏。
- 「…」沿用 `CheckEvaluator` 現有的遮蔽字元。

### 5.4 執行端怎麼對人說話

- 成敗用真實值判斷，寫入結果也照真實值；回應內容（訊息、代碼、清單、可不可按）只能用關卡給的值。
- 訊息工廠裡「可能隱藏的數字」參數型別改成 `Disclosed`，傳裸 `decimal` 編不過。
- 給人選的清單（候選列、可轉列、預填值）算讀者輸出。條件欄位看不到時不評估。
- 看不到原因時，**訊息與 `code` 一起換成通用的**。

## 6. 架構測試

放 `backend/tests/DynamicModules.ApplicationTests/Visibility/`，純反射與原始碼掃描，輕量 gate 就會跑。

- **VG-A1 讀取依賴圖**：起點是「請求不是 `ITransactionalRequest` 的 `IRequestHandler`」、MCP 讀取工具與 Controller。沿建構子往下展開（介面取 Application 內全部實作），到 `IRecordGate` 停。走得到 `IRecordRepository` 或 `IServiceProvider` 就失敗，除非起點列在待遷移清單。
- **VG-A2 原始碼清單**：每個提到 `IRecordRepository` 的檔案都要在清單上，分類為 `gate`（關卡內部）、`execute`（執行端）、`pending`（待遷移），附一行理由；`pending` 另寫由哪個單元處理。漏列、多列、理由空白都失敗。
- **VG-A3 只減不增**：待遷移的筆數不得大於測試裡的上限常數，每個單元調低，U6 後為 0。
- **VG-A4 型別**：`VisibleRecord` 沒有公開建構子、沒有 `ValuesJson`、公開成員不回傳 `Record`；第 8 節列出的訊息工廠，指定參數的型別是 `Disclosed`。

清單放測試專案的資料檔，理由的寫法照 `AuditCoverageTests` 的白名單。

擋不到的：分類為 `execute` 的檔案直接把 `record.Title` 塞進訊息。靠清單理由與審查自查表；U6 把執行與組訊息混在一起的檔案拆開，縮小這塊。

## 7. 外洩位置的處理規則

### 7.1 數量守衛的訊息（#536-1、V1、Q1）

讀者以 `OpenForMessageAsync` 判斷。

| 讀者看得到什麼 | 改小來源數量 | 目標數量超過來源 |
|---|---|---|
| 全部 | 現行句子 | 現行句子 |
| 只有比例看不到 | `ConversionBelowLimit`，比例「…」 | `ConversionOverSourceTolerance`，比例與上限「…」 |
| 單據、標題或數量看不到 | `ConversionOverSourceHidden` | `ConversionOverSourceHidden` |

- 比例看不到時，**不管實際是 5%、0 還是空白，都用同一句**。否則換句子本身就透露有沒有設比例。
- 履約上限 `TraceTotalOverMax`、`TraceTotalHeaderOverMax`：上限由數量欄位與容許比例欄位算出，比例看不到時上限寫「…」；其他看不到的情況沿用 `TraceTotalBoundHidden`。
- `AllocationSourceInUseStage` 的訊息規則不變，只把讀者改成原操作者。
- 不需要新的語系鍵。

### 7.2 轉單（V2）

- **轉換狀況**（`GetRecordConversions`）：比例看不到時照列明細。逐列的 `maxQuantity`、`tolerancePercent` 與轉換層的 `tolerancePercent` 都不給，改給 `toleranceHidden: true`。
- **畫面**：`toleranceHidden` 時不在前端擋上限、不停用輸入、不顯示「允許超轉」提示；預填剩餘量，剩餘是 0 或負數時填 0。負數、非數字照舊在前端擋。
- **執行轉換**：拿掉容許比例的 403，照真實上限判斷。超過時一律回 `ConversionOverLimit`「轉換數量超過剩餘量加允許超轉的上限」，不看實際比例是多少。
- **缺欄位詢問**（`GetConversionInputs`）：比例看不到時，用「數量－已轉量大於 0」決定評估哪幾組，不用上限。
- 分組欄位、數量欄位、明細條件看不到時的處理不變。

### 7.3 手選來源明細（#536-2、V3）

**條件**指三種：`headerGuard`、`where` 的欄位、`where` 的 `via` 欄位與它指向的模組。

- 任一條件的欄位看不到，或沒有 `via` 目標模組的 Read：挑選端點回空清單，並在 `LineOptionPage` 新增的 `reason` 欄位寫明原因。新增語系鍵 `LinePickConditionHidden`「沒有挑選條件欄位的檢視權限，無法列出可選的明細」。
- `via` 指向的記錄在讀者資料範圍外：那一列不列；判斷順序同 pb1 D-11。
- 直接送 API 挑選：上面兩種情況都回 403，不論那一列符不符合條件。只檢查這次新填或改掉的值；沒動過的既有值照常存檔。
- 系統寫入（事件、整合代填）照真實值判斷，不受影響。
- 前端單選挑選框與多選對話框都要顯示 `reason`。單選走的 `toLightPage` 目前會丟掉多出來的欄位，要一起改。

候選清單的系統身分路徑在子表時，中層用 `ListByIdsAsync`，沒確認根表頭未刪除（#547-4），同檔一併修：任一上層已刪除就不是候選。

### 7.4 履約欄位能不能手填（#536-2）

`TraceTotalActivity.LockedAsync` 依條件判斷「這一列由系統算，不能手填」。

- 給讀者的 `manualTraceFields`、`editAccess`：條件看不到時，一律列為不能手填。
- 寫入照真實條件判斷。被擋時，條件看得到回現行 `TraceTotalLocked`；看不到回通用的 `RecordReadOnly`，不帶欄位鍵。

### 7.5 事件的逐列條件（#536-2）

`eachWhere` 是系統自動動作，照真實值執行。只改 409 `EventEachValueMissing` 的內容：

- 來源標題看不到時只寫列次。
- 條件欄位看不到時，不寫模組與欄位名稱，改用新增的語系鍵 `EventEachValueMissingHidden`「自動動作「{0}」無法執行：有資料沒有設定，請洽管理員」。
- `code` 保留，它只代表自動動作缺資料，不透露值。

### 7.6 狀態類訊息（#554）

| 位置 | 看得到 | 看不到 |
|---|---|---|
| 上游已鎖定（`TraceUpstreamLocked`、`TraceUpstreamLockedReduce`） | 現行句子 | 不提那一筆 |
| 手動動作（`EventActionNotAllowed`） | 現行句子 | `EventActionUnavailable` |
| 簽核守衛（`ApprovalEventBlocked`、`ApprovalTransitionBlocked`、`ApprovalFieldLocked`） | 現行句子 | `RecordReadOnly` |
| 參照狀態限制（`RefStateMismatch`） | 現行句子 | `RefNotFound` |
| 轉換留白提示（`ConvertGuardDropped`） | 現行句子 | `ConvertGuardDroppedUnnamed` |

「看得到」指讀者讀得到那筆記錄，而且看得到狀態欄位。參照狀態限制看的是 `refGuard` 用的那個欄位。

- **上游已鎖定**：只列看得到的上游。看不到的不寫筆數，因為「另有 1 筆」等於說它已結案。一筆都不能列時回 `RecordReadOnly`、不帶 `TraceUpstreamLocked` 代碼。
- **手動動作**：新增語系鍵 `EventActionUnavailable`「目前不能執行「{0}」」，不帶 `EventActionNotAllowed` 代碼。`when` 條件用到隱藏欄位時同樣用這句。看不到記錄的人改回 404，和不存在相同。
- **簽核守衛**：看不到時不帶記錄 id、欄位鍵與欄位名稱。明細列以根表頭判斷。
- **參照狀態限制**：`RefNotFound` 的文字「參照的資料不存在或無權選取」本來就涵蓋無權，沒有說謊。
- 下游守衛的「另有 {0} 筆你無權檢視的下游單據」不變：它只說有下游，沒說狀態。

### 7.7 子表與根表頭（#547）

- **轉換的兩個查詢**（#547-1）：`GetConversionInputs`、`GetRecordConversions` 讀明細改用關卡的 `ByRefAsync`，範圍判斷與取值同一次查詢。
- **`RowsScope`**（#547-2）：明細模組一律逐層連回未刪除的根表頭，範圍不限時也一樣。改這一處，所有使用點一起生效。
- **報表目錄**（#547-3）：`GetReportCatalogHandler` 對明細目標改用 `ReportModuleLoader` 的授權方式，經根表頭逐層授權。
- **手選**（#547-4）：見 7.3。

## 8. 實作單元

第一批是 U0、U1、U2，合起來可以獨立上線，並關掉 #536、#554。單元之間不並行，因為都會改清單檔與 `MessageText.cs`。舊路徑在搬走前原樣保留；任何單元都不放寬既有判斷，V2 除外。

檔案路徑省略 `backend/src/DynamicModules.Application/`；`Dynamic/` 下的也省略 `Dynamic/`。每個單元都會改 `Visibility/` 的清單與對應測試。

### U0 關卡與架構測試（行為不變）

- 新增 `Common/Visibility/*`；測試專案新增 `Visibility/*` 與清單檔。
- 改 `DependencyInjection.cs`、`WorkflowService/StateEditGate.cs`（讀者判斷改用共用版）。

### U1 守衛訊息（關 #554，#536 第 1 項）

- 數量：`ConversionService/ConversionQuantityStage.cs`、`ConversionMessages.cs`、`TraceService/TraceTotalStage.cs`、`TraceTotalMessages.cs`、`AllocationService/AllocationSourceInUseStage.cs`
- 轉單：`ConversionService/Commands/ConvertRecord/ConvertRecordHandler.cs`、`Queries/GetRecordConversions/GetRecordConversions.cs`、`Queries/GetConversionInputs/GetConversionInputs.cs`、`Data/ConversionModels.cs`
- 狀態：`TraceService/TraceMessages.cs`、`TraceGuardStage.cs`、`ApprovalService/ApprovalBackstopStage.cs`、`ApprovalMessages.cs`、`EventService/Manual/RecordActions.cs`、`References/ReferenceValidator.cs`、`ConversionService/ConversionGuardFilter.cs`
- 共用：`Common/MessageText.cs`（新增 `EventActionUnavailable` 四語；移除不再使用的 `ConversionToleranceHidden`、`TraceUpstreamHidden`），`ServerTextBaseline` 的 `i525.json`、`s2e-trace.json` 一起改
- 前端：`presentation/dynamic/conversions/ConvertDialog.vue`、`domain/dynamic/conversion.ts`、`domain/dynamic/types.ts`
- 文件：`docs/manual.md`（第 11 節）

### U2 條件與手選（關 #536；#547 第 4 項）

- `References/LinePickSelector.cs`、`LinePickStep.cs`、`RecordService/Queries/GetLineOptions/GetLineOptionsHandler.cs`、`ConversionService/ConversionLineFilter.cs`
- `TraceService/TraceTotalInputs.cs`（`TraceTotalActivity`）、`TraceTotalSnapshot.cs`、`RecordService/DetailReader.cs`（只改手填判斷）
- `EventService/EffectApplier.cs`（只改 `EachValueMissingAsync`）
- `Common/MessageText.cs`（`LinePickConditionHidden`、`EventEachValueMissingHidden` 四語）
- 前端：`domain/dynamic/types.ts`、`services/api/dynamic-api.ts`、`presentation/dynamic/details/LineMultiPickDialog.vue`、單選挑選框元件
- 文件：`docs/manual.md`

### U3 記錄讀取面（關 #547）

- #547：`Common/Security/RecordScopeCheck.cs`（`RowsScope`）、`ReportService/Queries/GetReportCatalog/GetReportCatalogHandler.cs`、`ReportModuleLoader.cs`、`GetConversionInputs.cs`、`GetRecordConversions.cs`
- 搬進關卡：`RecordService/Data/RecordReadGate.cs`、`RecordResponses.cs`、`DetailReader.cs`、`RecordEditAccess.cs`、`GetRecordHandler.cs`、`GetPagedRecordsHandler.cs`、`GetRecordByHostHandler.cs`、`CreateRecordHandler.cs` 與 `UpdateRecordHandler.cs` 的回應、`RelationService/Data/RelatedTabs.cs`、`GetRelatedPagedHandler.cs`、`GetRelatedTabsHandler.cs`、`ViewService/Board/BoardPlanner.cs`、`ExportService/Queries/ExportRecords/ExportRecordsHandler.cs`、`PrintService/PrintRecordHandler.cs`、`PrintTemplateHandlers.cs`

### U4 參照與標題

- `References/ReferenceResolver.cs`、`LookupReader.cs`、`LookupHints.cs`、`LookupCandidates.cs`、`DefaultChainFill.cs`、`ScaleFromResolver.cs`
- `RecordService/Queries/GetLightRecords/GetLightRecordsHandler.cs`、`PreviewRow/PreviewRowHandler.cs`、`ImportService/ImportPlanner.cs`
- `EventService/RecordOrigin.cs`、`RecordEffects.cs`、`MatchDisclosure.cs`、`LedgerService/ReverseRecord.cs`、`TaskService/TaskAccess.cs`、`RecordService/Commands/DeleteRecord/DeleteRecordChecks.cs`、`DeleteSourceDisclosure.cs`

### U5 其他讀者輸出

- `AllocationService/AvailabilityQueries.cs`、`DueMarks.cs`、`SuggestQueries.cs`
- `ReportService/ReportRunner.cs`、`ReportRunner.Cells.cs`、`StructureService/ExplodeStructure.cs`、`PeriodLockService/PeriodLockData.cs`、`LedgerService/LedgerHandlers.cs`
- `ApprovalService/` 的 `ApprovalHandlers.cs`、`ApprovalQueryHandlers.cs`、`ApprovalActionPreview.cs`、`ApprovalPreviewer.cs`、`ApprovalNotifyComposer.cs`、`ApprovalReadGrant.cs`；`Common/Security/ApprovalHiddenFields.cs`
- `AttachmentService/AttachmentHandlers.cs`、`CheckService/CheckEvaluator.cs`、`CheckHandlers.cs`、`EventService/CatchUp/CatchUpRequests.cs`、`EventService/Amend/AmendReconciler.cs`
- `RecordService/Queries/GetRecordHistory/GetRecordHistoryHandler.cs`、`AmendService/Queries/GetRecordAmendments/GetRecordAmendmentsHandler.cs`

U5 開工時盤點歷程、帳本分錄、任務、簽核實例這些「不在記錄表但帶記錄值」的來源，回給讀者的標題與欄位值都要經關卡。

### U6 收尾（關 #540、#258）

- 清空 `pending`，把執行與組訊息混在一起的檔案拆開。
- #258：`Common/Security/PermissionResolver.cs`、`DynamicAccessGuard.cs`。以 `asSystem` 抄來的快照欄位，在來源欄位對讀者隱藏或讀不到時視為隱藏；過帳檢查與守衛照用真實值。
- **開工前先列影響清單**：每個內建應用程式的 `asSystem` 快照，對每個內建群組會不會變空白。`asSystem` 在會計套件最多（66 處），其次庫存（19）、生產（6）、銷售（2）、採購（1）。
- 清單要一併檢查：手選條件、轉換條件、容許比例有沒有用到這些快照。快照變隱藏後，V3 會讓那個群組整個不能手選。會讓內建群組做不了事的，先問使用者再做。

## 9. 驗收案例

共同前提：讀者 W 屬於群組 G，M 是系統管理員。「回應一致」指兩次回應的狀態碼、`code` 與本文相同，只扣掉時間與 `rowVersion`。

### U0

- **VG-01** Given 新增一個讀取 handler 直接注入 `IRecordRepository`，When 跑架構測試，Then VG-A1 與 VG-A2 失敗並指出型別與檔名。實作時真的做一次違規確認會紅，再還原。
- **VG-02** Given 清單上有一個已不使用 `IRecordRepository` 的檔案，When 跑測試，Then 失敗。
- **VG-03** Given W 的權限輸入讀不到，When `OpenAsync`，Then 回 null。
- **VG-04** Given 處於事件的系統身分，When W 觸發而呼叫 `OpenAsync`，Then 看得到的欄位和系統身分外相同。
- **VG-05** Given 沒有身分（排程），Then `OpenAsync` 回 null、`OpenForMessageAsync` 回完整可見；Given 身分是 `feed:x`，Then 兩者都回 null。
- **VG-06** Given W 的範圍只含自己的記錄，When `ByIdsAsync` 查自己的、別人的、不存在的，Then 依序是 `Visible`、`Restricted`、`Missing`，後兩者沒有任何值。
- **VG-07** Given 子表列的根表頭已刪除，When 以關卡讀子表列，Then 讀不到；三層各刪一次。

### U1：數量與轉單

- **VG-11** Given G 看不到容許比例，來源 100、已轉 100、比例 5%，When W 把來源改成 90，Then 409，訊息的比例是「…」，不含 5 與 94.5。
- **VG-12** Given 同 VG-11，When 比例依序改成 7%、0、空白後各重做一次，Then 四次回應一致。
- **VG-13** Given 同 VG-11，When W 改成 96，Then 存得進去（照真實比例）。
- **VG-14** Given 同 VG-11，When M 改成 90，Then 訊息含 5%（行為不變）。
- **VG-15** Given G 看不到容許比例，When W 把目標數量改成超過上限，Then 409，比例與上限都是「…」；比例改成 7%、0、空白，回應一致。
- **VG-16** Given G 看不到容許比例，When W 的出貨讓履約量超過上限，Then 訊息的上限是「…」；履約欄位在明細、在表頭各測一次。
- **VG-17** Given 事件以系統身分寫入而撞到 VG-11、VG-15、VG-16 與佔用守衛，When 由 W 觸發，Then 訊息和 W 直接寫入時的遮蔽相同。
- **VG-18** Given G 看不到容許比例，When W 開轉換對話框，Then 列出明細、預填剩餘量、沒有上限與比例；回應本文不含比例與上限。改比例後回應一致。
- **VG-19** Given 同上，剩餘 0、比例 5%、數量 100，When W 轉 5，Then 成功；When 轉 6，Then 400 `ConversionOverLimit`。比例改成 0 時轉 6，回應一致。
- **VG-20** Given 轉換有分組且目標表頭有必填欄位，G 看不到容許比例，When W 取要補的欄位，Then 只依「還有剩餘量」的組判斷；改比例後回應一致。

### U1：狀態類（#554）

每一案都做「看得到／狀態欄位隱藏／記錄在範圍外」三種參數；後兩種還要把隱藏的狀態換成另一個會被擋的狀態重做，回應一致。

- **VG-21**（#554-1）Given 上游處於鎖定狀態，When W 取消、刪除、改掛、沖銷下游，或寫入會減少上游履約量的單，Then 看得到時列出上游；看不到時是 `RecordReadOnly`，沒有筆數、沒有 `TraceUpstreamLocked`。
- **VG-22**（#554-1）Given 兩張上游都鎖定，W 只看得到一張，When W 取消下游，Then 訊息只有看得到的那張，不提另一張。
- **VG-23**（#554-2）Given 手動動作限定狀態，When W 在不允許的狀態直接呼叫，Then 看得到狀態時是現行句子；狀態隱藏時是 `EventActionUnavailable`、沒有 `EventActionNotAllowed`。
- **VG-24**（#554-2）Given 記錄在 W 的範圍外，When W 呼叫手動動作，Then 404，和不存在的 id 回應一致。
- **VG-25**（#554-3）Given 事件改到另一筆簽核中、需要送簽才能轉移、或鎖定欄位的記錄，When W 觸發，Then 看不到狀態時是 `RecordReadOnly`，不含記錄 id 與欄位名稱。被改的是明細列時以根表頭判斷。
- **VG-26**（#554-4）Given 參照欄位限定目標狀態，When 事件以系統身分或轉換複製帶入不符狀態的目標，Then 看得到時是 `RefStateMismatch`；看不到時是 `RefNotFound`，和目標已刪除的回應一致。
- **VG-27**（#554-4）Given 轉換因狀態限制留白一個欄位，When W 看不到那筆或它的狀態，Then 提示不寫單據標題。

### U2

- **VG-31** Given 手選的條件欄位對 G 隱藏（`headerGuard`、`where` 欄位、`via` 欄位、`via` 目標模組沒有 Read，各一），When W 開挑選清單，Then 空清單加原因；把任一列的條件值改掉，回應一致。
- **VG-32** Given 同上，When W 直接送 API 指定一列，Then 403；該列符合與不符合條件，回應一致。
- **VG-33** Given `via` 指向的記錄在 W 的範圍外，When W 開清單，Then 沒有那一列；直接送 API 回 403。
- **VG-34** Given 同 VG-31，單據上已有先前挑好的列，When W 只改備註，Then 存得進去。
- **VG-35** Given 同 VG-31，When 事件以系統身分代填同一欄位，Then 照真實條件判斷，結果和 M 觸發時相同。
- **VG-36** Given 履約欄位的條件對 G 隱藏，When W 開單據，Then 該欄位不在可手填清單；When 條件值改掉，回應一致。
- **VG-37** Given 同 VG-36，When W 直接送 API 手填而真實條件不允許，Then `RecordReadOnly`，不帶欄位鍵。
- **VG-38** Given 事件的 `eachWhere` 依隱藏欄位，When W 觸發，Then 產生的列和 M 觸發時相同；缺值被擋時，訊息沒有模組、欄位名稱與看不到的標題。
- **VG-39**（#547-4）Given 三層追溯目標的根表頭已刪除、中層還在，When 以系統身分判斷候選，Then 那一列不是候選。
- **VG-40** Given 瀏覽器寬 390、820、1366、1920，When W 開單選與多選挑選框，Then 都看得到原因文字，不橫向捲動。

### U3

- **VG-41** Given 欄位 F 對 G 隱藏，When W 走單筆、清單、明細、看板、匯出、列印、新增與修改的回應，Then 都沒有 F 的值。一張表驅動的測試，每條路徑一列。
- **VG-42** Given 查詢進行中記錄被移出 W 的範圍並改值，When 走 VG-41 的各路徑，Then 不回舊值也不回新值（用 `ScopeHookApp`）。
- **VG-43** Given M，When 走同一批請求，Then 回應和改動前一致。
- **VG-44**（#547-1）Given 判斷完表頭之後，單據被移出 W 的範圍，When 取轉換狀況與要補的欄位，Then 不回任何明細值。
- **VG-45**（#547-2）Given 子表列的根表頭已刪除，範圍為「全部」與「只看建立者」各一，When 經查表參照、預設值鏈、報表明細讀取，Then 都讀不到。
- **VG-46**（#547-3）Given W 有明細模組授權、沒有根表頭的 Read，When 取報表目錄，Then 目錄沒有那個明細目標。
- **VG-47**（#547 刪除確認）Given 三層單據，When 刪中層明細、刪整張表頭，各一次，Then 資料庫裡沒有未刪除的子表列。

### U4

- **VG-51** Given 標題欄位對 G 隱藏，When W 取參照、輕量清單、記錄來源、事件結果、沖銷連結、任務、刪除阻擋訊息，Then 都沒有標題。
- **VG-52** Given 參照目標分別在範圍外、已刪除、不存在，Then 是 `restricted`、`missing`、`missing`，和改動前一致。

### U5

- **VG-61** Given F 對 G 隱藏，When W 取可用量、到期標示、建議、結構展開、簽核清單、附件、歷程、變更紀錄，Then 不含 F 的值，也不含只由 F 推得的標示。
- **VG-62** Given 同一請求先為收件人 A、再為收件人 B 組通知，Then 兩份遮蔽各自正確。

### U6

- **VG-71** Given 清單，Then `pending` 是 0，上限常數是 0。
- **VG-72** Given 批號效期對 G 隱藏，When W 看分配子表、列印與匯出，Then 效期快照空白；過帳過期批號仍被擋；改效期後回應一致。
- **VG-73** Given 會計套件的一個 `asSystem` 快照，它的來源欄位對 G 隱藏，When W 看同一張單，Then 快照空白，過帳檢查照用真實值。
- **VG-74** Given 內建群組的預設權限，When 比對 U6 前後每個內建應用程式的畫面，Then 變空白的欄位和開工前的影響清單一致，沒有多的。

VG-06、VG-07、VG-39、VG-42、VG-44、VG-45 標 `Category=Postgres`，兩種資料庫都跑。

## 10. 並行與效能

- 範圍判斷與取值同一次查詢。表頭與明細分兩次查時，下層自己再帶完整範圍，不依賴上一步的判斷。
- 範圍不限時沿用現有捷徑，直接用手上那筆，不多查。
- 權限與資料不在同一個快照：權限同時被改時，以讀到的那版為準。這是現況。
- 視圖只在同一個請求內快取，鍵是讀者身分、模組與用途（資料或訊息）。`VisibleRecord` 與 `Disclosed` 不跨請求快取。
- 訊息只在被擋時才組，正常寫入不增加查詢。
- `RowsScope` 改成逐層連回根表頭，會讓範圍不限的明細查詢多出 `EXISTS`。U3 要在 PostgreSQL 印出三層範圍條件與投影查詢的執行計畫，確認沒有對整張表掃描，結果寫進交付說明。
- U3 對單筆（含兩種明細）、清單 50 筆、匯出，記下改動前後的 SQL 次數並寫成測試上限。增減目前沒有實測。

## 11. 要同步的文件

設計文件已和本文件同一個 commit 更新：

- [轉換核心](2026-11-29-pb1-conversion-core-design.md) D-08（比例看不到時的訊息）、D-11（手選改為讀者視角）
- [允許超轉比例](2026-11-30-conversion-tolerance-design.md) D-05、D-07
- [訂單變更](2026-12-03-order-change-design.md) §8.2 的 #525 補充
- [訂單、工令與出貨](2026-11-11-order-workorder-shipment-design.md) §4.3 手選條件、§4.7 上游守衛、§5.5 訊息表與 T-A13
- [進銷存補強](2026-12-03-inventory-enhancement-design.md) D-55 手動動作、D-120 快照的排程
- [生產與採購規劃](2026-12-05-s4p-production-purchase-planning-design.md) D-28 缺欄位詢問

手冊 `docs/manual.md` 跟著實作改，因為它寫的是已上線的行為：

| 單元 | 要改的內容 |
|---|---|
| U1 | 改數量重驗、來源減量：補「看不到容許比例時寫…」與「要完全保密就連數量修改權也收回」 |
| U1 | 「看不到容許比例轉不了（403）」改成可以轉、超過才擋 |
| U1 | 「看不到的上游或下游只寫筆數」改成只有下游寫筆數 |
| U1 | 一般下拉的狀態限制（V4）寫成已知限制 |
| U2 | 手選明細看不到條件欄位時的提示 |
| U6 | 快照欄位跟著來源欄位隱藏 |

## 12. 技術裁決

| 編號 | 裁決 | 理由 |
|---|---|---|
| T-01 | 採讀者關卡，不改 repository 回傳型別 | 能分批合併 |
| T-02 | 讀者解析用 `Suspend` 加既有守衛，不另寫權限解析 | 只留一份規則 |
| T-03 | 排程帶完整原因、資料饋送不透露 | 沿用 #550 |
| T-04 | 比例看不到時句子固定，不看實際值 | 換句子會透露有沒有設比例 |
| T-05 | 遮蔽沿用既有句子加「…」 | 不增加語系鍵，和檢查訊息一致 |
| T-06 | 比例看不到時，前端不擋上限 | 擋了就等於給出上限 |
| T-07 | 缺欄位詢問改看剩餘量 | 不能依隱藏的上限決定問什麼 |
| T-08 | 看不到原因時 `code` 一起拿掉 | 代碼和訊息一樣讀得到 |
| T-09 | 看不到的上游不寫筆數 | 筆數等於說它已結案 |
| T-10 | 看不到狀態的參照回 `RefNotFound` | 文字已涵蓋無權，且和已刪除分不出來 |
| T-11 | 手動動作看不到記錄回 404 | 避免探測 id |
| T-12 | 手填判斷對讀者從嚴、寫入照真實值 | 畫面不洩漏，資料結果不變 |
| T-13 | 手選只檢查這次改的值 | 看不到條件的人仍要能改其他欄位 |
| T-14 | `RowsScope` 改一處，不逐處補 | 查證後多數路徑走不到子表 |
| T-15 | 讀者與執行端的分類由 U0 逐檔判定 | 草案的分類是人工歸類，已過時 |

## 13. 開關組合

| 情況 | 誰負責 |
|---|---|
| 沒開任何應用程式 | 關卡照常運作，對自建模組一樣有效 |
| 來源應用程式關閉、目標開著 | 來源模組不可讀，`OpenAsync` 回 null，訊息走無權句 |
| 整合暫停 | 守衛照 pb1 D-06 照常重驗，訊息遮蔽相同 |
| 應用程式開著、模組唯讀 | 讀取照常；寫入由既有的唯讀檢查先擋 |
| 依賴的欄位停用或已刪除 | 視為隱藏：數字「…」、清單不給 |
| 宣告了容許欄位、整列空白 | 執行端退回轉換設定的比例；看不到的人仍是同一句 |
| 沒有宣告容許欄位 | 沒有東西可隱藏，照現行句子 |
| 模組沒有流程 | 狀態類訊息不會發生 |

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
- 架構測試的清單與上限常數：測試程式碼。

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

- **成敗可以反推隱藏值**：V1、V2 已接受。
- **一般下拉的狀態限制**：看不到狀態的人，仍能從清單有沒有某一筆推知狀態（V4）。
- **手動動作的按鈕**：動作只在允許的狀態出現，看不到狀態的人能從按鈕有沒有出現推知。本段維持現況。
- **下游守衛的筆數**：「另有 N 筆你無權檢視的下游單據」仍透露下游存在。本段維持現況。
- **已轉滿的組要再超轉**：看不到比例、而且那一組的目標表頭另缺必填欄位時，不會先問，執行時回 400 指出缺哪一欄。
- **條件看不到就不能手選**：管理員要幫群組補欄位的檢視權限。內建庫存、生產、會計群組的預設都看得到條件欄位（分流時已逐一查過），自訂權限的客戶才會遇到。
- **冪等回放不重新遮蔽**：以使用者隔離，維持現況。
- **測試期才擋得住**：清單分類寫錯時仍可能漏，靠清單理由與審查。
- **U3 到 U5 改動面大**：審查量太大時可以再拆，以清單的分組為界。

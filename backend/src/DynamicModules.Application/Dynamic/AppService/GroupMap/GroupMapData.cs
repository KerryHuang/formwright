using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.ValueObjects;

namespace DynamicModules.Application.Dynamic.AppService.GroupMap;

/// <summary>GET app-group-maps/{key}。Available 是 false：沒有升級基準（範本，或更新功能上線前開啟的），沒有套件內容可以算權限。</summary>
public record AppGroupMapResponse(bool Available, List<AppGroupMapRow> Groups);

/// <summary>
/// 積木包的一個群組目前對應到誰。Status：mapped、unmapped（開啟時略過，或基準沒有這個代號）、missing（對應的群組已刪除）。
/// Substitutions：簽核流程裡仍由備援頂替的來源，看目前生效的定義；補了對應不會跟著改流程，在設計器接回去之後才消失。
/// </summary>
public record AppGroupMapRow(string Code, I18nText Name, string Status, long? GroupId, I18nText? GroupName,
    IReadOnlyList<AppApprovalFlowCodec.Substitution> Substitutions);

/// <summary>目標群組的選擇。Mode：map（GroupId 必填）、create（Name 沒給時用套件的群組名稱）。</summary>
public record GroupMapChoice(string? Mode, long? GroupId, string? Name);

public record GroupMapPreviewBody(string? Group, string? Mode, long? GroupId, string? Name);

/// <summary>Token 是預覽回傳的；伺服器重算後不同（權限、對應或套件內容變了）就回 409。</summary>
public record GroupMapApplyBody(string? Mode, long? GroupId, string? Name, string? Token);

/// <summary>
/// 調整對應的預覽，也是套用的回應。只列目標群組現在沒有、或會變寬的項目。CurrentGroupId 是目前的對應（沒有對應是 null）；
/// TargetGroupId 在 create 預覽時是 null。
/// </summary>
public record GroupMapPreview(
    string Token, string Group, I18nText GroupName, long? CurrentGroupId, I18nText? CurrentGroupName, long? TargetGroupId, I18nText TargetGroupName,
    List<GroupMapModule> Modules, List<GroupMapField> Fields, List<GroupMapOption> Options,
    List<GroupMapNotApplied> NotApplied, List<GroupMapSkipped> Skipped,
    IReadOnlyList<AppApprovalFlowCodec.Substitution> Substitutions);

public record GroupMapModule(string ModuleKey, I18nText ModuleName, List<GroupMapChange> Changes);

/// <summary>Added：這些動作是新增的；false 是已有、資料範圍變寬的。Before／After 是資料範圍（共用主檔的同一動作可以有多個）。</summary>
/// <param name="AfterReopen">積木包關閉中：這些寫入類的動作要等重新開啟才生效。</param>
public record GroupMapChange(bool Added, List<PermissionAction> Actions, List<DataScope> Before, List<DataScope> After, bool AfterReopen = false);

/// <summary>Before／After：visible（貢獻欄位可看見）、hidden、readOnly；Before 是 null 代表原本沒有設定。</summary>
public record GroupMapField(string ModuleKey, I18nText ModuleName, long FieldId, I18nText FieldName, string? Before, string After);

public record GroupMapOption(string ModuleKey, I18nText ModuleName, long OptionId, I18nText FieldName, I18nText OptionName);

/// <summary>
/// 套件有定義、但不套用的項目。Kind：access（這個模組的動作與範圍，整組不給；Actions 是套件給的動作、Wanted 是範圍；
/// 宣告了幾種彼此無法比較的範圍時 Wanted 是 null，改列在 Scopes）、field、option；Wanted 是套件的值。
/// Reason：wouldTighten（有人會失去現在的權限）、wouldExceed（有人會得到套件沒給的權限）、notComparable（資料範圍無法比較）、
/// fieldExposed（欄位限制套不上，給了動作會露出或開放套件要限制的欄位）、protected（標題欄位或自動動作用到，不能隱藏）、
/// managed（限制是別的積木包或管理員在共用主檔設的）。
/// </summary>
public record GroupMapNotApplied(string Kind, string ModuleKey, I18nText ModuleName, I18nText? Name, string? Wanted, string Reason)
{
    public List<PermissionAction>? Actions { get; init; }
    public IReadOnlyList<DataScope>? Scopes { get; init; }
}

/// <summary>
/// 開啟或更新積木包時，套件對共用主檔的權限裡沒有套用的一項（#570）：對應到哪個客戶群組（這次才要建立的是 null），項目與原因同調整群組對應。
/// </summary>
public record MasterNotApplied(long? GroupId, I18nText GroupName, GroupMapNotApplied Item);

/// <summary>套件有定義、但現在的模組裡找不到的項目（刪掉了，或更新時沒有套用）。Kind：module、field、option；Code 是套件代號。</summary>
public record GroupMapSkipped(string Kind, string Code, I18nText? Name);

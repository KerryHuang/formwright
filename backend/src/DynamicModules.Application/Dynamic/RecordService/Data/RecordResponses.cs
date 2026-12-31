using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Common.Visibility;
using DynamicModules.Application.Dynamic.References;
using DynamicModules.Domain.Entities.Dynamic;

namespace DynamicModules.Application.Dynamic.RecordService.Data;

public record DynamicRecordResponse(
    long Id, string ModuleKey, string Title, Dictionary<string, JsonElement?> Values, string OwnerUserId,
    string CreatedUserId, DateTime CreatedTime, string ModifiedUserId, DateTime ModifiedTime, string RowVersion,
    IReadOnlyDictionary<string, ReferenceInfo> References, string? HostKey,
    IReadOnlyDictionary<string, IReadOnlyList<DynamicRecordResponse>>? Details = null, bool FrozenByEffects = false)
{
    /// <summary>凍結的貢獻欄位（欄位 key → 所屬的已關閉應用程式，共用主檔設計 §7）；沒有時是 null。</summary>
    public IReadOnlyDictionary<string, SchemaService.Data.SchemaLock>? LockedBy { get; init; }

    /// <summary>簽核摘要（簽核設計 §15）：只有單筆讀取會填；沒有實例也不能送簽時是 null。</summary>
    public ApprovalService.RecordApprovalSummary? Approval { get; init; }

    /// <summary>簽核鎖定的欄位（只列讀者看得到的）；記錄不在簽核鎖定狀態時是 null。只有單筆讀取會填。</summary>
    public ApprovalService.RecordApprovalLock? ApprovalLock { get; init; }

    /// <summary>這次讀取是靠簽核任務的臨時讀取權（簽核設計 §10.1）。</summary>
    public bool ApprovalGrant { get; init; }

    /// <summary>
    /// 讀者有模組讀取權、又是這筆的可動作者，彙總因此比一般權限多看得到（#171）：
    /// 欄位清單要改拿指定記錄的表單結構（<c>schema?recordId=</c>）。只有單筆讀取會填。
    /// </summary>
    public bool ApprovalRollups { get; init; }

    /// <summary>
    /// 金額欄位這筆的位數（#532，欄位 key → 位數）：欄位有位數來源時前端照它補零；沒有時是 null（回應省略）。
    /// </summary>
    public IReadOnlyDictionary<string, int>? AmountScales { get; init; }

    /// <summary>明細列目前可人工改的履約欄位代號（s2e §4.4）；模組沒有履約欄位時是 null。</summary>
    public IReadOnlyList<string>? ManualTraceFields { get; init; }

    /// <summary>因為已被引用而不能改的欄位代號（s2g1 C-04，只列讀者看得到的）；沒有時是 null。只有單筆讀取會填。</summary>
    public IReadOnlyList<string>? LockedByReference { get; init; }

    /// <summary>所屬期間已鎖定（s3b 設計 §11）：第一個成立的鎖定組；明細看表頭。沒鎖是 null。只有單筆讀取會填。</summary>
    public PeriodLockService.PeriodLockRecordDto? PeriodLock { get; init; }

    /// <summary>由哪筆記錄的事件建立（s2g1 C-13）；不是事件建立的是 null。只有單筆讀取會填。</summary>
    public RecordOriginResponse? Origin { get; init; }

    /// <summary>
    /// 狀態的可修改群組擋住讀者（gr1 設計 §7.1）：只有 true 時帶，其餘是 null（回應省略）。前端據此把整張單設成唯讀。
    /// 只有單筆讀取與修改的回應會填。
    /// </summary>
    public bool? StateEditLocked { get; init; }

    /// <summary>
    /// 讀者對這筆能做的編輯（fl1 設計 I-17，<see cref="RecordEditAccess"/>）：<c>full</c> 沒有整筆限制、<c>limited</c> 一般內容鎖住但還有能補的註記、
    /// 可手記的履約格子或能做的轉移、<c>none</c> 有模組修改權但這筆沒有可執行的編輯（含不在修改範圍）。只給等級、不帶原因，是畫面提示；
    /// 沒有修改權或經簽核臨時讀取時是 null（回應省略）。只有單筆讀取與修改的回應會填（修改回應在寫入後階段跑完才算）。
    /// </summary>
    public string? EditAccess { get; init; }

    /// <summary>計畫執行產生、還在而且讀者看得到的單據（s4p4 §8.3）；不是計畫的執行紀錄時省略。只有單筆讀取會填。</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<PlanService.PlanOutputLink>? PlanOutputs { get; init; }

    /// <summary>可補連動而且讀者有權補的整合事件（s2e §4.14）；沒有時是 null。只有單筆讀取會填。</summary>
    public IReadOnlyList<EventService.CatchUp.CatchUpOption>? CatchUp { get; init; }

    /// <summary>讀者可以執行的手動動作（s2g4 C-09）；沒有時是 null。只有單筆讀取會填。</summary>
    public IReadOnlyList<EventService.Manual.RecordActionOption>? Actions { get; init; }

    /// <summary>目前未結束的變更（s2f §4.7）；沒有時是 null。只有單筆讀取會填。</summary>
    public AmendService.Data.AmendmentSummary? Amendment { get; init; }

    /// <summary>變更次數（含未結束的那次）。只有單筆讀取會填。</summary>
    public int AmendmentCount { get; init; }

    /// <summary>查表預設的提示（tx1a §11.2：查到的日期、過期、偏離）；單筆讀取、新增、修改會填，沒有時省略。</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<RecordHint>? Hints { get; init; }

    /// <summary>到期標示 expired／soon（s2g5 §10.5，最終審查 F前2，<see cref="AllocationService.DueMarks"/>）：查詢時計算；沒有時省略。</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? DueState { get; init; }
}

/// <summary>記錄來源；讀者看不到來源記錄時只有 Readable = false。</summary>
public record RecordOriginResponse(
    bool Readable, string? ModuleKey, string? ModuleName, long? RecordId, string? Title, string? LineModuleKey, long? LineId, int? LineSeq);

public static class RecordMapper
{
    public static readonly MessageRef ModuleNotFound = MessageRef.Of(MessageText.ModuleNotAvailable);
    public static readonly MessageRef RecordNotFound = MessageRef.Of(MessageText.RecordNotFound);

    /// <summary>讀者看得到的記錄（<see cref="IRecordGate"/>）組成回應：模組與權限取自它的視圖，不能另外指定。</summary>
    public static DynamicRecordResponse ToResponse(this VisibleRecord r, IReadOnlyDictionary<string, ReferenceInfo>? references = null) =>
        r.SourceRow.ToResponse(r.View.Module.Key, r.Perms, r.View.Module, references);

    /// <summary>白名單：values 只留模組內且使用者看得到的欄位；Module 沒載入欄位時結果為空（fail-closed）。</summary>
    public static DynamicRecordResponse ToResponse(this Record r, string moduleKey, EffectivePermissions p, Module module,
        IReadOnlyDictionary<string, ReferenceInfo>? references = null)
    {
        var values = RecordValueProcessor.Parse(r.ValuesJson);
        var visible = module.Blocks.SelectMany(b => b.Fields).Where(p.CanSee).Select(f => f.Key).ToHashSet();
        values = values.Where(kv => visible.Contains(kv.Key)).ToDictionary(kv => kv.Key, kv => kv.Value);
        var title = module.TitleVisibleTo(p) ? r.Title : "";
        var locked = p.Frozen.Count == 0 ? null : module.Blocks.SelectMany(b => b.Fields).Where(f => p.Frozen.ContainsKey(f.Id) && visible.Contains(f.Key))
            .ToDictionary(f => f.Key, f => new SchemaService.Data.SchemaLock(p.Frozen[f.Id].AppKey, p.Frozen[f.Id].AppName));
        return new(r.Id, moduleKey, title, values, r.OwnerUserId,
            r.CreatedUserId, r.CreatedTime, r.ModifiedUserId ?? r.CreatedUserId, r.ModifiedTime ?? r.CreatedTime,
            r.RowVersion, references ?? new Dictionary<string, ReferenceInfo>(), r.HostKey) { LockedBy = locked };
    }

    /// <summary>
    /// 決定標題的欄位（標題欄位與標題樣板引用的欄位）有任何一個對使用者不可見時，Title 與關鍵字搜尋都不能外露
    /// （fail-closed：找不到標題欄位也視為不可見）。
    /// </summary>
    public static bool TitleVisibleTo(this Module module, EffectivePermissions p)
    {
        if (module.Kind == ModuleKind.Extension) return true;
        var ids = module.TitleFieldIds();
        var fields = module.Blocks.SelectMany(b => b.Fields).Where(f => ids.Contains(f.Id)).ToList();
        return module.TitleFieldId is not null && fields.Count == ids.Count && fields.All(p.CanSee);
    }
}

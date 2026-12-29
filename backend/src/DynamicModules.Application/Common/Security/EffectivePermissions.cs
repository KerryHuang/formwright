using DynamicModules.Domain.Authorization;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.ValueObjects;

namespace DynamicModules.Application.Common.Security;

public sealed record EffectivePermissions(
    IReadOnlySet<PermissionAction> Actions, DataScope Scope,
    RecordScope Records,
    IReadOnlySet<long> HiddenFieldIds, IReadOnlySet<long> ReadOnlyFieldIds,
    IReadOnlySet<long> UnselectableOptionIds, string Hash)
{
    public bool Can(PermissionAction a) => Actions.Contains(a);
    public bool CanSee(Field f) => !HiddenFieldIds.Contains(f.Id);
    public bool CanWrite(Field f) => CanSee(f) && !ReadOnlyFieldIds.Contains(f.Id);

    /// <summary>
    /// 資料範圍不限（全部）。範圍不是全部時，單筆是否在範圍內一律經 <c>RecordScopeCheck</c>（SQL，主控決定 T-02），
    /// Scope 只是顯示用的標籤，不拿來判斷可見性（HRM 設計 §8.4）。
    /// </summary>
    public bool Unrestricted => Records.IsAll;

    /// <summary>
    /// 「只看我負責的」（HRM 設計 §8.5，H-09）：本人範圍的主體判斷，不論群組範圍；清單與檢視選了它時再和 <see cref="Records"/> 取交集。
    /// 沒有算的（系統身分、明細）是 None：只看我負責的什麼都不列（fail closed）。
    /// </summary>
    public RecordScope Mine { get; init; } = RecordScope.None;

    /// <summary>
    /// 凍結的欄位：貢獻者應用程式不是 Open 的貢獻欄位（共用主檔設計 §7）。這不是權限而是狀態，系統管理員與系統寫入也一樣；
    /// 凍結的欄位同時放進 ReadOnlyFieldIds 供畫面顯示。
    /// </summary>
    public IReadOnlyDictionary<long, FieldLock> Frozen { get; init; } = new Dictionary<long, FieldLock>();

    /// <summary>
    /// 原值對讀者隱藏、但可以顯示依讀者組好的文字的欄位（計畫執行紀錄的產出單號，s4p 設計 U-47）：同時在 <see cref="HiddenFieldIds"/> 裡，
    /// 所以沒特別處理的出口一律當看不到；列出欄位的地方用 <see cref="CanShow"/>，值由 <c>PlanOutputText</c> 給。
    /// </summary>
    public IReadOnlySet<long> ComposedFieldIds { get; init; } = new HashSet<long>();
    public bool CanShow(Field f) => CanSee(f) || ComposedFieldIds.Contains(f.Id);

    /// <summary>
    /// 同時受另一個動作的有效權限限制：範圍物件取交集、範圍標籤取較窄（不可比較取本人），隱藏與唯讀欄位取聯集；動作與凍結照本身。
    /// 共用主檔模組的範圍逐動作不同（設計 §6），列印與匯出要同時符合讀取與列印匯出的範圍（審查必修 2）；一般模組兩者相同，結果不變。
    /// </summary>
    public EffectivePermissions Within(EffectivePermissions other)
    {
        var label = DataScopeOrder.Covers(Scope, other.Scope) ? other.Scope
            : DataScopeOrder.Covers(other.Scope, Scope) ? Scope : DataScope.Own;
        return this with
        {
            Scope = label, Records = Records.And(other.Records),
            HiddenFieldIds = HiddenFieldIds.Union(other.HiddenFieldIds).ToHashSet(),
            ReadOnlyFieldIds = ReadOnlyFieldIds.Union(other.ReadOnlyFieldIds).ToHashSet(),
            ComposedFieldIds = ComposedFieldIds.Intersect(other.ComposedFieldIds).ToHashSet(),
            Hash = Hash == other.Hash ? Hash : Hash + other.Hash
        };
    }
}

/// <summary>欄位為什麼凍結：屬於哪個已關閉的應用程式。</summary>
public sealed record FieldLock(string AppKey, I18nText AppName);

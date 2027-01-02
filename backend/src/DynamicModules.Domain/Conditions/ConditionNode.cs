using DynamicModules.Domain.Authorization;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.FieldTypes;

namespace DynamicModules.Domain.Conditions;

public abstract record ConditionNode;

/// <summary>All 為 true 是 all（且），false 是 any（或）。</summary>
public sealed record ConditionGroup(bool All, IReadOnlyList<ConditionNode> Children) : ConditionNode;

/// <summary>
/// Values 是比較值經處理器 Normalize、ToIndex 後的索引值：between 兩個、in／notIn N 個、
/// isEmpty／isNotEmpty、beforeToday 與 withinXxxDays 為空清單；contains／startsWith 是只填 TextValue 的一個值。
/// withinNextDays／withinLastDays 的天數放在 Days。規則條件的 value 可以是 fieldRef：此時 RefField 是被比較的欄位，Values 為空清單。
/// </summary>
public sealed record FieldCondition(
    Field Field, FilterOperator Op, IReadOnlyList<IndexValue> Values, int? Days, Field? RefField = null) : ConditionNode
{
    /// <summary>
    /// 參照條件另外限定目標（匯出，#635）：欄位有值、但目標已刪除或不在範圍內的記錄，不論哪個運算子都不符合；沒填參照的記錄不受影響。null 是不限定。
    /// 只有清單查詢（<c>DynamicQueryBuilder</c>）認得。
    /// </summary>
    public ConditionTarget? Target { get; init; }
}

/// <summary>參照條件看得到的目標：<paramref name="ModuleId"/> 模組裡、未刪除且在 <paramref name="Scope"/> 範圍內的記錄。</summary>
public sealed record ConditionTarget(long ModuleId, RecordScope Scope);

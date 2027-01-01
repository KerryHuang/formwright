using DynamicModules.Domain.Authorization;
using DynamicModules.Domain.Conditions;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.FieldTypes;

namespace DynamicModules.Domain.Repositories.Dynamic;

/// <summary>清單查詢：Filter 為 null 表示不篩選；Keyword 對 Title 做 contains；Today 供 withinXxxDays 使用；Scope 是資料範圍（範圍物件；null 視為不限，只給測試與系統查詢用，權限路徑一律由有效權限帶入）；
/// Approval 為 null 表示不看簽核（簽核設計 §13.4.1）；
/// OriginRecordId 只列這筆記錄的事件建出或寫入、或這次計畫執行產生的記錄（s2g1 C-13、s4p4 K-06）；Titles 有給時只列標題完全相同（分大小寫）的。</summary>
public sealed record RecordQuery(
    long ModuleId, ConditionNode? Filter, IReadOnlyList<RecordSort> Sorts, string? Keyword,
    DateOnly Today, int Page, int Size, RecordScope? Scope = null, ApprovalListFilter? Approval = null, long? OriginRecordId = null,
    IReadOnlyCollection<string>? Titles = null);

/// <summary>清單的簽核系統篩選：Pending＝有進行中的簽核實例，None＝沒有（簽核設計 §13.4.1）。以實例表子查詢現算，不是記錄上的欄位。</summary>
public enum ApprovalListFilter { Pending, None }

/// <summary>ByTitle：依持久化的 Record.Title 排序（模組有標題樣板時，標題欄位代表組好的標題）。</summary>
public sealed record RecordSort(Field Field, bool Descending, bool ByTitle = false);

/// <summary>組鍵的一個欄位；Value 為 null 代表「這個欄位沒有值」。</summary>
public sealed record AggregateGroupKey(Field Field, IndexValue? Value);

/// <summary>SumField 為 null 時只數筆數。Where 與列表篩選共用同一套條件轉 SQL。</summary>
public sealed record AggregateQuery(
    long ModuleId, IReadOnlyList<AggregateGroupKey> Group, ConditionNode? Where, Field? SumField, DateOnly Today,
    AggregateCancelledParents? CancelledParents = null);

/// <summary>
/// 明細模組的檢查不計表頭處於取消類狀態的列（s2g2 設計 §7.2 D-08，和轉換帳、履約合計同一個語意）：
/// DetailFieldId 是明細欄位，ParentModuleId 是表頭模組，StatusFieldKey 是表頭流程狀態欄位的鍵（直接讀記錄值，不靠索引），CancelledValues 是取消類狀態的選項值（opt_&lt;id&gt;）。
/// </summary>
public sealed record AggregateCancelledParents(long DetailFieldId, long ParentModuleId, string StatusFieldKey, IReadOnlyList<string> CancelledValues)
{
    /// <summary>子表（s2g5 D-110）：DetailFieldId 指向明細列，再經這個明細列上的表頭欄位找到表頭；null 是一般明細（直接指向表頭）。</summary>
    public long? LineDetailFieldId { get; init; }
}

/// <summary>
/// Count：組內筆數；ScaledSum：SumField 的 ScaledValue 加總（沒有任何列時為 0）；
/// MissingScaled：有索引列卻沒有 ScaledValue 的筆數（大於 0 代表索引不完整，呼叫端要 fail-closed）。
/// </summary>
public sealed record AggregateResult(long Count, long ScaledSum, long MissingScaled);

/// <summary>
/// 餘額與佔用的分組加總（s2g4 C-06）：模組裡依 DimFieldIds 分組加總 QtyFieldId。Prefix 是前幾個維度的等值篩選（RefKey，null＝該維度空白）；
/// Exclude 是某個維度不算的值（排除條件，例：不計可用量的倉庫）。空白維度的記錄照算、分組鍵為 null。
/// </summary>
public sealed record BalanceSumQuery(
    long ModuleId, long QtyFieldId, IReadOnlyList<long> DimFieldIds, IReadOnlyList<string?> Prefix, IReadOnlyList<BalanceExclusion> Exclude);

public sealed record BalanceExclusion(long DimFieldId, IReadOnlyList<string> RefKeys);

/// <summary>Keys 依 DimFieldIds 的順序；ScaledSum、MissingScaled 同 <see cref="AggregateResult"/>。</summary>
public sealed record BalanceSumRow(IReadOnlyList<string?> Keys, long ScaledSum, long MissingScaled);

using DynamicModules.Application.Dynamic.AppService.Data;

namespace DynamicModules.Application.Dynamic.PlanService;

/// <summary>檢查來源時要知道的一個欄位。Target 是參照指向的模組（不是指向模組的參照就是 null），寫法由呼叫端決定、只要全部一致。</summary>
public sealed record PlanFieldView(string? Target, bool IsDate, bool IsNumber, bool Indexed);

public enum PlanSourceFault { SubjectTarget, QtyNotNumber, QtyNotIndexed, DateNotDate, OriginNotReference }

/// <summary>
/// 計畫來源的欄位合不合用（s4p 設計 D-116）：匯入、內建目錄、執行前三處只有這一份規則，差別是各自看得到哪些欄位。
/// 欄位在不在、是不是那個模組的，由各處自己先查；看不到的（夥伴的）回 null，這裡略過。
/// </summary>
public static class PlanSourceCheck
{
    /// <param name="subject">計畫對象的模組，寫法和 <see cref="PlanFieldView.Target"/> 相同。</param>
    public static IEnumerable<(PlanSourceFault Fault, string Symbol)> Faults(AppPlanSource source, string subject, Func<string, PlanFieldView?> find)
    {
        if (source.Subject is { } of && find(of) is { } reference && reference.Target != subject) yield return (PlanSourceFault.SubjectTarget, of);
        if (source.Qty is { } symbol && find(symbol) is { } qty)
        {
            if (!qty.IsNumber) yield return (PlanSourceFault.QtyNotNumber, symbol);
            else if (!qty.Indexed) yield return (PlanSourceFault.QtyNotIndexed, symbol);   // 靠索引在資料庫端加總
        }
        // $parent.$id 是表頭本身，只有來源記錄清單能寫
        foreach (var date in source.Date ?? [])
            if (date == PlanParent.Self || find(date) is { IsDate: false }) yield return (PlanSourceFault.DateNotDate, date);
        foreach (var origin in source.Origin ?? [])
            if (origin.Field != PlanParent.Self && find(origin.Field) is { Target: null }) yield return (PlanSourceFault.OriginNotReference, origin.Field);
    }

    /// <summary>來源記錄清單各指向哪個模組：只有 $parent.$id 代表列的表頭，其餘看參照實際指向哪裡；看不到的是 null。</summary>
    public static IEnumerable<(string Symbol, string? Target)> Origins(AppPlanSource source, string? header, Func<string, PlanFieldView?> find) =>
        (source.Origin ?? []).Select(o => (o.Field, o.Field == PlanParent.Self ? header : find(o.Field)?.Target));

    /// <summary>全部來源記錄和帶值目標要是同一個模組，不然 Id 會寫到別的模組去；看不到的不比。</summary>
    public static bool SameOrigin(string? target, IEnumerable<string?> origins) => target is not null && origins.All(o => o is null || o == target);
}

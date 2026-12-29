using DynamicModules.Application.Common;
using DynamicModules.Application.Dynamic.ReportService;
using DynamicModules.Application.Dynamic.ReportService.Data;
using DynamicModules.Domain.Reports;
using DynamicModules.Domain.ValueObjects;

namespace DynamicModules.Application.Dynamic.DashboardService.Data;

/// <summary>儀表板版面的存檔驗證（結構，不碰資料庫）。報表可見性由 <see cref="DashboardAccess"/> 檢查。</summary>
public static class DashboardRules
{
    public const string NotFound = "儀表板不存在", BadVersion = "版本不正確，請重新載入後再改";
    /// <summary>技術限制（設計 §10）；卡片數是政策 A24（dashboard.maxCards），由呼叫端傳入。</summary>
    public const int Columns = 12, MaxHeight = 40, MaxTitleLength = 100, MaxComparePeriods = 12;

    public static MessageRef TitleTooLong => MessageRef.Of(MessageText.DashboardCardTitleTooLong, MaxTitleLength);

    private static readonly string[] Vizs = ["table", "indicator", "line", "bar", "donut"];

    /// <param name="existingCount">更新既有版面時是原本的卡片數：調低上限後只擋這次比原本多的存檔（§3.5）；新增與預覽傳 0。</param>
    public static List<MessageRef> CheckLayout(
        DashboardLayout layout, ReportLimits limits, int maxCards, int existingCount = 0, IReadOnlyList<DashboardCard>? existingCards = null)
    {
        var errors = new List<MessageRef>();
        if (layout.Cards.Count > maxCards && layout.Cards.Count > existingCount) errors.Add(MessageRef.Literal($"卡片最多 {maxCards} 張"));
        if (layout.Cards.Any(c => c is null))
        {
            errors.Add(MessageRef.Literal("卡片不可為空"));
            return errors;
        }
        if (layout.Cards.Select(c => c.Id).Distinct().Count() != layout.Cards.Count || layout.Cards.Any(c => string.IsNullOrWhiteSpace(c.Id) || c.Id.Length > 40))
            errors.Add(MessageRef.Literal("卡片 Id 不可空白、重複或超過 40 字"));
        foreach (var c in layout.Cards)
        {
            if (!Vizs.Contains(c.Viz)) errors.Add(MessageRef.Literal("圖表種類不合法"));
            if (c.X < 0 || c.Y < 0 || c.W < 1 || c.H < 1 || c.X + c.W > Columns || c.H > MaxHeight) errors.Add(MessageRef.Literal("卡片位置或大小不合法"));
            // 卡片標題選填多語：只檢查格式與長度，不檢查必填語系（名稱多語設計 §7.2 T7）
            if (c.Title is { } title && I18nNameRules.CheckShape(title, MaxTitleLength, TitleTooLong) is { } titleError) errors.Add(titleError);
            CheckOptions(c, limits, errors, existingCards?.FirstOrDefault(e => e.Id == c.Id)?.Options.TopN);
        }
        return errors.DistinctBy(e => e.Resolve(I18nText.FallbackLocale)).ToList();
    }

    /// <param name="existingTopN">這張卡片原本的 N：調低政策後只擋這次把 N 加大的存檔（政策設計 §3.5）；新增與預覽傳 null。</param>
    private static void CheckOptions(DashboardCard c, ReportLimits limits, List<MessageRef> errors, int? existingTopN)
    {
        var o = c.Options;
        if (ReportRules.CheckRange(o.Range, limits.MaxRangeDays) is { } rangeError) errors.Add(MessageRef.Literal(rangeError));
        if (o.TopN is { } n && (n < 1 || (n > limits.MaxTopN && n > (existingTopN ?? 0))))
            errors.Add(ReportRules.TopNOutOfRange(limits.MaxTopN));
        if (o.ComparePeriods is { } p && (p < 1 || p > MaxComparePeriods)) errors.Add(MessageRef.Literal($"期間比較的期數必須介於 1 到 {MaxComparePeriods}"));
        if (o.Cumulative && c.Viz != "bar") errors.Add(MessageRef.Literal("累計占比只限長條圖"));
        if (o.ComparePeriods is not null && c.Viz != "indicator") errors.Add(MessageRef.Literal("期間比較只限指標卡"));
        if (o.SortKey is { Length: > 60 } || o.SortKey?.Length == 0) errors.Add(MessageRef.Literal("排序鍵不合法"));
        if (o.LinkDashboardId is <= 0) errors.Add(MessageRef.Literal("連結的儀表板不合法"));
    }
}

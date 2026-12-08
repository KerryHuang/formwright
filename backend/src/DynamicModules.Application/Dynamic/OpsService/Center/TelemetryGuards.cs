using System.Globalization;
using System.Text.Json;
using DynamicModules.Application.Dynamic.OpsService.Incidents;
using DynamicModules.Domain.Entities.Dynamic;

namespace DynamicModules.Application.Dynamic.OpsService.Center;

/// <summary>
/// 已登記的產品路由樣板（O3 設計 §7.2、審查 M1）：匿名回報的 <c>route</c> 必須是其中之一，否則送 null。
/// 伺服器對照實際註冊的端點（WebAPI 實作），前端對照 <c>shared/ops-center/client-routes.json</c>。
/// 前端錯誤收件是匿名 API，路由由瀏覽器帶入；只驗字元會讓客戶自訂的模組代碼（<c>/dynamic/payroll</c>）送到廠商。
/// </summary>
public interface IProductRouteCatalog
{
    bool IsProductRoute(IncidentSource source, string route);
}

/// <summary>
/// 產品前端建置實際產出的資產檔名（<c>assets/</c> 底下，含 Vite 雜湊；審查 M1 r2）：前端事件的呼叫框只收這些檔名。
/// 前端錯誤收件是匿名 API，stack 由瀏覽器帶入；只驗「同站 /assets/」擋不住呼叫端自填的 <c>alice-payroll.js</c>。
/// 空集合＝沒有可信清單（開發模式、讀不到建置產物），一律不存呼叫框（fail closed）。
/// </summary>
public interface IClientAssetCatalog
{
    IReadOnlySet<string> Files { get; }
}

/// <summary>前端路由清單（內嵌 <c>shared/ops-center/client-routes.json</c>），換算成事件存的樣板形式。</summary>
public static class OpsCenterClientRoutes
{
    /// <summary>事件 <c>Route</c> 欄的形式：和前端錯誤收件同一套清理與樣板化。</summary>
    public static IReadOnlySet<string> Templates { get; } = Load();

    private static HashSet<string> Load()
    {
        using var stream = typeof(OpsCenterClientRoutes).Assembly.GetManifestResourceStream("ops-center/client-routes.json")
            ?? throw new InvalidOperationException("找不到內嵌資源 ops-center/client-routes.json");
        using var doc = JsonDocument.Parse(stream);
        return doc.RootElement.GetProperty("routes").EnumerateArray()
            .Select(r => IncidentTitles.RouteTemplate(ReportClientErrorHandler.CleanRoute(r.GetString())))
            .OfType<string>().ToHashSet(StringComparer.Ordinal);
    }
}

/// <summary>
/// 匿名回報的水位（審查 M2）：最後送出那件事件的 <c>LastSeenUtc</c> 與 <c>Id</c>，和取件的排序（時間、Id）相同，
/// 同一個時間的事件不會被跳過。設定值格式 <c>{ISO 時間}#{Id}</c>；舊格式只有時間，視為「這個時間以前（含）都送過」。
/// </summary>
public sealed record TelemetryCursor(DateTime Utc, long Id)
{
    public static TelemetryCursor? Parse(string? text)
    {
        if (string.IsNullOrEmpty(text)) return null;
        var hash = text.IndexOf('#');
        var utc = OpsCenterTelemetry.ParseUtc(hash < 0 ? text : text[..hash]);
        if (utc is null) return null;
        if (hash < 0) return new TelemetryCursor(utc.Value, long.MaxValue);
        return long.TryParse(text[(hash + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out var id) ? new TelemetryCursor(utc.Value, id) : null;
    }

    public static TelemetryCursor Of(OpsIncident i) => new(DateTime.SpecifyKind(i.LastSeenUtc, DateTimeKind.Utc), i.Id);

    public string Format() => $"{OpsCenterTelemetry.Iso(Utc)}#{Id.ToString(CultureInfo.InvariantCulture)}";

    /// <summary>這件事件目前的狀態已經送過（時間、Id 不晚於水位）。</summary>
    public bool Covers(DateTime lastSeenUtc, long id) => lastSeenUtc < Utc || (lastSeenUtc == Utc && id <= Id);
}

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DynamicModules.Application.Dynamic.AppService;
using DynamicModules.Application.Dynamic.AppService.Data;
using DynamicModules.Application.Dynamic.AppService.Integrations;
using DynamicModules.Domain.Entities.Dynamic;

namespace DynamicModules.Application.Dynamic.PlanService;

/// <summary>
/// 計畫範圍的指紋（s4p 設計 §8.5、U-35）：系統管理員開啟排程時同意的是「以這個人的權限做這件事」，所以對象、門檻、批量、來源、產出、
/// 沒有產出時的結果與紀錄模組任一改變就不同；名稱、結果文字、備註欄位與出廠時間不算。夥伴替這個計畫加的產出也在範圍內（D-118），
/// 夥伴暫時關閉不算改變。
/// </summary>
public static class PlanFingerprint
{
    public static string Of(AppPlan d)
    {
        var scope = new
        {
            d.Kind, d.Subject, d.Threshold, d.Lot, d.Supply, d.Outputs, d.Otherwise, d.Demand, d.Explode, d.Recycle,
            Log = new { d.RunLog.Module, d.RunLog.Lines },
        };
        return Hash(scope);
    }

    /// <summary>自己的宣告加上夥伴的產出；沒有夥伴產出時和 <see cref="Of(AppPlan)"/> 相同。</summary>
    public static string Of(App app, AppPlan d, IReadOnlyList<App> all) => Partners(app, d, all) is { } partners ? Hash(new { Own = Of(d), partners }) : Of(d);

    /// <summary>其他應用程式（不論開關）的整合替這個計畫加的產出；沒有回 null。</summary>
    public static string? Partners(App app, AppPlan d, IReadOnlyList<App> all)
    {
        var plan = PlanDeclarations.SymbolOf(app.Key, d.Code);
        var found = all.Where(a => a.Id != app.Id).OrderBy(a => a.Key, StringComparer.Ordinal)
            .SelectMany(a => IntegrationRegistry.Readable(a).OrderBy(g => g.Code, StringComparer.Ordinal).SelectMany(g => (g.PlanOutputs ?? []).Where(o => o.Plan == plan)
                .OrderBy(o => o.Code, StringComparer.Ordinal).Select(o => new { App = a.Key, g.Code, g.With, Output = o }))).ToList();
        return found.Count == 0 ? null : Hash(found);
    }

    /// <summary>先轉成鍵排序過的 JSON：同一份宣告重新匯出再匯入，鍵的順序不同不算變更。</summary>
    private static string Hash<T>(T scope) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Canonical(JsonSerializer.SerializeToElement(scope, AppJson.StrictOptions))))).ToLowerInvariant();

    private static string Canonical(JsonElement e) => e.ValueKind switch
    {
        JsonValueKind.Object => "{" + string.Join(",", e.EnumerateObject().Where(p => p.Value.ValueKind != JsonValueKind.Null)
            .OrderBy(p => p.Name, StringComparer.Ordinal).Select(p => JsonSerializer.Serialize(p.Name) + ":" + Canonical(p.Value))) + "}",
        JsonValueKind.Array => "[" + string.Join(",", e.EnumerateArray().Select(Canonical)) + "]",
        _ => e.GetRawText(),
    };
}

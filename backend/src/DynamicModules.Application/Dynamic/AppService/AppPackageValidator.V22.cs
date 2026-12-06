using DynamicModules.Application.Dynamic.AppService.Data;
using static DynamicModules.Application.Dynamic.TemplateService.TemplateGraph;

namespace DynamicModules.Application.Dynamic.AppService;

// 格式 22（s2g5）：明細子表（C-05，明細的明細，最多兩層）、餘額的 suggest（C-06）、create 效果的 match 與 as（C-08）。
// 21 以下出現新鍵整份拒絕（AppJson.Format22KeysInOlderFormat）；子表關係不是新鍵（明細參照指向另一個明細模組），在這裡依結構判斷。
public static partial class AppPackageValidator
{
    public const int SubLineFormatVersion = 22;

    /// <summary>
    /// 明細模組代號 → 表頭模組代號（本積木包內）。子表：表頭本身也是明細；再往上一層還是明細就超過兩層（SubLineDepthExceeded）。
    /// </summary>
    private static void Format22Structure(AppPackageData p, List<string> errors)
    {
        var parents = TemplateService.TemplateInstantiator.DetailParentsOf(AppPackageAdapter.ToTemplate(p));
        foreach (var (child, parent) in parents)
        {
            if (!parents.TryGetValue(parent, out var grand)) continue;
            if (p.FormatVersion < SubLineFormatVersion)
                errors.Add($"{child}: formatVersion {SubLineFormatVersion} 才支援明細子表（明細的明細）");
            else if (parents.ContainsKey(grand) || grand == child)
                errors.Add($"{child}: {SubLineDepthText}");
        }
        // 進入狀態時檢查（D-105）：形狀在這裡，狀態欄位屬於哪個表頭、選項存不存在交安裝時的 CheckValidator
        var checks = p.Checks.Select((c, i) => (c, $"checks[{i}]"))
            .Concat(p.Integrations.Where(g => g is not null).SelectMany(g => g.Checks.Select((c, i) => (c, $"integrations[{g.Code}].checks[{i}]"))));
        foreach (var (c, at) in checks)
            if (c?.OnEnter is { } on && (string.IsNullOrEmpty(on.Status) || on.States is not { Count: > 0 } || on.States.Any(string.IsNullOrEmpty)))
                errors.Add($"{at}.onEnter: 要有 status 與至少一個 states");
    }

    /// <summary>套件驗證是靜態檢查，訊息用繁中固定句（同其他格式檢查）；執行期同一條規則的訊息鍵是 SubLineDepthExceeded。</summary>
    internal const string SubLineDepthText = "明細最多兩層（表頭 → 明細 → 子表），子表不能再有明細";
}

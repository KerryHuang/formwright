using DynamicModules.Application.Common;
using DynamicModules.Application.Dynamic.AppService.Data;

namespace DynamicModules.Application.Dynamic.AppService;

// 格式 19（s2g1）：主檔套件的唯一類檢查（C-16）。18 以下帶了整份拒絕（AppJson.Format19KeysInOlderFormat）。之後同版新鍵也加在這裡。
public static partial class AppPackageValidator
{
    public const int UnitFormatVersion = 19;

    private static void Format19Structure(AppPackageData p, List<string> errors, Dictionary<string, MessageRef> refs)
    {
        if (p.FormatVersion < UnitFormatVersion) return;
        if (p.Manifest.IsMaster) MasterChecks(p, errors);
    }

    /// <summary>主檔只收計數類檢查，且只看本主檔的模組與欄位：跨模組會讓主檔依賴別人（計畫 P-02）。</summary>
    private static void MasterChecks(AppPackageData p, List<string> errors)
    {
        var own = p.Modules.Where(m => m is not null).Select(m => m.Code).ToHashSet(StringComparer.Ordinal);
        for (var i = 0; i < p.Checks.Count; i++)
        {
            if (p.Checks[i] is not { } c) continue;
            if (c.Function != "count") errors.Add($"checks[{i}].function: 主檔積木包的檢查只收 count");
            var fields = c.GroupBy.Concat(c.Where is { } where ? CheckWhereFields(where) : []).Append(c.Assert?.Limit?.Field).Append(c.Assert?.Limit?.Via);
            if (c.Module is null || !own.Contains(c.Module)
                || fields.Any(f => f is not null && !own.Contains(f.Split('.')[0])))
                errors.Add($"checks[{i}].module: 只能檢查本主檔的模組");
        }
    }

    /// <summary>條件樹裡所有 field 引用（限定名）。</summary>
    private static IEnumerable<string> CheckWhereFields(System.Text.Json.JsonElement node)
    {
        if (node.ValueKind == System.Text.Json.JsonValueKind.Array)
            return node.EnumerateArray().SelectMany(CheckWhereFields);
        if (node.ValueKind != System.Text.Json.JsonValueKind.Object) return [];
        return node.EnumerateObject().SelectMany(prop =>
            prop.Name is "field" or "fieldRef" && prop.Value.ValueKind == System.Text.Json.JsonValueKind.String
                ? [prop.Value.GetString()!] : CheckWhereFields(prop.Value));
    }
}

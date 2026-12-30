using System.Text.Json;
using DynamicModules.Application.Dynamic.AppService.Data;
using DynamicModules.Application.Dynamic.AppService.Upgrade;
using DynamicModules.Application.Dynamic.TemplateService.Data;
using DynamicModules.Domain.Entities.Dynamic;
using static DynamicModules.Application.Dynamic.TemplateService.TemplateGraph;

namespace DynamicModules.Application.Dynamic.AppService;

// 格式 42（ac2r 設計 §9、#531）：linePick.where 的數字條件、linePick.remainingOnly、upgradeTogether。41 以下帶了整份拒絕（AppJson）。
public static partial class AppPackageValidator
{
    public const int PickFilterFormatVersion = 42;

    /// <summary>數字條件的形狀：field、認得的 op，value（數字）與 compareTo（同一記錄的 { field }）恰好一個，不帶 in。</summary>
    private static void NumericWhereShape(string at, JsonElement where, List<string> errors)
    {
        if (where.TryGetProperty("in", out _)) errors.Add($"{at}: 數字條件不收 in");
        var field = ConfigString(where, "field");
        if (field is null) errors.Add($"{at}: 要有 field");
        if (ConfigString(where, "op") is not { } op || !Domain.Entities.Dynamic.ConversionLineWhere.Ops.Contains(op))
            errors.Add($"{at}.op: 要是 {string.Join("、", Domain.Entities.Dynamic.ConversionLineWhere.Ops)} 其中之一");
        var hasValue = where.TryGetProperty("value", out var value);
        var hasCompare = where.TryGetProperty("compareTo", out var compare);
        if (hasValue == hasCompare) errors.Add($"{at}: value 與 compareTo 要恰好寫一個");
        if (hasValue && (value.ValueKind != JsonValueKind.Number || !value.TryGetDecimal(out _))) errors.Add($"{at}.value: 要是數字");
        if (!hasCompare) return;
        var other = compare.ValueKind == JsonValueKind.Object && compare.EnumerateObject().All(x => x.Name == "field") ? ConfigString(compare, "field") : null;
        // 同一筆記錄：限定名的模組部分要和 field 相同
        static string? Holder(string? symbol) => symbol is not null && symbol.LastIndexOf('.') is > 0 and var dot ? symbol[..dot] : null;
        if (other is null || Holder(other) is not { } holder || holder != Holder(field)) errors.Add($"{at}.compareTo: 要寫 {{ \"field\": <和 field 同一模組的欄位> }}");
    }

    private static void Format42Structure(AppPackageData p, Dictionary<string, TemplateField> fields, List<string> errors)
    {
        PickFilterReferences(p, fields, errors);
        UpgradeTogetherReferences(p, errors);
    }

    /// <summary>
    /// 本套件看得到型別的條件欄位與比較對象要是數字欄位（主檔、夥伴的欄位安裝時由建欄規則驗）；
    /// remainingOnly 要是布林值、設在 lineTrace 欄位，而且套件裡有以這個欄位當追溯欄位的明細轉換，否則宣告永遠不生效。
    /// </summary>
    private static void PickFilterReferences(AppPackageData p, Dictionary<string, TemplateField> fields, List<string> errors)
    {
        var conversions = p.Conversions.Concat(p.Integrations.Where(g => g is not null).SelectMany(g => g.Conversions ?? []))
            .Where(c => c?.Lines is not null).ToList();
        var picks = p.Modules.Where(m => m is not null).SelectMany(m => FieldsOf(m).Select(f => (Module: m.Code, f.Code, f.Config)))
            .Concat(p.Integrations.Where(g => g is not null).SelectMany(g => g.Fields.Where(f => f is not null).Select(f => (f.Module, f.Code, f.Config))));
        foreach (var (module, code, config) in picks)
        {
            if (ConfigObject(config, "linePick") is not { } pick) continue;
            var at = $"{module}.{code}: config.linePick";
            if (ConfigObject(pick, "where") is { } where && where.TryGetProperty("op", out _))
                foreach (var symbol in new[] { ConfigString(where, "field"), ConfigObject(where, "compareTo") is { } to ? ConfigString(to, "field") : null })
                    if (symbol is not null && fields.TryGetValue(symbol, out var target) && !IsNumericField(target))
                        errors.Add($"{at}.where: {symbol} 必須是數字欄位");
            if (!pick.TryGetProperty("remainingOnly", out var remaining)) continue;
            if (remaining.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) { errors.Add($"{at}.remainingOnly: 要是布林值"); continue; }
            if (remaining.ValueKind == JsonValueKind.True
                && (RelationOf(config) != ReferenceRelation.LineTrace
                    || !conversions.Any(c => c.Lines!.SourceLineField == $"{module}.{code}" && c.Lines.TargetModule == module)))
                errors.Add($"{at}.remainingOnly: 要有以 {module}.{code} 當追溯欄位的明細轉換，已無可轉量才判斷得出來");
        }
    }

    /// <summary>
    /// upgradeTogether（R-03）：每組至少兩項、不重複，同一項只能在一組；每個識別要對得到這份套件的項目（打錯字會讓綁定默默失效）。
    /// 識別是否存在最後才查：套件本身有錯時項目展不出來。
    /// </summary>
    private static void UpgradeTogetherReferences(AppPackageData p, List<string> errors)
    {
        if (p.UpgradeTogether is not { } groups) return;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < groups.Count; i++)
        {
            var at = $"upgradeTogether[{i}]";
            if (groups[i]?.Items is not { Count: >= 2 } items || items.Any(string.IsNullOrEmpty)) { errors.Add($"{at}: items 至少要有兩個項目識別"); continue; }
            foreach (var id in items.Where(id => !seen.Add(id))) errors.Add($"{at}: {id} 重複（同一項只能在一組、一組裡只能寫一次）");
        }
        if (errors.Count > 0) return;
        var codes = (p.Groups ?? []).Select(g => g.Code).ToList();
        var existing = UpgradeItems.Extract(p, c => codes.IndexOf(c) is var found and >= 0 ? found + 1 : null, _ => true);
        foreach (var id in seen.Where(id => !existing.ContainsKey(id))) errors.Add($"upgradeTogether: 積木包裡沒有項目 {id}");
    }
}

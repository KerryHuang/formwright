using System.Text.Json;
using DynamicModules.Application.Common;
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

    /// <summary>where 帶了任一個比較鍵就是數字條件（R-01），不收 in。</summary>
    private static bool NumericWhere(JsonElement where) =>
        where.TryGetProperty("op", out _) || where.TryGetProperty("value", out _) || where.TryGetProperty("compareTo", out _);

    /// <summary>數字條件的形狀：field、認得的 op，value（數字）與 compareTo（同一記錄的 { field }）恰好一個，不帶 in。</summary>
    private static void NumericWhereShape(string at, JsonElement where, List<string> errors, Dictionary<string, MessageRef> refs)
    {
        if (where.TryGetProperty("in", out _)) Keyed(errors, refs, MessageText.PickWhereNoIn, at);
        var field = ConfigString(where, "field");
        if (field is null) Keyed(errors, refs, MessageText.PickWhereNeedsField, at);
        if (ConfigString(where, "op") is not { } op || !Domain.Entities.Dynamic.ConversionLineWhere.Ops.Contains(op))
            Keyed(errors, refs, MessageText.PickWhereOpInvalid, at, string.Join(", ", Domain.Entities.Dynamic.ConversionLineWhere.Ops));
        var hasValue = where.TryGetProperty("value", out var value);
        var hasCompare = where.TryGetProperty("compareTo", out var compare);
        if (hasValue == hasCompare) Keyed(errors, refs, MessageText.PickWhereOneOperand, at);
        if (hasValue && (value.ValueKind != JsonValueKind.Number || !value.TryGetDecimal(out _))) Keyed(errors, refs, MessageText.PickWhereValueNumber, at);
        if (!hasCompare) return;
        var other = compare.ValueKind == JsonValueKind.Object && compare.EnumerateObject().All(x => x.Name == "field") ? ConfigString(compare, "field") : null;
        // 同一筆記錄：限定名的模組部分要和 field 相同
        static string? Holder(string? symbol) => symbol is not null && symbol.LastIndexOf('.') is > 0 and var dot ? symbol[..dot] : null;
        if (other is null || Holder(other) is not { } holder || holder != Holder(field)) Keyed(errors, refs, MessageText.PickWhereCompareSame, at);
    }

    private static void Format42Structure(AppPackageData p, Dictionary<string, TemplateField> fields, List<string> errors, Dictionary<string, MessageRef> refs)
    {
        PickFilterReferences(p, fields, errors, refs);
        UpgradeTogetherReferences(p, errors, refs);
    }

    /// <summary>
    /// 本套件看得到型別的條件欄位與比較對象要是數字欄位（主檔、夥伴的欄位安裝時由建欄規則驗）；
    /// remainingOnly 要是布林值、設在 lineTrace 欄位，而且套件裡有以這個欄位當追溯欄位的明細轉換，否則宣告永遠不生效。
    /// </summary>
    private static void PickFilterReferences(AppPackageData p, Dictionary<string, TemplateField> fields, List<string> errors, Dictionary<string, MessageRef> refs)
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
                        Keyed(errors, refs, MessageText.PickWhereFieldNumeric, at, symbol);
            if (!pick.TryGetProperty("remainingOnly", out var remaining)) continue;
            if (remaining.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) { Keyed(errors, refs, MessageText.PickRemainingBoolean, at); continue; }
            if (remaining.ValueKind == JsonValueKind.True && (RelationOf(config) != ReferenceRelation.LineTrace || !TracedByConversion(conversions, module, code)))
                Keyed(errors, refs, MessageText.PickRemainingNeedsConversion, at, $"{module}.{code}");
        }
    }

    /// <summary>有沒有以這個欄位當追溯欄位的明細轉換（remainingOnly 的前提）；匯出時以同一份判斷決定帶不帶 remainingOnly。</summary>
    internal static bool TracedByConversion(IEnumerable<AppConversion> conversions, string module, string field) =>
        conversions.Any(c => c.Lines is { } l && l.SourceLineField == $"{module}.{field}" && l.TargetModule == module);

    /// <summary>
    /// upgradeTogether（R-03）：每組至少兩項、不重複，同一項只能在一組；每個識別要對得到這份套件的項目（打錯字會讓綁定默默失效）。
    /// 帶群組的項目寫套件的群組代號（<see cref="UpgradeItems.ResolveDeclared"/>），寫編號一律對不到。
    /// 識別是否存在最後才查：套件本身有錯時項目展不出來。
    /// </summary>
    private static void UpgradeTogetherReferences(AppPackageData p, List<string> errors, Dictionary<string, MessageRef> refs)
    {
        if (p.UpgradeTogether is not { } groups) return;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < groups.Count; i++)
        {
            var at = $"upgradeTogether[{i}]";
            if (groups[i]?.Items is not { Count: >= 2 } items || items.Any(string.IsNullOrEmpty)) { Keyed(errors, refs, MessageText.UpgradeTogetherTooFew, at); continue; }
            foreach (var id in items.Where(id => !seen.Add(id))) Keyed(errors, refs, MessageText.UpgradeTogetherDuplicate, at, id);
        }
        if (errors.Count > 0) return;
        var codes = (p.Groups ?? []).Select(g => g.Code).ToList();
        long? GroupOf(string code) => codes.IndexOf(code) is var found and >= 0 ? found + 1 : null;
        var existing = UpgradeItems.Extract(p, GroupOf, _ => true);
        foreach (var id in seen.Where(id => UpgradeItems.ResolveDeclared(id, existing, GroupOf) is null)) Keyed(errors, refs, MessageText.UpgradeTogetherUnknown, id);
    }
}

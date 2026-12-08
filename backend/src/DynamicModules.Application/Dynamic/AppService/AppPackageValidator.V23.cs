using System.Text.Json;
using DynamicModules.Application.Dynamic.TemplateService.Data;
using DynamicModules.Domain.Entities.Dynamic;
using System.Text.RegularExpressions;
using static DynamicModules.Application.Dynamic.TemplateService.TemplateGraph;

namespace DynamicModules.Application.Dynamic.AppService;

// 格式 23（tx1a，稅別與幣別核心）：參照欄位的 defaultChain 擴充（flagged、onCreateOnly）、fill.map[].convert、refGuard 陣列與布林條件、
// 公式取位（ROUNDUP、ROUNDDOWN、ROUND 的欄位位數）。22 以下出現新鍵整份拒絕（AppJson.Format23KeysInOlderFormat）。
public static partial class AppPackageValidator
{
    public const int TaxFormatVersion = 23;

    [GeneratedRegex(@"\bROUND\s*\(", RegexOptions.IgnoreCase)]
    private static partial Regex RoundCall();

    [GeneratedRegex(@"\bROUND(UP|DOWN)\b", RegexOptions.IgnoreCase)]
    private static partial Regex RoundUpDown();

    /// <summary>公式用了格式 23 才有的取位：ROUNDUP、ROUNDDOWN，或 ROUND 的位數不是數字常數。位數是最後一個最外層逗號之後的運算式。</summary>
    internal static bool UsesTaxRounding(string formula)
    {
        if (RoundUpDown().IsMatch(formula)) return true;
        foreach (Match call in RoundCall().Matches(formula))
        {
            int depth = 1, lastComma = -1, i = call.Index + call.Length;
            for (; i < formula.Length && depth > 0; i++)
            {
                switch (formula[i])
                {
                    case '(': depth++; break;
                    case ')': depth--; break;
                    case ',' when depth == 1: lastComma = i; break;
                }
            }
            var digits = lastComma < 0 ? "" : formula[(lastComma + 1)..(i - 1)].Trim();
            if (!Regex.IsMatch(digits, @"^\d+(\.\d+)?$")) return true;
        }
        return false;
    }

    /// <summary>參照守衛一個欄位最多幾個條件（技術上限，防止無界陣列）。</summary>
    public const int MaxRefGuards = 5;

    /// <summary>refGuard 的形狀：物件或 1～<see cref="MaxRefGuards"/> 個物件的陣列（格式 23），每項的鍵、field 必填，in 與 eq 擇一。</summary>
    private static void RefGuardShape(string at, JsonElement value, int formatVersion, List<string> errors)
    {
        if (value.ValueKind is not (JsonValueKind.Object or JsonValueKind.Array))
        {
            errors.Add($"{at}: config.refGuard 要是物件或物件陣列");
            return;
        }
        if (value.ValueKind == JsonValueKind.Array)
        {
            if (formatVersion < TaxFormatVersion) errors.Add($"{at}: formatVersion {TaxFormatVersion} 才支援 config.refGuard 的陣列");
            if (value.GetArrayLength() is 0 or > MaxRefGuards) errors.Add($"{at}: config.refGuard 陣列要有 1 到 {MaxRefGuards} 個條件");
        }
        foreach (var (guard, suffix) in RefGuardConditions(value))
        {
            foreach (var inner in guard.EnumerateObject().Where(x => !RefGuardKeys.Contains(x.Name)))
                errors.Add($"{at}{suffix}: config.refGuard 不認得 \"{inner.Name}\"");
            if (guard.TryGetProperty("eq", out _) && formatVersion < TaxFormatVersion)
                errors.Add($"{at}{suffix}: formatVersion {TaxFormatVersion} 才支援 config.refGuard 的 eq");
        }
        if (value.ValueKind == JsonValueKind.Array && value.EnumerateArray().Any(x => x.ValueKind != JsonValueKind.Object))
            errors.Add($"{at}: config.refGuard 陣列的每一項要是物件");
    }

    /// <summary>條件是不是布林（eq）：布林只收 true／false 且不能同時有 in；回傳 true 表示是布林條件。形狀錯誤記進 errors。</summary>
    private static bool RefGuardIsBoolean(JsonElement guard, string at, List<string> errors)
    {
        if (!guard.TryGetProperty("eq", out var eq)) return false;
        if (eq.ValueKind is not (JsonValueKind.True or JsonValueKind.False) || guard.TryGetProperty("in", out _))
            errors.Add($"{at}.eq: 布林條件只收 true 或 false，且不能同時有 in");
        return true;
    }

    private static bool IsNumberField(TemplateField? f) =>
        f is { Type: FieldType.Integer or FieldType.Decimal or FieldType.Currency }
        || f is { Type: FieldType.Formula } && ConfigString(f.Config, "resultType") is "number" or "currency";

    /// <summary>
    /// fill.map[].convert（tx1a §8.5）：multiply、divide 至少一個，值是本模組數字欄位代號或「$parent.表頭數字欄位代號」（只在明細模組），
    /// 目的欄位也要是數字欄位（整數、小數、金額）。格式 23 才收（22 以下由 AppJson 整份拒絕）。
    /// </summary>
    private static void FillConvertCheck(string at, TemplateModule m, string? to, JsonElement convert,
        Dictionary<string, TemplateField> fields, List<string> errors)
    {
        if (convert.ValueKind != JsonValueKind.Object) { errors.Add($"{at} 要是 {{ multiply?, divide? }}"); return; }
        foreach (var inner in convert.EnumerateObject().Where(x => x.Name is not ("multiply" or "divide")))
            errors.Add($"{at} 不認得 \"{inner.Name}\"");
        if (!convert.TryGetProperty("multiply", out _) && !convert.TryGetProperty("divide", out _))
            errors.Add($"{at}: multiply 與 divide 至少要寫一個");
        if (to is not null && fields.GetValueOrDefault(Qualify(m.Code, to)) is { } dst && dst.Type is not (FieldType.Integer or FieldType.Decimal or FieldType.Currency))
            errors.Add($"{at}: 目的欄位 {to} 必須是整數、小數或金額欄位");
        var parent = m.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => ConfigString(f.Config, "relation") == "detail") is { } link
            && ConfigObject(link.Config, "refTarget") is { } rt && ConfigString(rt, "app") is null ? ConfigString(rt, "key") : null;
        foreach (var key in new[] { "multiply", "divide" }.Where(k => convert.TryGetProperty(k, out _)))
        {
            var name = ConfigString(convert, key);
            if (name is null) { errors.Add($"{at}.{key}: 要寫欄位代號"); continue; }
            var onParent = name.StartsWith("$parent.", StringComparison.Ordinal);
            if (onParent && parent is null) { errors.Add($"{at}.{key}: 「$parent」只能用在明細模組"); continue; }
            var qualified = onParent ? Qualify(parent!, name["$parent.".Length..]) : Qualify(m.Code, name);
            if (!IsNumberField(fields.GetValueOrDefault(qualified))) errors.Add($"{at}.{key}: {name} 必須是數字欄位");
        }
    }
}

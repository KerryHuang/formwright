using DynamicModules.Application.Common;
using DynamicModules.Application.Dynamic.AppService.Data;
using DynamicModules.Domain.Entities.Dynamic;

namespace DynamicModules.Application.Dynamic.AppService;

// 格式 19（s2g1）：主檔套件的唯一類檢查（C-16）。18 以下帶了整份拒絕（AppJson.Format19KeysInOlderFormat）。之後同版新鍵也加在這裡。
public static partial class AppPackageValidator
{
    public const int UnitFormatVersion = 19;

    private static void Format19Structure(AppPackageData p, List<string> errors, Dictionary<string, MessageRef> refs)
    {
        if (p.FormatVersion < UnitFormatVersion) return;
        if (p.Manifest.IsMaster) MasterChecks(p, errors);
        SeedRecordShapes(p, errors);
    }

    /// <summary>
    /// lockWhenReferenced 是 true 或至少一項的 "app/module.field" 清單；格式 37（s4p2 K-03）起另可寫 { by, transitions }，
    /// transitions 的選項代號與欄位型別在 <see cref="Format37LockTransitions"/> 檢查。
    /// </summary>
    private static void LockWhenReferencedShape(string at, System.Text.Json.JsonElement v, int formatVersion, List<string> errors)
    {
        if (v.ValueKind == System.Text.Json.JsonValueKind.Object)
        {
            if (formatVersion < StructureFormatVersion) { errors.Add($"{at}: formatVersion {StructureFormatVersion} 才支援 config.lockWhenReferenced 的 transitions"); return; }
            if (v.EnumerateObject().Any(x => x.Name is not ("by" or "transitions")) || !v.TryGetProperty("by", out var by))
            {
                errors.Add($"{at}: config.lockWhenReferenced 物件要寫 {{ by, transitions }}");
                return;
            }
            LockWhenReferencedShape(at, by, formatVersion, errors);
            if (!v.TryGetProperty("transitions", out var transitions) || transitions.ValueKind != System.Text.Json.JsonValueKind.Array
                || transitions.GetArrayLength() == 0
                || !transitions.EnumerateArray().All(t => t.ValueKind == System.Text.Json.JsonValueKind.Object
                    && t.EnumerateObject().All(x => x.Name is "from" or "to" && x.Value.ValueKind == System.Text.Json.JsonValueKind.String)
                    && t.TryGetProperty("from", out _) && t.TryGetProperty("to", out _)))
                errors.Add($"{at}: config.lockWhenReferenced.transitions 至少一項，每項是 {{ from, to }}（選項代號）");
            return;
        }
        var ok = v.ValueKind == System.Text.Json.JsonValueKind.True
            || v.ValueKind == System.Text.Json.JsonValueKind.Array && v.GetArrayLength() > 0
            && v.EnumerateArray().All(x => x.ValueKind == System.Text.Json.JsonValueKind.String
                && Domain.ValueObjects.LockReference.Parse(x.GetString()) is not null);
        if (!ok) errors.Add($"{at}: config.lockWhenReferenced 要寫 true 或 [\"app/module.field\"]");
    }

    public const int MaxSeedRecords = 100;

    /// <summary>
    /// 出廠記錄只收單一值的欄位型別；明細、自動編號、計算欄位沒有「開啟前就能寫死」的值。
    /// 參照欄位格式 33 起可寫 {by, value}（V33 SeedReferenceValue），32 以下不收。
    /// </summary>
    private static void SeedRecordShapes(AppPackageData p, List<string> errors)
    {
        if (p.SeedRecords is not { Count: > 0 } seeds) return;
        // 應用程式積木包從格式 30 起也能帶（s3c1 K-12），同樣只能寫自己的模組；29 以下由 AppJson.Format30KeysInOlderFormat 整份拒絕
        if (!p.Manifest.IsMaster && p.FormatVersion < CoreOneFormatVersion) { errors.Add("seedRecords: 只有主檔積木包可以帶出廠記錄"); return; }
        if (seeds.Count > MaxSeedRecords) { errors.Add($"seedRecords: 最多 {MaxSeedRecords} 筆"); return; }
        for (var i = 0; i < seeds.Count; i++)
        {
            var at = $"seedRecords[{i}]";
            var module = seeds[i] is { } s ? p.Modules.FirstOrDefault(m => m?.Code == s.Module) : null;
            if (module is null || seeds[i].Values is null) { errors.Add($"{at}.module: 必須是本積木包自己的模組，並附 values"); continue; }
            var fields = module.Blocks.SelectMany(b => b.Fields).Where(f => f is not null).ToList();
            if (fields.Any(f => TemplateService.TemplateGraph.ConfigString(f.Config, "relation") == "detail"))
            {
                errors.Add($"{at}.module: 明細模組不能有出廠記錄");
                continue;
            }
            foreach (var (code, value) in seeds[i].Values)
            {
                var field = fields.FirstOrDefault(f => f.Code == code);
                // 參照欄位（格式 33，#509）：依同積木包目標模組的唯一欄位指到前面的出廠記錄；32 以下照舊拒絕
                if (field?.Type == FieldType.Reference && (value is System.Text.Json.Nodes.JsonObject || p.FormatVersion >= SeedReferenceFormatVersion))
                {
                    SeedReferenceValue(p, i, field, value, errors);
                    continue;
                }
                var kind = value?.GetValueKind();
                var ok = field?.Type switch
                {
                    FieldType.Text or FieldType.Textarea or FieldType.Date or FieldType.DateTime or FieldType.Time
                        or FieldType.Email or FieldType.Phone or FieldType.Url => kind == System.Text.Json.JsonValueKind.String,
                    FieldType.Integer or FieldType.Decimal or FieldType.Currency or FieldType.Percent => kind == System.Text.Json.JsonValueKind.Number,
                    FieldType.Boolean => kind is System.Text.Json.JsonValueKind.True or System.Text.Json.JsonValueKind.False,
                    FieldType.Enum => kind == System.Text.Json.JsonValueKind.String && field.Options.Any(o => o.Code == value!.GetValue<string>()),
                    _ => false,
                };
                if (!ok) errors.Add($"{at}.values.{code}: 欄位不存在、型別不支援或值和型別不符（下拉寫選項代號）");
            }
        }
    }

    /// <summary>主檔只收計數類檢查，且只看本主檔的模組與欄位：跨模組會讓主檔依賴別人（計畫 P-02）。</summary>
    private static void MasterChecks(AppPackageData p, List<string> errors)
    {
        var own = p.Modules.Where(m => m is not null).Select(m => m.Code).ToHashSet(StringComparer.Ordinal);
        for (var i = 0; i < p.Checks.Count; i++)
        {
            if (p.Checks[i] is not { } c) continue;
            if (c.Function != "count") errors.Add($"checks[{i}].function: 主檔積木包的檢查只收 count");
            if (!OnlyOwnModules(c, own)) errors.Add($"checks[{i}].module: 只能檢查本主檔的模組");
        }
    }

    /// <summary>主檔套件帶得走的檢查（匯入驗證與匯出共用同一個判準）。</summary>
    public static bool FitsMaster(AppCheck c, IReadOnlySet<string> own) => c.Function == "count" && OnlyOwnModules(c, own);

    private static bool OnlyOwnModules(AppCheck c, IReadOnlySet<string> own)
    {
        var fields = c.GroupBy.Concat(c.Where is { } where ? CheckWhereFields(where) : []).Append(c.Assert?.Limit?.Field).Append(c.Assert?.Limit?.Via);
        return c.Module is not null && own.Contains(c.Module) && fields.All(f => f is null || own.Contains(f.Split('.')[0]));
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

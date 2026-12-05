using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Dynamic.AppService.Data;
using DynamicModules.Domain.Entities.Dynamic;
using static DynamicModules.Application.Dynamic.TemplateService.TemplateGraph;

namespace DynamicModules.Application.Dynamic.AppService;

// 格式 20（s2g2 銷貨與採購退回）：轉換的 header.same（C-18）、套件明細追溯可手選（linePick，C-14）、整合欄位的 derivedFrom；
// 同一整合對同一履約欄位可宣告多個來源（C-11，見 IntegrationTraceTotals）。19 以下帶了新鍵整份拒絕（AppJson.Format20KeysInOlderFormat）。
public static partial class AppPackageValidator
{
    public const int ReturnFormatVersion = 20;

    private static void Format20Structure(AppPackageData p, List<string> errors, Dictionary<string, MessageRef> refs)
    {
        for (var i = 0; i < p.Conversions.Count; i++) HeaderSame(p, p.Conversions[i], $"conversions[{i}]", errors);
        for (var i = 0; i < p.Integrations.Count; i++)
        {
            var list = p.Integrations[i]?.Conversions ?? [];
            for (var j = 0; j < list.Count; j++) HeaderSame(p, list[j], $"integrations[{i}].conversions[{j}]", errors);
        }
    }

    /// <summary>表頭一致欄位（C-18）：格式 20；每一項是表頭複製（header.copy）的目的欄位、不重複。</summary>
    private static void HeaderSame(AppPackageData p, AppConversion? c, string at, List<string> errors)
    {
        if (c?.Header?.Same is not { } same) return;
        if (p.FormatVersion < ReturnFormatVersion) { errors.Add($"{at}.header.same: formatVersion {ReturnFormatVersion} 才支援 header.same"); return; }
        if (same.Count == 0 || same.Distinct().Count() != same.Count || same.Any(x => c.Header.Copy.All(m => m?.To != x)))
            errors.Add($"{at}.header.same: 要列出 header.copy 的目的欄位（{c.Target}.<欄位>），至少一個、不重複");
    }

    /// <summary>套件欄位的 linePick 形狀（C-14）：headerGuard 與 where 的欄位是限定欄位名（可用主檔符號），pickerFields 是追溯列模組的欄位代號。</summary>
    private static void ModuleLinePickShape(string at, JsonElement pick, List<string> errors)
    {
        if (pick.ValueKind != JsonValueKind.Object) { errors.Add($"{at}: config.linePick 必須是物件"); return; }
        foreach (var inner in pick.EnumerateObject().Where(x => !LinePickKeys.Contains(x.Name)))
            errors.Add($"{at}: config.linePick 不認得 \"{inner.Name}\"");
        if (ConfigObject(pick, "headerGuard") is { } guard
            && (ConfigString(guard, "field") is not { } gf || !gf.Contains('.') || !guard.TryGetProperty("in", out var gin)
                || gin.ValueKind != JsonValueKind.Array || gin.GetArrayLength() == 0))
            errors.Add($"{at}: config.linePick.headerGuard 要有 field（限定欄位名）與至少一個 in");
        if (ConfigObject(pick, "where") is { } where)
        {
            foreach (var inner in where.EnumerateObject().Where(x => !LinePickWhereKeys.Contains(x.Name)))
                errors.Add($"{at}: config.linePick.where 不認得 \"{inner.Name}\"");
            if (ConfigString(where, "field") is null || !where.TryGetProperty("in", out var win) || win.ValueKind != JsonValueKind.Array || win.GetArrayLength() == 0)
                errors.Add($"{at}: config.linePick.where 要有 field 與至少一個 in");
        }
        if (pick.TryGetProperty("pickerFields", out var pf) && (pf.ValueKind != JsonValueKind.Array || pf.EnumerateArray().Any(x => x.ValueKind != JsonValueKind.String)))
            errors.Add($"{at}: config.linePick.pickerFields 要是追溯列模組的欄位代號陣列");
    }

    /// <summary>
    /// 整合欄位的 derivedFrom（s2g2）：格式 20；唯讀 lineTrace、沒有 linePick 與 derive；trace 是同模組的擁有者追溯欄位（&lt;模組&gt;.&lt;欄位&gt;），
    /// field 是擁有者模組的欄位（追溯列模組的欄位，安裝時由建欄規則再驗）。
    /// </summary>
    private static void IntegrationDerivedFrom(string at, AppIntegrationField f, List<string> errors, int formatVersion)
    {
        if (ConfigObject(f.Config, "derivedFrom") is not { } from)
        {
            if (f.Config.ValueKind == JsonValueKind.Object && f.Config.TryGetProperty("derivedFrom", out _)) errors.Add($"{at}.config.derivedFrom: 必須是物件");
            return;
        }
        if (formatVersion < ReturnFormatVersion) { errors.Add($"{at}.config: formatVersion {ReturnFormatVersion} 才支援 derivedFrom"); return; }
        if (RelationOf(f.Config) != ReferenceRelation.LineTrace || !(f.Config.TryGetProperty("readOnly", out var ro) && ro.ValueKind == JsonValueKind.True)
            || f.Config.TryGetProperty("linePick", out _) || f.Config.TryGetProperty("derive", out _))
            errors.Add($"{at}.config.derivedFrom: 只能設在唯讀、沒有 linePick 與 derive 的 lineTrace 欄位");
        foreach (var inner in from.EnumerateObject().Where(x => x.Name is not ("trace" or "field")))
            errors.Add($"{at}.config.derivedFrom 不認得 \"{inner.Name}\"");
        if (ConfigString(from, "trace") is not { } trace || !trace.StartsWith(f.Module + ".", StringComparison.Ordinal) || trace.Contains('/'))
            errors.Add($"{at}.config.derivedFrom.trace: 要是 {f.Module} 的追溯欄位（{f.Module}.<欄位>）");
        if (ConfigString(from, "field") is not { } field || !field.Contains('.') || field.Contains('/'))
            errors.Add($"{at}.config.derivedFrom.field: 要是本積木包追溯列模組的欄位（<模組>.<欄位>）");
    }
}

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
    /// <summary>格式 21（s2g4）：餘額與佔用、佔用與釋放效果、檢查與守衛的等級、整合事件的 activeIsPolicy。</summary>
    public const int AllocationFormatVersion = 21;

    private static void Format20Structure(AppPackageData p, List<string> errors, Dictionary<string, MessageRef> refs, bool declarationOnly)
    {
        for (var i = 0; i < p.Conversions.Count; i++) HeaderSame(p, p.Conversions[i], $"conversions[{i}]", errors);
        for (var i = 0; i < p.Integrations.Count; i++)
        {
            var list = p.Integrations[i]?.Conversions ?? [];
            for (var j = 0; j < list.Count; j++) HeaderSame(p, list[j], $"integrations[{i}].conversions[{j}]", errors);
        }
        if (p.FormatVersion < ReturnFormatVersion) return;
        foreach (var g in p.Integrations.Where(g => g is not null))
            foreach (var f in g.Fields.Where(f => f is not null && f.Config.ValueKind == JsonValueKind.Object))
                if (ConfigObject(f.Config, "derivedFrom") is { } from) DerivedFromRefs(p, g, $"integrations[{g.Code}].fields[{f.Module}.{f.Code}]", f, from, errors, declarationOnly);
    }

    /// <summary>
    /// derivedFrom 的引用（s2g2 審查 M3）：trace 是同模組、啟用中、可手選（linePick）的明細追溯，且指向本積木包的模組；
    /// field 是該追溯列模組的參照欄位，參照目標和本欄位相同。不合法整份拒絕（否則安裝後推不出上游明細，履約回寫靜默少算）。
    /// </summary>
    private static void DerivedFromRefs(AppPackageData p, AppIntegrationDecl g, string at, AppIntegrationField f, JsonElement from, List<string> errors, bool declarationOnly)
    {
        var trace = PackageField(p, ConfigString(from, "trace"));
        // 只有宣告時看不到擁有者（與別的整合）的追溯欄位，只驗 field 帶的夥伴有列在 with
        if (trace is null && declarationOnly)
        {
            if (SplitPartner(ConfigString(from, "field")) is { } origin && g.With.All(w => w.Id != origin.App))
                errors.Add($"{at}.config.derivedFrom.field: 夥伴 {origin.App} 沒有列在 with");
            return;
        }
        if (trace is not { } t || SplitQualified(ConfigString(from, "trace"))?.Module != f.Module || t.Active == false
            || t.Type != FieldType.Reference || RelationOf(t.Config) != ReferenceRelation.LineTrace || ConfigObject(t.Config, "linePick") is null)
        {
            errors.Add($"{at}.config.derivedFrom.trace: 要是 {f.Module} 啟用中、可手選（linePick）的明細追溯欄位");
            return;
        }
        // 格式 34（s3c4）：追溯指向同一個整合的夥伴模組時，field 寫 <夥伴 id>/<模組>.<欄位>；夥伴欄位上傳時不一定在，安裝時解析（解析不到整合不啟用）
        if (ConfigObject(t.Config, "refTarget") is { } partnerTarget && ConfigString(partnerTarget, "app") is { } partnerApp && partnerApp != p.Manifest.Id)
        {
            if (p.FormatVersion < SelfAndPartnerDeriveFormatVersion || g.With.All(w => w?.Id != partnerApp))
                errors.Add($"{at}.config.derivedFrom.trace: 追溯要指向本積木包的模組（格式 {SelfAndPartnerDeriveFormatVersion} 起也可以是同一個整合的夥伴模組）");
            else if (ConfigString(from, "field") is not { } partnerField || !partnerField.StartsWith($"{partnerApp}/{ConfigString(partnerTarget, "key")}.", StringComparison.Ordinal))
                errors.Add($"{at}.config.derivedFrom.field: 追溯指向夥伴模組時要寫 {partnerApp}/{ConfigString(partnerTarget, "key")}.<欄位>");
            return;
        }
        var traceTarget = ConfigObject(t.Config, "refTarget") is { } tt && (ConfigString(tt, "app") is null || ConfigString(tt, "app") == p.Manifest.Id)
            ? ConfigString(tt, "key") : null;
        if (traceTarget is null) { errors.Add($"{at}.config.derivedFrom.trace: 追溯要指向本積木包的模組"); return; }
        var own = ConfigObject(f.Config, "refTarget");
        var field = PackageField(p, ConfigString(from, "field"));
        if (field is not { } d || SplitQualified(ConfigString(from, "field"))?.Module != traceTarget || d.Active == false || d.Type != FieldType.Reference
            || own is null || ConfigObject(d.Config, "refTarget") is not { } dt
            || ConfigString(dt, "app") != ConfigString(own.Value, "app") || ConfigString(dt, "key") != ConfigString(own.Value, "key"))
            errors.Add($"{at}.config.derivedFrom.field: 要是追溯列模組 {traceTarget} 的參照欄位，且參照目標和本欄位相同");
    }

    /// <summary>本積木包的欄位（模組欄位或整合欄位），以限定名 &lt;模組&gt;.&lt;欄位&gt; 查。</summary>
    private static (FieldType Type, JsonElement Config, bool? Active)? PackageField(AppPackageData p, string? qualified)
    {
        if (SplitQualified(qualified) is not { } q) return null;
        var field = p.Modules.Where(m => m?.Code == q.Module).SelectMany(m => m.Blocks ?? []).SelectMany(b => b?.Fields ?? []).FirstOrDefault(x => x?.Code == q.Field);
        if (field is not null) return (field.Type, field.Config, field.Active);
        var integrated = p.Integrations.Where(g => g is not null).SelectMany(g => g.Fields).FirstOrDefault(x => x is not null && x.Module == q.Module && x.Code == q.Field);
        return integrated is null ? null : (integrated.Type, integrated.Config, null);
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
    private static void ModuleLinePickShape(string at, JsonElement pick, List<string> errors, Dictionary<string, Common.MessageRef> refs)
    {
        if (pick.ValueKind != JsonValueKind.Object) { errors.Add($"{at}: config.linePick 必須是物件"); return; }
        foreach (var inner in pick.EnumerateObject().Where(x => !LinePickKeys.Contains(x.Name) && !CoreTwoLinePickKeys.Contains(x.Name)))
            errors.Add($"{at}: config.linePick 不認得 \"{inner.Name}\"");
        CoreTwoLinePickShape(at, pick, errors);
        var (guard, where) = LinePickParts($"{at}: config.linePick", pick, errors, refs);
        if (guard is { } g && (ConfigString(g, "field") is not { } gf || !gf.Contains('.')))
            errors.Add($"{at}: config.linePick.headerGuard 要有 field（限定欄位名）與至少一個 in");
        if (where is { } w && ConfigString(w, "field") is null && !NumericWhere(w))
            errors.Add($"{at}: config.linePick.where 要有 field 與至少一個 in");
        if (pick.TryGetProperty("pickerFields", out var pf) && (pf.ValueKind != JsonValueKind.Array || pf.EnumerateArray().Any(x => x.ValueKind != JsonValueKind.String)))
            errors.Add($"{at}: config.linePick.pickerFields 要是追溯列模組的欄位代號陣列");
    }

    /// <summary>
    /// linePick 的 headerGuard、where（s2g2 審查 M4）：鍵存在就必須是物件、不帶未知鍵、in 是非空的選項代號字串陣列；
    /// 形狀不對整份拒絕，不默默略過（否則安裝後的挑選器少了表頭守衛或條件）。回傳形狀合法的物件供呼叫端再驗欄位。
    /// </summary>
    private static (JsonElement? Guard, JsonElement? Where) LinePickParts(string at, JsonElement pick, List<string> errors, Dictionary<string, Common.MessageRef> refs)
    {
        JsonElement? Part(string name, IReadOnlySet<string> keys)
        {
            if (!pick.TryGetProperty(name, out var v)) return null;
            if (v.ValueKind != JsonValueKind.Object) { errors.Add($"{at}.{name}: 必須是物件"); return null; }
            foreach (var inner in v.EnumerateObject().Where(x => !keys.Contains(x.Name)))
                errors.Add($"{at}.{name}: 不認得 \"{inner.Name}\"");
            foreach (var key in new[] { "field", "via" })
                if (v.TryGetProperty(key, out var s) && s.ValueKind != JsonValueKind.String) errors.Add($"{at}.{name}.{key}: 必須是字串");
            if (name == "where" && NumericWhere(v)) { NumericWhereShape($"{at}.{name}", v, errors, refs); return v; }
            if (!v.TryGetProperty("in", out var values) || values.ValueKind != JsonValueKind.Array || values.GetArrayLength() == 0
                || values.EnumerateArray().Any(x => x.ValueKind != JsonValueKind.String || string.IsNullOrEmpty(x.GetString())))
                errors.Add($"{at}.{name}.in: 要是至少一個選項代號（字串）的陣列");
            return v;
        }
        return (Part("headerGuard", LinePickGuardKeys), Part("where", LinePickWhereKeys));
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
        if (ConfigString(from, "field") is not { } field || !field.Contains('.') || field.Contains('/') && formatVersion < SelfAndPartnerDeriveFormatVersion)
            errors.Add($"{at}.config.derivedFrom.field: 要是本積木包追溯列模組的欄位（<模組>.<欄位>）");
    }

    /// <summary>
    /// 整合欄位的 refGuard（s2g3）：格式 20；只能設在指向模組的參照欄位，field 是參照目標模組的欄位（&lt;積木包 id&gt;/&lt;模組&gt;.&lt;欄位&gt;），
    /// in 非空。欄位是不是下拉、選項屬不屬於它，上傳時夥伴不一定在，安裝時解析符號（解析不到就不啟用）再由建欄規則驗。
    /// </summary>
    private static void IntegrationRefGuard(string at, AppIntegrationField f, List<string> errors, int formatVersion)
    {
        if (!f.Config.TryGetProperty("refGuard", out var guard)) return;
        if (formatVersion < ReturnFormatVersion) { errors.Add($"{at}.config: formatVersion {ReturnFormatVersion} 才支援 refGuard"); return; }
        var target = f.Type == FieldType.Reference ? ConfigObject(f.Config, "refTarget") : null;
        if (guard.ValueKind is not (JsonValueKind.Object or JsonValueKind.Array) || target is not { } t
            || ConfigString(t, "app") is not { } app || ConfigString(t, "key") is not { } key)
        {
            errors.Add($"{at}.config.refGuard: 只能設在指向夥伴或主檔模組的參照欄位，且必須是物件或物件陣列");
            return;
        }
        // 格式 23（tx1a §8.9）：陣列（1 到 5 項，全部成立）與布林條件 eq；22 以下由 AppJson 整份拒絕，這裡再擋一次
        if (guard.ValueKind == JsonValueKind.Array)
        {
            if (formatVersion < TaxFormatVersion) errors.Add($"{at}.config: formatVersion {TaxFormatVersion} 才支援 refGuard 的陣列");
            if (guard.GetArrayLength() is 0 or > MaxRefGuards) errors.Add($"{at}.config.refGuard: 陣列要有 1 到 {MaxRefGuards} 個條件");
            if (guard.EnumerateArray().Any(x => x.ValueKind != JsonValueKind.Object)) { errors.Add($"{at}.config.refGuard: 陣列的每一項要是物件"); return; }
        }
        var prefix = $"{app}/{key}.";
        foreach (var (condition, suffix) in RefGuardConditions(guard))
        {
            var cat = $"{at}.config.refGuard{suffix}";
            foreach (var inner in condition.EnumerateObject().Where(x => x.Name is not ("field" or "in" or "eq")))
                errors.Add($"{cat} 不認得 \"{inner.Name}\"");
            if (ConfigString(condition, "field") is not { } field || !field.StartsWith(prefix, StringComparison.Ordinal) || field.Length == prefix.Length)
                errors.Add($"{cat}.field: 要是參照目標模組的欄位（{prefix}<欄位>）");
            if (condition.TryGetProperty("eq", out _))
            {
                if (formatVersion < TaxFormatVersion) errors.Add($"{cat}: formatVersion {TaxFormatVersion} 才支援 refGuard 的 eq");
                RefGuardIsBoolean(condition, cat, errors);
            }
            else if (!condition.TryGetProperty("in", out var allowed) || allowed.ValueKind != JsonValueKind.Array || allowed.GetArrayLength() == 0
                || allowed.EnumerateArray().Any(x => x.ValueKind != JsonValueKind.String || string.IsNullOrEmpty(x.GetString())))
                errors.Add($"{cat}.in: 至少要列一個允許的狀態（選項代號）");
        }
    }
}

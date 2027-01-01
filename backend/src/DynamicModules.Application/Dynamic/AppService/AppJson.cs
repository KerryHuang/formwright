using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using DynamicModules.Application.Common;
using DynamicModules.Application.Dynamic.AppService.Data;
using DynamicModules.Application.Dynamic.TemplateService;
using DynamicModules.Application.Dynamic.TemplateService.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.ValueObjects;

namespace DynamicModules.Application.Dynamic.AppService;

/// <summary>讀進來的套件：v1（範本格式 1 或 2；FormatVersion 一律是 1，範本自己的版號在 V1.FormatVersion）或 v2；失敗時只有 Errors。</summary>
public record AppParseResult(int? FormatVersion, AppPackageData? V2, TemplatePackage? V1, IReadOnlyList<string> Errors)
{
    public bool Ok => Errors.Count == 0;

    /// <summary>有四語的錯誤（格式 42 起）；沒有的只有 <see cref="Errors"/> 的繁中。</summary>
    public IReadOnlyList<MessageRef>? ErrorRefs { get; init; }
}

/// <summary>
/// 套件檔的讀取（檔案層與結構層的一部分）：大小、UTF-8、BOM、深度、重複屬性、版本分派、未知屬性拒絕。
/// 屬性只有 <c>x-</c> 開頭的會被丟掉（頂層與 manifest），內容永遠不被解讀。
/// </summary>
public static class AppJson
{
    public const int MaxBytes = 1024 * 1024;
    public const int MaxDepth = 32;

    /// <summary>v2 的讀取設定：同範本的轉換器，但屬性名稱區分大小寫、未知屬性拒絕。</summary>
    public static readonly JsonSerializerOptions StrictOptions = new(TemplateJson.Options)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        PropertyNameCaseInsensitive = false,
        WriteIndented = false,
        MaxDepth = MaxDepth
    };

    private static readonly UTF8Encoding StrictUtf8 = new(false, throwOnInvalidBytes: true);

    /// <summary>已通過 <see cref="Parse(byte[])"/> 的檔案內容轉成文字（UTF-8、去 BOM）：升級基準存的原文（套件更新設計 §5.2）。</summary>
    public static string TextOf(byte[] content)
    {
        var skip = content.Length >= 3 && content[0] == 0xEF && content[1] == 0xBB && content[2] == 0xBF ? 3 : 0;
        return Encoding.UTF8.GetString(content, skip, content.Length - skip);
    }

    public static AppParseResult Parse(byte[] content)
    {
        if (content.Length > MaxBytes) return Fail($"積木包檔案不能超過 {MaxBytes / 1024 / 1024} MiB");

        var bytes = content.AsSpan();
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF) bytes = bytes[3..];
        string text;
        try
        {
            text = StrictUtf8.GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            return Fail("積木包必須是 UTF-8 編碼");
        }

        var bytesForReader = Encoding.UTF8.GetBytes(text);
        if (FindDuplicateOrSyntaxError(bytesForReader) is { } scanError) return Fail(scanError);

        JsonNode? root;
        try
        {
            root = JsonNode.Parse(bytesForReader, nodeOptions: null, new JsonDocumentOptions { MaxDepth = MaxDepth });
        }
        catch (JsonException e)
        {
            return Fail($"積木包不是有效的 JSON：{e.Message}");
        }
        if (root is not JsonObject obj) return Fail("積木包必須是 JSON 物件");

        if (obj["formatVersion"] is not JsonValue fv || !fv.TryGetValue<int>(out var version))
            return Fail("缺少 formatVersion（整數）");

        // 範本檔（沒有 format 屬性）：格式 1 一律是範本；範本格式 2 起和套件格式同號，以有沒有 format 區分（名稱多語設計 §8.1）。
        // 比目前認得的範本格式新的，報「需要較新版本」，不走套件讀取器報誤導的「缺少 format」（i3c 審查 🟢4）
        var isTemplate = version == 1 || (version >= 2 && obj["format"] is null && obj["key"] is not null);
        if (isTemplate && version > TemplatePackage.CurrentFormatVersion) return Fail("這個積木包需要較新版本的 Formwright");
        if (isTemplate)
        {
            var (template, error) = TemplateJson.Parse(text);
            return template is null ? Fail(error ?? "範本格式錯誤") : new AppParseResult(1, null, template, []);
        }
        if (version > AppPackageData.CurrentFormatVersion) return Fail("這個積木包需要較新版本的 Formwright");
        if (version < AppPackageData.MinFormatVersion) return Fail($"不支援的 formatVersion：{version}");

        DropExtensionProperties(obj);
        if (obj["manifest"] is JsonObject manifest) DropExtensionProperties(manifest);

        var missing = new List<string>();
        foreach (var name in new[] { "format", "manifest", "modules" })
            if (obj[name] is null) missing.Add(name);
        if (obj["manifest"] is JsonObject m)
            foreach (var name in new[] { "id", "version", "name" })
                if (m[name] is null) missing.Add($"manifest.{name}");
        if (missing.Count > 0) return Fail($"缺少必要屬性：{string.Join("、", missing)}");
        if (Format18KeysInOlderFormat(obj, version) is { Count: > 0 } newer) return Fail(string.Join("；", newer));
        if (Format19KeysInOlderFormat(obj, version) is { Count: > 0 } latest) return Fail(string.Join("；", latest));
        if (Format20KeysInOlderFormat(obj, version) is { Count: > 0 } returns) return Fail(string.Join("；", returns));
        if (Format21KeysInOlderFormat(obj, version) is { Count: > 0 } allocations) return Fail(string.Join("；", allocations));
        if (Format22KeysInOlderFormat(obj, version) is { Count: > 0 } subLines) return Fail(string.Join("；", subLines));
        if (Format23KeysInOlderFormat(obj, version) is { Count: > 0 } taxCore) return Fail(string.Join("；", taxCore));
        if (Format30KeysInOlderFormat(obj, version) is { Count: > 0 } coreOne) return Fail(string.Join("；", coreOne));
        if (Format32KeysInOlderFormat(obj, version) is { Count: > 0 } coreTwo) return Fail(string.Join("；", coreTwo));
        if (Format33KeysInOlderFormat(obj, version) is { Count: > 0 } seedRefs) return Fail(string.Join("；", seedRefs));
        if (Format34KeysInOlderFormat(obj, version) is { Count: > 0 } selfRefs) return Fail(string.Join("；", selfRefs));
        if (Format35KeysInOlderFormat(obj, version) is { Count: > 0 } aging) return Fail(string.Join("；", aging));
        if (Format36KeysInOlderFormat(obj, version) is { Count: > 0 } grouping) return Fail(string.Join("；", grouping));
        if (Format37KeysInOlderFormat(obj, version) is { Count: > 0 } structure) return Fail(string.Join("；", structure));
        if (Format38KeysInOlderFormat(obj, version) is { Count: > 0 } editGroups) return Fail(string.Join("；", editGroups));
        if (Format39KeysInOlderFormat(obj, version) is { Count: > 0 } annotations) return Fail(string.Join("；", annotations));
        if (Format40Keys(obj, version) is { Count: > 0 } allocationSource) return Fail(string.Join("；", allocationSource));
        if (Format42Keys(obj, version) is { Count: > 0 } pickFilters)
            return Fail(string.Join("；", pickFilters.Select(e => e.Resolve(I18nText.FallbackLocale)))) with { ErrorRefs = pickFilters };
        // 格式 41（s4p4）：頂層 plans，40 以下出現就拒絕（值是 null 也算）
        if (version < AppPackageValidator.PlanFormatVersion && obj.ContainsKey("plans"))
            return Fail($"plans: formatVersion {AppPackageValidator.PlanFormatVersion} 才支援 plans");
        // 計畫的選填鍵寫 null 和沒寫不同（條件會變成無條件成立）：依原始鍵拒絕，與 app.schema.json 一致
        if (obj.ContainsKey("plans") && NullPaths(obj["plans"], "plans").ToList() is { Count: > 0 } nullPlans)
            return Fail(string.Join("；", nullPlans.Select(at => $"{at}: 不能是 null，不用時省略")));
        if (Format43Keys(obj, version) is { Count: > 0 } netPlans)
            return Fail(string.Join("；", netPlans.Select(e => e.Resolve(I18nText.FallbackLocale)))) with { ErrorRefs = netPlans };
        if (obj["integrations"] is JsonArray planned
            && planned.OfType<JsonObject>().Where(g => g.ContainsKey("planOutputs")).SelectMany(g => NullPaths(g["planOutputs"], "integrations.planOutputs")).ToList() is { Count: > 0 } nullOutputs)
            return Fail(string.Join("；", nullOutputs.Select(at => $"{at}: 不能是 null，不用時省略")));
        if (NullFieldActive(obj, version) is { Count: > 0 } nullActive) return Fail(string.Join("；", nullActive));
        // 格式 25（s3b1）：頂層 periodLocks，24 以下出現就拒絕（值是 null 也算）
        if (version < AppPackageValidator.PeriodLockFormatVersion && obj.ContainsKey("periodLocks"))
            return Fail($"periodLocks: formatVersion {AppPackageValidator.PeriodLockFormatVersion} 才支援 periodLocks");
        // 格式 26（s3b3）：報表定義的 subtotals、topN，25 以下出現就拒絕（值是 null 也算）
        if (version < AppPackageValidator.ReportStructureFormatVersion && Format26KeysInOlderFormat(obj) is { Count: > 0 } reportStructure)
            return Fail(string.Join("；", reportStructure));
        // 格式 27（s3b4）：報表量值的 window、報表定義的 layout，26 以下出現就拒絕（值是 null 也算）
        if (version < AppPackageValidator.ReportWindowLayoutFormatVersion && Format27KeysInOlderFormat(obj) is { Count: > 0 } windowLayout)
            return Fail(string.Join("；", windowLayout));
        // 格式 29（v1）：檢視的 display、board，28 以下出現就拒絕（值是 null 也算）
        if (version < AppPackageValidator.BoardViewFormatVersion && Format29KeysInOlderFormat(obj) is { Count: > 0 } boardKeys)
            return Fail(string.Join("；", boardKeys));
        // 格式 31（hr1b）：模組 subject、權限 scope 新值、檢視 mineOnly、運算子 isMe／userActive，30 以下出現就拒絕（值是 null 也算）
        if (version < AppPackageValidator.SubjectFormatVersion && Format31KeysInOlderFormat(obj) is { Count: > 0 } subjectKeys)
            return Fail(string.Join("；", subjectKeys));
        // 排除條件的 soonDays 明確寫 null 時拒絕（複審 G2）：反序列化後 null 和沒寫分不出來，依原始鍵判斷，與 app.schema.json 一致
        if (obj["ledgers"] is JsonArray soonLedgers
            && soonLedgers.OfType<JsonObject>().Where(l => l["balance"] is JsonObject b && b["exclude"] is JsonArray)
                .SelectMany(l => ((JsonArray)l["balance"]!["exclude"]!).OfType<JsonObject>().Select(x => (Ledger: l, Exclude: x)))
                .Where(t => t.Exclude.ContainsKey("soonDays") && t.Exclude["soonDays"] is null).ToList() is { Count: > 0 } nullSoon)
            return Fail(string.Join("；", nullSoon.Select(t =>
                $"ledgers[{(t.Ledger["module"] is JsonValue v && v.TryGetValue<string>(out var c) ? c : "?")}].balance.exclude.soonDays: 不能是 null，不用時省略")));
        // 頂層事件不收 activeIsPolicy（複審 R8）：依原始鍵判斷，值是 null 也算，與 app.schema.json 一致（反序列化後 null 和沒寫分不出來）
        if (obj["events"] is JsonArray topEvents
            && topEvents.OfType<JsonObject>().Where(e => e.ContainsKey("activeIsPolicy")).ToList() is { Count: > 0 } policyEvents)
            return Fail(string.Join("；", policyEvents.Select(e =>
                $"events[{(e["code"] is JsonValue v && v.TryGetValue<string>(out var c) ? c : "?")}].activeIsPolicy: 只能用在整合裡的自動動作")));

        try
        {
            var package = obj.Deserialize<AppPackageData>(StrictOptions);
            if (package is null) return Fail("積木包內容是空的");
            // 反序列化後再依格式版本檢查新的範圍值（含貢獻的權限）：原始鍵的檢查只比對契約寫法，這裡不論寫法（hr1b 審查 r1 必修 5）
            // null 項目先明確拒絕再列舉範圍（hr1b 審查 r2 必修 4）：不能拋例外變 500，也不能略過當成有效
            if (version < AppPackageValidator.SubjectFormatVersion && NullScopeItems(package) is { Count: > 0 } nulls)
                return Fail($"積木包格式錯誤：{string.Join("；", nulls)}");
            if (version < AppPackageValidator.SubjectFormatVersion && Format31Scopes(package).ToList() is [var late, ..])
                return Fail($"{late.Owner}.permissions: formatVersion {AppPackageValidator.SubjectFormatVersion} 才支援 scope {JsonNamingPolicy.CamelCase.ConvertName(late.Scope.ToString())}");
            return new AppParseResult(version, package, null, []);
        }
        catch (JsonException e)
        {
            return Fail($"積木包格式錯誤：{e.Message}");
        }
    }

    public static AppParseResult Parse(string json) => Parse(Encoding.UTF8.GetBytes(json));

    /// <summary>
    /// 格式 18 的新鍵（狀態 amending、事件 amend、欄位設定 toleranceField、defaultChain）在 17 以下出現就拒絕（s2f §9.1）：
    /// 依原始 JSON 的鍵存在性判斷，值是 null 也算，與 app.schema.json 一致（反序列化後 null 和沒寫分不出來）。
    /// </summary>
    internal static List<string> Format31KeysInOlderFormat(JsonObject obj)
    {
        var errors = new List<string>();
        var v = AppPackageValidator.SubjectFormatVersion;
        if (obj["modules"] is JsonArray modules)
            foreach (var module in modules.OfType<JsonObject>())
            {
                var code = module["code"] is JsonValue cv && cv.TryGetValue<string>(out var c) ? c : "?";
                if (module.ContainsKey("subject")) errors.Add($"{code}: formatVersion {v} 才支援 subject");
                if (module["permissions"] is JsonArray perms)
                    foreach (var perm in perms.OfType<JsonObject>())
                        if (perm["scope"] is JsonValue sv && sv.TryGetValue<string>(out var scope) && scope is "department" or "departmentTree")
                            errors.Add($"{code}.permissions: formatVersion {v} 才支援 scope {scope}");
                if (module["views"] is JsonArray views && views.OfType<JsonObject>().Any(x => x.ContainsKey("mineOnly")))
                    errors.Add($"{code}.views: formatVersion {v} 才支援 mineOnly");
            }
        // 運算子出現在檢視、報表、規則、事件等任何條件裡都算
        if (ViewerOps(obj).FirstOrDefault() is { } op) errors.Add($"formatVersion {v} 才支援運算子 {op}");
        return errors;
    }

    /// <summary>範圍檢查會走到的清單裡的 null 項目（模組、模組權限、貢獻、貢獻權限）。</summary>
    private static List<string> NullScopeItems(AppPackageData package)
    {
        var errors = new List<string>();
        if (package.Modules is null) errors.Add("modules: 不能是 null");
        else
            for (var i = 0; i < package.Modules.Count; i++)
            {
                var m = package.Modules[i];
                if (m is null) { errors.Add($"modules[{i}]: 不能是 null"); continue; }
                if (m.Permissions is null) errors.Add($"{m.Code}.permissions: 不能是 null");
                else if (m.Permissions.IndexOf(null!) is >= 0 and var at) errors.Add($"{m.Code}.permissions[{at}]: 不能是 null");
            }
        if (package.Contributions is null) errors.Add("contributions: 不能是 null");
        else
            for (var i = 0; i < package.Contributions.Count; i++)
            {
                var c = package.Contributions[i];
                if (c is null) { errors.Add($"contributions[{i}]: 不能是 null"); continue; }
                if (c.Permissions?.IndexOf(null!) is >= 0 and var at) errors.Add($"{c.Master}/{c.Module}.permissions[{at}]: 不能是 null");
            }
        return errors;
    }

    private static IEnumerable<(string Owner, DataScope Scope)> Format31Scopes(AppPackageData package) =>
        package.Modules.SelectMany(m => m.Permissions.Select(p => (Owner: m.Code, p.Scope)))
            .Concat(package.Contributions.SelectMany(c => (c.Permissions ?? []).Select(p => (Owner: $"{c.Master}/{c.Module}", p.Scope))))
            .Where(x => x.Scope is DataScope.Department or DataScope.DepartmentTree)
            .Select(x => (x.Owner, x.Scope!.Value));

    private static IEnumerable<string> ViewerOps(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject o:
                if (o["op"] is JsonValue ov && ov.TryGetValue<string>(out var op) && op is "isMe" or "userActive") yield return op;
                foreach (var (_, child) in o)
                    foreach (var x in ViewerOps(child)) yield return x;
                break;
            case JsonArray a:
                foreach (var child in a)
                    foreach (var x in ViewerOps(child)) yield return x;
                break;
        }
    }

    internal static List<string> Format29KeysInOlderFormat(JsonObject obj)
    {
        var errors = new List<string>();
        if (obj["modules"] is not JsonArray modules) return errors;
        foreach (var module in modules.OfType<JsonObject>())
        {
            if (module["views"] is not JsonArray views) continue;
            var code = module["code"] is JsonValue v && v.TryGetValue<string>(out var c) ? c : "?";
            foreach (var view in views.OfType<JsonObject>())
                foreach (var key in new[] { "display", "board" }.Where(view.ContainsKey))
                    errors.Add($"{code}.views: formatVersion {AppPackageValidator.BoardViewFormatVersion} 才支援 {key}");
        }
        return errors;
    }

    internal static List<string> Format27KeysInOlderFormat(JsonObject obj)
    {
        var errors = new List<string>();
        if (obj["reports"] is not JsonArray reports) return errors;
        foreach (var report in reports.OfType<JsonObject>())
        {
            if (report["definition"] is not JsonObject definition) continue;
            var code = report["code"] is JsonValue v && v.TryGetValue<string>(out var c) ? c : "?";
            if (definition.ContainsKey("layout"))
                errors.Add($"reports[{code}].definition.layout: formatVersion {AppPackageValidator.ReportWindowLayoutFormatVersion} 才支援 layout");
            if (definition["measures"] is JsonArray measures)
                foreach (var measure in measures.OfType<JsonObject>().Where(m => m.ContainsKey("window")))
                    errors.Add($"reports[{code}].definition.measures[{measure["id"]}].window: formatVersion {AppPackageValidator.ReportWindowLayoutFormatVersion} 才支援 window");
        }
        return errors;
    }

    internal static List<string> Format26KeysInOlderFormat(JsonObject obj)
    {
        var errors = new List<string>();
        if (obj["reports"] is not JsonArray reports) return errors;
        foreach (var report in reports.OfType<JsonObject>())
        {
            if (report["definition"] is not JsonObject definition) continue;
            var code = report["code"] is JsonValue v && v.TryGetValue<string>(out var c) ? c : "?";
            foreach (var key in new[] { "subtotals", "topN" })
                if (definition.ContainsKey(key))
                    errors.Add($"reports[{code}].definition.{key}: formatVersion {AppPackageValidator.ReportStructureFormatVersion} 才支援 {key}");
        }
        return errors;
    }

    internal static List<string> Format18KeysInOlderFormat(JsonObject obj, int version)
    {
        var errors = new List<string>();
        if (version >= AppPackageValidator.AmendFormatVersion) return errors;
        string Need(string at, string key) => $"{at}: formatVersion {AppPackageValidator.AmendFormatVersion} 才支援 {key}";
        static IEnumerable<JsonObject> Objects(JsonNode? n) => n is JsonArray a ? a.OfType<JsonObject>() : [];
        static string Code(JsonObject o, string key) => o[key] is JsonValue v && v.TryGetValue<string>(out var c) ? c : "?";
        foreach (var w in Objects(obj["workflows"]))
            foreach (var st in Objects(w["states"]).Where(st => st.ContainsKey("amending")))
                errors.Add(Need($"workflows[{Code(w, "module")}].states[{Code(st, "option")}].amending", "amending"));
        foreach (var ev in Objects(obj["events"]).Where(e => e.ContainsKey("amend")))
            errors.Add(Need($"events[{Code(ev, "code")}]", "amend"));
        foreach (var g in Objects(obj["integrations"]))
            foreach (var ev in Objects(g["events"]).Where(e => e.ContainsKey("amend")))
                errors.Add(Need($"integrations[{Code(g, "code")}].events[{Code(ev, "code")}]", "amend"));
        foreach (var m in Objects(obj["modules"]))
            foreach (var b in Objects(m["blocks"]))
                foreach (var f in Objects(b["fields"]))
                    if (f["config"] is JsonObject config)
                        foreach (var key in new[] { "toleranceField", "defaultChain" }.Where(config.ContainsKey))
                            errors.Add(Need($"{Code(m, "code")}.{Code(f, "code")}", $"config.{key}"));
        return errors;
    }

    private static readonly string[] Format19ConfigKeys = ["lockWhenReferenced", "lookup", "scaleFrom", "perUnitOf"];

    /// <summary>套件裡所有欄位設定：模組欄位、主檔貢獻欄位、整合欄位；At 是錯誤訊息用的「模組.欄位」。</summary>
    private static IEnumerable<(string At, JsonObject Config)> FieldConfigs(JsonObject obj)
    {
        static IEnumerable<JsonObject> Objects(JsonNode? n) => n is JsonArray a ? a.OfType<JsonObject>() : [];
        static string Code(JsonObject o, string key) => o[key] is JsonValue v && v.TryGetValue<string>(out var c) ? c : "?";
        var fields = Objects(obj["modules"]).SelectMany(m => Objects(m["blocks"]).SelectMany(b => Objects(b["fields"]))
                .Select(f => (Module: Code(m, "code"), Field: f)))
            .Concat(Objects(obj["contributions"]).SelectMany(c => Objects(c["fields"]).Select(f => (Module: Code(c, "module"), Field: f))))
            .Concat(Objects(obj["integrations"]).SelectMany(g => Objects(g["fields"]).Select(f => (Module: Code(f, "module"), Field: f))));
        return fields.Where(x => x.Field["config"] is JsonObject).Select(x => ($"{x.Module}.{Code(x.Field, "code")}", (JsonObject)x.Field["config"]!));
    }

    /// <summary>格式 19 的新鍵（s2g1）在 18 以下出現就拒絕，判斷方式同 <see cref="Format18KeysInOlderFormat"/>。</summary>
    internal static List<string> Format19KeysInOlderFormat(JsonObject obj, int version)
    {
        var errors = new List<string>();
        if (version >= AppPackageValidator.UnitFormatVersion) return errors;
        string Need(string at, string key) => $"{at}: formatVersion {AppPackageValidator.UnitFormatVersion} 才支援 {key}";
        var isMaster = obj["manifest"] is JsonObject m && m["kind"] is JsonValue k && k.TryGetValue<string>(out var kind) && kind == "master";
        if (isMaster && obj["checks"] is JsonArray { Count: > 0 }) errors.Add(Need("checks", "checks"));
        if (obj.ContainsKey("seedRecords")) errors.Add(Need("seedRecords", "seedRecords"));
        foreach (var (at, config) in FieldConfigs(obj))
        {
            foreach (var key in Format19ConfigKeys.Where(config.ContainsKey))
                errors.Add(Need(at, $"config.{key}"));
            // linePick 的 derive 是格式 15；沒有 linePick 的 derive（只鎖不推得）是格式 19
            if (config.ContainsKey("derive") && !config.ContainsKey("linePick")) errors.Add(Need(at, "config.derive"));
            if (config["defaultChain"] is JsonArray chain && chain.OfType<JsonObject>().Any(l => l.ContainsKey("lookup")))
                errors.Add(Need(at, "config.defaultChain[].lookup"));
        }
        return errors;
    }

    /// <summary>
    /// 格式 20 的新鍵（s2g2）在 19 以下出現就拒絕，判斷方式同 <see cref="Format18KeysInOlderFormat"/>：轉換（含整合轉換）的 header.same、
    /// 模組與貢獻欄位的 linePick（整合欄位的 linePick 是格式 15）、整合欄位的 derivedFrom 與 refGuard、整合的 blockWhenSet。
    /// </summary>
    internal static List<string> Format20KeysInOlderFormat(JsonObject obj, int version)
    {
        var errors = new List<string>();
        if (version >= AppPackageValidator.ReturnFormatVersion) return errors;
        string Need(string at, string key) => $"{at}: formatVersion {AppPackageValidator.ReturnFormatVersion} 才支援 {key}";
        static IEnumerable<JsonObject> Objects(JsonNode? n) => n is JsonArray a ? a.OfType<JsonObject>() : [];
        static string Code(JsonObject o, string key) => o[key] is JsonValue v && v.TryGetValue<string>(out var c) ? c : "?";
        var conversions = Objects(obj["conversions"]).Concat(Objects(obj["integrations"]).SelectMany(g => Objects(g["conversions"])));
        foreach (var c in conversions.Where(c => c["header"] is JsonObject h && h.ContainsKey("same")))
            errors.Add(Need($"conversions[{Code(c, "code")}].header", "header.same"));
        var own = Objects(obj["modules"]).SelectMany(m => Objects(m["blocks"]).SelectMany(b => Objects(b["fields"])).Select(f => (Module: Code(m, "code"), Field: f)))
            .Concat(Objects(obj["contributions"]).SelectMany(c => Objects(c["fields"]).Select(f => (Module: Code(c, "module"), Field: f))));
        foreach (var (module, f) in own.Where(x => x.Field["config"] is JsonObject config && config.ContainsKey("linePick")))
            errors.Add(Need($"{module}.{Code(f, "code")}", "config.linePick"));
        foreach (var f in Objects(obj["integrations"]).SelectMany(g => Objects(g["fields"])).Where(f => f["config"] is JsonObject config && config.ContainsKey("derivedFrom")))
            errors.Add(Need($"{Code(f, "module")}.{Code(f, "code")}", "config.derivedFrom"));
        foreach (var f in Objects(obj["integrations"]).SelectMany(g => Objects(g["fields"])).Where(f => f["config"] is JsonObject config && config.ContainsKey("refGuard")))
            errors.Add(Need($"{Code(f, "module")}.{Code(f, "code")}", "config.refGuard"));
        foreach (var g in Objects(obj["integrations"]).Where(g => g.ContainsKey("blockWhenSet")))
            errors.Add(Need($"integrations[{Code(g, "code")}]", "blockWhenSet"));
        ReferenceFieldRefs(obj, errors, Need);
        return errors;
    }

    private static readonly string[] Format21EffectKeys = ["key", "keyFrom", "amount", "altRatio", "onShort"];

    /// <summary>
    /// 格式 21 的新鍵（s2g4）在 20 以下出現就拒絕，判斷方式同 <see cref="Format18KeysInOlderFormat"/>：分錄的 balance、allocation，
    /// 效果種類 claim、release 與效果的 key、keyFrom、amount、altRatio、onShort，檢查的 severity，整合事件的 activeIsPolicy，整合欄位設定的 traceTotal、formula、resultType；
    /// s2g4b 的觸發 on action／schedule 與 at、orderBy，amend 的 mode、releaseSet。
    /// </summary>
    internal static List<string> Format21KeysInOlderFormat(JsonObject obj, int version)
    {
        var errors = new List<string>();
        if (version >= AppPackageValidator.AllocationFormatVersion) return errors;
        string Need(string at, string key) => $"{at}: formatVersion {AppPackageValidator.AllocationFormatVersion} 才支援 {key}";
        static IEnumerable<JsonObject> Objects(JsonNode? n) => n is JsonArray a ? a.OfType<JsonObject>() : [];
        static string Code(JsonObject o, string key) => o[key] is JsonValue v && v.TryGetValue<string>(out var c) ? c : "?";
        foreach (var l in Objects(obj["ledgers"]))
            foreach (var key in new[] { "balance", "allocation" }.Where(l.ContainsKey))
                errors.Add(Need($"ledgers[{Code(l, "module")}]", key));
        var integrations = Objects(obj["integrations"]).ToList();
        // 整合欄位的履約欄位與公式（審查 R8）：依原始鍵判斷，traceTotal: null 也算
        foreach (var f in integrations.SelectMany(g => Objects(g["fields"])))
            if (f["config"] is JsonObject config)
                foreach (var key in new[] { "traceTotal", "formula", "resultType" }.Where(config.ContainsKey))
                    errors.Add(Need($"{Code(f, "module")}.{Code(f, "code")}", $"config.{key}"));
        var events = Objects(obj["events"]).Select(e => (At: $"events[{Code(e, "code")}]", Event: e))
            .Concat(integrations.SelectMany(g => Objects(g["events"]).Select(e => (At: $"integrations[{Code(g, "code")}].events[{Code(e, "code")}]", Event: e))));
        foreach (var (at, e) in events)
        {
            if (e.ContainsKey("activeIsPolicy")) errors.Add(Need(at, "activeIsPolicy"));
            if (e["trigger"] is JsonObject tr)
            {
                if (tr["on"] is JsonValue on && on.TryGetValue<string>(out var onText) && onText is "action" or "schedule")
                    errors.Add(Need($"{at}.trigger", $"on {onText}"));
                foreach (var key in new[] { "at", "orderBy" }.Where(tr.ContainsKey)) errors.Add(Need($"{at}.trigger", key));
            }
            if (e["amend"] is JsonObject am)
                foreach (var key in new[] { "mode", "releaseSet" }.Where(am.ContainsKey)) errors.Add(Need($"{at}.amend", key));
            foreach (var fx in Objects(e["effects"]))
            {
                if (fx["kind"] is JsonValue k && k.TryGetValue<string>(out var kind) && kind is "claim" or "release")
                    errors.Add(Need($"{at}.effects[{Code(fx, "code")}]", $"kind {kind}"));
                foreach (var key in Format21EffectKeys.Where(fx.ContainsKey))
                    errors.Add(Need($"{at}.effects[{Code(fx, "code")}]", key));
            }
        }
        var checks = Objects(obj["checks"]).Select(c => $"checks[{Code(c, "code")}]")
            .Zip(Objects(obj["checks"])).Concat(integrations.SelectMany(g => Objects(g["checks"]).Select(c => ($"integrations[{Code(g, "code")}].checks[{Code(c, "code")}]", c))));
        foreach (var (at, c) in checks.Where(x => x.Item2.ContainsKey("severity")))
            errors.Add(Need(at, "severity"));
        return errors;
    }

    /// <summary>
    /// 格式 22 的新鍵（s2g5）在 21 以下出現就拒絕，判斷方式同 <see cref="Format18KeysInOlderFormat"/>：分錄餘額的 suggest（C-06），
    /// 效果的 match、as 與 set[].from.as（C-08）。子表關係不是新鍵，由 <see cref="AppPackageValidator"/> 依結構判斷。
    /// </summary>
    internal static List<string> Format22KeysInOlderFormat(JsonObject obj, int version)
    {
        var errors = new List<string>();
        if (version >= AppPackageValidator.SubLineFormatVersion) return errors;
        string Need(string at, string key) => $"{at}: formatVersion {AppPackageValidator.SubLineFormatVersion} 才支援 {key}";
        static IEnumerable<JsonObject> Objects(JsonNode? n) => n is JsonArray a ? a.OfType<JsonObject>() : [];
        static string Code(JsonObject o, string key) => o[key] is JsonValue v && v.TryGetValue<string>(out var c) ? c : "?";
        foreach (var l in Objects(obj["ledgers"]))
        {
            if (l["balance"] is not JsonObject b) continue;
            if (b.ContainsKey("suggest")) errors.Add(Need($"ledgers[{Code(l, "module")}].balance", "suggest"));
            if (Objects(b["exclude"]).Any(x => x.ContainsKey("before"))) errors.Add(Need($"ledgers[{Code(l, "module")}].balance.exclude", "before"));
            if (Objects(b["exclude"]).Any(x => x.ContainsKey("onlyIf"))) errors.Add(Need($"ledgers[{Code(l, "module")}].balance.exclude", "onlyIf"));
            if (Objects(b["exclude"]).Any(x => x.ContainsKey("soonDays"))) errors.Add(Need($"ledgers[{Code(l, "module")}].balance.exclude", "soonDays"));
        }
        var integrations = Objects(obj["integrations"]).ToList();
        var events = Objects(obj["events"]).Select(e => (At: $"events[{Code(e, "code")}]", Event: e))
            .Concat(integrations.SelectMany(g => Objects(g["events"]).Select(e => (At: $"integrations[{Code(g, "code")}].events[{Code(e, "code")}]", Event: e))));
        foreach (var (at, e) in events)
            foreach (var fx in Objects(e["effects"]))
            {
                var fxAt = $"{at}.effects[{Code(fx, "code")}]";
                foreach (var key in new[] { "match", "as" }.Where(fx.ContainsKey)) errors.Add(Need(fxAt, key));
                if (Objects(fx["set"]).Any(s => s["from"] is JsonObject from && from.ContainsKey("as"))) errors.Add(Need(fxAt, "set[].from.as"));
                if (Objects(fx["set"]).Any(s => s["from"] is JsonObject from && from.ContainsKey("via") && Code(from, "side") == "line"))
                    errors.Add(Need(fxAt, "set[].from.via（side line）"));
                if (Objects(fx["eachWhere"]).Any(w => w.ContainsKey("is"))) errors.Add(Need(fxAt, "eachWhere[].is"));
            }
        var checks = Objects(obj["checks"]).Select(c => (At: $"checks[{Code(c, "code")}]", Check: c))
            .Concat(integrations.SelectMany(g => Objects(g["checks"]).Select(c => (At: $"integrations[{Code(g, "code")}].checks[{Code(c, "code")}]", Check: c))));
        foreach (var (at, c) in checks.Where(x => x.Check.ContainsKey("onEnter"))) errors.Add(Need(at, "onEnter"));
        // 子表轉換：頂層與整合位置同一道閘門（fix2 N13）
        var conversions = Objects(obj["conversions"]).Select(c => (At: $"conversions[{Code(c, "code")}]", Conversion: c))
            .Concat(integrations.SelectMany(g => Objects(g["conversions"]).Select(c => (At: $"integrations[{Code(g, "code")}].conversions[{Code(c, "code")}]", Conversion: c))));
        foreach (var (at, c) in conversions.Where(x => x.Conversion["lines"] is JsonObject lines && lines.ContainsKey("subLines")))
            errors.Add(Need($"{at}.lines", "subLines"));
        foreach (var (at, config) in FieldConfigs(obj))
        {
            if (Objects(config["defaultChain"]).Any(l => l.ContainsKey("asSystem"))) errors.Add(Need(at, "config.defaultChain[].asSystem"));
            // 位數來源經參照的第一層寫 $parent.<表頭參照>（s2g5 R9，fix2 N13）
            if (config["scaleFrom"] is JsonObject scale && scale["via"] is JsonArray via
                && via.Any(v => v is JsonValue s && s.TryGetValue<string>(out var text) && text.StartsWith("$parent.", StringComparison.Ordinal)))
                errors.Add(Need(at, "config.scaleFrom.via 的 $parent.<表頭參照>"));
        }
        // 整合欄位的帶值鏈與布林型別（s2g5 T-G50）
        foreach (var g in integrations)
            foreach (var f in Objects(g["fields"]))
            {
                var fat = $"integrations[{Code(g, "code")}].fields[{Code(f, "module")}.{Code(f, "code")}]";
                if (f["config"] is JsonObject c && c.ContainsKey("defaultChain")) errors.Add(Need(fat, "config.defaultChain"));
                if (Code(f, "type") == "boolean") errors.Add(Need(fat, "布林型別"));
            }
        // 報表分組的空值顯示字與到期標示（s2g5 §10.5）
        foreach (var r in Objects(obj["reports"]))
            foreach (var g in Objects((r["definition"] as JsonObject)?["groups"]))
                foreach (var key in new[] { "blankLabel", "dueSoonDays" }.Where(g.ContainsKey))
                    errors.Add(Need($"reports[{Code(r, "code")}].definition.groups", key));
        return errors;
    }

    /// <summary>
    /// 格式 23 的新鍵（tx1a）在 22 以下出現就拒絕，判斷方式同 <see cref="Format18KeysInOlderFormat"/>（依原始鍵，值是 null 也算）：
    /// 欄位 config.refGuard 的陣列與條件的 eq、defaultChain 一層的 flagged 與 onCreateOnly、fill.map[].convert、頂層的 feeds（s2ha），
    /// 公式的 ROUNDUP、ROUNDDOWN 與 ROUND 的位數不是數字常數。
    /// </summary>
    internal static List<string> Format23KeysInOlderFormat(JsonObject obj, int version)
    {
        var errors = new List<string>();
        if (version >= AppPackageValidator.TaxFormatVersion) return errors;
        string Need(string at, string key) => $"{at}: formatVersion {AppPackageValidator.TaxFormatVersion} 才支援 {key}";
        static IEnumerable<JsonObject> Objects(JsonNode? n) => n is JsonArray a ? a.OfType<JsonObject>() : [];
        if (obj.ContainsKey("feeds")) errors.Add(Need("feeds", "feeds"));
        foreach (var (at, config) in FieldConfigs(obj))
        {
            if (config.ContainsKey("refGuard") && (config["refGuard"] is not JsonObject guard || guard.ContainsKey("eq")))
                errors.Add(Need(at, "config.refGuard 的陣列與 eq"));
            foreach (var key in new[] { "flagged", "onCreateOnly" })
                if (config["defaultChain"] is JsonArray chain && chain.OfType<JsonObject>().Any(l => l.ContainsKey(key)))
                    errors.Add(Need(at, $"config.defaultChain[].{key}"));
            if (config["fill"] is JsonObject fill && Objects(fill["map"]).Any(m => m.ContainsKey("convert")))
                errors.Add(Need(at, "config.fill.map[].convert"));
            if (config["formula"] is JsonValue f && f.TryGetValue<string>(out var formula) && AppPackageValidator.UsesTaxRounding(formula))
                errors.Add(Need(at, "公式的 ROUNDUP、ROUNDDOWN 或 ROUND 的欄位位數"));
        }
        return errors;
    }

    /// <summary>
    /// 格式 30 的新鍵（s3c1，s3c 設計 §11.1）在 29 以下出現就拒絕，判斷方式同 <see cref="Format18KeysInOlderFormat"/>（依原始鍵，值是 null 也算）：
    /// 文字欄位的 config.pattern（K-10）。
    /// </summary>
    internal static List<string> Format30KeysInOlderFormat(JsonObject obj, int version)
    {
        var errors = new List<string>();
        if (version >= AppPackageValidator.CoreOneFormatVersion) return errors;
        string Need(string at, string key) => $"{at}: formatVersion {AppPackageValidator.CoreOneFormatVersion} 才支援 {key}";
        // 應用程式積木包的出廠記錄（K-12）；主檔積木包從格式 19 就有
        var isMaster = obj["manifest"] is JsonObject m && m["kind"] is JsonValue k && k.TryGetValue<string>(out var kind) && kind == "master";
        if (!isMaster && obj.ContainsKey("seedRecords")) errors.Add(Need("seedRecords", "應用程式積木包的 seedRecords"));
        foreach (var (at, config) in FieldConfigs(obj))
        {
            if (config.ContainsKey("pattern")) errors.Add(Need(at, "config.pattern"));
            if (config["formula"] is JsonValue fx && fx.TryGetValue<string>(out var formula) && Domain.Formulas.FormulaReferences.HasParent(formula))
                errors.Add(Need(at, "公式的 {$parent.欄位}"));
        }
        // 事件 set 的取值鏈與查表（K-02）、效果的明細樣板 lines（K-01）
        static IEnumerable<JsonObject> Objects(JsonNode? n) => n is JsonArray a ? a.OfType<JsonObject>() : [];
        static string Code(JsonObject o, string key) => o[key] is JsonValue v && v.TryGetValue<string>(out var c) ? c : "?";
        var events = Objects(obj["events"]).Select(e => (At: $"events[{Code(e, "code")}]", Event: e))
            .Concat(Objects(obj["integrations"]).SelectMany(g => Objects(g["events"]).Select(e => (At: $"integrations[{Code(g, "code")}].events[{Code(e, "code")}]", Event: e))));
        foreach (var (at, e) in events)
        {
            foreach (var fx in Objects(e["effects"]).Where(fx => fx.ContainsKey("lines"))) errors.Add(Need($"{at}.effects[{Code(fx, "code")}]", "lines"));
            var sets = Objects(e["effects"]).Select(fx => (At: $"{at}.effects[{Code(fx, "code")}]", Sets: Objects(fx["set"])))
                .Append(($"{at}.amend", e["amend"] is JsonObject am ? Objects(am["releaseSet"]) : []));
            foreach (var (setAt, list) in sets)
                foreach (var key in new[] { "chain", "lookup" }.Where(k => list.Any(s => s.ContainsKey(k))))
                    errors.Add(Need(setAt, $"set[].{key}"));
        }
        return errors;
    }

    /// <summary>
    /// 格式 32 的新鍵（s3c3，s3c 設計 §11.1）在 31 以下出現就拒絕，判斷方式同 <see cref="Format18KeysInOlderFormat"/>（依原始鍵，值是 null 也算）：
    /// 頂層 traceTotals 與 relation headerTrace（K-04）、自動轉移不寫 lines（K-05）、linePick 的 multiple／match／defaults（K-07）、
    /// defaultChain 一層的 when（K-08）、轉換明細的 anyOf 與條件的 onEmpty（K-11）。
    /// </summary>
    internal static List<string> Format32KeysInOlderFormat(JsonObject obj, int version)
    {
        var errors = new List<string>();
        if (version >= AppPackageValidator.CoreTwoFormatVersion) return errors;
        string Need(string at, string key) => $"{at}: formatVersion {AppPackageValidator.CoreTwoFormatVersion} 才支援 {key}";
        static IEnumerable<JsonObject> Objects(JsonNode? n) => n is JsonArray a ? a.OfType<JsonObject>() : [];
        static string Code(JsonObject o, string key) => o[key] is JsonValue v && v.TryGetValue<string>(out var c) ? c : "?";
        if (obj.ContainsKey("traceTotals")) errors.Add(Need("traceTotals", "頂層 traceTotals"));
        foreach (var (at, config) in FieldConfigs(obj))
        {
            if (config["relation"] is JsonValue r && r.TryGetValue<string>(out var relation)
                && string.Equals(relation, "headerTrace", StringComparison.OrdinalIgnoreCase))
                errors.Add(Need(at, "config.relation headerTrace"));
            if (config["linePick"] is JsonObject pick)
                foreach (var key in new[] { "multiple", "match", "defaults" }.Where(pick.ContainsKey))
                    errors.Add(Need(at, $"config.linePick.{key}"));
            if (config["defaultChain"] is JsonArray chain && chain.OfType<JsonObject>().Any(l => l.ContainsKey("when")))
                errors.Add(Need(at, "config.defaultChain[].when"));
        }
        foreach (var w in Objects(obj["workflows"]))
            foreach (var t in Objects(w["transitions"]))
                if (t["auto"] is JsonObject auto && !auto.ContainsKey("lines"))
                    errors.Add(Need($"workflows[{Code(w, "module")}].transitions[{Code(t, "from")}>{Code(t, "to")}].auto", "不寫 lines 的自動轉移（表頭條件）"));
        var conversions = Objects(obj["conversions"]).Select(c => (At: $"conversions[{Code(c, "code")}]", Conversion: c))
            .Concat(Objects(obj["integrations"]).SelectMany(g => Objects(g["conversions"]).Select(c => (At: $"integrations[{Code(g, "code")}].conversions[{Code(c, "code")}]", Conversion: c))));
        foreach (var (at, c) in conversions)
        {
            if (c["lines"] is not JsonObject lines) continue;
            if (lines.ContainsKey("anyOf")) errors.Add(Need($"{at}.lines", "anyOf"));
            if (lines["where"] is JsonObject where && where.ContainsKey("onEmpty")) errors.Add(Need($"{at}.lines.where", "onEmpty"));
        }
        return errors;
    }

    /// <summary>
    /// 格式 33（#509）在 32 以下出現就拒絕：出廠記錄的值寫成物件（參照欄位的 {by, value}）。依原始 JSON 判斷，
    /// 32 以下物件值本來就不合法，這裡只是讓錯誤訊息指出要升格式。
    /// </summary>
    /// <summary>
    /// 格式 35（s3c5）：報表分組或欄分組帶 ageBreaks、bucket 是 age，或 headerTrace 欄位帶 linePick、derive；34 以下帶了整份拒絕（依原始 JSON，值是 null 也算）。
    /// </summary>
    internal static List<string> Format35KeysInOlderFormat(JsonObject obj, int version)
    {
        var errors = new List<string>();
        if (version >= AppPackageValidator.HeaderPickFormatVersion) return errors;
        static IEnumerable<JsonObject> Objects(JsonNode? n) => n is JsonArray a ? a.OfType<JsonObject>() : [];
        static string? Str(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
        foreach (var report in Objects(obj["reports"]))
        {
            if (report["definition"] is not JsonObject d) continue;
            var groups = Objects(d["groups"]).Concat(d["layout"] is JsonObject l && l["columnGroup"] is JsonObject c ? [c] : []);
            if (groups.Any(g => g.ContainsKey("ageBreaks") || Str(g["bucket"]) == DynamicModules.Domain.Reports.ReportAging.Bucket))
                errors.Add($"reports[{Str(report["code"])}]: formatVersion {AppPackageValidator.AgeBucketFormatVersion} 才支援帳齡分段（bucket age、ageBreaks）");
        }
        foreach (var m in Objects(obj["modules"]))
            foreach (var f in Objects(m["blocks"]).SelectMany(b => Objects(b["fields"])))
                if (f["config"] is JsonObject config && Str(config["relation"]) == "headerTrace" && (config.ContainsKey("linePick") || config.ContainsKey("derive")))
                    errors.Add($"{Str(m["code"])}.{Str(f["code"])}: formatVersion {AppPackageValidator.HeaderPickFormatVersion} 起 headerTrace 欄位才能設定 linePick、derive");
        return errors;
    }

    /// <summary>
    /// 格式 36（s4p1 K-01）：轉換明細的 groupBy、headerFromLines，35 以下帶了整份拒絕（依原始 JSON，值是 null 也算）。
    /// 不論格式，寫在轉換本身或 header（不在 lines 裡）一律拒絕：表頭轉換不能分組。
    /// </summary>
    internal static List<string> Format36KeysInOlderFormat(JsonObject obj, int version)
    {
        var errors = new List<string>();
        static IEnumerable<JsonObject> Objects(JsonNode? n) => n is JsonArray a ? a.OfType<JsonObject>() : [];
        static string Code(JsonObject o, string key) => o[key] is JsonValue v && v.TryGetValue<string>(out var c) ? c : "?";
        string[] keys = ["groupBy", "headerFromLines"];
        var conversions = Objects(obj["conversions"]).Select(c => (At: $"conversions[{Code(c, "code")}]", Conversion: c))
            .Concat(Objects(obj["integrations"]).SelectMany(g => Objects(g["conversions"]).Select(c => (At: $"integrations[{Code(g, "code")}].conversions[{Code(c, "code")}]", Conversion: c))));
        foreach (var (at, c) in conversions)
        {
            if (keys.Any(c.ContainsKey) || c["header"] is JsonObject h && keys.Any(h.ContainsKey))
                errors.Add($"{at}: 表頭轉換不能分組（groupBy、headerFromLines 只能寫在 lines 裡）");
            if (version < AppPackageValidator.GroupByFormatVersion && c["lines"] is JsonObject lines && keys.Any(lines.ContainsKey))
                errors.Add($"{at}.lines: formatVersion {AppPackageValidator.GroupByFormatVersion} 才支援 groupBy、headerFromLines");
        }
        return errors;
    }

    /// <summary>
    /// 格式 37（s4p2）：頂層 structures（K-02）、模組 copy（K-04）、欄位 lockWhenReferenced 的物件形（transitions，K-03）、
    /// 事件效果的 each 物件形、trace、sync（K-05）、查表的 date.orToday 與 value "$id"（C-01 擴充）；36 以下帶了整份拒絕（依原始 JSON，值是 null 也算）。
    /// </summary>
    internal static List<string> Format37KeysInOlderFormat(JsonObject obj, int version)
    {
        var errors = new List<string>();
        if (version >= AppPackageValidator.StructureFormatVersion) return errors;
        static IEnumerable<JsonObject> Objects(JsonNode? n) => n is JsonArray a ? a.OfType<JsonObject>() : [];
        static string Code(JsonObject o, string key) => o[key] is JsonValue v && v.TryGetValue<string>(out var c) ? c : "?";
        var need = $"formatVersion {AppPackageValidator.StructureFormatVersion} 才支援";
        if (obj.ContainsKey("structures")) errors.Add($"structures: {need} structures");
        foreach (var m in Objects(obj["modules"]))
        {
            if (m.ContainsKey("copy")) errors.Add($"modules[{Code(m, "code")}].copy: {need} copy");
            foreach (var f in Objects(m["blocks"]).SelectMany(b => Objects(b["fields"]))) Field($"{Code(m, "code")}.{Code(f, "code")}", f);
        }
        foreach (var c in Objects(obj["contributions"]))
            foreach (var f in Objects(c["fields"])) Field($"contributions[{Code(c, "master")}/{Code(c, "module")}].{Code(f, "code")}", f);
        foreach (var g in Objects(obj["integrations"]))
            foreach (var f in Objects(g["fields"])) Field($"integrations[{Code(g, "code")}].{Code(f, "module")}.{Code(f, "code")}", f);
        var events = Objects(obj["events"]).Select(e => (At: $"events[{Code(e, "code")}]", Event: e))
            .Concat(Objects(obj["integrations"]).SelectMany(g => Objects(g["events"]).Select(e => (At: $"integrations[{Code(g, "code")}].events[{Code(e, "code")}]", Event: e))));
        foreach (var (at, e) in events)
            foreach (var fx in Objects(e["effects"]))
            {
                var fat = $"{at}.effects[{Code(fx, "code")}]";
                if (fx["each"] is JsonObject) errors.Add($"{fat}.each: {need} each 物件形（via、lines）");
                if (fx.ContainsKey("trace")) errors.Add($"{fat}.trace: {need} trace");
                if (fx.ContainsKey("sync")) errors.Add($"{fat}.sync: {need} sync");
            }
        return errors;

        void Field(string at, JsonObject f)
        {
            if (f["config"] is not JsonObject config) return;
            if (config["lockWhenReferenced"] is JsonObject) errors.Add($"{at}.config.lockWhenReferenced: {need} transitions");
            var tables = new List<JsonObject>();
            if (config["lookup"] is JsonObject own) tables.Add(own);
            tables.AddRange(Objects(config["defaultChain"]).Select(l => l["lookup"]).OfType<JsonObject>());
            foreach (var t in tables)
            {
                if (t["date"] is JsonObject date && date.ContainsKey("orToday")) errors.Add($"{at}.config.lookup.date.orToday: {need} orToday");
                if (t["value"] is JsonValue v && v.TryGetValue<string>(out var s) && s == Domain.ValueObjects.LookupConfig.SelfValue)
                    errors.Add($"{at}.config.lookup.value: {need} \"{Domain.ValueObjects.LookupConfig.SelfValue}\"");
            }
        }
    }

    /// <summary>
    /// 格式 40（s4p3）：轉換明細的 limit（K-09）、佔用效果的 locksSource 與 inUseHint（K-10）；39 以下帶了整份拒絕（依原始 JSON，值是 null 也算）。
    /// 40 起也依原始 JSON 驗值：limit 只收字串 always、onConvert，locksSource 只收布林；寫 null 不當成沒寫（只有沒寫 limit 才當 always）。
    /// </summary>
    internal static List<string> Format40Keys(JsonObject obj, int version)
    {
        var errors = new List<string>();
        static IEnumerable<JsonObject> Objects(JsonNode? n) => n is JsonArray a ? a.OfType<JsonObject>() : [];
        static string Code(JsonObject o, string key) => o[key] is JsonValue v && v.TryGetValue<string>(out var c) ? c : "?";
        var need = $"formatVersion {AppPackageValidator.AllocationSourceFormatVersion} 才支援";
        var older = version < AppPackageValidator.AllocationSourceFormatVersion;
        var conversions = Objects(obj["conversions"]).Select(c => (At: $"conversions[{Code(c, "code")}]", Conversion: c))
            .Concat(Objects(obj["integrations"]).SelectMany(g => Objects(g["conversions"]).Select(c => (At: $"integrations[{Code(g, "code")}].conversions[{Code(c, "code")}]", Conversion: c))));
        foreach (var (at, c) in conversions)
        {
            if (c["lines"] is not JsonObject lines || !lines.ContainsKey("limit")) continue;
            if (older) errors.Add($"{at}.lines.limit: {need} limit");
            else if (lines["limit"] is not JsonValue v || !v.TryGetValue<string>(out var limit) || !Domain.Entities.Dynamic.ConversionLines.IsValidLimit(limit))
                errors.Add($"{at}.lines.limit: 只能是 always 或 onConvert");
        }
        var events = Objects(obj["events"]).Select(e => (At: $"events[{Code(e, "code")}]", Event: e))
            .Concat(Objects(obj["integrations"]).SelectMany(g => Objects(g["events"]).Select(e => (At: $"integrations[{Code(g, "code")}].events[{Code(e, "code")}]", Event: e))));
        foreach (var (at, e) in events)
            foreach (var fx in Objects(e["effects"]))
            {
                var fat = $"{at}.effects[{Code(fx, "code")}]";
                if (fx.ContainsKey("locksSource"))
                {
                    if (older) errors.Add($"{fat}.locksSource: {need} locksSource");
                    else if (fx["locksSource"] is not JsonValue b || b.GetValueKind() is not (JsonValueKind.True or JsonValueKind.False))
                        errors.Add($"{fat}.locksSource: 要寫 true 或 false");
                }
                if (fx.ContainsKey("inUseHint"))
                {
                    if (older) errors.Add($"{fat}.inUseHint: {need} inUseHint");
                    else if (fx["inUseHint"] is not JsonObject) errors.Add($"{fat}.inUseHint: 要寫多語文字物件");
                }
            }
        return errors;
    }

    /// <summary>
    /// 格式 42（ac2r）：linePick.where 的數字條件（op、value、compareTo）、linePick.remainingOnly、頂層 upgradeTogether；
    /// 41 以下帶了整份拒絕（依原始 JSON，值是 null 也算）。42 起 upgradeTogether 寫 null 也拒絕（反序列化後和沒寫分不出來）。
    /// 轉換、事件與履約來源的 where 沒有這些屬性，寫了由反序列化的未知鍵拒絕。
    /// </summary>
    internal static List<MessageRef> Format42Keys(JsonObject obj, int version)
    {
        var errors = new List<MessageRef>();
        if (version >= AppPackageValidator.PickFilterFormatVersion)
        {
            if (obj.ContainsKey("upgradeTogether") && obj["upgradeTogether"] is null) errors.Add(MessageRef.Of(MessageText.UpgradeTogetherNull));
            return errors;
        }
        void Need(string at, string key) => errors.Add(MessageRef.Of(MessageText.AppFormatKeyNeedsVersion, at, AppPackageValidator.PickFilterFormatVersion, key));
        if (obj.ContainsKey("upgradeTogether")) Need("upgradeTogether", "upgradeTogether");
        foreach (var (at, config) in FieldConfigs(obj))
        {
            if (config["linePick"] is not JsonObject pick) continue;
            if (pick.ContainsKey("remainingOnly")) Need(at, "config.linePick.remainingOnly");
            if (pick["where"] is JsonObject where)
                foreach (var key in new[] { "op", "value", "compareTo" }.Where(where.ContainsKey))
                    Need(at, $"config.linePick.where.{key}");
        }
        return errors;
    }

    /// <summary>
    /// 格式 43（s4p5）：計畫的 net 種類與它用到的鍵、來源引用夥伴模組、整合的 planOutputs；42 以下帶了整份拒絕（依原始 JSON，值是 null 也算）。
    /// </summary>
    internal static List<MessageRef> Format43Keys(JsonObject obj, int version)
    {
        var errors = new List<MessageRef>();
        if (version >= AppPackageValidator.NetPlanFormatVersion) return errors;
        static IEnumerable<JsonObject> Objects(JsonNode? n) => n is JsonArray a ? a.OfType<JsonObject>() : [];
        static string? Str(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
        void Need(string at, string key) => errors.Add(MessageRef.Of(MessageText.AppFormatKeyNeedsVersion, at, AppPackageValidator.NetPlanFormatVersion, key));
        void Keys(JsonNode? node, string at, params string[] keys)
        {
            if (node is JsonObject o)
                foreach (var key in keys.Where(o.ContainsKey)) Need(at, key);
        }
        foreach (var plan in Objects(obj["plans"]))
        {
            var at = $"plans[{Str(plan["code"]) ?? "?"}]";
            if (Str(plan["kind"]) == PlanService.PlanKinds.Net) Need(at, $"kind {PlanService.PlanKinds.Net}");
            Keys(plan, at, "demand", "explode", "recycle", "guide");
            foreach (var s in Objects(plan["supply"]))
            {
                Keys(s, $"{at}.supply", "date", "origin");
                if (Str(s["module"])?.Contains('/') == true) Need($"{at}.supply", $"module {Str(s["module"])}");
            }
            foreach (var o in Objects(plan["outputs"]))
            {
                Keys(o, $"{at}.outputs", "structureField", "plan");
                if (Str(o["per"]) == PlanService.PlanOutputs.PerSubject) Need($"{at}.outputs", $"per {PlanService.PlanOutputs.PerSubject}");
                foreach (var set in Objects(o["set"]).Concat(Objects(o["lineSet"]))) Keys(set, $"{at}.outputs", "integration");
            }
            if (plan["runLog"] is not JsonObject log) continue;
            Keys(log["header"], $"{at}.runLog.header", "counts", "recycled");
            Keys(log["columns"], $"{at}.runLog.columns", "level", "demand", "net", "date", "copy");
        }
        foreach (var g in Objects(obj["integrations"])) Keys(g, $"integrations[{Str(g["code"]) ?? "?"}]", "planOutputs");
        return errors;
    }

    /// <summary>格式 39（fl1 F-01）：欄位 config.editableAfterBooking（入帳後仍可補）；38 以下帶了整份拒絕（依原始 JSON，值是 false、null 也算）。</summary>
    internal static List<string> Format39KeysInOlderFormat(JsonObject obj, int version)
    {
        var errors = new List<string>();
        if (version >= AppPackageValidator.AnnotationFormatVersion) return errors;
        foreach (var (at, _) in FieldConfigs(obj).Where(x => x.Config.ContainsKey("editableAfterBooking")))
            errors.Add($"{at}: formatVersion {AppPackageValidator.AnnotationFormatVersion} 才支援 config.editableAfterBooking");
        return errors;
    }

    /// <summary>計畫宣告裡值是 null 的位置；條件（when、where）的內容由條件解析判斷，不往下看。</summary>
    private static IEnumerable<string> NullPaths(JsonNode? node, string path) => node switch
    {
        null => [path],
        JsonArray list => list.SelectMany((x, i) => NullPaths(x, $"{path}[{i}]")),
        JsonObject o => o.SelectMany(x => x is { Key: "when" or "where", Value: not null } ? [] : NullPaths(x.Value, $"{path}.{x.Key}")),
        _ => [],
    };

    /// <summary>
    /// 一般積木包（非主檔）模組欄位的 <c>active</c> 寫成 JSON null（fl1 審查 N8）：反序列化後 null 和沒寫分不出來，會被當成沒寫而收下，
    /// 與 app.schema.json（格式 39 起只收 false、38 以下不收）不一致。依原始 JSON 的鍵存在性拒絕；其他型別與 true 由反序列化與
    /// <see cref="AppPackageValidator"/> 照舊拒絕。主檔與 contributions 的欄位不在此列（它們的 active 收 true／false，契約不變）。
    /// </summary>
    internal static List<string> NullFieldActive(JsonObject obj, int version)
    {
        var errors = new List<string>();
        if (obj["manifest"] is JsonObject m && m["kind"] is JsonValue k && k.TryGetValue<string>(out var kind) && kind == AppManifest.MasterKindName) return errors;
        static IEnumerable<JsonObject> Objects(JsonNode? n) => n is JsonArray a ? a.OfType<JsonObject>() : [];
        static string Code(JsonObject o, string key) => o[key] is JsonValue v && v.TryGetValue<string>(out var c) ? c : "?";
        foreach (var mod in Objects(obj["modules"]))
            foreach (var f in Objects(mod["blocks"]).SelectMany(b => Objects(b["fields"])).Where(f => f.ContainsKey("active") && f["active"] is null))
                errors.Add($"{Code(mod, "code")}.{Code(f, "code")}.active: " + (version >= AppPackageValidator.RetiredFieldFormatVersion
                    ? "不能是 null，退役欄位寫 false，否則省略"
                    : "只有主檔積木包的模組與 contributions 的欄位可以設 active"));
        return errors;
    }

    /// <summary>
    /// 格式 38（gr1 K-01）：狀態的 editGroups（可修改的群組）；37 以下帶了整份拒絕（依原始 JSON，值是 null 也算）。
    /// 38 起明確寫 null 也拒絕（P2-01）：反序列化後 null 和沒寫分不出來，會被當成「有修改權限的人都能改」；與 app.schema.json（只收陣列）一致。
    /// </summary>
    internal static List<string> Format38KeysInOlderFormat(JsonObject obj, int version)
    {
        var errors = new List<string>();
        var newer = version >= AppPackageValidator.EditGroupsFormatVersion;
        static IEnumerable<JsonObject> Objects(JsonNode? n) => n is JsonArray a ? a.OfType<JsonObject>() : [];
        static string Code(JsonObject o, string key) => o[key] is JsonValue v && v.TryGetValue<string>(out var c) ? c : "?";
        foreach (var w in Objects(obj["workflows"]))
            foreach (var st in Objects(w["states"]).Where(st => st.ContainsKey("editGroups") && (!newer || st["editGroups"] is null)))
                errors.Add($"workflows[{Code(w, "module")}].states[{Code(st, "option")}].editGroups: " + (newer
                    ? "不能是 null，不限群組時省略"
                    : $"formatVersion {AppPackageValidator.EditGroupsFormatVersion} 才支援 editGroups"));
        return errors;
    }

    /// <summary>格式 34（s3c4）：事件 set[].from.field 寫 $self、整合欄位 derivedFrom.field 寫夥伴欄位（含 /）；33 以下帶了整份拒絕。</summary>
    internal static List<string> Format34KeysInOlderFormat(JsonObject obj, int version)
    {
        var errors = new List<string>();
        if (version >= AppPackageValidator.SelfAndPartnerDeriveFormatVersion) return errors;
        static IEnumerable<JsonObject> Objects(JsonNode? n) => n is JsonArray a ? a.OfType<JsonObject>() : [];
        static string? Str(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
        var events = Objects(obj["events"]).Concat(Objects(obj["integrations"]).SelectMany(g => Objects(g["events"])));
        foreach (var fx in events.SelectMany(e => Objects(e["effects"])))
            foreach (var set in Objects(fx["set"]).Concat(Objects(fx["lines"]).SelectMany(l => Objects(l["set"]))))
                if (set["from"] is JsonObject from && Str(from["field"]) == EventFrom.SelfSymbol)
                    errors.Add($"effects[{Str(fx["code"])}].set[{Str(set["to"])}]: formatVersion {AppPackageValidator.SelfAndPartnerDeriveFormatVersion} 才支援 $self");
        foreach (var f in Objects(obj["integrations"]).SelectMany(g => Objects(g["fields"])))
            if (f["config"] is JsonObject config && config["derivedFrom"] is JsonObject derived && Str(derived["field"]) is { } df && df.Contains('/'))
                errors.Add($"{Str(f["module"])}.{Str(f["code"])}: formatVersion {AppPackageValidator.SelfAndPartnerDeriveFormatVersion} 才支援 derivedFrom 讀夥伴模組的欄位");
        return errors;
    }

    internal static List<string> Format33KeysInOlderFormat(JsonObject obj, int version)
    {
        var errors = new List<string>();
        if (version >= AppPackageValidator.SeedReferenceFormatVersion || obj["seedRecords"] is not JsonArray seeds) return errors;
        for (var i = 0; i < seeds.Count; i++)
            // 項目不是物件（數字、字串、陣列）不在這裡判斷，交給反序列化回格式錯誤（400）；直接用字串索引會拋例外變 500（#509 審查）
            if (seeds[i] is JsonObject seed && seed["values"] is JsonObject values)
                foreach (var (code, value) in values.Where(v => v.Value is JsonObject))
                    errors.Add($"seedRecords[{i}].values.{code}: formatVersion {AppPackageValidator.SeedReferenceFormatVersion} 才支援參照欄位的出廠值");
        return errors;
    }

    /// <summary>
    /// 條件用 fieldRef 比兩個參照欄位是格式 20 起（s2g3）。模組內的條件寫欄位代號，其他地方寫限定名（&lt;模組&gt;.&lt;欄位&gt;）。
    /// </summary>
    private static void ReferenceFieldRefs(JsonObject obj, List<string> errors, Func<string, string, string> need)
    {
        static IEnumerable<JsonObject> Objects(JsonNode? n) => n is JsonArray a ? a.OfType<JsonObject>() : [];
        static string? Str(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
        static IEnumerable<JsonObject> Fields(JsonObject m) => Objects(m["blocks"]).SelectMany(b => Objects(b["fields"]));
        void Walk(JsonNode? node, HashSet<string> references, string at)
        {
            if (node is JsonArray array) { foreach (var item in array) Walk(item, references, at); return; }
            if (node is not JsonObject o) return;
            if (o["value"] is JsonObject value && Str(value["fieldRef"]) is { } other && Str(o["field"]) is { } field
                && (references.Contains(field) || references.Contains(other)))
                errors.Add(need(at, $"參照欄位的 fieldRef（{field}、{other}）"));
            foreach (var child in o) Walk(child.Value, references, at);
        }
        var qualified = new HashSet<string>(StringComparer.Ordinal);
        foreach (var m in Objects(obj["modules"]))
        {
            var own = Fields(m).Where(f => Str(f["type"]) == "reference").Select(f => Str(f["code"]) ?? "").ToHashSet(StringComparer.Ordinal);
            qualified.UnionWith(own.Select(code => $"{Str(m["code"])}.{code}"));
            Walk(m, own, $"modules[{Str(m["code"])}]");
        }
        qualified.UnionWith(Objects(obj["integrations"]).SelectMany(g => Objects(g["fields"])).Where(f => Str(f["type"]) == "reference")
            .Select(f => $"{Str(f["module"])}.{Str(f["code"])}"));
        foreach (var section in obj.Where(p => p.Key != "modules")) Walk(section.Value, qualified, section.Key);
    }

    private static void DropExtensionProperties(JsonObject obj)
    {
        foreach (var name in obj.Select(p => p.Key).Where(k => k.StartsWith("x-", StringComparison.Ordinal)).ToList())
            obj.Remove(name);
    }

    /// <summary>System.Text.Json 預設讓後面的重複屬性覆蓋前面的，所以要自己掃一遍；順便抓語法與深度錯誤。</summary>
    private static string? FindDuplicateOrSyntaxError(byte[] utf8)
    {
        var reader = new Utf8JsonReader(utf8, new JsonReaderOptions { MaxDepth = MaxDepth });
        var scopes = new Stack<HashSet<string>?>();
        try
        {
            while (reader.Read())
            {
                switch (reader.TokenType)
                {
                    case JsonTokenType.StartObject:
                        scopes.Push([]);
                        break;
                    case JsonTokenType.StartArray:
                        scopes.Push(null);
                        break;
                    case JsonTokenType.EndObject or JsonTokenType.EndArray:
                        scopes.Pop();
                        break;
                    case JsonTokenType.PropertyName:
                        var name = reader.GetString()!;
                        if (scopes.Peek() is { } seen && !seen.Add(name))
                            return $"重複的屬性：{name}";
                        break;
                }
            }
        }
        catch (JsonException e)
        {
            return $"積木包不是有效的 JSON：{e.Message}";
        }
        return null;
    }

    private static AppParseResult Fail(string error) => new(null, null, null, [error]);
}

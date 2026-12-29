using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using DynamicModules.Application.Common;
using DynamicModules.Application.Dynamic.AppService.Data;
using DynamicModules.Application.Dynamic.TemplateService.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Reports;

namespace DynamicModules.Application.Dynamic.AppService;

/// <summary>
/// 報表定義在套件（代號）與資料庫（Id）之間互轉。解析不了的引用一律累積成錯誤，不丟例外也不猜；
/// 開啟前的驗證用「只看存不存在」的解析器，開啟時用真正配發的 Id。
/// </summary>
public static partial class AppReportCodec
{
    [GeneratedRegex(@"^opt_(.+)$")]
    private static partial Regex OptionValue();

    /// <summary>
    /// 代號 → Id 所需的查表。ModuleKey：模組代號 → Module.Key；FieldId：限定欄位名 → 欄位 Id；OptionId：「模組代號.選項代號」→ 選項 Id；
    /// TypeOf：限定欄位名 → 欄位型別（只有選項型欄位才做 opt_ 對應；參照型與使用者型欄位的條件值是這個資料庫專屬的記錄 Id／帳號）。
    /// </summary>
    /// <param name="GroupId">套件群組代號 → 開啟時對應的群組 Id（事件 amend.notify 用，s2f §6.1）；null 或回 null 的代號略過（同轉移群組）。</param>
    /// <param name="FieldById">欄位 Id → 資料庫裡的欄位（含選項）：報表條件落到別的應用程式（主檔）的欄位時，用它判斷型別、確認選項屬於該欄位。
    /// 真正寫入的開啟與升級要給；只檢查格式的驗證不給（不碰資料庫，見 <see cref="ToDefinition"/>）。</param>
    public sealed record Lookups(
        Func<string, string?> ModuleKey, Func<string, long?> FieldId, Func<string, long?> OptionId, Func<string, FieldType?> TypeOf,
        Func<string, long?>? GroupId = null, Func<long, Field?>? FieldById = null);

    /// <summary>套件裡「模組代號.欄位代號」→ 欄位型別，給 <see cref="Lookups.TypeOf"/> 用。</summary>
    public static Func<string, FieldType?> TypesOf(IEnumerable<TemplateModule> modules)
    {
        var types = modules.SelectMany(m => m.Blocks.SelectMany(b => b.Fields).Select(f => ($"{m.Code}.{f.Code}", f.Type)))
            .ToDictionary(x => x.Item1, x => x.Type);
        return name => name is not null && types.TryGetValue(name, out var type) ? type : null;
    }

    /// <summary>安裝與升級共用的查表：套件代號 → 這次配發的 Id（兩邊必須一致）。<paramref name="groupIds"/> 為 null 時不解析群組。</summary>
    internal static Lookups LookupsOf(AppPackageData p, TemplateIdMap ids, IReadOnlyDictionary<string, long>? groupIds = null) => new(
        code => ids.ModuleKeys.GetValueOrDefault(code),
        name => ids.FieldIds.TryGetValue(name, out var id) ? id : null,
        name => ids.OptionIds.TryGetValue(name, out var id) ? id : null,
        TypesOf(p.Modules),
        groupIds is null ? null : code => groupIds.TryGetValue(code, out var id) ? id : null);

    internal static bool IsOptionType(FieldType? type) => type is FieldType.Enum or FieldType.MultiEnum;

    /// <summary>限定名指向別的應用程式的欄位（<c>app/module.field</c>）。</summary>
    private static bool IsForeign(string? qualified) => qualified is not null && qualified.Contains('/');

    /// <summary>
    /// 指定哪一筆記錄或哪個帳號的條件（參照欄位 = / ≠ / 屬於 / 屬於（含下級）某個 Id，使用者欄位 = / ≠ / 屬於 某個帳號）：
    /// 換一個資料庫 Id 會指到別的記錄、帳號在另一個資料庫不存在（還會把真實帳號寫進公開的套件），套件不收。
    /// 報表 codec 另外對「含下級」一律拒絕；事件、任務規則等條件的匯出也經這裡判斷，所以「含下級」要留著（複審 r3 必修 2）。
    /// </summary>
    /// <param name="allowFieldRef">和同一筆記錄的另一個欄位比（fieldRef），沒有指定哪一筆（s4p3 N1）：只有事件與檢查的條件支援，
    /// 報表條件不支援，維持在套件驗證就拒絕（#565）。</param>
    internal static bool PicksConcreteRecord(string op, JsonElement? value, bool allowFieldRef = false) =>
        op is "eq" or "ne" or "in" or "notIn" or ReportService.Data.ReportRules.InTreeOp
        && value is { ValueKind: not (JsonValueKind.Null or JsonValueKind.Undefined) } v
        && !(allowFieldRef && v.ValueKind == JsonValueKind.Object && v.TryGetProperty("fieldRef", out _));

    public const string ConcreteRecordMessage = "報表條件指定了具體記錄，換一個資料庫會指到別的記錄，積木包不收這種條件";
    /// <summary>「是其中之一（含下級）」指定的是這個資料庫的部門：積木包匯入、匯出一律拒絕，不看欄位型別（經實體標題帶出的欄位判斷不到型別）。</summary>
    public const string InTreeMessage = "報表條件用了「是其中之一（含下級）」，指定的是這個資料庫的部門，積木包不收這種條件";
    public const string ConcreteUserMessage = "報表條件指定了具體的使用者帳號，帳號屬於這個資料庫，積木包不收這種條件";

    internal static bool IsIdentityType(FieldType? type) => type is FieldType.Reference or FieldType.User;

    private static string MessageFor(FieldType? type) => type == FieldType.User ? ConcreteUserMessage : ConcreteRecordMessage;

    public static (ReportDefinition? Definition, List<string> Errors) ToDefinition(AppReportDefinition d, Lookups l)
    {
        var errors = new List<string>();
        string? Module(string code)
        {
            var key = l.ModuleKey(code);
            if (key is null) errors.Add($"報表引用了積木包沒有的模組 {code}");
            return key;
        }
        long Field(string qualified)
        {
            var id = l.FieldId(qualified);
            if (id is null) errors.Add($"報表引用了積木包沒有的欄位 {qualified}");
            return id ?? 0;
        }
        ReportFieldRef? Ref(AppReportFieldRef? r)
        {
            if (r is null) return null;
            if (r.Field is null && r.Via is null) { errors.Add("報表欄位引用需要 field 或 via"); return null; }
            return new ReportFieldRef(r.Source, r.Field is null ? 0 : Field(r.Field), r.Via is null ? null : Field(r.Via));
        }
        ReportFilter? Filter(AppReportFilter? f)
        {
            if (f is null) return null;
            var field = Ref(f.Field);
            if (field is null) return null;
            // 值裡的 opt_<選項代號> 換成 opt_<選項 Id>：只有選項型欄位才換（文字欄位剛好填了 opt_paid 就是字面值）；欄位來源模組由限定名決定
            if (f.Op == ReportService.Data.ReportRules.InTreeOp) { errors.Add(InTreeMessage); return null; }
            var name = f.Field.Field;
            var type = name is null ? null : l.TypeOf(name);
            var optionId = l.OptionId;
            // 別的應用程式（主檔）的欄位不在這個套件裡（s3c6 I-56，例如 401 對照用稅別種類）：型別與選項看資料庫的欄位，
            // 只有選項型欄位才換，且選項要屬於這個欄位（最終審查必修 2：文字欄位的 "opt_service" 是字面值）
            var foreign = IsForeign(name);
            if (foreign && l.FieldById is { } byId)
            {
                var target = l.FieldId(name!) is { } fid ? byId(fid) : null;
                type = target?.Type;
                optionId = code => l.OptionId(code) is { } oid && target is not null && target.Options.Any(o => o.Id == oid) ? oid : null;
            }
            if (IsIdentityType(type) && PicksConcreteRecord(f.Op, f.Value)) errors.Add($"{MessageFor(type)}（{name}）");
            // 只檢查格式、不碰資料庫的驗證沒有欄位可查：選項代號在那個模組查得到就換（換出的值只拿來判格式，不寫入）
            var module = (IsOptionType(type) || foreign && type is null && l.FieldById is null) && name is { } q && TemplateQualified.ModuleOf(q) is { } m ? m : null;
            return new ReportFilter(field, f.Op, f.Value is { } v ? ConvertValue(v, module, optionId) : null);
        }

        ReportLayout? layout = null;
        if (d.Layout is { } l0)
            layout = new ReportLayout(l0.Kind, l0.ColumnGroup is { } cg && Ref(cg.Field) is { } cgf ? new ReportColumnGroup(cgf, cg.Bucket, cg.AgeBreaks) : null,
                [.. l0.Lines.Select(line => new ReportLine(line.Id, line.Type, line.Label,
                    line.Filters?.Select(Filter).OfType<ReportFilter>().ToList(), Ref(line.ValueField),
                    line.Expand is { } ex && Ref(ex.Field) is { } exf ? new ReportExpand(exf, ex.HideZero) : null,
                    line.Expression, line.Negate, line.Indent, line.Bold, line.Format ?? "number", line.Decimals))]);
        var main = Module(d.MainModule);
        var child = d.Child is { } c ? new ReportChild(Module(c.Module) ?? "", Field(c.LinkField)) : null;
        var def = new ReportDefinition(
            d.Version, main ?? "", child,
            d.Columns.Select(Ref).OfType<ReportFieldRef>().ToList(),
            d.Groups.Select(g => Ref(g.Field) is { } r ? new ReportGroup(r, g.Bucket, g.BlankLabel, Ref(g.DueSoonDays), g.AgeBreaks) : null).OfType<ReportGroup>().ToList(),
            d.Measures.Select(m => new ReportMeasure(m.Id, m.Kind, Ref(m.Field), Filter(m.Condition), m.Label, Window: m.Window)).ToList(),
            d.Filters.Select(Filter).OfType<ReportFilter>().ToList(),
            Ref(d.PrimaryDateField), d.DateRange,
            d.Sort.Select(s => new ReportSort(SortKey(s.Key, d, Field), s.Desc)).ToList(), d.Viz, Subtotals: d.Subtotals, TopN: d.TopN, Layout: layout);
        return (errors.Count == 0 ? def : null, errors.Distinct().ToList());
    }

    private static string SortKey(string key, AppReportDefinition d, Func<string, long> field)
    {
        if (d.Measures.Any(m => m.Id == key)) return key;
        var parts = key.Split(':');
        if (parts.Length != 3) return key;
        var id = parts[1].Length == 0 ? 0 : field(parts[1]);
        return parts[2].Length == 0 ? $"{parts[0]}:{id}:" : $"{parts[0]}:{id}:{field(parts[2])}";
    }

    internal static JsonElement ConvertValue(JsonElement value, string? module, Func<string, long?> optionId)
    {
        JsonNode? Walk(JsonNode? node) => node switch
        {
            JsonArray array => new JsonArray(array.Select(Walk).ToArray()),
            JsonValue v when module is not null && v.TryGetValue<string>(out var s) && OptionValue().Match(s) is { Success: true } match
                && optionId($"{module}.{match.Groups[1].Value}") is { } id => JsonValue.Create($"opt_{id}"),
            _ => node?.DeepClone()
        };
        return JsonSerializer.SerializeToElement(Walk(JsonNode.Parse(value.GetRawText())));
    }

    // ---- 匯出方向：Id → 代號 ----

    /// <summary>Id → 代號所需的查表。Module：Module.Key → 模組代號；Field：欄位 Id → 限定欄位名；Option：選項 Id → 選項代號（只收該欄位的選項）。</summary>
    public sealed record Names(
        Func<string, string?> Module, Func<long, string?> Field, Func<long, long, string?> Option, Func<long, bool> IsOptionField,
        Func<long, FieldType?> IdentityTypeOf)
    {
        /// <summary>先查 first，查不到再查 second（例如本套件的欄位，再來是共用主檔的符號）。</summary>
        public static Names Or(Names first, Names second) => new(
            key => first.Module(key) ?? second.Module(key),
            id => first.Field(id) ?? second.Field(id),
            (field, option) => first.Option(field, option) ?? second.Option(field, option),
            id => first.IsOptionField(id) || second.IsOptionField(id),
            id => first.IdentityTypeOf(id) ?? second.IdentityTypeOf(id));
    }

    public static (AppReportDefinition? Definition, List<MessageRef> Errors) ToPackage(ReportDefinition d, Names n)
    {
        var errors = new List<MessageRef>();
        string Module(string key)
        {
            var code = n.Module(key);
            if (code is null) errors.Add(MessageRef.Of(MessageText.ExportReasonReportModuleOutside, key));
            return code ?? "";
        }
        string? Field(long id)
        {
            var name = n.Field(id);
            if (name is null) errors.Add(MessageRef.Of(MessageText.ExportReasonReportField));
            return name;
        }
        AppReportFieldRef? Ref(ReportFieldRef? r)
        {
            if (r is null) return null;
            var field = r.FieldId == 0 && r.ViaFieldId is not null ? null : Field(r.FieldId);
            return new AppReportFieldRef(r.Source, field, r.ViaFieldId is { } via ? Field(via) : null);
        }
        AppReportFilter? Filter(ReportFilter? f)
        {
            if (f is null) return null;
            if (f.Op == ReportService.Data.ReportRules.InTreeOp) { errors.Add(MessageRef.Of(MessageText.ExportReasonReportInTree)); return null; }
            var field = Ref(f.Field);
            if (field is null) return null;
            if (f.Field.FieldId != 0 && n.IdentityTypeOf(f.Field.FieldId) is { } identity && PicksConcreteRecord(f.Op, f.Value))
                errors.Add(MessageRef.Of(identity == FieldType.User
                    ? MessageText.ExportReasonReportConcreteUser : MessageText.ExportReasonReportConcreteRecord, field.Field ?? ""));
            return new AppReportFilter(field, f.Op, f.Value is { } v ? ExportValue(v, f.Field.FieldId, n) : null);
        }

        AppReportLayout? layout = null;
        if (d.Layout is { } l0)
            layout = new AppReportLayout(l0.Kind, l0.ColumnGroup is { } cg && Ref(cg.Field) is { } cgf ? new AppReportColumnGroup(cgf, cg.Bucket, cg.AgeBreaks) : null,
                [.. (l0.Lines ?? []).Select(line => new AppReportLine(line.Id, line.Type, line.Label,
                    line.Filters?.Select(Filter).OfType<AppReportFilter>().ToList(), Ref(line.ValueField),
                    line.Expand is { } ex && Ref(ex.Field) is { } exf ? new AppReportExpand(exf, ex.HideZero) : null,
                    line.Expression, line.Negate, line.Indent, line.Bold, line.Format, line.Decimals))]);
        var def = new AppReportDefinition(
            d.Version, Module(d.MainModuleKey),
            d.Child is { } c ? new AppReportChild(Module(c.ModuleKey), Field(c.LinkFieldId) ?? "") : null,
            (d.Columns ?? []).Select(Ref).OfType<AppReportFieldRef>().ToList(),
            (d.Groups ?? []).Select(g => Ref(g.Field) is { } r ? new AppReportGroup(r, g.Bucket, g.BlankLabel, Ref(g.DueSoonDays), g.AgeBreaks) : null).OfType<AppReportGroup>().ToList(),
            (d.Measures ?? []).Select(m => new AppReportMeasure(m.Id, m.Kind, Ref(m.Field), Filter(m.Condition), m.Label, m.Window)).ToList(),
            (d.Filters ?? []).Select(Filter).OfType<AppReportFilter>().ToList(),
            Ref(d.PrimaryDateField), d.DateRange,
            (d.Sort ?? []).Select(s => new AppReportSort(ExportSortKey(s.Key, d, Field), s.Desc)).ToList(), d.Viz, d.Subtotals, d.TopN, layout);
        return (errors.Count == 0 ? def : null, errors);
    }

    private static string ExportSortKey(string key, ReportDefinition d, Func<long, string?> field)
    {
        if ((d.Measures ?? []).Any(m => m.Id == key)) return key;
        if (ReportFieldKeys.TryParse(key) is not { } r) return key;
        var f = r.FieldId == 0 ? "" : field(r.FieldId) ?? "";
        var via = r.ViaFieldId is { } v ? field(v) ?? "" : "";
        return $"{r.Source}:{f}:{via}";
    }

    internal static JsonElement ExportValue(JsonElement value, long fieldId, Names n)
    {
        if (fieldId == 0 || !n.IsOptionField(fieldId)) return value;
        JsonNode? Walk(JsonNode? node) => node switch
        {
            JsonArray array => new JsonArray(array.Select(Walk).ToArray()),
            JsonValue v when v.TryGetValue<string>(out var s) && OptionValue().Match(s) is { Success: true } match
                && long.TryParse(match.Groups[1].Value, out var id) && n.Option(fieldId, id) is { } code => JsonValue.Create($"opt_{code}"),
            _ => node?.DeepClone()
        };
        return JsonSerializer.SerializeToElement(Walk(JsonNode.Parse(value.GetRawText())));
    }
}

/// <summary>限定名 &lt;模組代號&gt;.&lt;代號&gt; 的拆解（TemplateGraph.SplitQualified 的薄包裝，避免報表編碼器依賴整個範本圖）。</summary>
internal static class TemplateQualified
{
    public static string? ModuleOf(string qualified) => TemplateService.TemplateGraph.SplitQualified(qualified)?.Module;
    public static string FieldOf(string qualified) => TemplateService.TemplateGraph.SplitQualified(qualified)?.Field ?? qualified;
}

using System.Globalization;
using System.Text.Json;
using DynamicModules.Application.Dynamic.AppService;
using DynamicModules.Application.Dynamic.AppService.Data;
using DynamicModules.Application.Dynamic.RecordService;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.FieldTypes.Handlers;
using DynamicModules.Domain.Modules;
using DynamicModules.Domain.Repositories.Dynamic;

namespace DynamicModules.Application.Dynamic.StructureService;

/// <summary>App.StructuresJson 的讀寫（同 FeedDeclarations）。</summary>
public static class StructureDeclarations
{
    public static List<AppStructure> Parse(string? json) =>
        string.IsNullOrWhiteSpace(json) ? [] : JsonSerializer.Deserialize<List<AppStructure>>(json, AppJson.StrictOptions) ?? [];

    public static string? ToJson(IReadOnlyCollection<AppStructure>? structures) =>
        structures is not { Count: > 0 } ? null : JsonSerializer.Serialize(structures, AppJson.StrictOptions);
}

/// <summary>解析成實際模組與欄位的結構（s4p2 K-02）。欄位都是 Field 實體（含 Key 與 Id）。</summary>
public sealed record ResolvedStructure(
    string Code, App App, Module Header, Field Output, Field Base, Field Date, Field Status, IReadOnlySet<long> ActiveOptionIds, Field? Label,
    Module Lines, Field LinesParent, Field Component, Field Qty, Field? Scrap, Field? Unit)
{
    public bool IsActive(IReadOnlyDictionary<string, JsonElement?> values) =>
        OptionId(values.GetValueOrDefault(Status.Key)) is { } id && ActiveOptionIds.Contains(id);

    public static long? OptionId(JsonElement? v) =>
        v is { ValueKind: JsonValueKind.String } s && s.GetString() is { } text && text.StartsWith("opt_", StringComparison.Ordinal)
        && long.TryParse(text.AsSpan(4), NumberStyles.None, CultureInfo.InvariantCulture, out var id) ? id : null;

    public static long? RefId(JsonElement? v) =>
        v is { } e && ReferenceHandler.KeyOf(e) is { } key && long.TryParse(key, NumberStyles.None, CultureInfo.InvariantCulture, out var id) ? id : null;

    public static decimal? Number(JsonElement? v) => v switch
    {
        { ValueKind: JsonValueKind.Number } n => n.GetDecimal(),
        { ValueKind: JsonValueKind.String } s when decimal.TryParse(s.GetString(), NumberStyles.Number, CultureInfo.InvariantCulture, out var d) => d,
        _ => null
    };

    public static DateOnly? DateOf(JsonElement? v) =>
        v is { ValueKind: JsonValueKind.String } s && DateOnly.TryParseExact(s.GetString(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : null;
}

/// <summary>
/// 已開啟的應用程式宣告的結構（代號經應用程式的代號對照解析；解析不到的整個略過——夥伴模組或欄位不在時不運作，不猜）。
/// 應用程式清單取自 <see cref="AppService.Integrations.TemplatePartnerScan"/>：寫入後階段內與事件、檢查階段共用同一份；
/// 以外每次都是當下的清單（不同實例），所以會重新解析，看得到之後開啟的應用程式。
/// </summary>
public class StructureCatalog(IAppRepository apps, IModuleRepository modules, AppService.Integrations.TemplatePartnerScan scan)
{
    private List<ResolvedStructure>? _all;
    private IReadOnlyList<App>? _source;

    public async Task<IReadOnlyList<ResolvedStructure>> ListAsync(CancellationToken ct)
    {
        var appList = await scan.AppsAsync(ct);
        if (_all is not null && ReferenceEquals(_source, appList)) return _all;
        _source = appList;
        var result = new List<ResolvedStructure>();
        foreach (var app in appList.Where(a => !string.IsNullOrWhiteSpace(a.StructuresJson)).OrderBy(a => a.Key, StringComparer.Ordinal))
        {
            var bindings = await apps.GetBindingsAsync(app.Id, ct);
            foreach (var st in StructureDeclarations.Parse(app.StructuresJson))
                if (await ResolveAsync(app, bindings, st, ct) is { } resolved) result.Add(resolved);
        }
        return _all = result;
    }

    /// <summary>有沒有任何已開啟的應用程式宣告這個代號（不看記錄，回應不透露記錄是否存在）。</summary>
    public async Task<bool> AnyAsync(string code, CancellationToken ct) => (await ListAsync(ct)).Any(s => s.Code == code);

    /// <summary>
    /// 代號與表頭模組對應的結構。代號只在應用程式內唯一，不同應用程式可能宣告同一個代號，所以一定要給表頭模組；
    /// 沒有對應的回 null，不退回其他應用程式的那一份。
    /// </summary>
    public async Task<ResolvedStructure?> FindAsync(string code, long headerModuleId, CancellationToken ct) =>
        (await ListAsync(ct)).FirstOrDefault(s => s.Code == code && s.Header.Id == headerModuleId);

    private async Task<ResolvedStructure?> ResolveAsync(App app, AppBindings bindings, AppStructure st, CancellationToken ct)
    {
        async Task<Module?> ModuleAsync(string code) =>
            app.Modules.FirstOrDefault(m => m.Code == code) is { } am ? await modules.GetByIdAsync(am.ModuleId, includeChildren: true, ct) : null;
        var header = await ModuleAsync(st.Module);
        var lines = await ModuleAsync(st.Lines);
        if (header is null || lines is null || ModuleRelations.ParentKeyOf(lines) != header.Key) return null;
        Field? On(Module m, string? name) =>
            name is not null && bindings.Fields.TryGetValue(name, out var id)
                ? m.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Id == id && f.Status == FieldStatus.Active) : null;
        var output = On(header, st.Output);
        var @base = On(header, st.Base);
        var date = On(header, st.Date);
        var status = On(header, st.Status.Field);
        var component = On(lines, st.Component);
        var qty = On(lines, st.Qty);
        if (output is null || @base is null || date is null || status is null || component is null || qty is null
            || ModuleRelations.DetailFieldOf(lines) is not { } parent) return null;
        var active = st.Status.Active.Select(code => bindings.Options.TryGetValue($"{st.Module}.{code}", out var id) ? id : 0).Where(id => id > 0).ToHashSet();
        if (active.Count != st.Status.Active.Count) return null;
        return new ResolvedStructure(st.Code, app, header, output, @base, date, status, active, On(header, st.Label),
            lines, parent, component, qty, On(lines, st.Scrap), On(lines, st.Unit));
    }

    /// <summary>某個表頭模組的結構（記錄頁的「多層展開」入口用）。</summary>
    public async Task<IReadOnlyList<ResolvedStructure>> OfHeaderAsync(long moduleId, CancellationToken ct) =>
        (await ListAsync(ct)).Where(s => s.Header.Id == moduleId).ToList();
}

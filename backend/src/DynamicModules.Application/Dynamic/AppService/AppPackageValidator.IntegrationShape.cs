using DynamicModules.Application.Dynamic.AppService.Data;
using DynamicModules.Application.Dynamic.TemplateService.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.ValueObjects;
using static DynamicModules.Application.Dynamic.TemplateService.TemplateGraph;

namespace DynamicModules.Application.Dynamic.AppService;

// 存進資料庫的整合宣告還可不可信（#578）：整合的規則只有匯入那一份，讀回時把宣告當成「只有這個整合、看不到擁有者」的積木包，跑同一支 Validate。
// 匯入能通過的，讀回一定通過；要有擁有者（模組、欄位、選項、主檔清單）才判斷得了的，讀回時只看寫法。新增整合規則時改 IntegrationOwner，不在這裡另寫一套。
public static partial class AppPackageValidator
{
    /// <summary>不會有積木包叫這個名字：讀回時沒有擁有者的代號可用，這裡只是讓 manifest 的格式檢查通過。</summary>
    private const string UnseenOwnerId = "stored-integration-without-its-package";

    /// <summary>宣告不可信時回第一個原因（log 與測試用，不給使用者看），可信回 null。</summary>
    public static string? DeclarationError(AppIntegrationDecl g)
    {
        if (NullsInLists(g, "") is [var nulls, ..]) return nulls;
        var name = new I18nText([new(I18nText.FallbackLocale, UnseenOwnerId)]);
        var only = new AppPackageData(AppPackageData.FormatName, AppPackageData.CurrentFormatVersion,
            new AppManifest(UnseenOwnerId, "1.0.0", name, null, null, null, null), [], [], null, null, null, null, null, null, null, null, Integrations: [g]);
        return Check(only, null, null, declarationOnly: true).Errors.FirstOrDefault();
    }

    /// <summary>
    /// 整合規則用得到的擁有者。匯入時是整份積木包；讀回宣告時看不到（<see cref="Seen"/> 為 false），名稱寫法像擁有者的（不帶積木包前綴）就當成存在，
    /// 型別、選項、狀態流程不判斷。
    /// </summary>
    private sealed class IntegrationOwner(AppPackageData p, Dictionary<string, TemplateField> fields, bool seen)
    {
        private readonly Dictionary<string, TemplateModule> _modules = p.Modules.ToDictionary(m => m.Code, m => m);
        private readonly HashSet<string> _options =
            [.. p.Modules.SelectMany(m => m.Blocks.SelectMany(b => b.Fields).SelectMany(f => f.Options.Select(o => $"{m.Code}.{o.Code}")))];
        private readonly Func<string, FieldType?> _types = AppReportCodec.TypesOf(p.Modules);

        public bool Seen => seen;
        public Dictionary<string, TemplateField> Fields => fields;
        /// <summary>看不到擁有者時回 null。</summary>
        public TemplateModule? Module(string? code) => code is null ? null : _modules.GetValueOrDefault(code);
        public bool HasModule(string? code) => seen ? Module(code) is not null : !string.IsNullOrWhiteSpace(code) && !code.Contains('/') && !code.Contains('.');
        public bool HasBlock(string module, string? block) => seen ? Module(module)?.Blocks.Any(b => b.Code == block) == true : !string.IsNullOrWhiteSpace(block);
        public bool HasField(string? name) => seen ? name is not null && fields.ContainsKey(name) : Written(name);
        public bool HasOption(string? name) => seen ? name is not null && _options.Contains(name) : Written(name);
        public FieldType? TypeOf(string name) => _types(name);

        private bool Written(string? name) => SplitQualified(name) is { } q && HasModule(q.Module) && !string.IsNullOrWhiteSpace(q.Field) && !q.Field.Contains('/');
    }
}

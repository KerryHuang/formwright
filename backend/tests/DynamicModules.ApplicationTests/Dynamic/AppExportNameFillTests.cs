using System.Text.Json;
using System.Text.Json.Nodes;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Localization;
using DynamicModules.Application.Dynamic.AppService;
using DynamicModules.Application.Dynamic.AppService.Data;
using DynamicModules.Application.Dynamic.TemplateService;
using DynamicModules.Application.Dynamic.TemplateService.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.ValueObjects;
using FluentAssertions;
using Xunit;

namespace DynamicModules.ApplicationTests.Dynamic;

/// <summary>#128：匯出時缺繁中的名稱一律補值並列出警告；把內建套件的繁中全部改成越南文，補值後仍是合法套件。</summary>
public class AppExportNameFillTests
{
    private static readonly LocaleContext Vi = new("vi", ["zh-TW"]);

    private static readonly Lazy<IReadOnlyList<AppPackageData>> BuiltIns = new(() =>
        AppCatalog.Load(AppCatalog.DefaultDirectory).BuiltIns.ToList());

    public static TheoryData<string> Ids() => [.. Directory.GetFiles(AppCatalog.DefaultDirectory, "*.app.json")
        .Select(f => Path.GetFileName(f)[..^".app.json".Length]).Order(StringComparer.Ordinal)];

    private static AppExportNameFill.Result Fill(AppPackageData p) => AppExportNameFill.Apply(p, Vi, BuiltinMessageCatalog.Instance);

    /// <summary>整份套件的繁中改成只有越南文；整合與計畫宣告是匯入時驗過的原文照抄，匯出不改它，這裡也不動。</summary>
    private static AppPackageData ViOnly(AppPackageData p)
    {
        var root = JsonSerializer.SerializeToNode(p, TemplateJson.Options)!.AsObject();
        static void Wrap(JsonNode? owner, string property)
        {
            if (owner?[property] is JsonValue v && v.TryGetValue<string>(out var s)) owner[property] = new JsonObject { ["zh-TW"] = s };
        }
        foreach (var r in root["reports"]?.AsArray() ?? [])
        {
            Wrap(r, "name");
            foreach (var m in r!["definition"]!["measures"]!.AsArray()) Wrap(m, "label");
        }
        foreach (var m in root["modules"]!.AsArray()) Wrap(m, "section");
        static void Walk(JsonNode? node)
        {
            switch (node)
            {
                case JsonObject o when o["zh-TW"] is JsonValue zh && zh.TryGetValue<string>(out var text):
                    o.Clear();
                    o["vi"] = text;
                    break;
                case JsonObject o:
                    foreach (var (key, child) in o.ToList()) if (key is not ("integrations" or "plans")) Walk(child);
                    break;
                case JsonArray a:
                    foreach (var child in a) Walk(child);
                    break;
            }
        }
        root["manifest"]!.AsObject().Remove("description"); // 匯出一律不寫套件說明
        Walk(root);
        return root.Deserialize<AppPackageData>(TemplateJson.Options)!;
    }

    [Theory]
    [MemberData(nameof(Ids))]
    public void EveryRequiredName_IsFilled_SoThePackageStaysValid(string id)
    {
        var original = BuiltIns.Value.Single(p => p.Manifest.Id == id);
        var stripped = ViOnly(original);
        AppPackageValidator.Validate(stripped).Errors.Should().NotBeEmpty("沒有繁中的套件格式不收");

        var result = Fill(stripped);

        result.Errors.Should().BeEmpty();
        AppPackageValidator.Validate(result.Package).Errors.Should().BeEmpty();
        result.Warnings.Should().NotBeEmpty();
        result.Package.Manifest.Name.Values["zh-TW"].Should().Be(original.Manifest.Name.Values["zh-TW"]);
        result.Package.Manifest.Name.Values["vi"].Should().Be(original.Manifest.Name.Values["zh-TW"], "原有語系照留");
    }

    [Theory]
    [MemberData(nameof(Ids))]
    public void CompleteTraditionalChinese_NoWarnings_NothingChanges(string id)
    {
        var original = BuiltIns.Value.Single(p => p.Manifest.Id == id);

        var result = Fill(original);

        result.Warnings.Should().BeEmpty();
        result.Errors.Should().BeEmpty();
        JsonSerializer.Serialize(result.Package, TemplateJson.Options).Should().Be(JsonSerializer.Serialize(original, TemplateJson.Options));
    }

    [Theory]
    [InlineData("quality", RuleKind.Required)]
    [InlineData("sales", RuleKind.Validation)]
    public void RuleMessages_AreFilled_AndListedAsRuleMessages(string id, RuleKind kind)
    {
        var original = BuiltIns.Value.Single(p => p.Manifest.Id == id);
        static List<TemplateRule> Worded(AppPackageData p) => p.Modules.SelectMany(m => m.Rules)
            .Where(r => r.Kind is RuleKind.Validation or RuleKind.Required && r.Message?.HasAnyText() == true).ToList();
        var expected = Worded(original).Select(r => r.Message!.Values["zh-TW"]).ToList();
        Worded(original).Select(r => r.Kind).Should().Contain(kind);

        var result = Fill(ViOnly(original));

        Worded(result.Package).Select(r => r.Message!.Values["zh-TW"]).Should().Equal(expected);
        var names = result.Fills.Should().ContainSingle(g => g.Kind == "RuleMessage").Which.Names;
        foreach (var text in expected) names.Should().Contain(n => n.EndsWith($" / {text}"));
        result.Warnings.Should().ContainSingle(w => w.Contains(names[0]));
    }

    /// <summary>更新頁的補值清單用 ui.json 的 apps.exportFill.kind.&lt;種類&gt; 當分類標題，四語每一種都要有。</summary>
    [Fact]
    public void EveryFillKind_HasALabelInEveryBuiltInLanguage()
    {
        var kinds = typeof(MessageText).GetFields()
            .Where(f => f.IsLiteral && f.Name.StartsWith(AppExportNameFill.KindPrefix, StringComparison.Ordinal))
            .Select(f => f.Name[AppExportNameFill.KindPrefix.Length..]).ToList();
        kinds.Should().NotBeEmpty();
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, "shared", "i18n"))) dir = dir.Parent;
        dir.Should().NotBeNull("要找得到 shared/i18n");

        foreach (var code in new[] { "zh-TW", "en-US", "th", "vi" })
        {
            using var ui = JsonDocument.Parse(File.ReadAllText(Path.Combine(dir!.FullName, "shared", "i18n", code, "ui.json")));
            ui.RootElement.GetProperty("apps").TryGetProperty("exportFill", out var fill).Should().BeTrue(code);
            fill.GetProperty("kind").EnumerateObject().Select(p => p.Name).Should().BeEquivalentTo(kinds, code);
        }
    }

    [Fact]
    public void NameAtMaxLocalesWithoutZhTw_IsAnError_NotSilentlyDropped()
    {
        var original = BuiltIns.Value.Single(p => p.Manifest.Id == "crm");
        var name = new I18nText(Enumerable.Range(0, I18nNameRules.MaxLocales)
            .Select(i => KeyValuePair.Create($"x{(char)('a' + i / 26)}{(char)('a' + i % 26)}", "n")));
        var p = original with { Manifest = original.Manifest with { Name = name } };

        Fill(p).Errors.Should().ContainSingle().Which.Should().Contain(I18nNameRules.MaxLocales.ToString());
    }

    [Fact]
    public void RuleMessageAtMaxLocalesWithoutZhTw_IsAnError_ThatSaysRuleMessage()
    {
        var original = BuiltIns.Value.Single(p => p.Manifest.Id == "quality");
        var message = new I18nText(Enumerable.Range(0, I18nNameRules.MaxLocales)
            .Select(i => KeyValuePair.Create($"x{(char)('a' + i / 26)}{(char)('a' + i % 26)}", "n")));
        var module = original.Modules.First(m => m.Rules.Any(r => r.Kind == RuleKind.Required));
        var changed = module with
        {
            Rules = module.Rules.Select(r => r.Kind == RuleKind.Required ? r with { Message = message } : r).ToList()
        };
        var p = original with { Modules = original.Modules.Select(m => m == module ? changed : m).ToList() };

        Fill(p).Errors.Should().NotBeEmpty().And.OnlyContain(e => e.Contains("Thông báo quy tắc") && e.Contains(I18nNameRules.MaxLocales.ToString()));
    }

    private static I18nText Name(string locale, string text) => new([KeyValuePair.Create(locale, text)]);

    /// <summary>名稱只有沒安裝語系的文字（例如 de）：清單與上層路徑照樣寫得出名稱，同層兩個欄位不會併成一筆。</summary>
    [Fact]
    public void NamesInAnUninstalledLocale_AreListedWithTheTextThatWasFilledIn()
    {
        var config = JsonDocument.Parse("{}").RootElement;
        var fields = new[] { "Menge", "Preis" }
            .Select((text, i) => new TemplateField($"f{i}", FieldType.Text, Name("de", text), config, [])).ToList();
        var module = new TemplateModule("m", "m", Name("de", "Auftrag"), null, null, ModuleKind.Standalone, null, "f0",
            [new TemplateBlock("b", Name("zh-TW", "主要"), false, fields)], [], [], []);
        var template = new TemplatePackage(TemplatePackage.CurrentFormatVersion, "m", module.Name, null, [module], null);

        var result = AppExportNameFill.ApplyTemplate(template, Vi, BuiltinMessageCatalog.Instance);

        result.Fills.Single(g => g.Kind == "Module").Names.Should().Equal("Auftrag");
        result.Fills.Single(g => g.Kind == "Field").Names.Should().Equal("Auftrag / Menge", "Auftrag / Preis");
    }

    [Fact]
    public void OverflowError_NamesTheItem_EvenWhenOnlyUninstalledLocalesHaveText()
    {
        var original = BuiltIns.Value.Single(p => p.Manifest.Id == "crm");
        var name = new I18nText(Enumerable.Range(0, I18nNameRules.MaxLocales)
            .Select(i => KeyValuePair.Create($"x{(char)('a' + i / 26)}{(char)('a' + i % 26)}", "Zu lang")));
        var p = original with { Manifest = original.Manifest with { Name = name } };

        Fill(p).Errors.Should().ContainSingle().Which.Should().Contain("Zu lang");
    }
}

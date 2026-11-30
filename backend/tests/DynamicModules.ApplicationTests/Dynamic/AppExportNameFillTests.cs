using System.Text.Json;
using System.Text.Json.Nodes;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Localization;
using DynamicModules.Application.Dynamic.AppService;
using DynamicModules.Application.Dynamic.AppService.Data;
using DynamicModules.Application.Dynamic.TemplateService;
using DynamicModules.Application.Dynamic.TemplateService.Data;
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

    /// <summary>整份套件的繁中改成只有越南文；整合宣告是匯入時驗過的原文照抄，匯出不改它，這裡也不動。</summary>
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
                    foreach (var (key, child) in o.ToList()) if (key != "integrations") Walk(child);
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

    [Fact]
    public void NameAtMaxLocalesWithoutZhTw_IsAnError_NotSilentlyDropped()
    {
        var original = BuiltIns.Value.Single(p => p.Manifest.Id == "crm");
        var name = new I18nText(Enumerable.Range(0, I18nNameRules.MaxLocales)
            .Select(i => KeyValuePair.Create($"x{(char)('a' + i / 26)}{(char)('a' + i % 26)}", "n")));
        var p = original with { Manifest = original.Manifest with { Name = name } };

        Fill(p).Errors.Should().ContainSingle().Which.Should().Contain(I18nNameRules.MaxLocales.ToString());
    }
}

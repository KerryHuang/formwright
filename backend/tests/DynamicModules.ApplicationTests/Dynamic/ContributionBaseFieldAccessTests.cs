using DynamicModules.Application.Dynamic.AppService;
using DynamicModules.Application.Dynamic.AppService.Data;
using FluentAssertions;

namespace DynamicModules.ApplicationTests.Dynamic;

/// <summary>
/// 貢獻的 fieldAccess 可以收緊主檔的基本欄位（共用主檔設計 §4.3 fieldAccess 列、§5.3「業務看不到進價」）：
/// 只收 Hidden、ReadOnly，群組只能是本套件宣告的；標題欄位與標題樣板用到的欄位不能隱藏。純函式，用內建往來對象主檔當定義。
/// </summary>
public class ContributionBaseFieldAccessTests
{
    private static readonly AppPackageData Partner =
        AppCatalog.Load(AppCatalog.DefaultDirectory).BuiltIns.Single(p => p.Manifest.Id == "partner");

    private static string Package(string field = "partner/partner.purchasePaymentTerms", string group = "g", string access = "hidden") => $$"""
        {
          "format": "formwright-app", "formatVersion": 6,
          "manifest": { "id": "fa-test", "version": "1.0.0", "name": { "zh-TW": "欄位存取測試" },
            "requires": { "masters": [ { "id": "partner", "modules": ["partner"] } ] } },
          "groups": [ { "code": "g", "name": { "zh-TW": "群組" } } ],
          "modules": [ { "code": "note", "key": "fa-test-note", "name": { "zh-TW": "筆記" }, "kind": "standalone", "titleField": "title",
            "blocks": [ { "code": "main", "label": { "zh-TW": "基本資料" }, "fields": [
              { "code": "title", "type": "text", "label": { "zh-TW": "標題" }, "config": {} } ] } ],
            "permissions": [ { "group": "g", "scope": "all", "privileges": { "read": true, "add": true, "edit": true, "delete": false, "printExport": false, "pricing": false, "approve": false } } ] } ],
          "contributions": [ {
            "master": "partner", "module": "partner",
            "block": { "code": "fa", "name": { "zh-TW": "欄位存取測試" } },
            "fields": [],
            "permissions": [ { "group": "g", "scope": "all", "privileges": { "read": true, "add": false, "edit": false, "delete": false, "printExport": false, "pricing": false, "approve": false } } ],
            "fieldAccess": [ { "field": "{{field}}", "group": "{{group}}", "access": "{{access}}" } ]
          } ]
        }
        """;

    private static AppPackageData Parse(string json)
    {
        var parsed = AppJson.Parse(json);
        parsed.Errors.Should().BeEmpty();
        return parsed.V2!;
    }

    private static IReadOnlyList<string> Errors(string json, AppPackageData? master = null) =>
        AppPackageValidator.Validate(Parse(json), new Dictionary<string, AppPackageData> { ["partner"] = master ?? Partner }).Errors;

    [Theory]
    [InlineData("hidden")]
    [InlineData("readOnly")]
    public void OnABaseField_OfOwnGroup_IsValid(string access)
    {
        Errors(Package(access: access)).Should().BeEmpty();
        AppPackageValidator.Validate(Parse(Package(access: access))).Errors.Should().BeEmpty("主檔定義未知時，符號第一段在 requires.masters 就放行，留給開啟時解析");
    }

    [Fact]
    public void OnABaseField_OfAnotherPackagesGroup_IsRejected() =>
        Errors(Package(group: "sales")).Should().Contain(e => e.StartsWith("contributions[0].fieldAccess[0].group"));

    [Fact]
    public void HidingTheMastersTitleField_IsRejected() =>
        Errors(Package(field: "partner/partner.name")).Should().Contain(e => e.StartsWith("contributions[0].fieldAccess[0]") && e.Contains("標題欄位"));

    [Fact]
    public void HidingAFieldUsedByTheMastersTitleTemplate_IsRejected()
    {
        var module = Partner.Modules.Single();
        var titled = Partner with { Modules = [module with { TitleTemplate = "{name}（{purchasePaymentTerms}）" }] };
        Errors(Package(), titled).Should().Contain(e => e.StartsWith("contributions[0].fieldAccess[0]") && e.Contains("標題樣板"));
        Errors(Package(access: "readOnly"), titled).Should().BeEmpty("唯讀不影響標題");
    }

    [Fact]
    public void OnAnUnknownBaseField_IsRejected() =>
        Errors(Package(field: "partner/partner.nope")).Should().Contain(e => e.StartsWith("contributions[0].fieldAccess[0].field"));

    [Fact]
    public void OnAnotherMastersField_IsRejected() =>
        AppPackageValidator.Validate(Parse(Package(field: "contact/contact.name"))).Errors
            .Should().Contain(e => e.StartsWith("contributions[0].fieldAccess[0].field"));

    [Fact]
    public void WithAccessVisible_IsRejected()
    {
        var parsed = AppJson.Parse(Package(access: "visible"));
        parsed.Errors.Should().ContainSingle().Which.Should().Contain("fieldAccess[0]");
    }
}

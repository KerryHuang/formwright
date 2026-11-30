using DynamicModules.Application.Dynamic.AppService;
using DynamicModules.Application.Dynamic.AppService.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Localization;
using DynamicModules.Domain.ValueObjects;
using FluentAssertions;

namespace DynamicModules.ApplicationTests.Dynamic;

/// <summary>內建應用程式「生產」（apps/production.app.json）的載入驗證與約定：四語系、代碼前綴、不依賴其他應用程式。</summary>
public class MesPackageTests
{
    private static readonly Lazy<AppPackageData> Package = new(() =>
        AppCatalog.Load(AppCatalog.DefaultDirectory).BuiltIns.Single(p => p.Manifest.Id == "production"));

    [Fact]
    public void Catalog_LoadsMes_AndTheValidatorReportsNoErrors()
    {
        var p = Package.Value;
        p.FormatVersion.Should().Be(13);
        p.Modules.Single(m => m.Code == "equipment").TitleTemplate.Should().Be("{no} {name}");
        p.Manifest.Requires.Apps.Should().BeEmpty("三個應用程式彼此獨立");
        AppPackageValidator.Validate(p).Errors.Should().BeEmpty();
        p.Modules.Should().HaveCount(9, "客戶擴充模組改為往來對象的貢獻；pb2 報價、訂單與明細搬到銷售積木包、加工序主檔；pb3 出貨單只歸庫存");
        p.Modules.Should().OnlyContain(m => m.Key.StartsWith("mes-") || m.Key.StartsWith("prod-"));
        p.Events.Should().OnlyContain(e => e.Code.StartsWith("mes-"));
        p.Checks.Should().OnlyContain(c => c.Code.StartsWith("mes-"));
        p.Conversions.Should().BeEmpty("pb2 報價轉訂單搬到銷售");
        p.PrintTemplates.Should().OnlyContain(t => t.Code.StartsWith("mes-"));
    }

    [Fact]
    public void EveryBuiltInModuleWithTitleTemplate_HasSortableTitleField()
    {
        // 列表標題欄的排序開關取自標題欄位的 isSortable；有樣板的模組依 Record.Title 排序
        var offenders = AppCatalog.Load(AppCatalog.DefaultDirectory).BuiltIns
            .SelectMany(p => p.Modules.Where(m => !string.IsNullOrEmpty(m.TitleTemplate)).Select(m => (p, m)))
            .Where(x => !(x.m.Blocks.SelectMany(b => b.Fields).Single(f => f.Code == x.m.TitleField).Config
                .TryGetProperty("isSortable", out var v) && v.ValueKind == System.Text.Json.JsonValueKind.True))
            .Select(x => $"{x.p.Manifest.Id}/{x.m.Code}")
            .ToList();
        offenders.Should().BeEmpty();
    }

    [Fact]
    public void EveryLabel_HasAllFourLocales()
    {
        var p = Package.Value;
        var texts = new List<(string Where, I18nText Text)> { ("manifest.name", p.Manifest.Name), ("manifest.description", p.Manifest.Description!) };
        texts.AddRange(p.Groups.Select(g => ($"group {g.Code}", g.Name)));
        foreach (var m in p.Modules)
        {
            texts.Add(($"{m.Code}", m.Name));
            foreach (var b in m.Blocks)
            {
                texts.Add(($"{m.Code}.{b.Code}", b.Label));
                foreach (var f in b.Fields)
                {
                    texts.Add(($"{m.Code}.{f.Code}", f.Label));
                    texts.AddRange(f.Options.Select(o => ($"{m.Code}.{f.Code}.{o.Code}", o.Label)));
                }
            }
            texts.AddRange(m.Rules.Where(r => r.Message is not null).Select(r => ($"{m.Code} rule", r.Message!)));
            texts.AddRange(m.Views.Select(v => ($"{m.Code} view", v.Name)));
        }
        texts.AddRange(p.Events.Select(e => ($"event {e.Code}", e.Name)));
        texts.AddRange(p.Checks.SelectMany(c => new[] { ($"check {c.Code}", c.Name), ($"check {c.Code} message", c.Message) }));
        texts.AddRange(p.Conversions.Select(c => ($"conversion {c.Code}", c.Name)));
        texts.AddRange(p.PrintTemplates.Select(t => ($"print {t.Code}", t.Name)));

        foreach (var (where, text) in texts)
            text.Values.Keys.Should().BeEquivalentTo(BuiltinLocales.Codes, where);
    }

    [Fact]
    public void Equipment_IsMesOwnModule_NotAnExtensionOfACoreEntity()
    {
        // s2d-0：設備歸 MES 自己的模組，不依賴核心的模擬實體
        var p = Package.Value;
        p.Manifest.Requires.Entities.Should().BeEmpty();
        var equipment = p.Modules.Single(m => m.Code == "equipment");
        equipment.Key.Should().Be("mes-equipment");
        equipment.Kind.Should().Be(ModuleKind.Standalone);
        equipment.HostEntityKey.Should().BeNull();
        equipment.TitleField.Should().Be("name");
        var fields = equipment.Blocks.SelectMany(b => b.Fields).ToDictionary(f => f.Code);
        fields.Keys.Should().BeEquivalentTo("no", "name", "lastCareDate", "cycleDays", "runHours");
        fields["no"].Type.Should().Be(FieldType.Text);
        fields["no"].Config.GetProperty("required").GetBoolean().Should().BeTrue();
        fields["name"].Config.GetProperty("required").GetBoolean().Should().BeTrue();
        equipment.Blocks.Single(b => b.Code == "care").Fields.Select(f => f.Code).Should().Equal("lastCareDate", "cycleDays", "runHours");
    }

    [Fact]
    public void EveryModuleExceptDetailChildren_HasAMenuSection()
    {
        // 沒有 section 的模組在選單會被歸到「自訂功能」；明細子模組（relation: detail）不上選單，不需要
        var p = Package.Value;
        var detailChildren = p.Modules
            .Where(m => m.Blocks.SelectMany(b => b.Fields).Any(f =>
                f.Type == FieldType.Reference && f.Config.TryGetProperty("relation", out var r) && r.GetString() == "detail"))
            .Select(m => m.Code);
        p.Modules.Where(m => !detailChildren.Contains(m.Code) && m.Kind == ModuleKind.Standalone)
            .Where(m => string.IsNullOrEmpty(m.Section?.Values.GetValueOrDefault("zh-TW"))).Select(m => m.Code)
            .Should().BeEmpty();
    }

    [Fact]
    public void Customers_AreThePartnerMaster_NotAnExtensionOfACoreEntity()
    {
        // s2d-1f（共用主檔設計 §11.2）：客戶改用往來對象。pb2 起報價、訂單在銷售積木包，信用等級與網站改由銷售貢獻；
        // pb3 起出貨單只在庫存（D-08），往來對象貢獻沒有欄位、只留讀取權限（參照標題要有讀取權限才看得到）
        var p = Package.Value;
        var builtIns = AppCatalog.Load(AppCatalog.DefaultDirectory).BuiltIns;
        var sales = builtIns.Single(x => x.Manifest.Id == "sales");
        var inventory = builtIns.Single(x => x.Manifest.Id == "inventory");
        p.Manifest.Requires.Entities.Should().BeEmpty();
        p.Manifest.Requires.Masters.Select(r => $"{r.Id}:{string.Join(',', r.Modules)}").Should().Equal("partner:partner", "item:item,style");
        p.Modules.Should().NotContain(m => m.Kind == ModuleKind.Extension || m.Code == "customer");
        foreach (var (package, module) in new[] { (inventory, "shipment"), (sales, "quote"), (sales, "order") })
        {
            var config = package.Modules.Single(m => m.Code == module).Blocks.SelectMany(b => b.Fields).Single(f => f.Code == "customer").Config;
            var target = config.GetProperty("refTarget");
            (target.GetProperty("kind").GetString(), target.GetProperty("key").GetString(), target.GetProperty("app").GetString())
                .Should().Be(("module", "partner", "partner"), module);
            config.GetProperty("refGuard").GetProperty("field").GetString().Should().Be("partner/partner.role", module);
            config.GetProperty("refGuard").GetProperty("in").EnumerateArray().Select(x => x.GetString()).Should().Equal(["customer", "both"], module);
            config.GetProperty("required").GetBoolean().Should().BeTrue(module);
        }
        var contribution = p.Contributions.Should().ContainSingle(c => c.Master == "partner").Which;
        (contribution.Master, contribution.Module, contribution.Block.Code, contribution.Block.Name.Resolve("zh-TW"))
            .Should().Be(("partner", "partner", "production", "生產"));
        contribution.Fields.Should().BeEmpty("信用等級、網站 pb2 起由銷售貢獻");
        contribution.FieldAccess.Should().BeEmpty();
        // 會看或開含客戶欄位單據的群組（生管、現場、品保）只讀
        contribution.Permissions.Select(x => x.Group).Should().Equal("sales", "salesManager", "planner", "floor", "qa");
        contribution.Permissions.Should().OnlyContain(x => x.Privileges.Read && !x.Privileges.Delete && !x.Privileges.Approve,
            "主檔的刪除與核准留給 steward");
        var writers = contribution.Permissions.Where(x => x.Privileges.Add || x.Privileges.Edit).ToDictionary(x => x.Group, x => x.Privileges);
        writers.Keys.Should().BeEquivalentTo(["sales", "salesManager"], "原本只有業務與業務主管能改客戶資料");
        writers["sales"].Add.Should().BeFalse("業務原本就不能新增客戶資料");
        writers["salesManager"].Add.Should().BeTrue();

        var salesContribution = sales.Contributions.Should().ContainSingle(c => c.Master == "partner").Which;
        salesContribution.Fields.Select(f => $"{f.Code}:{f.Type}").Should().Equal("creditLevel:Enum", "website:Url");
        salesContribution.Fields[0].Options.Select(o => o.Code).Should().Equal("a", "b", "c");
    }

    [Theory]
    [InlineData("repair")]
    [InlineData("care")]
    public void RepairAndCare_ReferToTheEquipmentModule(string module)
    {
        var field = Package.Value.Modules.Single(m => m.Code == module).Blocks.SelectMany(b => b.Fields).Single(f => f.Code == "equipment");
        var target = field.Config.GetProperty("refTarget");
        target.GetProperty("kind").GetString().Should().Be("module");
        target.GetProperty("key").GetString().Should().Be("equipment");
    }
}

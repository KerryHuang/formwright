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
    /// <summary>角色守衛：refGuard 可能是單一物件（格式 22 以下）或陣列（格式 23，角色加啟用條件）；回角色那一條。</summary>
    private static System.Text.Json.JsonElement RoleGuard(System.Text.Json.JsonElement config)
    {
        var guard = config.GetProperty("refGuard");
        return guard.ValueKind == System.Text.Json.JsonValueKind.Array ? guard.EnumerateArray().Single(g => g.GetProperty("field").GetString() == "partner/partner.role") : guard;
    }

    private static readonly Lazy<AppPackageData> Package = new(() =>
        AppCatalog.Load(AppCatalog.DefaultDirectory).BuiltIns.Single(p => p.Manifest.Id == "production"));

    [Fact]
    public void Catalog_LoadsMes_AndTheValidatorReportsNoErrors()
    {
        var p = Package.Value;
        p.FormatVersion.Should().Be(43, "s4p5 簡化 MRP（格式 43）；s4p3 工令用料、依物料表展開與用料已領量（格式 40）；s4p2 物料表的結構、複製、鎖轉移與製程同步（格式 37）；s3b4 良率月報用報表列結構是 27；s2g5 完工批號的整合欄位帶值鏈與布林型別是 22，s2g1 工令單位改參照單位主檔時是 19");
        p.Manifest.Requires.Apps.Should().BeEmpty("三個應用程式彼此獨立");
        AppPackageValidator.Validate(p).Errors.Should().BeEmpty();
        p.Modules.Should().HaveCount(10, "s4p5 加 MRP 執行與結果；s4p3 加工令用料；s4p2 加物料表、用料、物料表製程三個模組；客戶擴充模組改為往來對象的貢獻；pb2 報價、訂單與明細搬到銷售積木包、加工序主檔；pb3 出貨單只歸庫存；pb4 設備、報修、保養、零件搬到設備保養，品質異常搬到品質管理");
        p.Modules.Should().OnlyContain(m => m.Key.StartsWith("mes-") || m.Key.StartsWith("prod-"));
        p.Events.Should().OnlyContain(e => e.Code.StartsWith("mes-") || e.Code.StartsWith("prod-"), "s4p2 的物料表事件照設計命名 prod-");
        p.Checks.Should().OnlyContain(c => c.Code.StartsWith("mes-") || c.Code.StartsWith("prod-"), "s4p2 的物料表檢查照設計命名 prod-");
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
        // s2d-1f（共用主檔設計 §11.2）：客戶改用往來對象。pb2 起報價、訂單在銷售積木包，信用等級改由銷售貢獻（網站 #161 起是往來對象基本欄位）；
        // pb3 起出貨單只在庫存（D-08）；pb4 D-12b 起生產沒有欄位參照往來對象，依賴與只帶權限的貢獻都拿掉
        var p = Package.Value;
        var builtIns = AppCatalog.Load(AppCatalog.DefaultDirectory).BuiltIns;
        var sales = builtIns.Single(x => x.Manifest.Id == "sales");
        var inventory = builtIns.Single(x => x.Manifest.Id == "inventory");
        p.Manifest.Requires.Entities.Should().BeEmpty();
        p.Manifest.Requires.Masters.Select(r => $"{r.Id}:{string.Join(',', r.Modules)}").Should().Equal("item:item,style,unit,item-uom");
        p.Modules.Should().NotContain(m => m.Kind == ModuleKind.Extension || m.Code == "customer");
        foreach (var (package, module) in new[] { (inventory, "shipment"), (sales, "quote"), (sales, "order") })
        {
            var config = package.Modules.Single(m => m.Code == module).Blocks.SelectMany(b => b.Fields).Single(f => f.Code == "customer").Config;
            var target = config.GetProperty("refTarget");
            (target.GetProperty("kind").GetString(), target.GetProperty("key").GetString(), target.GetProperty("app").GetString())
                .Should().Be(("module", "partner", "partner"), module);
            RoleGuard(config).GetProperty("field").GetString().Should().Be("partner/partner.role", module);
            RoleGuard(config).GetProperty("in").EnumerateArray().Select(x => x.GetString()).Should().Equal(["customer", "both"], module);
            config.GetProperty("required").GetBoolean().Should().BeTrue(module);
        }
        p.Contributions.Should().NotContain(c => c.Master == "partner");

        var salesContribution = sales.Contributions.Should().ContainSingle(c => c.Master == "partner").Which;
        salesContribution.Fields.Select(f => $"{f.Code}:{f.Type}").Should().Equal("creditLevel:Enum", "overDeliveryPercent:Percent", "salesTax:Reference", "salesCurrency:Reference");
        salesContribution.FieldAccess!.Select(a => $"{a.Field}:{a.Group}:{a.Access}".ToLowerInvariant())
            .Should().Equal(["partner/partner.creditlevel:viewer:hidden"], "網站是公司公開資訊，不對銷售查詢隱藏（#161）");
        salesContribution.Fields[0].Options.Select(o => o.Code).Should().Equal("a", "b", "c");
    }
}

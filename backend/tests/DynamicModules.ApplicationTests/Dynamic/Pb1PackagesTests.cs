using DynamicModules.Application.Dynamic.AppService;
using DynamicModules.Application.Dynamic.AppService.Data;
using DynamicModules.Application.Dynamic.TemplateService.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.ValueObjects;
using FluentAssertions;

namespace DynamicModules.ApplicationTests.Dynamic;

/// <summary>pb1 D-18：內建積木包的取消類狀態、來源明細（lineTrace）與採購轉進貨的明細條件（pb3 起是庫存對採購的整合轉換）。</summary>
public class Pb1PackagesTests
{
    private static readonly Lazy<AppCatalog> Catalog = new(() => AppCatalog.Load(AppCatalog.DefaultDirectory));

    private static AppPackageData Package(string id) => Catalog.Value.BuiltIns.Single(p => p.Manifest.Id == id);

    [Theory]
    [InlineData("crm", 31, "2.3.0", new string[0])]
    [InlineData("design-case", 13, "1.0.0", new[] { "design-case.cancelled" })]
    [InlineData("sales", 37, "3.5.0", new[] { "order.cancelled" })]
    [InlineData("purchase", 38, "3.3.0", new[] { "pr.cancelled", "po.cancelled" })]
    [InlineData("inventory", 40, "4.8.0", new[] { "receipt.cancelled", "shipment.cancelled", "adjust.cancelled", "sreturn.cancelled", "preturn.cancelled", "transfer.cancelled", "misc.cancelled", "issue.cancelled" })]
    [InlineData("production", 40, "3.4.0", new[] { "workorder.cancelled" })]
    public void CancelledStates_AreFlagged(string id, int format, string version, string[] expected)
    {
        var p = Package(id);

        (p.FormatVersion, p.Manifest.Version).Should().Be((format, version), "s2e-a：銷售、生產、庫存升格式 15");
        AppPackageValidator.Validate(p).Errors.Should().BeEmpty();
        p.Workflows.SelectMany(w => w.States.Where(s => s.Cancelled == true).Select(s => $"{w.Module}.{s.Option}"))
            .Should().BeEquivalentTo(expected, "潛在客戶、商機的 lost 不是唯讀，不標");
    }

    [Theory]
    [InlineData("sales", "order-line", "fromLine", "quote-line")]
    [InlineData("inventory", "receipt-line", "sourceLine", "po-line")]
    public void SourceLineFields_AreListedLineTrace(string id, string module, string code, string target)
    {
        // 庫存的進貨明細來源明細是對採購的整合欄位（pb3 D-05）
        var p = Package(id);
        var field = p.Modules.Single(m => m.Code == module).Blocks.SelectMany(b => b.Fields).Where(f => f.Code == code)
            .Select(f => (f.Type, f.Label, f.Config))
            .Concat(p.Integrations.SelectMany(i => i.Fields).Where(f => f.Module == module && f.Code == code).Select(f => (f.Type, f.Label, f.Config)))
            .Should().ContainSingle().Subject;

        field.Type.Should().Be(FieldType.Reference);
        field.Label.Resolve("zh-TW").Should().Be("來源明細");
        foreach (var locale in new[] { "en-US", "th", "vi" }) field.Label.Values.Keys.Should().Contain(locale);
        field.Config.GetProperty("relation").GetString().Should().Be("lineTrace");
        field.Config.GetProperty("readOnly").GetBoolean().Should().BeTrue();
        field.Config.GetProperty("showInList").GetBoolean().Should().BeTrue();
        field.Config.GetProperty("refTarget").GetProperty("key").GetString().Should().Be(target);
    }

    [Fact]
    public void PoToReceipt_ConvertsOnlyGoodsLines()
    {
        var conversion = Package("inventory").Integrations.Single(i => i.Code == "fromPurchase").Conversions!.Single(c => c.Code == "inv-po-to-receipt");
        var where = conversion.Lines!.Where!;

        (conversion.Source, conversion.Target).Should().Be(("purchase/po", "receipt"));
        (where.Via, where.Field).Should().Be(("purchase/po-line.item", "item/item.itemType"));
        where.In.Should().Equal("goods");
    }
}

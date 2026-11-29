using DynamicModules.Application.Dynamic.AppService;
using DynamicModules.Application.Dynamic.AppService.Data;
using DynamicModules.Application.Dynamic.TemplateService.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.ValueObjects;
using FluentAssertions;

namespace DynamicModules.ApplicationTests.Dynamic;

/// <summary>pb1 D-18：內建積木包的取消類狀態、來源明細（lineTrace）與採購轉進貨的明細條件。</summary>
public class Pb1PackagesTests
{
    private static readonly Lazy<AppCatalog> Catalog = new(() => AppCatalog.Load(AppCatalog.DefaultDirectory));

    private static AppPackageData Package(string id) => Catalog.Value.BuiltIns.Single(p => p.Manifest.Id == id);

    [Theory]
    [InlineData("crm", "2.0.0", new[] { "design-case.cancelled" })]
    [InlineData("sales", "1.0.0", new[] { "order.cancelled" })]
    [InlineData("inventory", "1.5.0", new[] { "po.cancelled", "receipt.cancelled", "shipment.cancelled", "adjust.cancelled" })]
    [InlineData("production", "2.0.0", new[] { "workorder.cancelled", "shipment.cancelled" })]
    public void CancelledStates_AreFlagged(string id, string version, string[] expected)
    {
        var p = Package(id);

        (p.FormatVersion, p.Manifest.Version).Should().Be((13, version));
        AppPackageValidator.Validate(p).Errors.Should().BeEmpty();
        p.Workflows.SelectMany(w => w.States.Where(s => s.Cancelled == true).Select(s => $"{w.Module}.{s.Option}"))
            .Should().BeEquivalentTo(expected, "潛在客戶、商機的 lost 不是唯讀，不標");
    }

    [Theory]
    [InlineData("sales", "order-line", "fromLine", "quote-line")]
    [InlineData("inventory", "receipt-line", "sourceLine", "po-line")]
    public void SourceLineFields_AreListedLineTrace(string id, string module, string code, string target)
    {
        var field = Package(id).Modules.Single(m => m.Code == module).Blocks.SelectMany(b => b.Fields).Single(f => f.Code == code);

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
        var where = Package("inventory").Conversions.Single(c => c.Code == "inv-po-to-receipt").Lines!.Where!;

        (where.Via, where.Field).Should().Be(("po-line.item", "item/item.itemType"));
        where.In.Should().Equal("goods");
    }
}

using System.Text.Json;
using DynamicModules.Application.Dynamic.AppService;
using DynamicModules.Application.Dynamic.AppService.Data;
using DynamicModules.Domain.Entities.Dynamic;
using FluentAssertions;
using Xunit;

namespace DynamicModules.ApplicationTests.Dynamic;

/// <summary>
/// s3c6 I-56：報表條件經參照落到別的應用程式（主檔）的選項欄位（<c>app/module.field</c>），套件裡查不到型別，
/// 選項代號 <c>opt_&lt;代號&gt;</c> 要在那個模組查得到時換成選項 Id；查不到就保留原值、由報表規則判定格式錯誤（不默默換成別的）。
/// 會計 401 對照用稅別種類（tax/tax.kind），這裡用品項類型（item/item.itemType）驗第二個不相干的用法。
/// </summary>
public class AppReportForeignOptionTests
{
    private static readonly AppReportCodec.Lookups Lookups = new(
        code => code == "order-line" ? "mod-line" : null,
        name => name switch { "order-line.item" => 21, "item/item.itemType" => 31, "order-line.note" => 22, _ => null },
        name => name switch { "item/item.service" => 901, "item/item.goods" => 902, _ => null },
        name => name switch { "order-line.item" => FieldType.Reference, "order-line.note" => FieldType.Text, _ => null });

    private static AppReportDefinition Package(AppReportFilter filter) =>
        new(1, "order-line", null, [], [], [new AppReportMeasure("n", "count", null, null)], [filter], null, null, [], "table");

    private static string? ValueOf(AppReportFieldRef field, object value)
    {
        var (definition, errors) = AppReportCodec.ToDefinition(Package(new AppReportFilter(field, "eq", JsonSerializer.SerializeToElement(value))), Lookups);
        errors.Should().BeEmpty();
        return definition!.Filters.Single().Value!.Value.GetString();
    }

    [Fact]
    public void Foreign_option_code_is_mapped_to_option_id()
    {
        ValueOf(new AppReportFieldRef("main", "item/item.itemType", "order-line.item"), "opt_service").Should().Be("opt_901");
    }

    [Fact]
    public void Foreign_unknown_option_code_is_left_as_is()
    {
        ValueOf(new AppReportFieldRef("main", "item/item.itemType", "order-line.item"), "opt_nope").Should().Be("opt_nope");
    }

    [Fact]
    public void Own_text_field_keeps_literal_opt_value()
    {
        ValueOf(new AppReportFieldRef("main", "order-line.note", null), "opt_service").Should().Be("opt_service");
    }
}

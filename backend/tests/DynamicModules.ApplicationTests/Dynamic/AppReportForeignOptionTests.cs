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

    // ---- 最終審查必修 2：開啟與升級有資料庫的欄位可查，跨包欄位依真實型別與選項歸屬轉換 ----

    /// <summary>品項主檔：itemType（選項：service 901、goods 902）、spec（文字）、grade（選項：premium 903）。</summary>
    private static readonly Dictionary<long, Field> ItemFields = new()
    {
        [31] = new Field { Id = 31, Type = FieldType.Enum, Options = [new FieldOption { Id = 901 }, new FieldOption { Id = 902 }] },
        [32] = new Field { Id = 32, Type = FieldType.Text },
        [33] = new Field { Id = 33, Type = FieldType.Enum, Options = [new FieldOption { Id = 903 }] },
    };

    private static readonly AppReportCodec.Lookups Installing = Lookups with
    {
        FieldId = name => name switch { "item/item.spec" => 32, "item/item.grade" => 33, _ => Lookups.FieldId(name) },
        FieldById = id => ItemFields.GetValueOrDefault(id),
    };

    private static string? InstalledValueOf(string field, object value)
    {
        var filter = new AppReportFilter(new AppReportFieldRef("main", field, "order-line.item"), "eq", JsonSerializer.SerializeToElement(value));
        var (definition, errors) = AppReportCodec.ToDefinition(Package(filter), Installing);
        errors.Should().BeEmpty();
        return definition!.Filters.Single().Value!.Value.GetString();
    }

    [Fact]
    public void Installing_foreign_text_field_keeps_literal_opt_value()
    {
        InstalledValueOf("item/item.spec", "opt_service").Should().Be("opt_service", "文字欄位的值是字面值，模組剛好有同名選項也不換");
    }

    [Fact]
    public void Installing_foreign_enum_maps_only_its_own_options()
    {
        InstalledValueOf("item/item.itemType", "opt_service").Should().Be("opt_901");
        InstalledValueOf("item/item.grade", "opt_service").Should().Be("opt_service", "service 是品項類型的選項，不屬於等級，不換");
    }

    [Fact]
    public void Installing_foreign_enum_round_trips_through_export()
    {
        var filter = new AppReportFilter(new AppReportFieldRef("main", "item/item.itemType", "order-line.item"), "eq", JsonSerializer.SerializeToElement("opt_goods"));
        var (definition, _) = AppReportCodec.ToDefinition(Package(filter), Installing);
        var names = new AppReportCodec.Names(
            key => key == "mod-line" ? "order-line" : null,
            id => id switch { 21 => "order-line.item", 31 => "item/item.itemType", 32 => "item/item.spec", _ => null },
            (field, option) => field == 31 && option == 902 ? "goods" : field == 31 && option == 901 ? "service" : null,
            id => ItemFields.TryGetValue(id, out var f) && f.Type == FieldType.Enum,
            _ => null);
        var (exported, errors) = AppReportCodec.ToPackage(definition!, names);
        errors.Should().BeEmpty();
        exported!.Filters.Single().Value!.Value.GetString().Should().Be("opt_goods");

        var text = new AppReportFilter(new AppReportFieldRef("main", "item/item.spec", "order-line.item"), "eq", JsonSerializer.SerializeToElement("opt_goods"));
        var (textDefinition, _) = AppReportCodec.ToDefinition(Package(text), Installing);
        AppReportCodec.ToPackage(textDefinition!, names).Definition!.Filters.Single().Value!.Value.GetString().Should().Be("opt_goods", "文字欄位來回都不換");
    }
}

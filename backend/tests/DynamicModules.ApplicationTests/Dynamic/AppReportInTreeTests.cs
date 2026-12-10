using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Dynamic.AppService;
using DynamicModules.Application.Dynamic.AppService.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Reports;
using DynamicModules.Domain.ValueObjects;
using FluentAssertions;
using Xunit;

namespace DynamicModules.ApplicationTests.Dynamic;

/// <summary>
/// 複審 r2 新必修 2：報表條件「是其中之一（含下級）」（inTree）指定的是這個資料庫的部門，積木包匯入、匯出一律拒絕，
/// 不靠欄位型別判斷。經實體標題帶出的欄位（fieldId 0＋viaFieldId，套件裡只有 via）也一樣；篩選、量值條件、列條件三個位置都擋。
/// </summary>
public class AppReportInTreeTests
{
    public enum Spot { Filter, Measure, Line }

    private static readonly JsonElement Departments = JsonSerializer.SerializeToElement(new[] { "7" });

    // ---- 匯入 ----

    private static readonly AppReportCodec.Lookups Lookups = new(
        code => code == "m" ? "mod-m" : null,
        name => name switch { "m.dept" => 11, "m.title" => 12, _ => null },
        _ => null,
        name => name switch { "m.dept" => FieldType.Reference, "m.title" => FieldType.Text, _ => null });

    private static AppReportDefinition Package(Spot spot, AppReportFieldRef field)
    {
        var filter = new AppReportFilter(field, "inTree", Departments);
        var line = new AppReportLine("l1", "row", new I18nText([KeyValuePair.Create("zh-TW", "列")]), [filter], null, null, null, false, 0, false, null, null);
        return new AppReportDefinition(1, "m", null, [], [],
            [new AppReportMeasure("n", "countIf", null, spot == Spot.Measure ? filter : null)],
            spot == Spot.Filter ? [filter] : [], null, null, [], "table",
            Layout: spot == Spot.Line ? new AppReportLayout("statement", null, [line]) : null);
    }

    [Theory]
    [InlineData(Spot.Filter)]
    [InlineData(Spot.Measure)]
    [InlineData(Spot.Line)]
    public void Import_rejects_inTree_on_entity_title_via_only(Spot spot)
    {
        var (definition, errors) = AppReportCodec.ToDefinition(Package(spot, new AppReportFieldRef("main", null, "m.dept")), Lookups);
        definition.Should().BeNull();
        errors.Should().Contain(AppReportCodec.InTreeMessage);
    }

    [Fact]
    public void Import_rejects_inTree_on_the_department_field_itself()
    {
        var (definition, errors) = AppReportCodec.ToDefinition(Package(Spot.Filter, new AppReportFieldRef("main", "m.dept", null)), Lookups);
        definition.Should().BeNull();
        errors.Should().Contain(AppReportCodec.InTreeMessage);
    }

    // ---- 匯出 ----

    /// <summary>識別型別一律回 null：模擬型別判斷不到（經實體標題）的情況，守衛不能靠它。</summary>
    private static readonly AppReportCodec.Names Names = new(_ => "m", id => $"m.f_{id}", (_, _) => null, _ => false, _ => null);

    private static ReportDefinition Stored(Spot spot)
    {
        var filter = new ReportFilter(new ReportFieldRef("main", 0, 11), "inTree", Departments);
        var line = new ReportLine("l1", "row", new I18nText([KeyValuePair.Create("zh-TW", "列")]), [filter], null, null, null, false, 0, false, "number", null);
        return new ReportDefinition(1, "mod-m", null, [], [],
            [new ReportMeasure("n", "countIf", null, spot == Spot.Measure ? filter : null)],
            spot == Spot.Filter ? [filter] : [], null, null, [], "table",
            Layout: spot == Spot.Line ? new ReportLayout("statement", null, [line]) : null);
    }

    [Theory]
    [InlineData(Spot.Filter)]
    [InlineData(Spot.Measure)]
    [InlineData(Spot.Line)]
    public void Export_rejects_inTree_on_entity_title_via_only(Spot spot)
    {
        var (definition, errors) = AppReportCodec.ToPackage(Stored(spot), Names);
        definition.Should().BeNull();
        errors.Select(e => e.Key).Should().Contain(MessageText.ExportReasonReportInTree);
    }
}

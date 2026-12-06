using System.Text.Json.Nodes;
using DynamicModules.Application.Dynamic.AppService;
using DynamicModules.Application.Dynamic.ReportService.Data;
using DynamicModules.Domain.Reports;
using DynamicModules.Domain.ValueObjects;
using FluentAssertions;

namespace DynamicModules.ApplicationTests.Dynamic;

/// <summary>
/// s2g5 §10.5 報表分組的兩個通用設定：空值顯示字（blankLabel）與日期分組的到期標示（dueSoonDays）。
/// 結構檢查、舊定義 JSON 不變、舊格式積木包拒收。到期標示的計算與權限在 WebAPI 的批號報表測試（InventoryLotTests）。
/// </summary>
public class ReportGroupMarkTests
{
    private static readonly ReportFieldRef Date = new("main", 1, null), Days = new("main", 2, null);

    private static ReportDefinition Def(ReportGroup g, string? dataset = null) =>
        new(1, dataset is null ? "m" : "", null, [], [g], [new ReportMeasure("n", "countMain", null, null)], [], null, null, [], "table", dataset);

    private static List<string> Errors(ReportGroup g, string? dataset = null) =>
        ReportRules.CheckShape(Def(g, dataset), 3650).Select(e => e.Resolve("zh-TW")).ToList();

    private static I18nText Text(params (string Locale, string? Value)[] values) => new(values.Select(v => KeyValuePair.Create(v.Locale, v.Value!)));

    [Fact]
    public void BlankLabel_MustHaveText_ValidLocale_WithinLimit()
    {
        Errors(new ReportGroup(Date, null, Text(("zh-TW", "期初未分批")))).Should().BeEmpty();
        foreach (var bad in new[] { Text(("zh-TW", " ")), Text(("xx_bad", "a")), Text(("zh-TW", null)), Text(("zh-TW", new string('字', ReportRules.MaxNameLength + 1))) })
            Errors(new ReportGroup(Date, null, bad)).Should().ContainSingle().Which.Should().Contain($"最多 {ReportRules.MaxNameLength} 字");
    }

    [Fact]
    public void DueSoonDays_NotWithBucket_NotOnTaskDataset()
    {
        Errors(new ReportGroup(Date, null, null, Days)).Should().BeEmpty();
        Errors(new ReportGroup(Date, "month", null, Days)).Should().Equal("到期標示的日期分組不能同時分桶");
        Errors(new ReportGroup(Date, null, null, Days), ReportDatasets.Tasks).Should().Contain("任務資料來源的分組不能標示到期");
    }

    [Fact]
    public void OldDefinitionJson_Unchanged_NewKeysRoundTrip()
    {
        var plain = ReportDefinition.Serialize(Def(new ReportGroup(Date, null)));
        plain.Should().NotContain("blankLabel").And.NotContain("dueSoonDays");
        var marked = ReportDefinition.Parse(ReportDefinition.Serialize(Def(new ReportGroup(Date, null, Text(("zh-TW", "期初未分批")), Days))));
        marked.Groups[0].BlankLabel!.Values["zh-TW"].Should().Be("期初未分批");
        marked.Groups[0].DueSoonDays.Should().Be(Days);
    }

    /// <summary>內建庫存的批號餘額報表用到這兩個鍵；同一份改成格式 21 時伺服器拒收（依原始鍵判斷）。</summary>
    [Fact]
    public void Format21_GroupKeysRejected()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "apps", "inventory.app.json"))) dir = dir.Parent;
        var p = JsonNode.Parse(File.ReadAllText(Path.Combine(dir!.FullName, "apps", "inventory.app.json")))!;
        AppJson.Parse(p.ToJsonString()).Errors.Should().BeEmpty();
        p["formatVersion"] = 21;
        var errors = string.Join("\n", AppJson.Parse(p.ToJsonString()).Errors);
        errors.Should().Contain("reports[invLotBalance].definition.groups: formatVersion 22 才支援 blankLabel")
            .And.Contain("reports[invLotBalance].definition.groups: formatVersion 22 才支援 dueSoonDays")
            .And.Contain("reports[invLotTrace].definition.groups: formatVersion 22 才支援 blankLabel");
    }
}

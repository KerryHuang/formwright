using System.Text.Json.Nodes;
using DynamicModules.Application.Dynamic.AppService;
using FluentAssertions;

namespace DynamicModules.ApplicationTests.Dynamic;

/// <summary>
/// 格式 20（s2g2 銷貨與採購退回）：履約來源放寬（C-11，同一整合對同一目標可有多個來源，(target, module, trace) 不可重複）、
/// 轉換 header.same（C-18）、套件明細追溯可手選（linePick，C-14）、整合欄位 derivedFrom；19 以下帶新鍵整份拒絕。以內建庫存積木包為基底。
/// </summary>
public class AppFormat20PackageTests
{
    private static JsonNode Inventory() => JsonNode.Parse(File.ReadAllText(Path.Combine(AppCatalog.DefaultDirectory, "inventory.app.json")))!;

    private static JsonArray SalesTotals(JsonNode p) =>
        p["integrations"]!.AsArray().Single(i => (string?)i!["code"] == "fromSales")!["traceTotals"]!.AsArray();

    private static List<string> Errors(JsonNode p)
    {
        var parsed = AppJson.Parse(p.ToJsonString());
        return parsed.Errors.Count > 0 ? parsed.Errors.ToList() : AppPackageValidator.Validate(parsed.V2!).Errors.ToList();
    }

    [Fact]
    public void TwoSourcesOnOneTarget_DifferentModules_Pass()   // T-G20 第 1 步
    {
        var p = Inventory();
        SalesTotals(p).Where(t => (string?)t!["target"] == "sales/order-line.deliveredQty").Select(t => (string?)t!["module"])
            .Should().Equal("shipment-line", "sreturn-line");
        Errors(p).Should().BeEmpty();
    }

    [Fact]
    public void SameModuleAndTraceTwice_Rejected()   // T-G20 第 2 步
    {
        var p = Inventory();
        var totals = SalesTotals(p);
        totals.Add(totals[1]!.DeepClone());
        Errors(p).Should().Contain(e => e.Contains("同一個整合重複宣告 sales/order-line.deliveredQty 的來源 sreturn-line（sreturn-line.orderLine）"));
    }

    [Fact]
    public void Format19_NewKeysRejected()
    {
        var p = Inventory();
        p["formatVersion"] = 19;
        var errors = AppJson.Parse(p.ToJsonString()).Errors;
        errors.Should().Contain(e => e.Contains("header.same"));
        errors.Should().Contain(e => e.Contains("linePick"));
        errors.Should().Contain(e => e.Contains("derivedFrom"));
    }

    [Fact]
    public void HeaderSame_MustBeACopyTarget()
    {
        var p = Inventory();
        p["conversions"]![0]!["header"]!["same"] = new JsonArray("sreturn.remark");
        Errors(p).Should().Contain(e => e.Contains("header.same") && e.Contains("header.copy"));
    }

    [Fact]
    public void DerivedFrom_OnlyOnReadOnlyLineTrace_WithOwnTrace()
    {
        var p = Inventory();
        var field = p["integrations"]!.AsArray().Single(i => (string?)i!["code"] == "fromSales")!["fields"]!.AsArray()
            .Single(f => (string?)f!["code"] == "orderLine")!;
        field["config"]!["derivedFrom"]!["trace"] = "shipment-line.sourceLine";
        field["config"]!["readOnly"] = false;
        var errors = Errors(p);
        errors.Should().Contain(e => e.Contains("derivedFrom.trace"));
        errors.Should().Contain(e => e.Contains("只能設在唯讀"));
    }
}

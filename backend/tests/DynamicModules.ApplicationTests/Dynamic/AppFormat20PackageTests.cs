using System.Text.Json.Nodes;
using DynamicModules.Application.Dynamic.AppService;
using FluentAssertions;

namespace DynamicModules.ApplicationTests.Dynamic;

/// <summary>
/// 格式 20（s2g2 銷貨與採購退回）：履約來源放寬（C-11，同一整合對同一目標可有多個來源，(target, module, trace) 不可重複）、
/// 轉換 header.same（C-18）、套件明細追溯可手選（linePick，C-14）、整合欄位 derivedFrom；s2g3 同版號再加整合欄位 refGuard 與整合的 blockWhenSet。19 以下帶新鍵整份拒絕。以內建庫存積木包為基底。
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
        errors.Should().Contain(e => e.Contains("支援 config.refGuard"));
        errors.Should().Contain(e => e.Contains("支援 blockWhenSet"));
        errors.Should().Contain(e => e.Contains("參照欄位的 fieldRef"));
    }

    private static JsonNode Production(JsonNode p) => p["integrations"]!.AsArray().Single(i => (string?)i!["code"] == "fromProduction")!;

    private static JsonNode WorkorderGuard(JsonNode p) =>
        Production(p)["fields"]!.AsArray().Single(f => (string?)f!["module"] == "issue" && (string?)f["code"] == "workOrder")!["config"]!["refGuard"]!;

    [Fact]
    public void IntegrationRefGuard_MustPointToTargetModule_WithOptions()
    {
        var p = Inventory();
        WorkorderGuard(p)["field"] = "production/routing.status";
        Errors(p).Should().Contain(e => e.Contains("refGuard.field"));

        p = Inventory();
        WorkorderGuard(p)["in"] = new JsonArray();
        Errors(p).Should().Contain(e => e.Contains("refGuard.in"));

        p = Inventory();
        Production(p)["blockWhenSet"] = new JsonArray("issue.remark");
        Errors(p).Should().Contain(e => e.Contains("blockWhenSet"));
    }

    private static JsonNode TransferRule(JsonNode p) =>
        p["modules"]!.AsArray().Single(m => (string?)m!["code"] == "transfer")!["rules"]![0]!["condition"]!;

    [Fact]   // s2g3：條件比兩個參照欄位，要指向同一個模組且只收 eq、ne
    public void ReferenceFieldRef_OnlySameTargetModule_EqNe()
    {
        Errors(Inventory()).Should().BeEmpty();

        var p = Inventory();
        p["modules"]!.AsArray().Single(m => (string?)m!["code"] == "transfer")!["blocks"]!.AsArray()
            .SelectMany(b => b!["fields"]!.AsArray()).Single(f => (string?)f!["code"] == "fromWarehouse")!["config"]!["refTarget"]!["key"] = "item";
        Errors(p).Should().Contain(e => e.Contains("參照欄位比較不成立"));

        p = Inventory();
        TransferRule(p)["op"] = "gt";
        Errors(p).Should().Contain(e => e.Contains("參照欄位比較不成立"));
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
            .Single(f => (string?)f!["code"] == "orderLine" && (string?)f!["module"] == "sreturn-line")!;
        field["config"]!["derivedFrom"]!["trace"] = "shipment-line.sourceLine";
        Errors(p).Should().Contain(e => e.Contains("derivedFrom.trace"));

        p = Inventory();
        field = p["integrations"]!.AsArray().Single(i => (string?)i!["code"] == "fromSales")!["fields"]!.AsArray()
            .Single(f => (string?)f!["code"] == "orderLine" && (string?)f!["module"] == "sreturn-line")!;
        field["config"]!["readOnly"] = false;
        Errors(p).Should().Contain(e => e.Contains("只能設在唯讀"));
    }

    private static JsonNode OrderLineConfig(JsonNode p) =>
        p["integrations"]!.AsArray().Single(i => (string?)i!["code"] == "fromSales")!["fields"]!.AsArray()
            .Single(f => (string?)f!["code"] == "orderLine" && (string?)f!["module"] == "sreturn-line")!["config"]!;

    private static JsonNode SalesReturnPick(JsonNode p) =>
        p["modules"]!.AsArray().Single(m => (string?)m!["code"] == "sreturn-line")!["blocks"]!.AsArray()
            .SelectMany(b => b!["fields"]!.AsArray()).Single(f => (string?)f!["code"] == "sourceLine")!["config"]!["linePick"]!;

    [Theory]   // 審查 M3：trace 要是同模組可手選的明細追溯
    [InlineData("sreturn-line.qty")]
    [InlineData("sreturn-line.orderLine")]
    [InlineData("sreturn-line.nope")]
    public void DerivedFrom_TraceMustBeAPickableLineTrace(string trace)
    {
        var p = Inventory();
        OrderLineConfig(p)["derivedFrom"]!["trace"] = trace;
        Errors(p).Should().Contain(e => e.Contains("derivedFrom.trace") && e.Contains("可手選"));
    }

    [Theory]   // 審查 M3：field 要是追溯列模組指向同一目標的參照欄位
    [InlineData("shipment-line.qty")]
    [InlineData("shipment-line.item")]
    [InlineData("sreturn-line.sourceLine")]
    [InlineData("shipment-line.nope")]
    public void DerivedFrom_FieldMustReferenceTheSameTargetOnTheTraceRow(string field)
    {
        var p = Inventory();
        OrderLineConfig(p)["derivedFrom"]!["field"] = field;
        Errors(p).Should().Contain(e => e.Contains("derivedFrom.field") && e.Contains("shipment-line"));
    }

    [Fact]   // 審查 M4：headerGuard、where 存在但形狀不對整份拒絕
    public void LinePick_MalformedGuardOrWhere_Rejected()
    {
        var p = Inventory();
        SalesReturnPick(p)["headerGuard"] = true;
        Errors(p).Should().Contain(e => e.Contains("linePick.headerGuard: 必須是物件"));

        p = Inventory();
        SalesReturnPick(p)["where"] = "goods";
        Errors(p).Should().Contain(e => e.Contains("linePick.where: 必須是物件"));

        p = Inventory();
        SalesReturnPick(p)["headerGuard"]!["status"] = "x";
        SalesReturnPick(p)["where"]!["in"] = new JsonArray(1);
        var errors = Errors(p);
        errors.Should().Contain(e => e.Contains("linePick.headerGuard: 不認得 \"status\""));
        errors.Should().Contain(e => e.Contains("linePick.where.in"));

        p = Inventory();
        SalesReturnPick(p)["headerGuard"]!["in"] = new JsonArray();
        Errors(p).Should().Contain(e => e.Contains("linePick.headerGuard.in"));
    }
}

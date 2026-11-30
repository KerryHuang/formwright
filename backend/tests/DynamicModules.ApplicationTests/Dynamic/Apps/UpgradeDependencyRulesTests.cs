using System.Text.Json.Nodes;
using DynamicModules.Application.Dynamic.AppService;
using DynamicModules.Application.Dynamic.AppService.Data;
using DynamicModules.Application.Dynamic.AppService.Upgrade;
using FluentAssertions;

namespace DynamicModules.ApplicationTests.Dynamic.Apps;

/// <summary>
/// 相依規則補強（套件更新設計 T43 第 1–4、6 點，純函式）與簽核流程的屬性拆法（Q27、T59）。
/// 拿內建套件原文抽比對項目，確認 References 連得上這幾類原本漏掉的引用。
/// </summary>
public class UpgradeDependencyRulesTests
{
    private static readonly Lazy<AppCatalog> Catalog = new(() => AppCatalog.Load(AppCatalog.DefaultDirectory));

    private static Dictionary<string, UpgradeItem> Items(string app, Action<JsonObject>? edit = null)
    {
        var p = JsonNode.Parse(Catalog.Value.OriginalOf(app)!)!.AsObject();
        edit?.Invoke(p);
        return UpgradeItems.Extract(AppJson.Parse(p.ToJsonString()).V2!, code => code.Length, _ => true);
    }

    private static JsonNode Flow(JsonObject p, string code) => p["approvalFlows"]!.AsArray().First(f => (string?)f!["code"] == code)!;

    /// <summary>第 1 點：所在模組上的列印範本、簽核流程、報表依賴那個模組（A55 的根因）；模組本身照舊不依賴自己。</summary>
    [Fact]
    public void CodedItemsAndReports_DependOnTheirOwnModule()
    {
        var items = Items("purchase");
        var po = items["module:po"];
        UpgradeItems.References(items["printTemplate:inv-po-sheet"], po).Should().BeTrue();
        UpgradeItems.References(items["approvalFlow:inv-po-large"], po).Should().BeTrue();
        UpgradeItems.References(items.Values.First(i => i.Section == "reports" && i.Module == "po"), po).Should().BeTrue();
        UpgradeItems.References(po, po).Should().BeFalse();
    }

    /// <summary>第 3 點：簽核流程依賴目標與退回狀態的狀態項目（不只是選項）。</summary>
    [Fact]
    public void ApprovalFlow_DependsOnTargetAndRejectStates()
    {
        // 正式積木包的簽核流程都沒寫 rejectTo（範本沒有升級基準，不拿來比），在原文上補一個
        var items = Items("purchase", p => Flow(p, "inv-po-large")["rejectTo"] = "cancelled");
        var flow = items["approvalFlow:inv-po-large"];
        UpgradeItems.References(flow, items["state:po.confirmed"]).Should().BeTrue();
        UpgradeItems.References(flow, items["state:po.cancelled"]).Should().BeTrue();
        UpgradeItems.References(flow, items["state:po.closed"]).Should().BeFalse();
    }

    /// <summary>第 4 點：列印範本的 {{#each 明細}} 依賴明細模組，迴圈裡的欄位以明細模組為限定名。</summary>
    [Fact]
    public void PrintTemplate_EachLoop_DependsOnDetailModuleAndItsFields()
    {
        var items = Items("purchase");
        var template = items["printTemplate:inv-po-sheet"];
        UpgradeItems.References(template, items["module:po-line"]).Should().BeTrue();
        UpgradeItems.References(template, items["field:po-line.qty"]).Should().BeTrue();
    }

    /// <summary>第 6 點：事件的觸發狀態、轉換的可轉狀態、狀態機的初始狀態依賴狀態項目（複核 N1）。</summary>
    [Fact]
    public void EventConversionAndWorkflow_DependOnStates()
    {
        var items = Items("inventory");
        UpgradeItems.References(items["event:inv-receipt-post"], items["state:receipt.posted"]).Should().BeTrue();
        UpgradeItems.References(items["event:inv-receipt-post"], items["state:receipt.draft"]).Should().BeTrue();
        var workflow = items["workflow:receipt"];
        UpgradeItems.References(workflow, items["state:receipt.draft"]).Should().BeTrue();
        // 採購轉進貨在 pb3 改成庫存對採購的整合轉換，包內轉換改看銷售的報價轉訂單
        var sales = Items("sales");
        UpgradeItems.References(sales["conversion:sales-quote-to-order"], sales["state:quote.approved"]).Should().BeTrue();
    }

    /// <summary>T59：簽核人拆成 approvers 屬性，nodes 不含簽核人；只改簽核人時 nodes 不變。格式 8 的 stages 比對前先轉成流程圖（fg6）。</summary>
    [Fact]
    public void ApprovalFlow_ApproversAreASeparateProperty()
    {
        var before = Items("purchase")["approvalFlow:inv-po-large"];
        var after = Items("purchase", p =>
            Flow(p, "inv-po-large")["nodes"]!.AsArray().First(n => (string?)n!["kind"] == "approval")!["approvers"]!["level"] = 2)["approvalFlow:inv-po-large"];
        before.Props.Should().ContainKey("approvers").And.ContainKey("nodes").And.ContainKey("edges").And.NotContainKey("stages");
        before.Props["shape"]!.GetValue<string>().Should().Be("graph");
        before.Props["nodes"]!.ToJsonString().Should().NotContain("approvers");
        UpgradeItems.Same(before.Props["nodes"], after.Props["nodes"]).Should().BeTrue();
        UpgradeItems.Same(before.Props["approvers"], after.Props["approvers"]).Should().BeFalse();
    }
}

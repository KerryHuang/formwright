using System.Text.Json.Nodes;
using DynamicModules.Application.Dynamic.AppService;
using FluentAssertions;

namespace DynamicModules.ApplicationTests.Dynamic;

/// <summary>s2g5 §10.4 存檔時自動分配（ledgers[].balance.suggest.fill）的形狀檢查：缺必填、空值、when 的比較值型別錯一律拒絕。</summary>
public class LedgerFillShapeTests
{
    private static JsonNode Inventory()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "apps", "inventory.app.json"))) dir = dir.Parent;
        return JsonNode.Parse(File.ReadAllText(Path.Combine(dir!.FullName, "apps", "inventory.app.json")))!;
    }

    private static JsonArray Fills(JsonNode p) =>
        p["ledgers"]!.AsArray().First(l => (string?)l!["module"] == "move")!["balance"]!["suggest"]!["fill"]!.AsArray();

    private static IReadOnlyList<string> Errors(JsonNode p) => AppPackageValidator.Validate(AppJson.Parse(p.ToJsonString()).V2!).Errors;

    [Fact]
    public void BuiltIn_Valid_FiveOutboundSubLines()
    {
        var p = Inventory();
        Errors(p).Should().BeEmpty();
        Fills(p).Select(f => (string?)f!["dim"]).Should().Equal("shipment-lot.lot", "transfer-lot.lot", "misc-lot.lot", "issue-lot.lot", "adjust-lot.lot");
    }

    [Theory]
    [InlineData("noDims", "每項都要有 dim、qty、need 與至少一個 dims")]
    [InlineData("blankNeed", "每項都要有 dim、qty、need 與至少一個 dims")]
    [InlineData("whenNumber", "when: 每個條件要有 field 與 eq（布林或選項）")]
    public void BadShape_Rejected(string change, string expected)
    {
        var p = Inventory();
        var f = Fills(p)[0]!.AsObject();
        switch (change)
        {
            case "noDims": f["dims"] = new JsonArray(); break;
            case "blankNeed": f["need"] = ""; break;
            case "whenNumber": f["when"]![0]!["eq"] = 1; break;
        }
        var errors = Errors(p);
        errors.Should().Contain(e => e.Contains(expected));
    }

    /// <summary>最終審查 A-C1：自動分配引用的欄位（子表的維度與數量、需要量、前面維度、成立條件）都算被分錄引用，停用與刪除要擋。</summary>
    [Fact]
    public void FieldGuard_FillFields_AreReferenced()
    {
        var d = new DynamicModules.Domain.Entities.Dynamic.LedgerDefinition
        {
            Balance = new DynamicModules.Domain.Entities.Dynamic.LedgerBalance(1, [2, 3], [])
            {
                Suggest = new DynamicModules.Domain.Entities.Dynamic.LedgerSuggest([new DynamicModules.Domain.Entities.Dynamic.LedgerSuggestKey(3, 4, false)])
                {
                    Fill = [new DynamicModules.Domain.Entities.Dynamic.LedgerFill(10, 11, 12, [13, 14],
                        [new DynamicModules.Domain.Entities.Dynamic.LedgerFillWhen(15, System.Text.Json.JsonSerializer.SerializeToElement(true))])]
                }
            }
        };
        DynamicModules.Application.Dynamic.AllocationService.AllocationFieldGuard.FieldsOf(d).Select(x => x.FieldId)
            .Should().Contain([10, 11, 12, 13, 14, 15]);
    }
}

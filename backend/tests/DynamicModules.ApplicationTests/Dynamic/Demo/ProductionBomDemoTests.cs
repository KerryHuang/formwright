using DynamicModules.Application.Dynamic.StructureService;
using FluentAssertions;

namespace DynamicModules.ApplicationTests.Dynamic.Demo;

/// <summary>
/// 物料表的 Demo（s4p 設計 §16，修正第一輪）：桌面板 P1 以 7 展開得到 T-P17 的數量（實木板材 3.85、塗料 1.4）；
/// 木作餐桌 V2 展開標出失敗標記——抽屜只有草稿（沒有生效版本）、桌框沒有物料表。只讀，不改共用 fixture 的資料。
/// </summary>
[Collection(DemoGeneratedCollection.Name)]
public class ProductionBomDemoTests(DemoGeneratedFixture fx)
{
    private const string Bom = "prod-bom";

    private async Task<long> BomId(string version)
    {
        var key = await fx.Key(Bom, "版本");
        return (await fx.Records(Bom)).Single(r => DemoGeneratedFixture.Text(r, key) == version).Id;
    }

    private async Task<ExplodeResponse> Explode(string version, decimal qty)
    {
        var r = await fx.As("admin", new ExplodeStructureRequest("bom", await BomId(version), qty, null));
        r.IsSuccess.Should().BeTrue(r.Message);
        return (ExplodeResponse)r.Data!;
    }

    [Fact]
    public async Task Demo_TopBoard_ExplodesToTP17Quantities()
    {
        fx.Generated();
        var rows = (await Explode("P1", 7)).Rows;
        rows.Select(r => (r.ComponentTitle, r.Qty)).Should().Contain([("實木板材", 3.85m), ("塗料", 1.4m)]);
    }

    [Fact]
    public async Task Demo_TableV2_ShowsNoActiveAndNoStructureMarkers()
    {
        fx.Generated();
        var rows = (await Explode("V2", 10)).Rows;
        rows.Single(r => r.ComponentTitle == "桌面板").Status.Should().Be("ok");
        rows.Single(r => r.ComponentTitle == "抽屜").Status.Should().Be("noActive", "只有草稿 D1");
        rows.Single(r => r.ComponentTitle == "桌框").Status.Should().Be("none", "自製但沒有物料表");
        rows.Where(r => r.Level == 2).Select(r => r.ComponentTitle).Should().Contain(["實木板材", "塗料"]);
    }
}

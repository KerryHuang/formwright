using System.Net;
using FluentAssertions;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using R = DynamicModules.WebAPITests.Dynamic.SalesRig;

namespace DynamicModules.WebAPITests.Dynamic;

public abstract partial class PlanReorderTests
{
    /// <summary>立即檢查、建議量、不重複、自製品、同時執行、可用性。</summary>
    [Trait("Category", "Postgres")]
    public sealed class Basics : PlanReorderTests
    {
        /// <summary>T-P25、T-P26：建議量與單位、請購內容、來源與建立者；再跑一次與轉成採購後都不重複建議。</summary>
        [Fact]
        public async Task TP25_TP26_SuggestsOnce_AndDraftsRequisition()
        {
            await OpenAsync();
            var supplier = await Inv.SupplierAsync("大同五金");
            var other = await Inv.SupplierAsync("清涼飲料");
            var (pallet, box) = (await UnitAsync("PLT9", "棧板"), await UnitAsync("BOX9", "箱"));
            var screw = await ItemAsync("螺絲包", 200, 500, supplier: supplier, opening: 150);
            var water = await ItemAsync("氣泡水", 2000, 1440, supplier: other, purchaseUnit: pallet, opening: 100, units: (pallet, 1440));
            var carton = await ItemAsync("包裝紙箱", 50, null, purchaseUnit: box, opening: 20, units: (box, 24));
            await ItemAsync("庫存充足", 10, opening: 10);
            await ItemAsync("沒設最低量", null);

            var run = await RunAsync(App.AsUser(Buyer));

            run.Rows.Keys.Should().BeEquivalentTo([screw, water, carton], "只列可用量低於最低量的");
            run.Rows[screw].Should().BeEquivalentTo(new { Min = 200m, Available = 150m, OpenPo = 0m, OpenPr = 0m, Total = 150m, Qty = 500m, Unit = Piece, UnitQty = 500m, Outcome = "已建議", Notes = "" });
            run.Rows[water].Should().BeEquivalentTo(new { Available = 100m, Qty = 2880m, Unit = pallet, UnitQty = 2m, Outcome = "已建議" });
            run.Rows[carton].Should().BeEquivalentTo(new { Available = 20m, Qty = 30m, Unit = box, UnitQty = 2m, Outcome = "已建議" });
            (run.Header["檢查項數"].GetInt32(), run.Header["低於最低量項數"].GetInt32(), run.Header["建議項數"].GetInt32(), run.Header["產生請購張數"].GetInt32()).Should().Be((4, 3, 3, 1));
            OptionLabel(run.Header["狀態"]).Should().Be("成功");
            OptionLabel(run.Header["觸發方式"]).Should().Be("手動");

            var pr = (await ListAsync(Pr)).Should().ContainSingle().Subject;
            pr.GetProperty("createdUserId").GetString().Should().Be(Buyer);
            var lines = await LinesOfAsync(R.Id(pr), PrLine);
            lines.Select(l => (l["品項"].GetInt64(), l["單位"].GetInt64(), l["數量"].GetDecimal())).Should().BeEquivalentTo([(screw, Piece, 500m), (water, pallet, 2m), (carton, box, 2m)]);
            lines.Single(l => l["品項"].GetInt64() == screw)["供應商"].GetInt64().Should().Be(supplier);
            lines.Single(l => l["品項"].GetInt64() == carton).Should().NotContainKey("供應商");
            run.Header["請購單號"].GetString().Should().Be(run.Rows[screw].Pr).And.StartWith("PR-");

            // T-P26：請購草稿算進供給
            var again = await RunAsync(App.AsUser(Buyer));
            again.Rows.Values.Select(r => r.Outcome).Should().OnlyContain(o => o == "不需補").And.HaveCount(3);
            again.Rows[water].OpenPr.Should().Be(2880m);
            again.Header["建議項數"].GetInt32().Should().Be(0);
            (await ListAsync(Pr)).Should().ContainSingle();

            // 補上供應商、送出、轉成採購單（兩家供應商兩張）：未進貨的採購單算進供給
            var id = R.Id(pr);
            var l2 = await KeysAsync(PrLine);
            var current = await Rig.GetAsync(id);
            var row = current.GetProperty("details").GetProperty(PrLine).EnumerateArray().Single(x => x.GetProperty("values").GetProperty(l2["品項"]).GetInt64() == carton);
            await OkAsync(await System.Net.Http.Json.HttpClientJsonExtensions.PutAsJsonAsync(Admin, $"{Base}/records/{id}", new
            {
                values = new { }, rowVersion = current.GetProperty("rowVersion").GetString(),
                details = new Dictionary<string, object[]> { [PrLine] = [new { id = R.Id(row), rowVersion = row.GetProperty("rowVersion").GetString(), values = new Dictionary<string, object> { [l2["供應商"]] = supplier } }] }
            }));
            await MovePrAsync(id, "已送出");
            (await ToPoAsync(id, [.. lines.Select(l => (l["id"].GetInt64(), l["數量"].GetDecimal()))])).Should().HaveCount(2);
            var third = await RunAsync(App.AsUser(Buyer));
            third.Rows[water].Should().BeEquivalentTo(new { OpenPo = 2880m, OpenPr = 0m, Outcome = "不需補" });
            third.Rows.Values.Should().OnlyContain(r => r.Outcome == "不需補");
            (await ListAsync(Pr)).Should().ContainSingle();
        }

        /// <summary>T-P25 後段：缺庫存讀取權的人 403 並指名模組，沒有紀錄、沒有請購。</summary>
        [Fact]
        public async Task TP25_WithoutInventoryRead_Forbidden_NamesModules()
        {
            await OpenAsync();
            await ItemAsync("螺絲包", 200, 500);
            var text = await RejectedAsync(await PostRunAsync(App.AsUser(OnlyPurchase)), HttpStatusCode.Forbidden, "PlanForbidden");
            text.Should().Contain("庫存異動").And.Contain("預留帳").And.NotContain("螺絲包");
            await NothingHappenedAsync();
        }

        /// <summary>T-P27：自製品列出但不建議；供應方式沒填照建議；在途已足是「不需補」。</summary>
        [Fact]
        public async Task TP27_SelfMade_NotSuggested()
        {
            await OpenAsync();
            var top = await ItemAsync("桌面板", 10, supply: "自製");
            var unset = await ItemAsync("供應方式未填", 10, supply: null);
            var plenty = await ItemAsync("自製充足", 10, supply: "自製", opening: 20);
            var coming = await ItemAsync("自製在途已足", 10, supply: "自製");
            await PrAsync(coming, 10);

            var run = await RunAsync();
            run.Rows[top].Should().BeEquivalentTo(new { Outcome = "自製品，這版不產生建議", Qty = (decimal?)null, Pr = (string?)null });
            run.Rows[unset].Should().BeEquivalentTo(new { Outcome = "已建議", Qty = 10m });
            run.Rows[coming].Should().BeEquivalentTo(new { Outcome = "不需補", OpenPr = 10m });
            run.Rows.Should().NotContainKey(plenty);
            var prs = await ListAsync(Pr);
            prs.Should().HaveCount(2);
            (await LinesOfAsync(prs.Max(R.Id), PrLine)).Select(l => l["品項"].GetInt64()).Should().Equal(unset);
        }

        /// <summary>T-P31：兩個請求同時執行，都成功、各一筆紀錄，只有一張請購。</summary>
        [Fact]
        public async Task TP31_TwoRunsAtOnce_OneRequisition()
        {
            await OpenAsync();
            await ItemAsync("螺絲包", 200, 500);
            var results = await Task.WhenAll(PostRunAsync(App.AsUser(Buyer)), PostRunAsync(App.AsUser(Manager)));
            var runs = new List<Result>();
            foreach (var r in results) runs.Add(await ReadRunAsync(R.Id(await R.OkAsync(r))));
            runs.Select(r => r.Header["建議項數"].GetInt32()).Order().Should().Equal(0, 1);
            (await ListAsync(Run)).Should().HaveCount(2);
            (await ListAsync(Pr)).Should().ContainSingle();
        }
    }
}

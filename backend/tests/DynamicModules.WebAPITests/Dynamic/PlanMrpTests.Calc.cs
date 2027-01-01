using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DynamicModules.TestSupport;
using FluentAssertions;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using R = DynamicModules.WebAPITests.Dynamic.SalesRig;

namespace DynamicModules.WebAPITests.Dynamic;

public abstract partial class PlanMrpTests
{
    /// <summary>逐層淨需求、需求日、來源、進位與沒有建議的原因。</summary>
    [Trait("Category", "Postgres")]
    public sealed class Calc : PlanMrpTests
    {
        private sealed record World(long Table, long Top, long Leg, long Screw, long Board, long Paint, long Barrel, long Supplier, long Order);

        /// <summary>§10.3 的例子：訂單 10 張餐桌確認後自動開工令 10 張（草稿）。</summary>
        private async Task<World> ExampleAsync()
        {
            await OpenMrpAsync();
            await EventActiveAsync("prod-order-to-workorder", true);
            var (liter, barrel, sheet) = (await UnitAsync("L9", "公升", 3), await UnitAsync("BRL9", "桶"), await UnitAsync("SHT9", "片"));
            var supplier = await Inv.SupplierAsync("宏昌木業");
            var table = await MakeAsync("餐桌", 2);
            var top = await ItemAsync("桌面板", null, supply: "自製", stockUnit: sheet, opening: 3);
            var leg = await BuyAsync("桌腳", 12, supplier);
            var screw = await BuyAsync("螺絲包", 50);
            var board = await ItemAsync("實木板材", null, stockUnit: sheet, opening: 1);
            var paint = await ItemAsync("塗料", null, stockUnit: liter, purchaseUnit: barrel, units: (barrel, 18));
            await BomAsync(table, 1, "V1", "2026-01-01", (top, 2, 0));
            await BomAsync(table, 1, "V2", "2026-06-01", (top, 1, 0), (leg, 4, 0), (screw, 1, 0));
            await BomAsync(top, 2, (board, 1, 10), (paint, 0.4m, 0));
            await ConfirmedPoAsync(supplier, leg, 8);
            var order = await OrderAsync((table, 10, "2027-01-15"));
            (await WoOfAsync(table))!["工令數量"].GetDecimal().Should().Be(10m, "訂單確認已自動開工令");
            return new World(table, top, leg, screw, board, paint, barrel, supplier, order);
        }

        /// <summary>T-P32：兩層展開的例子；由權限剛好夠的生管執行（T-P36 第 4 步的自建群組）。</summary>
        [Fact]
        public async Task TP32_TwoLevels_MatchesTheDesignExample()   // T-P32、T-P36 第 4 步
        {
            var w = await ExampleAsync();
            await MrpGroupAsync();

            var run = await MrpAsync(App.AsUser(Planner));

            run.Rows.Keys.Should().BeEquivalentTo([w.Table, w.Top, w.Leg, w.Screw, w.Board, w.Paint]);
            run.Rows[w.Table].Should().BeEquivalentTo(new { Level = 0, Method = "自製", Demand = 10m, OnHand = 2m, OpenWo = 10m, Total = 12m, Net = 0m, Qty = (decimal?)null, Outcome = NotNeeded, Notes = "" });
            run.Rows[w.Top].Should().BeEquivalentTo(new { Level = 1, Demand = 10m, OnHand = 3m, Net = 7m, Qty = 7m, UnitQty = 7m, Date = "2027-01-15", Outcome = Suggested });
            run.Rows[w.Leg].Should().BeEquivalentTo(new { Level = 1, Method = "外購", Demand = 40m, OnHand = 12m, OpenPo = 8m, Total = 20m, Net = 20m, Qty = 20m, Outcome = Suggested });
            run.Rows[w.Screw].Should().BeEquivalentTo(new { Demand = 10m, OnHand = 50m, Net = 0m, Outcome = NotNeeded });
            run.Rows[w.Board].Should().BeEquivalentTo(new { Level = 2, Demand = 3.85m, OnHand = 1m, Net = 2.85m, Qty = 3m, Outcome = Suggested });
            run.Rows[w.Paint].Should().BeEquivalentTo(new { Level = 2, Demand = 1.4m, OnHand = 0m, Net = 1.4m, Unit = w.Barrel, UnitQty = 1m, Outcome = Suggested });
            (run.Int("品項數"), run.Int("建議項數"), run.Int("建議工令數"), run.Int("建議請購列數"), run.Int("產生單據張數"), run.Int("回收張數")).Should().Be((6, 4, 1, 3, 2, 0));

            var wo = (await WoOfAsync(w.Top))!;
            wo["工令數量"].GetDecimal().Should().Be(7m);
            wo["交期"].GetString().Should().StartWith("2027-01-15");
            wo["為訂單（參考）"].GetInt64().Should().Be(w.Order, "只有一張訂單需要");
            wo.Should().ContainKey("物料表").And.NotContainKey("預計開工");
            (await LinesOfAsync(wo["id"].GetInt64(), WoMaterial)).Select(l => (l["品項"].GetInt64(), l["應領量"].GetDecimal())).Should().BeEquivalentTo([(w.Board, 4m), (w.Paint, 1.4m)]);

            var pr = (await AllAsync(Pr)).Should().ContainSingle().Subject;
            pr.Should().NotContainKey("需求日", "表頭留白，免得沒有交期的列帶到別人的日期");
            var lines = await LinesOfAsync(pr["id"].GetInt64(), PrLine);
            lines.Select(l => (l["品項"].GetInt64(), l["數量"].GetDecimal())).Should().BeEquivalentTo([(w.Leg, 20m), (w.Board, 3m), (w.Paint, 1m)]);
            lines.Should().OnlyContain(l => l["需求日"].GetString()!.StartsWith("2027-01-15"));
            lines.Single(l => l["品項"].GetInt64() == w.Leg)["供應商"].GetInt64().Should().Be(w.Supplier);
            run.Rows[w.Top].Doc.Should().Be(wo["工令號"].GetString());
            run.Rows[w.Leg].Doc.Should().Be(pr["請購單號"].GetString());

            // T-P34 第 1、2 步：工令改成 10 片後重跑，請購重建、工令保留並算進供給
            await SetAsync(Wo, wo["id"].GetInt64(), ("工令數量", 10));
            var (key, message) = await ConfirmKeyAsync();
            message.Should().Contain("1 張").And.Contain(pr["請購單號"].GetString()).And.NotContain(wo["工令號"].GetString());
            var again = await MrpAsync(acknowledge: key);
            again.Int("回收張數").Should().Be(1);
            again.Rows[w.Top].Should().BeEquivalentTo(new { OpenWo = 10m, Outcome = NotNeeded });
            again.Rows[w.Board].Should().BeEquivalentTo(new { Demand = 6m, Net = 5m, Qty = 5m }, "工令已展開的用料用進位後的應領量");
            again.Rows[w.Paint].UnitQty.Should().Be(1m);
            again.Rows[w.Leg].Qty.Should().Be(20m);
        }

        /// <summary>T-P33：現有量不扣預留、不算不計入可用量的倉與過期批號；執行者沒有預留帳的讀取權也照常執行。</summary>
        [Fact]
        public async Task TP33_OnHand_IgnoresReservationsBadWarehouseAndExpiredLots()   // T-P33
        {
            await OpenMrpAsync();
            await MrpGroupAsync();
            var (leg, lot) = (await BuyAsync("桌腳", 12), await BuyAsync("膠合劑"));
            var bad = await CreateAsync(Inv.Key("warehouse"), await ByLabelAsync("inv-warehouse", ("倉庫代號", "WH-X"), ("名稱", "不良品倉"), ("使用中", true), ("計入可用量", false)));
            await Inv.OpeningAsync(bad, leg, 10);
            await SetAsync(ApiTestKit.ItemModule, lot, ("批號控管", true), ("效期控管", true));
            var supplier = await Inv.SupplierAsync("大同五金");
            await LotAsync(supplier, Warehouse, lot, "OLD", new DateOnly(2027, 1, 4), 5);
            await LotAsync(supplier, Warehouse, lot, "OK", new DateOnly(2027, 1, 5), 2);
            await EventActiveAsync("inv-order-reserve", true);
            await OrderAsync((leg, 8, "2027-01-15"), (lot, 7, "2027-01-15"));
            await OrderAsync((leg, 12, "2027-01-20"));

            var run = await MrpAsync(App.AsUser(Planner));

            run.Rows[leg].Should().BeEquivalentTo(new { Demand = 20m, OnHand = 12m, Net = 8m }, "預留不在供給再扣一次");
            run.Rows[lot].Should().BeEquivalentTo(new { Demand = 7m, OnHand = 2m, Net = 5m }, "過期的批號不算；效期當天還算");
        }

        /// <summary>T-P62 (a)(f)：先進位再展開；外購品有物料表也不展開。</summary>
        [Fact]
        public async Task TP62_RoundsBeforeExploding_PurchasedDoesNotExplode()   // T-P62 (a)(f)
        {
            await OpenMrpAsync();
            var (a, b, c, k, l) = (await MakeAsync("甲"), await MakeAsync("乙"), await BuyAsync("丙"), await BuyAsync("K"), await BuyAsync("L"));
            await BomAsync(a, 10, (b, 11, 0));
            await BomAsync(b, 1, (c, 10, 0));
            await BomAsync(k, 1, (l, 1, 0));
            await OrderAsync((a, 1, "2027-01-15"), (k, 3, "2027-01-15"));

            var run = await MrpAsync();

            run.Rows[b].Should().BeEquivalentTo(new { Demand = 1.1m, Net = 1.1m, Qty = 2m });
            run.Rows[c].Should().BeEquivalentTo(new { Demand = 20m, Qty = 20m }, "用進位後的 2 個展開");
            run.Rows.Should().ContainKey(k).And.NotContainKey(l);
        }

        /// <summary>T-P62 (b)(c)(d)(e)(g)：算不出數量或沒展開時，下層照算得出的建議並標「上層資料不完整」；沒有需求的不列。</summary>
        [Fact]
        public async Task TP62_IncompleteMarkTravelsDown()   // T-P62 (b)(c)(d)(e)(g)
        {
            await OpenMrpAsync();
            var dead = await UnitAsync("DEAD9", "停用單位");
            var (a, b, c) = (await MakeAsync("A"), await MakeAsync("B", 10), await BuyAsync("C"));
            await BomAsync(a, 1, (b, 1, 0)); await BomAsync(b, 1, (c, 1, 0));
            var (d, e) = (await MakeAsync("D"), await BuyAsync("E"));
            await BomAsync(d, 1, (e, 1, 0));
            var (f, g) = (await ItemAsync("F", null, supply: "自製", stockUnit: dead), await BuyAsync("G"));
            await BomAsync(f, 1, (g, 4, 0));
            var (h, i, j, m) = (await MakeAsync("H"), await BuyAsync("I"), await BuyAsync("J"), await BuyAsync("M"));
            await BomAsync(h, 1, (i, 1, 0), (m, 1, 0)); await BomAsync(i, 1, (j, 1, 0));
            var supplier = await Inv.SupplierAsync("大同五金");
            foreach (var item in new[] { d, m }) await ClearAsync(await FirstLineAsync(await ConfirmedPoAsync(supplier, item, 5), PoLine), PoLine, "換算率", "未進庫存單位量", "庫存單位數量");
            foreach (var item in new[] { a, h }) await ClearAsync(await FirstLineAsync(await OrderAsync((item, 5, "2027-01-15")), R.OrderLine), R.OrderLine, "換算率", "未出庫存單位量", "庫存單位數量");
            await OrderAsync((b, 5, "2027-01-15"), (f, 10, "2027-01-15"));
            await SetAsync("master-unit", dead, ("啟用", false));

            var run = await MrpAsync();

            run.Rows[a].Should().BeEquivalentTo(new { Outcome = Incomplete, Qty = (decimal?)null, Net = (decimal?)null });
            run.Rows[b].Should().BeEquivalentTo(new { Outcome = NotNeeded, Notes = UpstreamNote });
            run.Rows[c].Should().BeEquivalentTo(new { Demand = 0m, Outcome = NotNeeded, Notes = UpstreamNote });
            run.Rows.Should().NotContainKeys(d, e);
            run.Rows[f].Outcome.Should().Be("單位已停用未建議");
            run.Rows[g].Should().BeEquivalentTo(new { Demand = 0m, Outcome = NotNeeded, Notes = UpstreamNote });
            foreach (var x in new[] { i, j }) run.Rows[x].Should().BeEquivalentTo(new { Demand = 0m, Outcome = NotNeeded, Notes = UpstreamNote });
            run.Rows[m].Should().BeEquivalentTo(new { Demand = 0m, Outcome = Incomplete, Notes = UpstreamNote });
            (await ListAsync(Pr)).Should().BeEmpty();
            (await ListAsync(Wo)).Should().BeEmpty();
        }

        /// <summary>T-P35：沒有建議的原因；上層供應方式未設定時下層照建議並提示（U-45）。</summary>
        [Fact]
        public async Task TP35_ReasonsWithoutSuggestion()   // T-P35
        {
            await OpenMrpAsync();
            var jia = await ItemAsync("甲", null, supply: null);
            var (yi, bing) = (await MakeAsync("乙"), await BuyAsync("丙"));
            var (ding, wu) = (await ItemAsync("丁", null, supply: null), await BuyAsync("戊", 10));
            var (ji, geng) = (await BuyAsync("己", 20), await BuyAsync("庚"));
            await BomAsync(ding, 1, (wu, 1, 0));
            var other = await MakeAsync("別的產品");
            await BomAsync(other, 1, (wu, 1, 0));
            await WorkorderAsync(other, 40, due: "2027-01-15");
            await OrderAsync((jia, 1, "2027-01-15"), (yi, 1, "2027-01-15"), (bing, 1, "2027-01-15"), (ji, 5, "2027-01-15"));
            var order = await OrderAsync((ding, 1, "2027-01-15"));
            foreach (var item in new[] { bing, ji }) await SetAsync(ApiTestKit.ItemModule, item, ("啟用", false));

            var run = await MrpAsync();
            run.Rows[jia].Should().BeEquivalentTo(new { Outcome = "供應方式未設定", Qty = (decimal?)null, Net = 1m });
            run.Rows[yi].Should().BeEquivalentTo(new { Outcome = Suggested, Notes = NoBomNote });
            run.Rows[bing].Outcome.Should().Be("品項已停用，未建議");
            run.Rows[ji].Outcome.Should().Be(NotNeeded);
            run.Rows.Should().NotContainKey(geng);
            run.Rows[ding].Outcome.Should().Be("供應方式未設定");
            run.Rows[wu].Should().BeEquivalentTo(new { Demand = 40m, Qty = 30m, Outcome = Suggested, Notes = UpstreamNote });
            (await WoOfAsync(yi))!.Should().NotContainKey("物料表");

            await ClearAsync(await FirstLineAsync(order, R.OrderLine), R.OrderLine, "換算率", "未出庫存單位量", "庫存單位數量");
            var again = await ConfirmedMrpAsync();
            again.Rows[ding].Outcome.Should().Be(Incomplete);
            again.Rows[wu].Should().BeEquivalentTo(new { Qty = 30m, Notes = UpstreamNote });
            again.Rows[yi].Outcome.Should().Be(Suggested);
        }

        /// <summary>T-P63：生效物料表含停用的元件時工令照建、用料照帶，元件自己列原因。</summary>
        [Fact]
        public async Task TP63_InactiveComponent_DoesNotFailTheRun()   // T-P63
        {
            await OpenMrpAsync();
            var unit = await UnitAsync("OLD9", "舊單位");
            var (product, ok, dead) = (await MakeAsync("書架"), await BuyAsync("層板"), await ItemAsync("舊式角鐵", null, stockUnit: unit));
            await BomAsync(product, 1, (ok, 1, 0), (dead, 1, 0));
            await OrderAsync((product, 10, "2027-01-15"));
            await SetAsync(ApiTestKit.ItemModule, dead, ("啟用", false));
            await SetAsync("master-unit", unit, ("啟用", false));

            var run = await MrpAsync();
            run.Rows[dead].Should().BeEquivalentTo(new { Net = 10m, Outcome = "品項已停用，未建議" });
            var wo = (await WoOfAsync(product))!;
            wo["工令數量"].GetDecimal().Should().Be(10m);
            (await LinesOfAsync(wo["id"].GetInt64(), WoMaterial)).Select(l => l["品項"].GetInt64()).Should().BeEquivalentTo([ok, dead]);
            (await RequisitionedAsync()).Select(l => l.Item).Should().Equal(ok);
            await DeleteRecordAsync(await WorkorderAsync(product, 1));
        }

        /// <summary>T-P63：停用的元件有一張採購明細換算率空白時，工令照建，元件標算不出。</summary>
        [Fact]
        public async Task TP63_InactiveComponent_WithUnknownSupply()   // T-P63
        {
            await OpenMrpAsync();
            var (product, dead) = (await MakeAsync("書架"), await BuyAsync("舊式角鐵"));
            await BomAsync(product, 1, (dead, 1, 0));
            await OrderAsync((product, 10, "2027-01-15"));
            await ClearAsync(await FirstLineAsync(await ConfirmedPoAsync(await Inv.SupplierAsync("大同五金"), dead, 5), PoLine), PoLine, "換算率", "未進庫存單位量", "庫存單位數量");
            await SetAsync(ApiTestKit.ItemModule, dead, ("啟用", false));

            var run = await MrpAsync();
            run.Rows[dead].Should().BeEquivalentTo(new { Demand = 10m, Net = (decimal?)null, Outcome = Incomplete });
            (await WoOfAsync(product))!["工令數量"].GetDecimal().Should().Be(10m);
            (await ListAsync(Pr)).Should().BeEmpty();
        }

        /// <summary>鐵則 3、4：沒有開任何內建應用程式，和生產、採購無關的套件照樣能用淨需求、展開與回收（自己的帳與配方、沒有單位）。</summary>
        [Fact]
        public async Task TP40_UnrelatedPackage_NetWithoutBuiltinApps()
        {
            await RefillPackage.OpenAsync(Admin, RefillPackage.WithNet);
            async Task<long> ThingAsync(string name, bool own, decimal stock)
            {
                var id = await CreateAsync(RefillPackage.Thing, await ByLabelAsync(RefillPackage.Thing, ("名稱", name), ("自配", own)));
                if (stock != 0) await CreateAsync(RefillPackage.Move, await ByLabelAsync(RefillPackage.Move, ("耗材", id), ("數量", stock)));
                return id;
            }
            var (buffer, salt, water) = (await ThingAsync("緩衝液", true, 2), await ThingAsync("鹽", false, 1), await ThingAsync("純水", false, 100));
            await CreateAsync(RefillPackage.Recipe, await ByLabelAsync(RefillPackage.Recipe, ("耗材", buffer), ("配製量", 2), ("生效日", "2026-01-01"), ("配方狀態", await Rig.OptionAsync(RefillPackage.Recipe, "配方狀態", "生效"))), new()
            {
                [RefillPackage.RecipeLine] = [new { values = await ByLabelAsync(RefillPackage.RecipeLine, ("成分", salt), ("用量", 1)) }, new { values = await ByLabelAsync(RefillPackage.RecipeLine, ("成分", water), ("用量", 4)) }]
            });
            await CreateAsync(RefillPackage.Need, await ByLabelAsync(RefillPackage.Need, ("耗材", buffer), ("數量", 10), ("使用日", "2027-01-20"), ("進度", await Rig.OptionAsync(RefillPackage.Need, "進度", "未用"))));

            await CreateAsync(RefillPackage.Run, []);
            var batch = (await ListAsync(RefillPackage.Batch)).Should().ContainSingle().Subject;
            var ask = R.Id((await ListAsync(RefillPackage.Ask)).Should().ContainSingle().Subject);
            var line = (await LinesOfAsync(ask, RefillPackage.AskLine)).Should().ContainSingle().Subject;
            (line["耗材"].GetInt64(), line["數量"].GetDecimal()).Should().Be((salt, 3m), "缺 8、每 2 配 1：需要 4，已有 1");

            // 重跑要確認；確認後沒人動過的都換成新的一批
            var res = await Admin.PostAsJsonAsync($"{Base}/modules/{RefillPackage.Run}/records", new { values = new { } });
            res.StatusCode.Should().Be(HttpStatusCode.Conflict);
            var key = JsonDocument.Parse(await res.Content.ReadAsStringAsync()).RootElement.GetProperty("params").GetProperty("warnings").GetString()!;
            using var again = new HttpRequestMessage(HttpMethod.Post, $"{Base}/modules/{RefillPackage.Run}/records") { Content = JsonContent.Create(new { values = new { } }) };
            again.Headers.Add("X-Acknowledge", key);
            await R.OkAsync(await Admin.SendAsync(again));
            R.Id((await ListAsync(RefillPackage.Batch)).Should().ContainSingle().Subject).Should().NotBe(R.Id(batch));
            R.Id((await ListAsync(RefillPackage.Ask)).Should().ContainSingle().Subject).Should().NotBe(ask);
        }

        /// <summary>T-P53：需求日取有效需求中最早、有填的那天；沒填的留白並說明，不標逾期。</summary>
        [Fact]
        public async Task TP53_NeedDate_FallbackBlankAndOverdue()   // T-P53
        {
            await OpenMrpAsync();
            App.Clock.Fixed = new DateTime(2027, 1, 12, 10, 0, 0);
            var ids = new Dictionary<string, long>();
            foreach (var n in new[] { "A", "B", "C", "D", "F", "G" }) ids[n] = await BuyAsync(n);
            (ids["E"], ids["H"]) = (await MakeAsync("E"), await BuyAsync("H", 100));
            await BomAsync(ids["E"], 1, (ids["F"], 1, 0));
            var (pb, pc) = (await MakeAsync("上層B", 50), await MakeAsync("上層C", 50));
            await BomAsync(pb, 1, (ids["B"], 1, 0));
            await BomAsync(pc, 1, (ids["C"], 1, 0));
            await WorkorderAsync(pb, 3, "2027-01-10", "2027-01-15");
            await WorkorderAsync(pc, 3, null, "2027-01-15");
            await OrderAsync((ids["A"], 1, "2027-01-20"), (ids["A"], 1, null), (ids["D"], 1, null), (ids["E"], 1, null), (ids["G"], 1, "2027-01-25"), (ids["G"], 1, "2027-01-18"), (ids["H"], 1, null));

            var run = await MrpAsync();

            (string? Date, string Notes) Of(string n) => (run.Rows[ids[n]].Date, run.Rows[ids[n]].Notes);
            Of("A").Should().Be(("2027-01-20", ""));
            Of("B").Should().Be(("2027-01-10", OverdueNote));
            Of("C").Should().Be(("2027-01-15", ""));
            foreach (var n in new[] { "D", "E", "F" }) Of(n).Should().Be((null, NoDateNote), n);
            Of("G").Should().Be(("2027-01-18", ""));
            run.Rows[ids["H"]].Should().BeEquivalentTo(new { Outcome = NotNeeded, Notes = "" });
            (await WoOfAsync(ids["E"]))!.Should().NotContainKey("交期");
            var pr = (await AllAsync(Pr)).Single();
            pr.Should().NotContainKey("需求日");
            var lines = (await LinesOfAsync(pr["id"].GetInt64(), PrLine)).ToDictionary(l => l["品項"].GetInt64());
            foreach (var n in new[] { "D", "F" }) lines[ids[n]].Should().NotContainKey("需求日", n);
            lines[ids["G"]]["需求日"].GetString().Should().StartWith("2027-01-18");
        }

        /// <summary>T-P54：工令未完工量超產時是 0、報工後扣掉；已預留的工令報工照樣更新。</summary>
        [Fact]
        public async Task TP54_OpenOutput_NeverNegative()   // T-P54
        {
            await OpenMrpAsync();
            var (a, b, part) = (await MakeAsync("A"), await MakeAsync("B", 4), await BuyAsync("零件", 100));
            await BomAsync(b, 1, (part, 1, 0));
            var (woA, woB) = (await WorkorderAsync(a, 10), await WorkorderAsync(b, 10));
            // 出廠的報工上限會擋超產；這裡直接寫已完工量，驗公式口徑
            foreach (var (wo, done) in new[] { (woA, 12m), (woB, 6m) })
            {
                await MoveWoAsync(wo, "已發放");
                await CompletedAsync(wo, done);
            }
            await OrderAsync((a, 5, "2027-01-15"), (b, 8, "2027-01-15"));

            var run = await MrpAsync();
            run.Rows[a].Should().BeEquivalentTo(new { OpenWo = 0m, Net = 5m, Qty = 5m }, "超產不倒扣供給");
            run.Rows[b].Should().BeEquivalentTo(new { OnHand = 4m, OpenWo = 4m, Net = 0m, Outcome = NotNeeded });
        }

        /// <summary>改已完工量與依公式算出的未完工量（值與索引一起寫）。</summary>
        private async Task CompletedAsync(long wo, decimal done)
        {
            var keys = await KeysAsync(Wo);
            var open = Math.Max(0, 10 - done);
            Tamper(wo, v => { v[keys["已完工量"]] = done; v[keys["未完工量"]] = open; }, i =>
            {
                if (i.FieldId == FieldId(keys["未完工量"])) (i.ScaledValue, i.NumberValue) = ((long)(open * 1000), (double)open);
                return true;
            });
        }

        /// <summary>T-P55：計畫把同一元件合計後才進位，工令各自進位；重跑時補上差額。</summary>
        [Fact]
        public async Task TP55_RoundingDifferenceAcrossWorkorders()   // T-P55
        {
            await OpenMrpAsync();
            var bracket = await BuyAsync("支架");
            var products = new List<long>();
            foreach (var n in new[] { "甲", "乙", "丙" })
            {
                var p = await MakeAsync(n);
                await BomAsync(p, 10, (bracket, 11, 0));
                products.Add(p);
            }
            await OrderAsync([.. products.Select(p => (p, 1m, (string?)"2027-01-15"))]);

            var run = await MrpAsync();
            run.Rows[bracket].Should().BeEquivalentTo(new { Demand = 3.3m, Qty = 4m });
            foreach (var p in products)
            {
                var wo = (await WoOfAsync(p))!["id"].GetInt64();
                (await LinesOfAsync(wo, WoMaterial)).Single()["應領量"].GetDecimal().Should().Be(2m);
                await SetAsync(Wo, wo, ("交期", "2027-01-14"));
            }
            var again = await ConfirmedMrpAsync();
            again.Int("回收張數").Should().Be(1);
            again.Rows[bracket].Should().BeEquivalentTo(new { Demand = 6m, OpenPr = 0m, Qty = 6m });
        }

        /// <summary>T-P38：只有一張訂單需要時才填「為訂單」；來源不只一張、有沒掛訂單的需求時留白；已出完、領完的不參與。</summary>
        [Fact]
        public async Task TP38_ForOrder_OnlyWhenSingleOrigin()   // T-P38
        {
            await OpenMrpAsync();
            var (top, mid, low, raw) = (await MakeAsync("成品"), await MakeAsync("半成品"), await MakeAsync("底層"), await BuyAsync("原料"));
            await BomAsync(top, 1, (mid, 1, 0));
            await BomAsync(mid, 1, (low, 1, 0));
            await BomAsync(low, 1, (raw, 1, 0));
            async Task<long?> ForAsync(long item) => (await WoOfAsync(item))!.TryGetValue("為訂單（參考）", out var v) ? v.GetInt64() : null;

            // 1、4：三層都掛同一張
            var a = await OrderAsync((top, 2, "2027-01-20"));
            await MrpAsync();
            foreach (var item in new[] { top, mid, low }) (await ForAsync(item)).Should().Be(a);

            // 2、8：第二張訂單直接要半成品 → 半成品與底層留白、交期取最早，成品照填
            var b = await OrderAsync((mid, 1, "2027-01-15"));
            await ConfirmedMrpAsync();
            (await ForAsync(top)).Should().Be(a);
            foreach (var item in new[] { mid, low }) (await ForAsync(item)).Should().BeNull();
            (await WoOfAsync(low))!["交期"].GetString().Should().StartWith("2027-01-15");

            // 3：回到一張訂單，手開沒有訂單的工令也用到半成品
            await DeleteRecordAsync(b);
            var manual = await WorkorderAsync(top, 1, due: "2027-01-20");
            await ConfirmedMrpAsync();
            (await ForAsync(mid)).Should().BeNull();

            // 7：手開工令掛上「為訂單」後，需求都來自同一張
            await SetAsync(Wo, manual, ("為訂單（參考）", a));
            await ConfirmedMrpAsync();
            (await ForAsync(mid)).Should().Be(a);
        }

        /// <summary>T-P56：超過一次請求的寫入上限整次不留；回收的刪除不佔額度；存下的物料表版本和計算不同整次 409、原本的草稿都還在。</summary>
        [Fact]
        public async Task TP56_WriteLimit_AndStructureVersionCheck()   // T-P56
        {
            await OpenMrpAsync();
            var part = await BuyAsync("零件", 1000);
            var process = await CreateAsync("prod-process", await ByLabelAsync("prod-process", ("代碼", "OP-1"), ("名稱", "組裝"), ("標準工時", 1), ("啟用", true)));
            var products = new List<long>();
            for (var i = 0; i < 8; i++)
            {
                var p = await MakeAsync($"產品{i}");
                await BomAsync(p, 1, "V0", "2025-01-01", (part, 3, 0));
                // 有製程也有用料：每張工令同步兩次，8 張共用掉 16 筆
                await BomAsync(p, 1, "V1", "2026-01-01", process, (part, 1, 0), (part, 2, 0));
                products.Add(p);
            }
            await OrderAsync([.. products.Select(p => (p, 1m, (string?)"2027-01-15"))]);

            await PolicyAsync("event.maxWritesPerRequest", "10");
            (await RejectedAsync(await PostMrpAsync(), HttpStatusCode.Conflict, "PlanTooManyWrites")).Should().Contain("8 張單據").And.Contain("10");
            (await ListAsync(Wo)).Should().BeEmpty();
            (await ListAsync(Mrp)).Should().BeEmpty();

            await PolicyAsync("event.maxWritesPerRequest", "500");
            (await MrpAsync()).Int("建議工令數").Should().Be(8);
            // 逐步調低到剛好夠建一次，重跑（刪 8 張再建 8 張）仍要成功
            await PolicyAsync("event.maxWritesPerRequest", "16");
            (await ConfirmedMrpAsync()).Int("回收張數").Should().Be(8);

            var before = (await ListAsync(Wo)).Select(R.Id).ToList();
            await BomDefaultRemovedAsync();
            var (key, _) = await ConfirmKeyAsync();
            var text = await RejectedAsync(await PostMrpAsync(acknowledge: key), HttpStatusCode.Conflict, "PlanOutputRejected");
            text.Should().Contain("版本");
            (await ListAsync(Wo)).Select(R.Id).Should().BeEquivalentTo(before);
            (await ListAsync(Mrp)).Should().HaveCount(2);
        }

        /// <summary>客戶把工令物料表的預設鏈改掉（這裡是拿掉），存下的版本就和計算用的不同。</summary>
        private async Task BomDefaultRemovedAsync()
        {
            var id = FieldId((await KeysAsync(Wo))["物料表"]);
            Rig.Db(db =>
            {
                var field = db.Set<DynamicModules.Domain.Entities.Dynamic.Field>().Single(f => f.Id == id);
                field.Config = field.Config with { DefaultChain = null };
                return db.SaveForTests();
            });
        }
    }

    /// <summary>自建群組（§10.4 第 2 條路）：來源全部唯讀、金額隱藏，加請購單新增。生管01 本來就在生管組。</summary>
    private protected async Task<long> MrpGroupAsync()
    {
        var group = await GroupAsync("MRP 執行", Planner);
        await GrantAsync(R.Order, group, ["read"], hidden: ["含稅總計"]);
        await GrantAsync(Po, group, ["read"]);
        await GrantAsync(PoLine, group, [], hidden: ["單價", "金額"]);
        await GrantAsync(Pr, group, ["read", "add"]);
        await GrantAsync("inv-move", group, ["read"]);
        // 請購明細帶主要供應商：要讀得到往來對象，以及採購貢獻到品項的那個欄位
        await GrantAsync("master-partner", group, ["read"]);
        await GrantAsync(ApiTestKit.ItemModule, group, ["read"], visible: ["主要供應商"]);
        return group;
    }
}

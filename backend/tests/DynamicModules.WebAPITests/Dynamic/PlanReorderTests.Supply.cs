using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.TestSupport;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using R = DynamicModules.WebAPITests.Dynamic.SalesRig;

namespace DynamicModules.WebAPITests.Dynamic;

public abstract partial class PlanReorderTests
{
    // ---- 供給用的單據與直接改資料 ----

    private protected async Task<long> FirstLineAsync(long id, string line) => (await LinesOfAsync(id, line))[0]["id"].GetInt64();

    /// <summary>採購單轉進貨並過帳，回傳進貨單。</summary>
    private protected async Task<long> ReceiveAsync(long po, decimal qty, long? warehouse = null)
    {
        var receipt = await R.OkAsync(await Admin.PostAsJsonAsync(R.ConvertUrl(po, "inv-po-to-receipt"), new
        {
            values = new Dictionary<string, object> { [(await Inv.F("receipt"))["入庫倉"]] = warehouse ?? Warehouse },
            lines = new[] { new { sourceLineId = await FirstLineAsync(po, PoLine), quantity = qty } }
        }));
        await Inv.TransitionOk(Admin, await Inv.GetAsync(R.Id(receipt)), "receipt", "已過帳");
        return R.Id(receipt);
    }

    /// <summary>把庫存領掉（盤點調整為負）。</summary>
    private protected async Task ConsumeAsync(long item, decimal qty) =>
        await Inv.TransitionOk(Admin, await Inv.AdjustDraftAsync(Warehouse, item, -qty), "adjust", "已過帳");

    /// <summary>改採購單狀態；取消時備註必填。</summary>
    private protected async Task MovePoAsync(long po, string status, string? reason = null) =>
        await OkAsync(await Admin.PutAsJsonAsync($"{Base}/records/{po}", new
        {
            values = status == "已取消"
                ? await ByLabelAsync(Po, ("狀態", await Rig.OptionAsync(Po, "狀態", status)), ("備註", "供應商停產"))
                : await ByLabelAsync(Po, ("狀態", await Rig.OptionAsync(Po, "狀態", status))),
            rowVersion = (await Rig.GetAsync(po)).GetProperty("rowVersion").GetString(), amendReason = reason,
        }));

    /// <summary>測試直接改資料：記錄的 JSON（null 是拿掉）與索引（index 為 null 時不動索引，回傳 false 的列刪掉）。</summary>
    private protected void Tamper(long record, Action<JsonObject>? json = null, Func<RecordIndex, bool>? index = null) => Db(db =>
    {
        if (json is not null)
        {
            var r = db.Set<DynamicModules.Domain.Entities.Dynamic.Record>().Single(x => x.Id == record);
            var values = JsonNode.Parse(r.ValuesJson)!.AsObject();
            json(values);
            r.ValuesJson = values.ToJsonString();
        }
        if (index is not null)
            foreach (var i in db.Set<RecordIndex>().Where(x => x.RecordId == record).ToList())
                if (!index(i)) db.Remove(i);
        db.SaveForTests();
        return 0;
    });

    private protected static long FieldId(string key) => long.Parse(key[2..]);

    /// <summary>清空某列的欄位（值與索引一起清，像沒算出來）。</summary>
    private protected async Task ClearAsync(long line, string module, params string[] labels)
    {
        var keys = (await KeysAsync(module)).Where(k => labels.Contains(k.Key)).Select(k => k.Value).ToList();
        keys.Should().HaveCount(labels.Length);
        var ids = keys.Select(FieldId).ToHashSet();
        Tamper(line, v => keys.ForEach(k => v.Remove(k)), i => !ids.Contains(i.FieldId));
    }

    /// <summary>供給口徑、單位與單據狀態的邊界。</summary>
    [Trait("Category", "Postgres")]
    public sealed class Supply : PlanReorderTests
    {
        private const string Suggested = "已建議", NotNeeded = "不需補", Incomplete = "有單據算不出庫存數量，未建議", NoUnit = "單位已停用未建議";
        private const string UnitOff = "預設採購單位已停用，改用庫存單位", UnitScale = "換算後不合庫存單位的小數位，改用庫存單位";

        /// <summary>T-P49 A～E、K、L：進貨、超收、退貨、結案、不計入的倉、人工基準量、變更中。</summary>
        [Fact]
        public async Task TP49_OpenOrders_CountOnlyWhatIsStillComing()
        {
            await OpenAsync();
            var supplier = await Inv.SupplierAsync("大同五金");
            var (a, b, c, d) = (await ItemAsync("A", 100), await ItemAsync("B", 100), await ItemAsync("C", 100), await ItemAsync("D", 100));
            var (e, k, l) = (await ItemAsync("E", 100), await ItemAsync("K", 100), await ItemAsync("L", 100));

            await ReceiveAsync(await ConfirmedPoAsync(supplier, a, 100), 40);
            await ConsumeAsync(a, 40);

            var line = await KeysAsync(PoLine);
            var over = await Inv.PoDraftAsync(supplier, b, 100);
            var row = over.GetProperty("details").GetProperty(PoLine)[0];
            await OkAsync(await Admin.PutAsJsonAsync($"{Base}/records/{R.Id(over)}", new
            {
                values = new { }, rowVersion = over.GetProperty("rowVersion").GetString(),
                details = new Dictionary<string, object[]> { [PoLine] = [new { id = R.Id(row), rowVersion = row.GetProperty("rowVersion").GetString(), values = new Dictionary<string, object> { [line["超收容許 %"]] = 10 } }] }
            }));
            await Inv.ConfirmPoAsync(Admin, await Inv.GetAsync(R.Id(over)), App.AsUser(Manager), Manager);
            await ReceiveAsync(R.Id(over), 110);
            await ConsumeAsync(b, 110);

            async Task<long> ReturnedAsync(long item)
            {
                var po = await ConfirmedPoAsync(supplier, item, 100);
                var receipt = await ReceiveAsync(po, 100);
                await ConsumeAsync(item, 70);
                var back = await R.OkAsync(await Admin.PostAsJsonAsync(R.ConvertUrl(receipt, "inv-receipt-to-preturn"),
                    new { lines = new[] { new { sourceLineId = await FirstLineAsync(receipt, Inv.Key("receipt-line")), quantity = 30 } } }));
                await Inv.TransitionOk(Admin, await Inv.GetAsync(R.Id(back)), "preturn", "已過帳");
                return po;
            }
            await ReturnedAsync(c);
            await MovePoAsync(await ReturnedAsync(d), "已結案");

            var aside = await Inv.WarehouseAsync("WH-X", "待驗倉");
            await OkAsync(await Rig.PutAsync(Admin, aside, new() { [(await Inv.F("warehouse"))["計入可用量"]] = false }));
            await ReceiveAsync(await ConfirmedPoAsync(supplier, e, 100), 100, aside);

            // K：沒有進貨單，已進貨量是人工記的（庫存對採購的整合運作時由進貨單算，先停用再補記）
            await OkAsync(await Admin.PutAsJsonAsync($"{Base}/apps/inventory/integrations/fromPurchase", new { enabled = false }));
            var manual = await Rig.GetAsync(await ConfirmedPoAsync(supplier, k, 100));
            row = manual.GetProperty("details").GetProperty(PoLine)[0];
            await OkAsync(await Admin.PutAsJsonAsync($"{Base}/records/{R.Id(manual)}", new
            {
                values = new { }, rowVersion = manual.GetProperty("rowVersion").GetString(),
                details = new Dictionary<string, object[]> { [PoLine] = [new { id = R.Id(row), rowVersion = row.GetProperty("rowVersion").GetString(), values = new Dictionary<string, object> { [line["已進貨量"]] = 40 } }] }
            }));
            await OkAsync(await Admin.PutAsJsonAsync($"{Base}/apps/inventory/integrations/fromPurchase", new { enabled = true }));
            await MovePoAsync(await ConfirmedPoAsync(supplier, l, 100), "變更中", "供應商改交期");

            var run = await RunAsync();
            run.Rows[a].Should().BeEquivalentTo(new { Available = 0m, OpenPo = 60m, Qty = 40m, Outcome = Suggested });
            run.Rows[b].Should().BeEquivalentTo(new { Available = 0m, OpenPo = 0m, Qty = 100m, Outcome = Suggested }, "超收不會變成負的未進貨量");
            run.Rows[c].Should().BeEquivalentTo(new { Available = 0m, OpenPo = 30m, Qty = 70m, Outcome = Suggested }, "退貨要補回未進貨量");
            run.Rows[d].Should().BeEquivalentTo(new { Available = 0m, OpenPo = 0m, Qty = 100m, Outcome = Suggested }, "結案的採購單不會再進貨");
            run.Rows[e].Should().BeEquivalentTo(new { Available = 0m, OpenPo = 0m, Qty = 100m, Outcome = Suggested }, "不計入可用量的倉不算");
            run.Rows[k].Should().BeEquivalentTo(new { Available = 0m, OpenPo = 60m, Qty = 40m, Outcome = Suggested }, "人工基準量也算已進貨");
            run.Rows[l].Should().BeEquivalentTo(new { Available = 0m, OpenPo = 100m, Outcome = NotNeeded, Qty = (decimal?)null }, "變更中的單仍算在途");
        }

        /// <summary>T-P49 F～J、N、O 與補貨量 0：換算不出來的單據、停用的單位與供應商、小數位。</summary>
        [Fact]
        public async Task TP49_UnitsAndIncompleteDocuments()
        {
            await OpenAsync();
            var supplier = await Inv.SupplierAsync("大同五金");
            var gone = await Inv.SupplierAsync("歇業商行");
            var (pallet, box, dead, dead2) = (await UnitAsync("PLT9", "棧板"), await UnitAsync("BOX9", "箱", decimals: 1), await UnitAsync("OLD1", "舊單位"), await UnitAsync("OLD2", "舊箱"));
            var f = await ItemAsync("F", 100);
            var g = await ItemAsync("G", 100, purchaseUnit: dead2, units: (dead2, 10));
            var h = await ItemAsync("H", 100, supplier: gone);
            var i = await ItemAsync("I", 1, purchaseUnit: box, units: (box, 24));
            var j = await ItemAsync("J", 100, stockUnit: dead, purchaseUnit: dead2, units: (dead2, 10));
            var n = await ItemAsync("N", 2000, 1440, purchaseUnit: pallet, opening: 100, units: (pallet, 1440));
            var o = await ItemAsync("O", 100, opening: 100);
            var zero = await ItemAsync("補貨量零", 100, 50);
            foreach (var bad in new[] { 0, -5 })
                (await Rig.PutAsync(Admin, zero, await ByLabelAsync(ItemModule, ("補貨量", bad)))).StatusCode.Should().Be(HttpStatusCode.BadRequest, $"補貨量不收 {bad}");
            var lot = (await KeysAsync(ItemModule))["補貨量"];
            Tamper(zero, v => v[lot] = 0);
            foreach (var item in new[] { f, o })
                await ClearAsync(await FirstLineAsync(await ConfirmedPoAsync(supplier, item, 100), PoLine), PoLine, "換算率", "未進庫存單位量", "庫存單位數量");
            foreach (var unit in new[] { pallet, dead, dead2 }) await SetAsync("master-unit", unit, ("啟用", false));
            await SetAsync("master-partner", gone, ("啟用", false));

            var run = await RunAsync();
            run.Rows[f].Should().BeEquivalentTo(new { Available = 0m, OpenPo = (decimal?)null, Total = (decimal?)null, Qty = (decimal?)null, Outcome = Incomplete });
            run.Rows[g].Should().BeEquivalentTo(new { Qty = 100m, Unit = Piece, UnitQty = 100m, Outcome = Suggested, Notes = UnitOff });
            run.Rows[h].Should().BeEquivalentTo(new { Qty = 100m, Outcome = Suggested });
            run.Rows[i].Should().BeEquivalentTo(new { Qty = 1m, Unit = Piece, UnitQty = 1m, Outcome = Suggested, Notes = UnitScale });
            run.Rows[j].Should().BeEquivalentTo(new { Qty = (decimal?)null, Outcome = NoUnit, Pr = (string?)null });
            run.Rows[n].Should().BeEquivalentTo(new { Available = 100m, Qty = 2880m, Unit = Piece, UnitQty = 2880m, Outcome = Suggested, Notes = UnitOff });
            run.Rows[o].Should().BeEquivalentTo(new { Min = 100m, Available = 100m, OpenPo = (decimal?)null, Outcome = Incomplete }, "沒有低於最低量也要列，否則看不到原因");
            run.Rows[zero].Should().BeEquivalentTo(new { Qty = 100m, Outcome = Suggested }, "補貨量 0 照空白處理");
            (run.Header["低於最低量項數"].GetInt32(), run.Header["建議項數"].GetInt32()).Should().Be((7, 5), "O 有列出但不算低於最低量");

            var lines = await LinesOfAsync(R.Id((await ListAsync(Pr)).Should().ContainSingle().Subject), PrLine);
            lines.Select(x => x["品項"].GetInt64()).Should().BeEquivalentTo([g, h, i, n, zero]);
            lines.Single(x => x["品項"].GetInt64() == h).Should().NotContainKey("供應商", "停用的供應商留空，由人補");
        }

        /// <summary>T-P49 M：不計入的倉、過期批號與不指定倉的預留都要扣。</summary>
        [Fact]
        public async Task TP49_M_Available_ExcludesExpiredAsideAndReserved()
        {
            await OpenAsync();
            await Rig.OpenAsync("sales");
            var item = await ItemAsync("凝膠墊", 100);
            await SetAsync(ItemModule, item, ("批號控管", true), ("效期控管", true));
            var supplier = await Inv.SupplierAsync("森和材料");
            var aside = await Inv.WarehouseAsync("WH-X", "待驗倉");
            await OkAsync(await Rig.PutAsync(Admin, aside, new() { [(await Inv.F("warehouse"))["計入可用量"]] = false }));
            async Task LotAsync(long warehouse, string no, int days, decimal qty)
            {
                var (h, l, s) = (await Inv.F("receipt"), await Inv.F("receipt-line"), await Inv.F("receipt-lot"));
                var receipt = await R.OkAsync(await Admin.PostAsJsonAsync($"{Base}/modules/{Inv.Key("receipt")}/records", new
                {
                    values = new Dictionary<string, object> { [h["供應商"]] = supplier, [h["入庫倉"]] = warehouse },
                    details = new Dictionary<string, object[]>
                    {
                        [Inv.Key("receipt-line")] = [new
                        {
                            values = new Dictionary<string, object> { [l["品項"]] = item, [l["數量"]] = qty },
                            details = new Dictionary<string, object[]> { [Inv.Key("receipt-lot")] = [new { values = new Dictionary<string, object>
                                { [s["批號"]] = no, [s["效期"]] = DateTime.Today.AddDays(days).ToString("yyyy-MM-dd"), [s["數量（庫存單位）"]] = qty } }] }
                        }]
                    }
                }));
                await Inv.TransitionOk(Admin, receipt, "receipt", "已過帳");
            }
            await LotAsync(Warehouse, "L-OLD", -2, 20);
            await LotAsync(Warehouse, "L-NEW", 90, 80);
            await LotAsync(aside, "L-X", 90, 50);
            var (o, ol) = (await KeysAsync(R.Order), await KeysAsync(R.OrderLine));
            var order = R.Id(await R.OkAsync(await Admin.PostAsJsonAsync($"{Base}/modules/{R.Order}/records", new
            {
                values = new Dictionary<string, object> { [o["客戶"]] = await PartnerAsync(Admin, "晨曦機械") },
                details = new Dictionary<string, object[]> { [R.OrderLine] = [new { values = new Dictionary<string, object> { [ol["品項"]] = item, [ol["數量"]] = 30, [ol["單價"]] = 10 } }] }
            })));
            await Rig.MoveAsync(order, R.Order, "狀態", "已確認");

            (await RunAsync()).Rows[item].Should().BeEquivalentTo(new { Available = 50m, Total = 50m, Qty = 50m, Outcome = Suggested }, "100 − 過期 20 − 預留 30");
        }

        /// <summary>T-P52 1～4：請購轉採購、取消、結案之後，供給各算在哪一張單。</summary>
        [Fact]
        public async Task TP52_RequisitionToOrder_KeepsSupplyInOnePlace()
        {
            await OpenAsync();
            var supplier = await Inv.SupplierAsync("大同五金");
            var item = await ItemAsync("螺絲包", 100);
            var pr = await PrAsync(item, 100, supplier);
            await MovePrAsync(pr, "已送出");
            var line = await FirstLineAsync(pr, PrLine);

            var po = (await ToPoAsync(pr, (line, 40))).Should().ContainSingle().Subject;
            await Inv.ConfirmPoAsync(Admin, await Inv.GetAsync(po), App.AsUser(Manager), Manager);
            (await RunAsync()).Rows[item].Should().BeEquivalentTo(new { OpenPr = 60m, OpenPo = 40m, Outcome = NotNeeded });

            await MovePoAsync(po, "已取消");
            (await RunAsync()).Rows[item].Should().BeEquivalentTo(new { OpenPr = 100m, OpenPo = 0m, Outcome = NotNeeded });

            po = (await ToPoAsync(pr, (line, 40))).Single();
            await Inv.ConfirmPoAsync(Admin, await Inv.GetAsync(po), App.AsUser(Manager), Manager);
            await ReceiveAsync(po, 10);
            await MovePoAsync(po, "已結案");
            (await RunAsync()).Rows[item].Should().BeEquivalentTo(new { Available = 10m, OpenPr = 60m, OpenPo = 0m, Total = 70m, Qty = 30m, Outcome = Suggested });

            var other = await ItemAsync("墊圈包", 100);
            var whole = await PrAsync(other, 100, supplier);
            await MovePrAsync(whole, "已送出");
            po = (await ToPoAsync(whole, (await FirstLineAsync(whole, PrLine), 100))).Single();
            var status = (await KeysAsync(Pr))["狀態"];
            async Task<string> StatusAsync() => (await Rig.GetAsync(whole)).GetProperty("values").GetProperty(status).GetString()!;
            (await StatusAsync()).Should().Be(await Rig.OptionAsync(Pr, "狀態", "已轉採購"));
            await MovePoAsync(po, "已取消");
            (await StatusAsync()).Should().Be(await Rig.OptionAsync(Pr, "狀態", "已送出"));
            (await RunAsync()).Rows[other].Should().BeEquivalentTo(new { OpenPr = 100m, OpenPo = 0m, Outcome = NotNeeded });
        }

        /// <summary>T-P59 第 1 步：先看供給夠不夠、再看建不建議、最後才看單位。</summary>
        [Fact]
        public async Task TP59_1_ResultOrder()
        {
            await OpenAsync();
            var supplier = await Inv.SupplierAsync("大同五金");
            var unit = await UnitAsync("OLD1", "舊單位");
            var make = await ItemAsync("甲", 100, supply: "自製", stockUnit: unit);
            var enough = await ItemAsync("乙", 100, stockUnit: unit);
            var buy = await ItemAsync("丙", 100, stockUnit: unit);
            await ConfirmedPoAsync(supplier, enough, 100);
            await SetAsync("master-unit", unit, ("啟用", false));

            var run = await RunAsync();
            run.Rows.ToDictionary(r => r.Key, r => r.Value.Outcome).Should().BeEquivalentTo(new Dictionary<long, string>
                { [make] = "自製品，這版不產生建議", [enough] = NotNeeded, [buy] = NoUnit });
            (await ListAsync(Pr)).Should().BeEmpty();
        }
    }
}

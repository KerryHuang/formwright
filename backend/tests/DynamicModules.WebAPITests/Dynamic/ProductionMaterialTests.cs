using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using R = DynamicModules.WebAPITests.Dynamic.SalesRig;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// s4p3 工令用料、依物料表領料、用料預留（設計 2026-12-05-s4p-production-purchase-planning-design.md §7、§12～§16；
/// 驗收 T-P20～T-P24、T-P43～T-P48、T-P57、T-P58，其餘子項在 ProductionMaterialTests.Cases.cs）。程式碼裡沒有工令或領料專用邏輯：用料展開、已領量、轉換、預留、檢查全是套件宣告。
/// 預留與已領量走佔用帳與履約加總，整個類別進 PostgreSQL 雙跑集。
/// 同一個測試類別只能串行，案例多又重，拆成四個巢狀類別讓 CI 能平行、能分到不同份（單一類別時 PostgreSQL 那份跑超過 30 分）。
/// </summary>
[Trait("Category", "Postgres")]
public abstract partial class ProductionMaterialTests : IDisposable
{
    private const string Mat = "prod-wo-material", Bom = "prod-bom", BomLine = "prod-bom-line", Conversion = "inv-wo-to-issue";
    private const string Recalc = "prod-wo-materials-recalc", ReserveNow = "inv-wo-reserve-now";

    private readonly TestApp _app = Mcp.McpTestKit.NewApp();
    private readonly R _rig;
    private InventoryRig? _inv;
    private long _warehouse;

    public ProductionMaterialTests() => _rig = new R(_app);

    public void Dispose() => _app.Dispose();

    private HttpClient Admin => _rig.Admin;
    private InventoryRig Inv => _inv!;

    // ---- 準備 ----

    private sealed record World(long Table, long Top, long Leg, long Screw, long Glue, long Bom);

    /// <summary>開生產（與庫存）；餐桌物料表 V1：桌面板 1、桌腳 4、螺絲包 1，生效。庫存開著時建主倉，桌腳期初 <paramref name="legStock"/>。</summary>
    private async Task<World> SetupAsync(bool inventory = true, decimal legStock = 0, bool sales = false)
    {
        if (sales) await _rig.OpenAsync("sales");
        await _rig.OpenAsync("production");
        if (inventory)
        {
            _inv = await InventoryRig.OpenAsync(Admin, assignMembers: false, purchase: false);
            _warehouse = await Inv.WarehouseAsync("WH-A", "主倉");
        }
        var table = await ItemAsync(Admin, "餐桌", supply: "自製");
        var top = await ItemAsync(Admin, "桌面板");
        var leg = await ItemAsync(Admin, "桌腳");
        var screw = await ItemAsync(Admin, "螺絲包");
        var glue = await ItemAsync(Admin, "膠水");
        var bom = await BomAsync(table, 1, (top, 1, 0), (leg, 4, 0), (screw, 1, 0));
        if (inventory && legStock > 0) await Inv.OpeningAsync(_warehouse, leg, legStock);
        return new World(table, top, leg, screw, glue, bom);
    }

    private async Task<long> CreateAsync(string module, Dictionary<string, object?> values, Dictionary<string, object[]>? details = null) =>
        R.Id(await R.OkAsync(await Admin.PostAsJsonAsync($"{Base}/modules/{module}/records", new { values, details })));

    /// <summary>生效的物料表；lines 是（元件、用量、損耗 %）。</summary>
    private async Task<long> BomAsync(long item, decimal baseQty, params (long Item, decimal Qty, decimal? Scrap)[] lines)
    {
        var b = await _rig.KeysAsync(Bom);
        var l = await _rig.KeysAsync(BomLine);
        var id = await CreateAsync(Bom, new() { [b["產出品項"]] = item, [b["版本"]] = "V1", [b["生效日"]] = "2026-01-01", [b["產出量"]] = baseQty },
            new() { [BomLine] = lines.Select(x => (object)new { values = new Dictionary<string, object?> { [l["元件品項"]] = x.Item, [l["用量"]] = x.Qty, [l["損耗率 %"]] = x.Scrap } }).ToArray() });
        await OkAsync(await _rig.PutAsync(Admin, id, new() { [b["狀態"]] = await _rig.OptionAsync(Bom, "狀態", "生效") }));
        return id;
    }

    private async Task<long> WorkorderAsync(long item, decimal qty)
    {
        var w = await _rig.KeysAsync(R.Workorder);
        return await CreateAsync(R.Workorder, new() { [w["品項"]] = item, [w["品名"]] = "餐桌", [w["工令數量"]] = qty, [w["預計開工"]] = "2026-12-05", [w["完工工序序號"]] = 1 });
    }

    /// <summary>照工令狀態機走一步；庫存開著時帶入庫倉。</summary>
    private async Task<HttpResponseMessage> MoveAsync(long wo, string label, HttpClient? c = null) =>
        await _rig.PutAsync(c ?? Admin, wo, await MoveValuesAsync(label));

    private async Task<Dictionary<string, object?>> MoveValuesAsync(string label)
    {
        var w = await _rig.KeysAsync(R.Workorder);
        var values = new Dictionary<string, object?> { [w["狀態"]] = await _rig.OptionAsync(R.Workorder, "狀態", label) };
        if (_inv is not null) values[w["入庫倉"]] = _warehouse;
        if (label == "完工") values[w["短交結案"]] = true;
        if (label == "暫停") values[w["暫停原因"]] = await _rig.OptionAsync(R.Workorder, "暫停原因", "缺料");
        return values;
    }

    private async Task ReleaseAsync(long wo) => await OkAsync(await MoveAsync(wo, "已發放"));

    private static async Task<string> OkAsync(HttpResponseMessage res, HttpStatusCode expected = HttpStatusCode.OK)
    {
        var body = R.Text(await res.Content.ReadAsStringAsync());
        res.StatusCode.Should().Be(expected, body);
        return body;
    }

    /// <summary>用料列（依品項）：值依 zh-TW 標籤取。</summary>
    private sealed record Line(long Id, long Item, Dictionary<string, decimal?> N, string? RowVersion);

    private async Task<List<Line>> MaterialsAsync(long wo)
    {
        var m = await _rig.KeysAsync(Mat);
        var record = await _rig.GetAsync(wo);
        if (!record.GetProperty("details").TryGetProperty(Mat, out var rows)) return [];
        return rows.EnumerateArray().Select(r =>
        {
            var v = r.GetProperty("values");
            decimal? Num(string label) => m.TryGetValue(label, out var k) && v.TryGetProperty(k, out var x) && x.ValueKind == JsonValueKind.Number ? x.GetDecimal() : null;
            return new Line(r.GetProperty("id").GetInt64(), v.GetProperty(m["品項"]).GetInt64(),
                new[] { "應領量", "已領量", "未領量", "已預留", "缺量" }.ToDictionary(l => l, Num),
                r.TryGetProperty("rowVersion", out var rv) ? rv.GetString() : null);
        }).ToList();
    }

    private async Task<Line> MaterialAsync(long wo, long item) => (await MaterialsAsync(wo)).Single(l => l.Item == item);

    /// <summary>改工令的用料列（表頭不改）：rows 是（列 Id 或 null 新增、標籤 → 值、刪除）。</summary>
    private Task<HttpResponseMessage> EditMaterialsAsync(long wo, params (long? Id, Dictionary<string, object?> Values, bool Delete)[] rows) =>
        SaveAsync(wo, [], rows);

    /// <summary>同一次存檔改表頭（欄位鍵 → 值）與用料列。</summary>
    private async Task<HttpResponseMessage> SaveAsync(long wo, Dictionary<string, object?> header, params (long? Id, Dictionary<string, object?> Values, bool Delete)[] rows)
    {
        var m = await _rig.KeysAsync(Mat);
        var current = await _rig.GetAsync(wo);
        var versions = current.GetProperty("details").TryGetProperty(Mat, out var existing)
            ? existing.EnumerateArray().ToDictionary(r => r.GetProperty("id").GetInt64(), r => r.TryGetProperty("rowVersion", out var v) ? v.GetString() : null)
            : [];
        return await Admin.PutAsJsonAsync($"{Base}/records/{wo}", new
        {
            values = header, rowVersion = current.GetProperty("rowVersion").GetString(),
            details = new Dictionary<string, object[]>
            {
                [Mat] = rows.Select(r => (object)new
                {
                    id = r.Id, rowVersion = r.Id is { } id ? versions.GetValueOrDefault(id) : null,
                    values = r.Values.ToDictionary(x => m[x.Key], x => x.Value), _delete = r.Delete
                }).ToArray()
            }
        });
    }

    private Task<HttpResponseMessage> ActionAsync(long wo, string action, HttpClient? c = null) =>
        (c ?? Admin).PostAsync($"{Base}/records/{wo}/actions/{action}", null);

    /// <summary>工令轉領料單（一列）；不給倉庫時只送明細。</summary>
    private async Task<HttpResponseMessage> ConvertAsync(long wo, long line, decimal qty, bool warehouse = true)
    {
        var values = new Dictionary<string, object>();
        if (warehouse) values[(await Inv.F("issue"))["倉庫"]] = _warehouse;
        return await Admin.PostAsJsonAsync(R.ConvertUrl(wo, Conversion), new { values, lines = new[] { new { sourceLineId = line, quantity = qty } } });
    }

    private async Task<JsonElement> ConvertedAsync(long wo, long line, decimal qty) =>
        await R.OkAsync(await ConvertAsync(wo, line, qty));

    private async Task<decimal> RemainingAsync(long wo, long line)
    {
        var conv = (await JsonOf(await Admin.GetAsync($"{Base}/records/{wo}/conversions"))).EnumerateArray()
            .Single(c => c.GetProperty("key").GetString() == Conversion);
        return conv.GetProperty("lines").EnumerateArray().Single(l => l.GetProperty("lineId").GetInt64() == line).GetProperty("maxQuantity").GetDecimal();
    }

    /// <summary>領退料單的明細列（第一列）改數量。</summary>
    private async Task<HttpResponseMessage> SetIssueQtyAsync(JsonElement issue, decimal qty)
    {
        var l = await Inv.F("issue-line");
        var current = await Inv.GetAsync(InventoryRig.Id(issue));
        var row = current.GetProperty("details").GetProperty(Inv.Key("issue-line"))[0];
        return await Admin.PutAsJsonAsync($"{Base}/records/{InventoryRig.Id(issue)}", new
        {
            values = new Dictionary<string, object>(), rowVersion = current.GetProperty("rowVersion").GetString(),
            details = new Dictionary<string, object[]> { [Inv.Key("issue-line")] = [new { id = row.GetProperty("id").GetInt64(), rowVersion = row.GetProperty("rowVersion").GetString(), values = new Dictionary<string, object> { [l["數量"]] = qty } }] }
        });
    }

    private async Task<HttpResponseMessage> PostIssueAsync(JsonElement issue) =>
        await Inv.TransitionAsync(Admin, await Inv.GetAsync(InventoryRig.Id(issue)), "issue", "已過帳");

    /// <summary>手開領退料單：type 是「領料」或「退料」；line 的鍵是明細欄位的 zh-TW 標籤。</summary>
    private async Task<HttpResponseMessage> ManualIssueAsync(string type, long? wo, Dictionary<string, object?> line)
    {
        var h = await Inv.F("issue");
        var l = await Inv.F("issue-line");
        var values = new Dictionary<string, object?> { [h["類型"]] = await Inv.Opt("issue", "類型", type), [h["倉庫"]] = _warehouse };
        if (wo is { } w) values[h["工令"]] = w;
        return await Admin.PostAsJsonAsync($"{Base}/modules/{Inv.Key("issue")}/records", new
        {
            values, details = new Dictionary<string, object[]> { [Inv.Key("issue-line")] = [new { values = line.ToDictionary(kv => l[kv.Key], kv => kv.Value) }] }
        });
    }

    private async Task<JsonElement> ManualIssueOk(string type, long? wo, Dictionary<string, object?> line) =>
        await R.OkAsync(await ManualIssueAsync(type, wo, line));

    /// <summary>用料展開、轉領料與退料檢查。</summary>
    [Trait("Category", "Postgres")]
    public sealed class Materials : ProductionMaterialTests
    {
        // ---- T-P20 ----

        [Fact]
        public async Task TP20_MaterialsFromBom_QtyChangeResyncs_ManualRowKept()   // T-P20
        {
            var w = await SetupAsync(inventory: false);
            var wo = await WorkorderAsync(w.Table, 10);
            (await MaterialsAsync(wo)).Select(l => (l.Item, l.N["應領量"])).Should().BeEquivalentTo([(w.Top, 10m), (w.Leg, 40m), (w.Screw, 10m)]);

            await OkAsync(await EditMaterialsAsync(wo, (null, new() { ["品項"] = w.Glue, ["應領量"] = 3 }, false)));
            var k = await _rig.KeysAsync(R.Workorder);
            await OkAsync(await _rig.PutAsync(Admin, wo, new() { [k["工令數量"]] = 12 }));
            (await MaterialsAsync(wo)).Select(l => (l.Item, l.N["應領量"])).Should().BeEquivalentTo([(w.Top, 12m), (w.Leg, 48m), (w.Screw, 12m), (w.Glue, 3m)],
                "數量改變依物料表重算，手加的列保留");
        }

        // ---- T-P43 ----

        [Fact]
        public async Task TP43_RequiredQty_Scrap_RoundsUpToStockDecimals_BaseQty()   // T-P43 (a)(b)(c)(d)(e)
        {
            var w = await SetupAsync(inventory: false);
            var wood = await ItemAsync(Admin, "實木板材", unit: "kg");
            var (a, b, c) = (await ItemAsync(Admin, "椅子", supply: "自製"), await ItemAsync(Admin, "桌面", supply: "自製"), await ItemAsync(Admin, "螺絲組", supply: "自製"));
            await BomAsync(a, 1, (w.Leg, 4, 5));
            await BomAsync(b, 1, (wood, 0.5m, 10));
            await BomAsync(c, 3, (w.Screw, 1, 0));
            (await MaterialsAsync(await WorkorderAsync(a, 3))).Single().N["應領量"].Should().Be(13m, "(a) 12.6 依「個」不收小數進位");
            (await MaterialsAsync(await WorkorderAsync(b, 7))).Single().N["應領量"].Should().Be(3.85m, "(b) 公斤收三位小數");
            (await MaterialsAsync(await WorkorderAsync(c, 3000))).Single().N["應領量"].Should().Be(1000m, "(c) 先乘後除，不是 999.999");

            // (d) 損耗率必填
            var bk = await _rig.KeysAsync(Bom);
            var l = await _rig.KeysAsync(BomLine);
            var empty = await Admin.PostAsJsonAsync($"{Base}/modules/{Bom}/records", new
            {
                values = new Dictionary<string, object?> { [bk["產出品項"]] = a, [bk["版本"]] = "V9", [bk["生效日"]] = "2027-01-01", [bk["產出量"]] = 1 },
                details = new Dictionary<string, object[]> { [BomLine] = [new { values = new Dictionary<string, object?> { [l["元件品項"]] = w.Leg, [l["用量"]] = 1, [l["損耗率 %"]] = null } }] }
            });
            (await OkAsync(empty, HttpStatusCode.BadRequest)).Should().Contain(l["損耗率 %"]).And.Contain("此欄位必填");

            // (e) 草稿的同一列改選不同小數位的品項，庫存單位與小數位跟著換
            var draft = await CreateAsync(Bom, new() { [bk["產出品項"]] = a, [bk["版本"]] = "V8", [bk["生效日"]] = "2027-02-01", [bk["產出量"]] = 1 },
                new() { [BomLine] = [new { values = new Dictionary<string, object?> { [l["元件品項"]] = wood, [l["用量"]] = 1, [l["損耗率 %"]] = 0 } }] });
            async Task<(decimal? Decimals, long? Unit, long Id, string? Rv)> Row()
            {
                var row = (await _rig.GetAsync(draft)).GetProperty("details").GetProperty(BomLine)[0];
                var v = row.GetProperty("values");
                return (v.TryGetProperty(l["庫存單位小數位"], out var d) && d.ValueKind == JsonValueKind.Number ? d.GetDecimal() : null,
                    v.TryGetProperty(l["庫存單位"], out var u) && u.ValueKind == JsonValueKind.Number ? u.GetInt64() : null, row.GetProperty("id").GetInt64(),
                    row.TryGetProperty("rowVersion", out var rv) ? rv.GetString() : null);
            }
            var (kg, each) = (await UnitIdAsync(Admin, "KG"), await UnitIdAsync(Admin));
            var first = await Row();
            (first.Decimals, first.Unit).Should().Be((3m, kg));
            foreach (var (item, decimals, unit) in new[] { (w.Leg, 0m, each), (wood, 3m, kg) })
            {
                var current = await _rig.GetAsync(draft);
                await OkAsync(await Admin.PutAsJsonAsync($"{Base}/records/{draft}", new
                {
                    values = new Dictionary<string, object>(), rowVersion = current.GetProperty("rowVersion").GetString(),
                    details = new Dictionary<string, object[]> { [BomLine] = [new { id = (await Row()).Id, rowVersion = (await Row()).Rv, values = new Dictionary<string, object?> { [l["元件品項"]] = item, [l["單位"]] = null } }] }
                }));
                var now = await Row();
                (now.Decimals, now.Unit).Should().Be((decimals, unit), "庫存單位與小數位一起換");
            }
        }

        // ---- T-P24 ----

        [Fact]
        public async Task TP24_ProductionOnly_MaterialsRounded_NoReservation_IssuedManual()   // T-P24
        {
            var w = await SetupAsync(inventory: false);
            var wo = await WorkorderAsync(w.Table, 10);
            await ReleaseAsync(wo);
            var m = await _rig.KeysAsync(Mat);
            m.Should().NotContainKey("已預留").And.NotContainKey("缺量");
            var leg = await MaterialAsync(wo, w.Leg);
            leg.N["應領量"].Should().Be(40m);
            await OkAsync(await EditMaterialsAsync(wo, (leg.Id, new() { ["已領量"] = 10 }, false)));
            (await MaterialAsync(wo, w.Leg)).N.Should().Contain("已領量", 10m).And.Contain("未領量", 30m);
            (await JsonOf(await Admin.GetAsync($"{Base}/records/{wo}/conversions"))).EnumerateArray()
                .Should().NotContain(c => c.GetProperty("key").GetString() == Conversion, "沒開庫存就沒有工令轉領料單");
        }

        // ---- T-P21 ----

        [Fact]
        public async Task TP21_ConvertToIssue_IssuedQty_Return_Remaining()   // T-P21
        {
            var w = await SetupAsync(legStock: 100);
            var wo = await WorkorderAsync(w.Table, 12);
            await ReleaseAsync(wo);
            var leg = await MaterialAsync(wo, w.Leg);
            leg.N["應領量"].Should().Be(48m);

            (await OkAsync(await ConvertAsync(wo, leg.Id, 48, warehouse: false), HttpStatusCode.BadRequest))
                .Should().Contain((await Inv.F("issue"))["倉庫"], "領料倉必填、工令上沒有（U-24）");
            var issue = await ConvertedAsync(wo, leg.Id, 48);
            await OkAsync(await SetIssueQtyAsync(issue, 30));
            await OkAsync(await PostIssueAsync(issue));
            (await MaterialAsync(wo, w.Leg)).N["已領量"].Should().Be(30m);

            var ret = await ManualIssueOk("退料", wo, new() { ["品項"] = w.Leg, ["數量"] = 5, ["退回的用料"] = leg.Id });
            await OkAsync(await PostIssueAsync(ret));
            var after = await MaterialAsync(wo, w.Leg);
            after.N["已領量"].Should().Be(25m);
            after.N["未領量"].Should().Be(23m);
            (await RemainingAsync(wo, leg.Id)).Should().Be(23m);
        }

        /// <summary>T-P21 後段：只開生產時手記已領 10，再開庫存：領 30、退 5 後已領 35、未領 13、剩餘量 13。</summary>
        [Fact]
        public async Task TP21_ManualBaselineBeforeInventory_AddsToIssued()   // T-P21
        {
            var w = await SetupAsync(inventory: false);
            var wo = await WorkorderAsync(w.Table, 12);
            await ReleaseAsync(wo);
            var leg = await MaterialAsync(wo, w.Leg);
            await OkAsync(await EditMaterialsAsync(wo, (leg.Id, new() { ["已領量"] = 10 }, false)));

            _inv = await InventoryRig.OpenAsync(Admin, assignMembers: false, purchase: false);
            _warehouse = await Inv.WarehouseAsync("WH-A", "主倉");
            await Inv.OpeningAsync(_warehouse, w.Leg, 100);
            var k = await _rig.KeysAsync(R.Workorder);
            await OkAsync(await _rig.PutAsync(Admin, wo, new() { [k["入庫倉"]] = _warehouse }));
            var issue = await ConvertedAsync(wo, leg.Id, 30);
            await OkAsync(await PostIssueAsync(issue));
            var ret = await ManualIssueOk("退料", wo, new() { ["品項"] = w.Leg, ["數量"] = 5, ["退回的用料"] = leg.Id });
            await OkAsync(await PostIssueAsync(ret));
            var after = await MaterialAsync(wo, w.Leg);
            after.N["已領量"].Should().Be(35m);
            after.N["未領量"].Should().Be(13m);
            (await RemainingAsync(wo, leg.Id)).Should().Be(13m);
        }

        // ---- T-P44 ----

        [Fact]
        public async Task TP44_OverIssueAndLowerRequirement_NotBlocked_ConvertStillLimited()   // T-P44 (a)(c)(d)
        {
            var w = await SetupAsync(legStock: 100);
            var wo = await WorkorderAsync(w.Table, 12);
            await ReleaseAsync(wo);
            var leg = await MaterialAsync(wo, w.Leg);
            var issue = await ConvertedAsync(wo, leg.Id, 48);
            await OkAsync(await SetIssueQtyAsync(issue, 50));
            await OkAsync(await PostIssueAsync(issue));
            (await MaterialAsync(wo, w.Leg)).N.Should().Contain("已領量", 50m).And.Contain("未領量", 0m);

            (await ConvertAsync(wo, leg.Id, 1)).StatusCode.Should().Be(HttpStatusCode.BadRequest, "(c) 已轉滿再轉超過剩餘量");

            // (d) 工令數量改小、重算後應領量低於已領量也不擋
            var k = await _rig.KeysAsync(R.Workorder);
            await OkAsync(await _rig.PutAsync(Admin, wo, new() { [k["工令數量"]] = 5 }));
            await OkAsync(await ActionAsync(wo, Recalc));
            (await MaterialAsync(wo, w.Leg)).N.Should().Contain("應領量", 20m).And.Contain("已領量", 50m).And.Contain("未領量", 0m);

            // 領料單手動加一列沒有來源用料的料可存可過帳
            var extra = await ManualIssueOk("領料", wo, new() { ["品項"] = w.Leg, ["數量"] = 1 });
            await OkAsync(await PostIssueAsync(extra));
        }

        // ---- T-P45 ----

        [Fact]
        public async Task TP45_ReturnAndTypeChecks_Return400()   // T-P45 (a)(b)(c)(d)(g)(i)(j)
        {
            var w = await SetupAsync(legStock: 100);
            var wo = await WorkorderAsync(w.Table, 12);
            await ReleaseAsync(wo);
            var leg = await MaterialAsync(wo, w.Leg);
            await OkAsync(await PostIssueAsync(await ConvertedAsync(wo, leg.Id, 10)));

            // (a) 退料超過這一列的已領量
            var over = await ManualIssueOk("退料", wo, new() { ["品項"] = w.Leg, ["數量"] = 11, ["退回的用料"] = leg.Id });
            (await OkAsync(await PostIssueAsync(over), HttpStatusCode.BadRequest)).Should().Contain("退料超過這一列的已領量");
            // (b) 不選用料的退料可過帳，已領量不變
            await OkAsync(await PostIssueAsync(await ManualIssueOk("退料", wo, new() { ["品項"] = w.Leg, ["數量"] = 8 })));
            (await MaterialAsync(wo, w.Leg)).N["已領量"].Should().Be(10m);

            // (c) 轉出的領料單草稿改成退料
            var converted = await ConvertedAsync(wo, leg.Id, 5);
            var h = await Inv.F("issue");
            var changed = await _rig.PutAsync(Admin, InventoryRig.Id(converted), new() { [h["類型"]] = await Inv.Opt("issue", "類型", "退料") });
            (await OkAsync(changed, HttpStatusCode.BadRequest)).Should().Contain("退料單不能填「來源用料」");
            // (d) 領料單填退回的用料
            (await OkAsync(await ManualIssueAsync("領料", wo, new() { ["品項"] = w.Leg, ["數量"] = 1, ["退回的用料"] = leg.Id }), HttpStatusCode.BadRequest))
                .Should().Contain("領料單不能填「退回的用料」");
            // (g) 同一列兩個用料都填：不論類型，擋下的是「只能填一個」這條檢查
            foreach (var type in new[] { "領料", "退料" })
                (await OkAsync(await ManualIssueAsync(type, wo, new() { ["品項"] = w.Leg, ["數量"] = 1, ["來源用料"] = leg.Id, ["退回的用料"] = leg.Id }), HttpStatusCode.BadRequest))
                    .Should().Contain("來源用料和退回的用料只能填一個");
            // (i) 轉出的領料單清空工令
            var cleared = await _rig.PutAsync(Admin, InventoryRig.Id(converted), new() { [h["工令"]] = null });
            (await OkAsync(cleared, HttpStatusCode.BadRequest)).Should().Contain("有選用料的領退料單要填工令");
            (await MaterialAsync(wo, w.Leg)).N["已領量"].Should().Be(10m);
            // (j) 沒有工令也沒有用料的領料單可過帳
            await OkAsync(await PostIssueAsync(await ManualIssueOk("領料", null, new() { ["品項"] = w.Leg, ["數量"] = 1 })));
        }

        // ---- T-P22 ----

        [Fact]
        public async Task TP22_RecalcAfterRelease_KeepsIssuedAndManualRows()   // T-P22
        {
            var w = await SetupAsync(legStock: 100);
            var wo = await WorkorderAsync(w.Table, 12);
            await ReleaseAsync(wo);
            var leg = await MaterialAsync(wo, w.Leg);
            var issue = await ConvertedAsync(wo, leg.Id, 25);
            await OkAsync(await PostIssueAsync(issue));

            var k = await _rig.KeysAsync(R.Workorder);
            await OkAsync(await _rig.PutAsync(Admin, wo, new() { [k["工令數量"]] = 15 }));
            (await MaterialAsync(wo, w.Leg)).N["應領量"].Should().Be(48m, "發放後改數量不自動重算");
            var screw = await MaterialAsync(wo, w.Screw);
            await OkAsync(await EditMaterialsAsync(wo, (screw.Id, new() { ["應領量"] = 99 }, false), (null, new() { ["品項"] = w.Glue, ["應領量"] = 2 }, false)));
            var reservedBefore = (await MaterialAsync(wo, w.Leg)).N["已預留"];

            await OkAsync(await ActionAsync(wo, Recalc));
            var rows = await MaterialsAsync(wo);
            rows.Should().HaveCount(4, "沒有列被刪");
            rows.Single(r => r.Item == w.Leg).N.Should().Contain("應領量", 60m).And.Contain("已領量", 25m).And.Contain("已預留", reservedBefore);
            rows.Single(r => r.Item == w.Screw).N["應領量"].Should().Be(15m);
            rows.Single(r => r.Item == w.Glue).N["應領量"].Should().Be(2m);
        }
    }

    /// <summary>用料預留、佔用中的來源守衛與報工。</summary>
    [Trait("Category", "Postgres")]
    public sealed class Reservation : ProductionMaterialTests
    {
        // ---- T-P23 ----

        [Fact]
        public async Task TP23_Reservation_PartialIssueCancelReserveNowDone()   // T-P23
        {
            var w = await SetupAsync(legStock: 50);
            var other = await WorkorderAsync(w.Table, 5);
            await ReleaseAsync(other);
            (await MaterialAsync(other, w.Leg)).N["已預留"].Should().Be(20m, "另一張工令先預留 20");

            var wo = await WorkorderAsync(w.Table, 12);
            await ReleaseAsync(wo);
            var leg = await MaterialAsync(wo, w.Leg);
            leg.N.Should().Contain("已預留", 30m).And.Contain("缺量", 18m);

            var issue = await ConvertedAsync(wo, leg.Id, 30);
            await OkAsync(await PostIssueAsync(issue));
            (await MaterialAsync(wo, w.Leg)).N.Should().Contain("已預留", 0m).And.Contain("缺量", 18m);

            await OkAsync(await Inv.TransitionAsync(Admin, await Inv.GetAsync(InventoryRig.Id(issue)), "issue", "已取消"));
            (await MaterialAsync(wo, w.Leg)).N["已預留"].Should().Be(0m, "取消領料單不自動補預留");
            await OkAsync(await ActionAsync(wo, ReserveNow));
            (await MaterialAsync(wo, w.Leg)).N["已預留"].Should().Be(30m);

            await OkAsync(await PostIssueAsync(await ConvertedAsync(wo, leg.Id, 10)));
            (await MaterialAsync(wo, w.Leg)).N["已預留"].Should().Be(20m);
            await OkAsync(await MoveAsync(wo, "生產中"));
            await OkAsync(await MoveAsync(wo, "完工"));
            (await MaterialAsync(wo, w.Leg)).N["已預留"].Should().Be(0m, "完工釋放");

            // T-P46 (c)：完工改回生產中重新預留
            await OkAsync(await MoveAsync(wo, "生產中"));
            (await MaterialAsync(wo, w.Leg)).N["已預留"].Should().Be(20m, "未領 38，另一張佔 20、庫存 40，只剩 20");
        }

        /// <summary>T-P23 (a)(b)：重算後應領 20，按兩次重新預留都只留 20；應領 0 再按就 0。</summary>
        [Fact]
        public async Task TP23_ReserveNow_ReleasesOverReserved_IsIdempotent()   // T-P23 (a)(b)
        {
            var w = await SetupAsync(legStock: 100);
            var wo = await WorkorderAsync(w.Table, 12);
            await ReleaseAsync(wo);
            var leg = await MaterialAsync(wo, w.Leg);
            leg.N["已預留"].Should().Be(48m);
            await OkAsync(await EditMaterialsAsync(wo, (leg.Id, new() { ["應領量"] = 20 }, false)));
            await OkAsync(await ActionAsync(wo, ReserveNow));
            (await MaterialAsync(wo, w.Leg)).N["已預留"].Should().Be(20m);
            await OkAsync(await ActionAsync(wo, ReserveNow));
            (await MaterialAsync(wo, w.Leg)).N["已預留"].Should().Be(20m, "第二次按不變");
            await OkAsync(await EditMaterialsAsync(wo, (leg.Id, new() { ["應領量"] = 0 }, false)));
            await OkAsync(await ActionAsync(wo, ReserveNow));
            (await MaterialAsync(wo, w.Leg)).N["已預留"].Should().Be(0m);
        }

        // ---- T-P46 ----

        [Fact]
        public async Task TP46_CancelBlockedByDraftIssue_ThenReleasesReservation()   // T-P46 (a)(b)
        {
            var w = await SetupAsync(legStock: 100);
            var wo = await WorkorderAsync(w.Table, 12);
            await ReleaseAsync(wo);
            var leg = await MaterialAsync(wo, w.Leg);
            var issue = await ConvertedAsync(wo, leg.Id, 10);
            var no = InventoryRig.Str(await Inv.GetAsync(InventoryRig.Id(issue)), (await Inv.F("issue"))["領退料單號"]);

            (await OkAsync(await MoveAsync(wo, "已取消"), HttpStatusCode.Conflict)).Should().Contain(no!);
            await OkAsync(await Inv.TransitionAsync(Admin, await Inv.GetAsync(InventoryRig.Id(issue)), "issue", "已取消"));
            await OkAsync(await MoveAsync(wo, "已取消"));
            (await MaterialAsync(wo, w.Leg)).N["已預留"].Should().Be(0m);
        }

        // ---- T-P58 ----

        [Fact]
        public async Task TP58_ReservedLine_ItemChangeAndDelete409_OtherEditsOk()   // T-P58 1～5
        {
            var w = await SetupAsync(legStock: 100);
            var wo = await WorkorderAsync(w.Table, 12);
            await ReleaseAsync(wo);
            await OkAsync(await EditMaterialsAsync(wo, (null, new() { ["品項"] = w.Glue, ["應領量"] = 2 }, false)));
            var leg = await MaterialAsync(wo, w.Leg);
            leg.N["已預留"].Should().Be(48m);
            var substitute = await ItemAsync(Admin, "替代桌腳");

            // 1. 改品項、刪列都 409，訊息帶預留量與換料步驟
            var change = await OkAsync(await EditMaterialsAsync(wo, (leg.Id, new() { ["品項"] = substitute }, false)), HttpStatusCode.Conflict);
            change.Should().Contain("AllocationSourceInUse").And.Contain("48");
            (await OkAsync(await EditMaterialsAsync(wo, (leg.Id, new(), true)), HttpStatusCode.Conflict)).Should().Contain("AllocationSourceInUse");
            (await MaterialAsync(wo, w.Leg)).N["已預留"].Should().Be(48m);

            // 2. 改說明、應領量；沒有預留的膠水列改品項、刪列都可以
            await OkAsync(await EditMaterialsAsync(wo, (leg.Id, new() { ["說明"] = "先領一半", ["應領量"] = 40 }, false)));
            var glue = await MaterialAsync(wo, w.Glue);
            await OkAsync(await EditMaterialsAsync(wo, (glue.Id, new() { ["品項"] = w.Screw }, false)));
            await OkAsync(await EditMaterialsAsync(wo, (glue.Id, new(), true)));

            // 3. 應領改 0、重新預留後可改品項
            await OkAsync(await EditMaterialsAsync(wo, (leg.Id, new() { ["應領量"] = 0 }, false)));
            await OkAsync(await ActionAsync(wo, ReserveNow));
            await OkAsync(await EditMaterialsAsync(wo, (leg.Id, new() { ["品項"] = substitute }, false)));

            // 4. 新增一列替代桌腳 48，重新預留依可用量預留（替代桌腳沒有庫存）
            await Inv.OpeningAsync(_warehouse, substitute, 30);
            await OkAsync(await EditMaterialsAsync(wo, (null, new() { ["品項"] = substitute, ["應領量"] = 48 }, false)));
            await OkAsync(await ActionAsync(wo, ReserveNow));
            (await MaterialsAsync(wo)).Where(r => r.Item == substitute).Sum(r => r.N["已預留"] ?? 0).Should().Be(30m);

            // 5. 工令取消（預留全部釋放）後刪除工令 409（有過佔用的單據不能刪）
            await OkAsync(await MoveAsync(wo, "已取消"));
            var current = await _rig.GetAsync(wo);
            var deleted = await Admin.DeleteAsync($"{Base}/records/{wo}?rowVersion={Uri.EscapeDataString(current.GetProperty("rowVersion").GetString()!)}");
            deleted.StatusCode.Should().Be(HttpStatusCode.Conflict, await deleted.Content.ReadAsStringAsync());
        }

        /// <summary>
        /// T-P58 第 8～10 步（第二輪審查 N2）：換料和發放同一次存檔。沒有舊預留就可過、預留落在新品項；有舊預留仍 409，整筆回滾。
        /// </summary>
        [Fact]
        public async Task TP58_ItemChangeAndReleaseInOneSave()   // T-P58 8～10
        {
            var w = await SetupAsync(legStock: 100);
            var substitute = await ItemAsync(Admin, "替代桌腳");
            await Inv.OpeningAsync(_warehouse, substitute, 200);
            var released = await MoveValuesAsync("已發放");

            // 8. 草稿：桌腳換成替代桌腳並發放
            var wo = await WorkorderAsync(w.Table, 12);
            await OkAsync(await SaveAsync(wo, released, ((await MaterialAsync(wo, w.Leg)).Id, new() { ["品項"] = substitute }, false)));
            (await MaterialAsync(wo, substitute)).N["已預留"].Should().Be(48m);
            (await ReservedAsync(w.Leg), await ReservedAsync(substitute)).Should().Be((0m, 48m));

            // 9. 暫停：沒有預留的膠水列換成替代桌腳並復工
            var paused = await WorkorderAsync(w.Table, 12);
            await ReleaseAsync(paused);
            await OkAsync(await EditMaterialsAsync(paused, (null, new() { ["品項"] = w.Glue, ["應領量"] = 2 }, false)));
            await OkAsync(await MoveAsync(paused, "暫停"));
            await OkAsync(await SaveAsync(paused, released, ((await MaterialAsync(paused, w.Glue)).Id, new() { ["品項"] = substitute }, false)));
            (await MaterialAsync(paused, substitute)).N["已預留"].Should().Be(2m);

            // 10. 暫停：有預留 48 的桌腳列換料並復工，409、狀態與預留都不變
            await OkAsync(await MoveAsync(paused, "暫停"));
            var before = (await _rig.GetAsync(paused)).GetRawText();
            var leg = await MaterialAsync(paused, w.Leg);
            leg.N["已預留"].Should().Be(48m);
            (await OkAsync(await SaveAsync(paused, released, (leg.Id, new() { ["品項"] = substitute, ["應領量"] = 60 }, false)), HttpStatusCode.Conflict))
                .Should().Contain("AllocationSourceInUse").And.Contain("還有佔用 48");
            (await _rig.GetAsync(paused)).GetRawText().Should().Be(before);
            (await ReservedAsync(w.Leg), await ReservedAsync(substitute)).Should().Be((48m, 50m));
        }

        /// <summary>預留帳上某個品項的未釋放量。</summary>
        private async Task<decimal> ReservedAsync(long item)
        {
            var k = await Inv.F("reserve");
            var page = await JsonOf(await Admin.GetAsync($"{Base}/modules/{Inv.Key("reserve")}/records/paged?currentPage=1&pagesSize=100"));
            return page.GetProperty("items").EnumerateArray().Select(r => r.GetProperty("values"))
                .Where(v => v.GetProperty(k["品項"]).GetInt64() == item).Sum(v => v.GetProperty(k["數量（庫存單位，預留正、釋放負）"]).GetDecimal());
        }

        // ---- T-P57 ----

        [Fact]
        public async Task TP57_ReportsAfterReservation_UpdateWorkorderAsUsual()   // T-P57 1、3
        {
            var w = await SetupAsync(legStock: 40);
            var wo = await WorkorderAsync(w.Table, 10);
            await ReleaseAsync(wo);
            (await MaterialAsync(wo, w.Leg)).N["已預留"].Should().Be(40m);

            var r = await _rig.KeysAsync("prod-report");
            var process = await ProcessAsync(Admin, "組裝");
            foreach (var good in new[] { 4, 3 })
                await R.OkAsync(await Admin.PostAsJsonAsync($"{Base}/modules/prod-report/records", new
                {
                    values = new Dictionary<string, object?> { [r["工令"]] = wo, [r["工序序號"]] = 1, [r["工序"]] = process, [r["報工日期"]] = "2026-12-05", [r["良品數"]] = good }
                }));
            var k = await _rig.KeysAsync(R.Workorder);
            var values = (await _rig.GetAsync(wo)).GetProperty("values");
            values.GetProperty(k["已完工量"]).GetDecimal().Should().Be(7m);
            values.GetProperty(k["剩餘量"]).GetDecimal().Should().Be(3m);

            // 3. 改數量 12、重算、重新預留都成功；可用 0 時預留維持 40、缺量 8
            await OkAsync(await _rig.PutAsync(Admin, wo, new() { [k["工令數量"]] = 12 }));
            await OkAsync(await ActionAsync(wo, Recalc));
            await OkAsync(await ActionAsync(wo, ReserveNow));
            (await MaterialAsync(wo, w.Leg)).N.Should().Contain("應領量", 48m).And.Contain("已預留", 40m).And.Contain("缺量", 8m);
        }

        // ---- T-P48 (d) ----

        /// <summary>T-P48 (d)：匯出的庫存套件保留轉換的 limit 與預留效果的 locksSource、inUseHint（匯入走同一份套件驗證，見 AppFormat40Tests）。</summary>
        [Fact]
        public async Task TP48d_ExportKeepsLimitAndLocksSource()   // T-P48 (d)
        {
            await SetupAsync();
            var res = await Admin.GetAsync($"{Base}/apps/inventory/export");
            res.StatusCode.Should().Be(HttpStatusCode.OK);
            var exported = await JsonOf(res);
            var fromProduction = exported.GetProperty("integrations").EnumerateArray().Single(i => i.GetProperty("code").GetString() == "fromProduction");
            fromProduction.GetProperty("conversions")[0].GetProperty("lines").GetProperty("limit").GetString().Should().Be("onConvert");
            var reserve = fromProduction.GetProperty("events").EnumerateArray().Single(e => e.GetProperty("code").GetString() == "inv-wo-reserve")
                .GetProperty("effects").EnumerateArray().Single(x => x.GetProperty("code").GetString() == "reserve");
            reserve.GetProperty("locksSource").GetBoolean().Should().BeFalse();
            reserve.GetProperty("inUseHint").GetProperty("zh-TW").GetString().Should().NotBeNullOrWhiteSpace();
        }

        // ---- T-P47 ----

        [Fact]
        public async Task TP47_OrderCancelBlockedByWorkorderWithIssue()   // T-P47 (a)
        {
            var w = await SetupAsync(legStock: 100, sales: true);
            var order = await _rig.ConfirmedOrderAsync();
            var line = await _rig.FirstOrderLineAsync(order);
            var res = await _rig.CreateWorkorderAsync(Admin, order);
            var wo = R.Id(await R.OkAsync(res));
            var k = await _rig.KeysAsync(R.Workorder);
            await OkAsync(await _rig.PutAsync(Admin, wo, new() { [k["完工工序序號"]] = 1 }));
            await OkAsync(await EditMaterialsAsync(wo, (null, new() { ["品項"] = w.Leg, ["應領量"] = 5 }, false)));
            await ReleaseAsync(wo);
            await R.OkAsync(await ConvertAsync(wo, (await MaterialAsync(wo, w.Leg)).Id, 1));
            var o = await _rig.KeysAsync(R.Order);
            var cancel = await _rig.PutAsync(Admin, order, new() { [o["狀態"]] = await _rig.OptionAsync(R.Order, "狀態", "已取消"), [o["取消原因"]] = "客戶撤單" });
            cancel.StatusCode.Should().Be(HttpStatusCode.Conflict, await cancel.Content.ReadAsStringAsync());
            line.Should().BeGreaterThan(0);
        }
    }
}

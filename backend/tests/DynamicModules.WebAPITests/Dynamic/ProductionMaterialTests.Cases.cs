using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using DynamicModules.Domain.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Mcp;
using DynamicModules.Domain.ValueObjects;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using R = DynamicModules.WebAPITests.Dynamic.SalesRig;
using Record = DynamicModules.Domain.Entities.Dynamic.Record;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>s4p3 驗收案例的其餘子項：訂單開出的工令、設計器開關、併發、換單位、看不到的人、整合到整合的往返。</summary>
public abstract partial class ProductionMaterialTests
{
    private const string Planner = "planner01", Keeper = InventoryRig.Keeper, ToShipment = "inv-order-to-shipment";

    // ---- 準備 ----

    /// <summary>訂單 <paramref name="qty"/> 張餐桌確認，自動開出草稿工令（填完工工序序號 1）。</summary>
    private async Task<(long Order, long Line, long Wo)> OrderedWorkorderAsync(World w, decimal qty)
    {
        var (quote, line) = await _rig.ApprovedQuoteAsync(w.Table, qty);
        var order = R.Id(await _rig.QuoteToOrderAsync(quote, line, qty));
        await _rig.MoveAsync(order, R.Order, "狀態", "已確認");
        var list = await R.OkAsync(await Admin.GetAsync($"{Base}/modules/{R.Workorder}/records/paged?currentPage=1&pagesSize=20"), HttpStatusCode.OK);
        var wo = list.GetProperty("items").EnumerateArray().Select(R.Id).Should().ContainSingle().Which;
        await OkAsync(await _rig.PutAsync(Admin, wo, new() { [(await _rig.KeysAsync(R.Workorder))["完工工序序號"]] = 1 }));
        return (order, await _rig.FirstOrderLineAsync(order), wo);
    }

    private async Task<decimal?> NumAsync(long record, string module, string label)
    {
        var values = (await _rig.GetAsync(record)).GetProperty("values");
        return values.TryGetProperty((await _rig.KeysAsync(module))[label], out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDecimal() : null;
    }

    private async Task<string?> TextOfAsync(long record, string module, string label)
    {
        var values = (await _rig.GetAsync(record)).GetProperty("values");
        return values.TryGetProperty((await _rig.KeysAsync(module))[label], out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    }

    private async Task<decimal?> OrderLineNumAsync(long order, string label)
    {
        var line = (await _rig.GetAsync(order)).GetProperty("details").GetProperty(R.OrderLine)[0].GetProperty("values");
        return line.TryGetProperty((await _rig.KeysAsync(R.OrderLine))[label], out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDecimal() : null;
    }

    private async Task<long> ReportAsync(long wo, decimal good, string date, long process)
    {
        var r = await _rig.KeysAsync("prod-report");
        return R.Id(await R.OkAsync(await Admin.PostAsJsonAsync($"{Base}/modules/prod-report/records", new
        {
            values = new Dictionary<string, object?> { [r["工令"]] = wo, [r["工序序號"]] = 1, [r["工序"]] = process, [r["報工日期"]] = date, [r["良品數"]] = good }
        })));
    }

    /// <summary>設計器存事件：讀出整份、改完存回。</summary>
    private async Task SetEventActiveAsync(string key, bool active)
    {
        var stored = JsonNode.Parse(await OkAsync2(await Admin.GetAsync($"{Base}/events/{key}")))!.AsObject();
        var body = new JsonObject
        {
            ["key"] = key, ["name"] = stored["name"]!.DeepClone(), ["sourceModuleKey"] = stored["sourceModuleKey"]!.DeepClone(),
            ["active"] = active, ["definition"] = stored["definition"]!.DeepClone()
        };
        await OkAsync(await Admin.PutAsJsonAsync($"{Base}/events/{key}", body));
    }

    /// <summary>設計器存轉換的「轉出後改數量也要檢查上限」；limit 是 null 表示打開（不帶鍵）。</summary>
    private async Task SetLimitAsync(string key, string? limit)
    {
        var body = JsonNode.Parse(await OkAsync2(await Admin.GetAsync($"{Base}/conversions/{key}")))!.AsObject();
        var lines = body["definition"]!["lines"]!.AsObject();
        lines.Remove("limit");
        if (limit is not null) lines["limit"] = limit;
        await OkAsync(await Admin.PutAsJsonAsync($"{Base}/conversions/{key}", body));
    }

    /// <summary>不解 unicode 跳脫的原文（要再解析成 JSON 時用）。</summary>
    private static async Task<string> OkAsync2(HttpResponseMessage res)
    {
        var body = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(HttpStatusCode.OK, body);
        return body;
    }

    private async Task<JsonElement> StatusOfLineAsync(long wo, long line) =>
        (await JsonOf(await Admin.GetAsync($"{Base}/records/{wo}/conversions"))).EnumerateArray()
            .Single(c => c.GetProperty("key").GetString() == Conversion).GetProperty("lines").EnumerateArray()
            .Single(l => l.GetProperty("lineId").GetInt64() == line);

    /// <summary>改領退料單：表頭標籤與第一列的標籤 → 值，一次存檔。</summary>
    private async Task<HttpResponseMessage> EditIssueAsync(HttpClient c, long issue, Dictionary<string, object?> header, Dictionary<string, object?> line)
    {
        var (h, l) = (await Inv.F("issue"), await Inv.F("issue-line"));
        var current = await Inv.GetAsync(issue);
        var row = current.GetProperty("details").GetProperty(Inv.Key("issue-line"))[0];
        return await c.PutAsJsonAsync($"{Base}/records/{issue}", new
        {
            values = header.ToDictionary(x => h[x.Key], x => x.Value), rowVersion = current.GetProperty("rowVersion").GetString(),
            details = new Dictionary<string, object[]>
            {
                [Inv.Key("issue-line")] = [new { id = row.GetProperty("id").GetInt64(), rowVersion = row.GetProperty("rowVersion").GetString(), values = line.ToDictionary(x => l[x.Key], x => x.Value) }]
            }
        });
    }

    private async Task<JsonElement> IssueLineAsync(long issue) =>
        (await Inv.GetAsync(issue)).GetProperty("details").GetProperty(Inv.Key("issue-line"))[0].GetProperty("values");

    private void HideField(string fieldKey, params string[] groupKeys) => _rig.Db(db =>
    {
        foreach (var g in db.Set<PermissionGroup>().Where(g => groupKeys.Contains(g.Key)).ToList())
            db.Set<FieldPermission>().Add(new FieldPermission { GroupId = g.Id, FieldId = long.Parse(fieldKey[2..]), Access = FieldAccess.Hidden });
        return 0;
    });

    private List<string> GroupKeysOf(string userId) => _rig.Db(db =>
        db.Set<UserGroupMapping>().Where(m => m.UserId == userId).Join(db.Set<PermissionGroup>(), m => m.GroupId, g => g.Id, (_, g) => g.Key).ToList());

    /// <summary>訂單開出的工令、設計器開關與轉換上限。</summary>
    [Trait("Category", "Postgres")]
    public sealed class Orders : ProductionMaterialTests
    {
        // ---- T-P20、T-P57、T-P47：訂單開出的工令 ----

        /// <summary>T-P20 後段、T-P57 第 1～2 步：訂單開出的草稿工令帶用料；發放預留後兩次報工、逐筆作廢，工令與訂單的數字都照常更新。</summary>
        [Fact]
        public async Task TP57_OrderedWorkorder_ReportsAndReversals_UpdateOrder()   // T-P20、T-P57 1、2、7
        {
            var w = await SetupAsync(legStock: 40, sales: true);
            var (order, _, wo) = await OrderedWorkorderAsync(w, 10);
            (await MaterialsAsync(wo)).Select(l => (l.Item, l.N["應領量"])).Should().BeEquivalentTo([(w.Top, 10m), (w.Leg, 40m), (w.Screw, 10m)], "T-P20 訂單確認建出的工令同樣帶用料");
            await ReleaseAsync(wo);
            (await MaterialAsync(wo, w.Leg)).N["已預留"].Should().Be(40m);

            async Task ExpectAsync(decimal completed, decimal remaining)
            {
                (await NumAsync(wo, R.Workorder, "已完工量")).Should().Be(completed);
                (await NumAsync(wo, R.Workorder, "剩餘量")).Should().Be(remaining);
                (await NumAsync(wo, R.Workorder, "訂單單位完工量")).Should().Be(completed);
                (await OrderLineNumAsync(order, "已完工量")).Should().Be(completed, "訂單明細的已生產量跟著走");
            }
            var process = await ProcessAsync(Admin, "組裝");
            _app.Clock.Fixed = new DateTime(2026, 12, 5, 10, 0, 0);
            var first = await ReportAsync(wo, 4, "2026-12-05", process);
            await ExpectAsync(4, 6);
            _app.Clock.Fixed = new DateTime(2026, 12, 6, 10, 0, 0);
            var second = await ReportAsync(wo, 3, "2026-12-06", process);
            await ExpectAsync(7, 3);
            (await TextOfAsync(wo, R.Workorder, "最後報工日")).Should().StartWith("2026-12-06");

            // 作廢也是寫一筆報工（負數），照既有的「報工推進工令」把最後報工日推到作廢當天；兩次作廢排在不同天才分得出來
            _app.Clock.Fixed = new DateTime(2026, 12, 8, 10, 0, 0);
            await R.OkAsync(await Admin.PostAsJsonAsync($"{Base}/records/{second}/reverse", new { }));
            await ExpectAsync(4, 6);
            (await TextOfAsync(wo, R.Workorder, "最後報工日")).Should().StartWith("2026-12-08");
            _app.Clock.Fixed = new DateTime(2026, 12, 9, 10, 0, 0);
            await R.OkAsync(await Admin.PostAsJsonAsync($"{Base}/records/{first}/reverse", new { }));
            await ExpectAsync(0, 10);
            (await TextOfAsync(wo, R.Workorder, "最後報工日")).Should().StartWith("2026-12-09");

            // 7. 之後才加的公式欄位（引用完工彙總），已發放、有預留的工令也補算出值
            await ReportAsync(wo, 2, "2026-12-07", process);
            var completedKey = (await _rig.KeysAsync(R.Workorder))["已完工量"];
            var added = await AddField(Admin, R.Workorder, "formula", new { formula = $"{{{completedKey[2..]}}}*3", resultType = "number" });
            (await _rig.GetAsync(wo)).GetProperty("values").GetProperty(added.Key).GetDecimal().Should().Be(6m);
        }

        private async Task<HttpResponseMessage> AmendQtyAsync(long order, long line, decimal qty)
        {
            var o = await _rig.KeysAsync(R.Order);
            var current = await _rig.GetAsync(order);
            await OkAsync(await Admin.PutAsJsonAsync($"{Base}/records/{order}", new
            {
                values = new Dictionary<string, object> { [o["狀態"]] = await _rig.OptionAsync(R.Order, "狀態", "變更中") },
                rowVersion = current.GetProperty("rowVersion").GetString(), amendReason = "客戶改量"
            }));
            current = await _rig.GetAsync(order);
            var row = current.GetProperty("details").GetProperty(R.OrderLine).EnumerateArray().Single(x => R.Id(x) == line);
            await OkAsync(await Admin.PutAsJsonAsync($"{Base}/records/{order}", new
            {
                values = new Dictionary<string, object>(), rowVersion = current.GetProperty("rowVersion").GetString(),
                details = new Dictionary<string, object[]>
                {
                    [R.OrderLine] = [new { id = line, rowVersion = row.GetProperty("rowVersion").GetString(), values = new Dictionary<string, object> { [(await _rig.KeysAsync(R.OrderLine))["數量"]] = qty } }]
                }
            }));
            return await _rig.PutAsync(Admin, order, new() { [o["狀態"]] = await _rig.OptionAsync(R.Order, "狀態", "已確認") });
        }

        /// <summary>T-P47 (b)：工令還是草稿，訂單變更把數量改成 0，工令照舊被取消，用料沒有預留。</summary>
        [Fact]
        public async Task TP47b_AmendToZero_CancelsDraftWorkorder_NothingReserved()   // T-P47 (b)
        {
            var w = await SetupAsync(legStock: 100, sales: true);
            var (order, line, wo) = await OrderedWorkorderAsync(w, 10);
            await OkAsync(await AmendQtyAsync(order, line, 0));
            (await TextOfAsync(wo, R.Workorder, "狀態")).Should().Be(await _rig.OptionAsync(R.Workorder, "狀態", "已取消"));
            (await MaterialAsync(wo, w.Leg)).N["已預留"].GetValueOrDefault().Should().Be(0m);
        }

        /// <summary>T-P47 (c)、(a)：工令已發放、有領料單時，訂單減量照舊完成、工令與用料不變；取消訂單 409，看不到工令的人訊息不帶工令號。</summary>
        [Fact]
        public async Task TP47_AmendDown_LeavesReleasedWorkorder_CancelHidesNumber()   // T-P47 (a)(c)
        {
            var w = await SetupAsync(legStock: 100, sales: true);
            var (order, line, wo) = await OrderedWorkorderAsync(w, 10);
            await ReleaseAsync(wo);
            await OkAsync(await PostIssueAsync(await ConvertedAsync(wo, (await MaterialAsync(wo, w.Leg)).Id, 10)));

            await OkAsync(await AmendQtyAsync(order, line, 6));
            (await NumAsync(wo, R.Workorder, "工令數量")).Should().Be(10m);
            (await MaterialAsync(wo, w.Leg)).N.Should().Contain("應領量", 40m).And.Contain("已領量", 10m).And.Contain("已預留", 30m);

            var no = (await TextOfAsync(wo, R.Workorder, "工令號"))!;
            var o = await _rig.KeysAsync(R.Order);
            var cancel = new Dictionary<string, object?> { [o["狀態"]] = await _rig.OptionAsync(R.Order, "狀態", "已取消"), [o["取消原因"]] = "客戶撤單" };
            (await OkAsync(await _rig.PutAsync(Admin, order, cancel), HttpStatusCode.Conflict)).Should().Contain(no);
            var blind = _app.AsUser("manager01");
            _rig.Db(db =>
            {
                var code = db.Set<Module>().Single(m => m.Key == R.Workorder).ProgramCode;
                db.Set<GroupProgramPrivilege>().RemoveRange(db.Set<GroupProgramPrivilege>().Where(p => p.ProgramCode == code));
                return 0;
            });
            (await blind.GetAsync($"{Base}/records/{wo}")).IsSuccessStatusCode.Should().BeFalse("前提：這個人看不到工令");
            (await OkAsync(await _rig.PutAsync(blind, order, cancel), HttpStatusCode.Conflict)).Should().NotContain(no);
        }

        // ---- T-P43 ----

        /// <summary>T-P43 (f)：物料表明細的小數位被清掉時建工令整筆擋下、指出應領量；(a) 應領 13 的工令轉得出領料單。</summary>
        [Fact]
        public async Task TP43_MissingDecimals_BlocksWorkorder_RoundedQtyConverts()   // T-P43 (a)(f)
        {
            var w = await SetupAsync(legStock: 20);
            var chair = await ItemAsync(Admin, "椅子", supply: "自製");
            await BomAsync(chair, 1, (w.Leg, 4, 5));
            var wo = await WorkorderAsync(chair, 3);
            await ReleaseAsync(wo);
            var leg = await MaterialAsync(wo, w.Leg);
            leg.N["應領量"].Should().Be(13m);
            await OkAsync(await PostIssueAsync(await ConvertedAsync(wo, leg.Id, 13)));
            (await MaterialAsync(wo, w.Leg)).N.Should().Contain("已領量", 13m).And.Contain("未領量", 0m);

            var decimals = (await _rig.KeysAsync(BomLine))["庫存單位小數位"];
            var line = (await _rig.GetAsync(w.Bom)).GetProperty("details").GetProperty(BomLine)[1].GetProperty("id").GetInt64();
            int Count(string key) => _rig.Db(db => db.Set<Record>().Count(x => !x.DeleteFlag && x.ModuleId == db.Set<Module>().Single(m => m.Key == key).Id));
            _rig.Db(db =>
            {
                var record = db.Set<Record>().Single(x => x.Id == line);
                var values = JsonNode.Parse(record.ValuesJson)!.AsObject();
                values.Remove(decimals).Should().BeTrue();
                record.ValuesJson = values.ToJsonString();
                return 0;
            });
            var before = (Count(R.Workorder), Count(Mat));
            var k = await _rig.KeysAsync(R.Workorder);
            var res = await Admin.PostAsJsonAsync($"{Base}/modules/{R.Workorder}/records", new
            {
                values = new Dictionary<string, object?> { [k["品項"]] = w.Table, [k["品名"]] = "餐桌", [k["工令數量"]] = 1, [k["預計開工"]] = "2026-12-05", [k["完工工序序號"]] = 1 }
            });
            var body = R.Text(await res.Content.ReadAsStringAsync());
            res.IsSuccessStatusCode.Should().BeFalse(body);
            body.Should().Contain("「應領量」此欄位必填", "訊息指出是哪一欄");
            (Count(R.Workorder), Count(Mat)).Should().Be(before, "沒有留下工令或空白用料");
        }

        // ---- T-P21 ----

        /// <summary>T-P21：轉換視窗預填 48、沒給倉庫時指出倉庫；轉來的列品項、單位由來源帶入，改單位被擋。</summary>
        [Fact]
        public async Task TP21_ConversionPrefill_AndDerivedUnitLocked()   // T-P21
        {
            var w = await SetupAsync(legStock: 100);
            var wo = await WorkorderAsync(w.Table, 12);
            await ReleaseAsync(wo);
            var leg = await MaterialAsync(wo, w.Leg);
            var status = await StatusOfLineAsync(wo, leg.Id);
            status.GetProperty("remaining").GetDecimal().Should().Be(48m);
            status.GetProperty("maxQuantity").GetDecimal().Should().Be(48m);

            var issue = InventoryRig.Id(await ConvertedAsync(wo, leg.Id, 48));
            var kg = await UnitIdAsync(Admin, "KG");
            var unit = (await Inv.F("issue-line"))["單位"];
            var before = (await IssueLineAsync(issue)).GetProperty(unit).GetInt64();
            var res = await EditIssueAsync(Admin, issue, new(), new() { ["單位"] = kg });
            ((int)res.StatusCode).Should().BeInRange(400, 409, await res.Content.ReadAsStringAsync());
            (await IssueLineAsync(issue)).GetProperty(unit).GetInt64().Should().Be(before);
        }

        // ---- T-P44、T-P48 ----

        /// <summary>T-P44 (b)(h)(e)：分兩張草稿後改大可存；同一請求送同一列兩次合計不能超過；設計器把檢查打開後再改大就 409。</summary>
        [Fact]
        public async Task TP44_TwoDrafts_DuplicateLines_DesignerSwitch()   // T-P44 (b)(e)(h)
        {
            var w = await SetupAsync(legStock: 200);
            var wo = await WorkorderAsync(w.Table, 12);
            await ReleaseAsync(wo);
            var leg = await MaterialAsync(wo, w.Leg);

            // (h)
            var twice = await Admin.PostAsJsonAsync(R.ConvertUrl(wo, Conversion), new
            {
                values = new Dictionary<string, object> { [(await Inv.F("issue"))["倉庫"]] = _warehouse },
                lines = new[] { new { sourceLineId = leg.Id, quantity = 30 }, new { sourceLineId = leg.Id, quantity = 30 } }
            });
            twice.StatusCode.Should().Be(HttpStatusCode.BadRequest, await twice.Content.ReadAsStringAsync());
            (await RemainingAsync(wo, leg.Id)).Should().Be(48m);

            // (b)
            var a = await ConvertedAsync(wo, leg.Id, 30);
            var b = await ConvertedAsync(wo, leg.Id, 18);
            await OkAsync(await SetIssueQtyAsync(a, 40));
            var status = await StatusOfLineAsync(wo, leg.Id);
            status.GetProperty("converted").GetDecimal().Should().Be(58m);
            status.GetProperty("maxQuantity").GetDecimal().Should().Be(0m);
            var now = (await MaterialAsync(wo, w.Leg)).N;
            (now["已領量"] ?? 0m).Should().Be(0m);
            now["未領量"].Should().Be(48m);
            await OkAsync(await Inv.TransitionAsync(Admin, await Inv.GetAsync(InventoryRig.Id(a)), "issue", "已取消"));
            (await RemainingAsync(wo, leg.Id)).Should().Be(30m);

            // (e)
            await SetLimitAsync(Conversion, null);
            await OkAsync(await SetIssueQtyAsync(b, 49), HttpStatusCode.Conflict);
            await SetLimitAsync(Conversion, "onConvert");
            await OkAsync(await SetIssueQtyAsync(b, 49));
        }

        /// <summary>T-P44 (g)：兩人同時各轉 48，只有一人成功。</summary>
        [Fact]
        public async Task TP44g_ConcurrentConversions_OnlyOneSucceeds()   // T-P44 (g)
        {
            var w = await SetupAsync(legStock: 200);
            var wo = await WorkorderAsync(w.Table, 12);
            await ReleaseAsync(wo);
            var leg = await MaterialAsync(wo, w.Leg);
            var gate = new Barrier(2);
            var results = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => Task.Run(async () =>
            {
                gate.SignalAndWait();
                return (await ConvertAsync(wo, leg.Id, 48)).StatusCode;
            })));
            results.Count(r => r == HttpStatusCode.Created).Should().Be(1, string.Join(",", results));
            results.Should().Contain(r => r == HttpStatusCode.BadRequest || r == HttpStatusCode.Conflict);
            (await StatusOfLineAsync(wo, leg.Id)).GetProperty("converted").GetDecimal().Should().Be(48m);
        }

        /// <summary>T-P44 (f)、T-P48 (b)：訂單轉出貨預設照舊 409；改成 onConvert 後草稿可存，過帳仍被「已出貨量」的履約上限擋下。</summary>
        [Fact]
        public async Task TP48b_ShipmentLimit_DefaultBlocks_OnConvertStillHitsFulfillmentCap()   // T-P44 (f)、T-P48 (b)
        {
            await SetupAsync(sales: true);
            var order = await _rig.ConfirmedOrderAsync();
            var row = (await _rig.GetAsync(order)).GetProperty("details").GetProperty(R.OrderLine)[0];
            var item = row.GetProperty("values").GetProperty((await _rig.KeysAsync(R.OrderLine))["品項"]).GetInt64();
            await Inv.OpeningAsync(_warehouse, item, 50);
            var shipment = R.Id(await R.OkAsync(await Admin.PostAsJsonAsync(R.ConvertUrl(order, ToShipment), new
            {
                values = new Dictionary<string, object> { [(await Inv.F("shipment"))["出庫倉"]] = _warehouse },
                lines = new[] { new { sourceLineId = R.Id(row), quantity = 5 } }
            })));
            async Task<HttpResponseMessage> SetQtyAsync(decimal qty)
            {
                var current = await Inv.GetAsync(shipment);
                var line = current.GetProperty("details").GetProperty(Inv.Key("shipment-line"))[0];
                return await Admin.PutAsJsonAsync($"{Base}/records/{shipment}", new
                {
                    values = new Dictionary<string, object>(), rowVersion = current.GetProperty("rowVersion").GetString(),
                    details = new Dictionary<string, object[]> { [Inv.Key("shipment-line")] = [new { id = R.Id(line), rowVersion = line.GetProperty("rowVersion").GetString(), values = new Dictionary<string, object> { [(Inv.F("shipment-line").Result)["數量"]] = qty } }] }
                });
            }
            await OkAsync(await SetQtyAsync(6), HttpStatusCode.Conflict);
            await SetLimitAsync(ToShipment, "onConvert");
            await OkAsync(await SetQtyAsync(6));
            var posted = await OkAsync(await Inv.TransitionAsync(Admin, await Inv.GetAsync(shipment), "shipment", "已出貨"), HttpStatusCode.Conflict);
            posted.Should().Contain("已出貨量");
        }

        /// <summary>
        /// T-P48 (d)：設計器改過的 limit 匯出後，匯入另一個系統再開啟，值不變（內建代號不能重複匯入，改代號當另一個積木包；
        /// locksSource、inUseHint 的往返見 AllocationSourceTests）。
        /// </summary>
        [Fact]
        public async Task TP48d_ExportThenImport_KeepsLimit()   // T-P48 (d)
        {
            await _rig.OpenAsync("sales");
            await SetLimitAsync(R.QuoteToOrder, "onConvert");
            var node = JsonNode.Parse(await OkAsync2(await Admin.GetAsync($"{Base}/apps/sales/export")))!;
            node["manifest"]!["id"] = "sales-copy";
            // 群組名稱不能和另一個系統既有的群組相同
            foreach (var g in node["groups"]!.AsArray())
                foreach (var (lang, name) in g!["name"]!.AsObject().ToList()) g["name"]![lang] = $"{name}（匯入）";
            using var target = new SharedMasterRig();
            await target.ImportAsync(node.ToJsonString());
            Dictionary<string, object> Create(params string[] codes) => codes.ToDictionary(c => c, _ => (object)new { mode = "create" });
            await target.OpenOkAsync("sales-copy", new
            {
                groupMap = Create([.. node["groups"]!.AsArray().Select(g => (string)g!["code"]!)]),
                masters = new Dictionary<string, object> { ["partner"] = Create("steward"), ["contact"] = Create("steward"), ["item"] = Create("steward") }
            });
            var conversion = await JsonOf(await target.Admin.GetAsync($"{Base}/conversions/{R.QuoteToOrder}"));
            conversion.GetProperty("definition").GetProperty("lines").GetProperty("limit").GetString().Should().Be("onConvert");
        }
    }

    /// <summary>D-78 與各驗收案例的其餘子項。</summary>
    [Trait("Category", "Postgres")]
    public sealed class Edges : ProductionMaterialTests
    {
        // ---- D-78：表頭追溯可以手選的條件 ----

        /// <summary>
        /// D-78（審查 S3）：不唯讀的表頭追溯，要靠明細追溯的挑選條件（linePick.match）比對「來源明細的表頭＝這個表頭欄位」才放行。
        /// 出廠的轉換原樣存回可以；沒有條件、或條件對到別的欄位，兩邊的來源可能不是同一張，照舊要求唯讀。
        /// </summary>
        [Fact]
        public async Task D78_HandPickedHeaderTrace_needs_a_match_on_that_header()
        {
            await SetupAsync();
            var trace = long.Parse((await Inv.F("issue-line"))["來源用料"][2..]);
            var warehouse = long.Parse((await Inv.F("issue"))["倉庫"][2..]);
            var item = long.Parse((await _rig.KeysAsync(Mat))["品項"][2..]);
            var stored = JsonNode.Parse(await OkAsync2(await Admin.GetAsync($"{Base}/conversions/{Conversion}")))!.AsObject();
            async Task<string> SaveWithMatchAsync(Func<LinePickMatch, List<LinePickMatch>?> match, HttpStatusCode expected)
            {
                var factory = _rig.Db(db =>
                {
                    var field = db.Set<Field>().Single(f => f.Id == trace);
                    var before = field.Config;
                    field.Config = before with { LinePick = before.LinePick! with { Match = match(before.LinePick.Match!.Single()) } };
                    return before;
                });
                var current = JsonNode.Parse(await OkAsync2(await Admin.GetAsync($"{Base}/conversions/{Conversion}")))!.AsObject();
                current["definition"] = stored["definition"]!.DeepClone();
                var body = await OkAsync(await Admin.PutAsJsonAsync($"{Base}/conversions/{Conversion}", current), expected);
                _rig.Db(db => { db.Set<Field>().Single(f => f.Id == trace).Config = factory; return 0; });
                return body;
            }
            await SaveWithMatchAsync(m => [m], HttpStatusCode.OK);
            (await SaveWithMatchAsync(_ => null, HttpStatusCode.BadRequest)).Should().Contain("definition.header.sourceFieldId");
            (await SaveWithMatchAsync(m => [m with { EqFieldId = warehouse }], HttpStatusCode.BadRequest)).Should().Contain("definition.header.sourceFieldId");
            (await SaveWithMatchAsync(m => [m with { FieldId = item }], HttpStatusCode.BadRequest)).Should().Contain("definition.header.sourceFieldId");
            await SaveWithMatchAsync(m => [m], HttpStatusCode.OK);
        }

        // ---- T-P45 ----

        /// <summary>T-P45 (a)(e)(f)(h)(k)(l)：同品項兩列用料，退料照列檢查；選別張工令的列、換追溯、換單位與看不到換算率。</summary>
        [Fact]
        public async Task TP45_TwoLines_CancelIssue_OtherWorkorder_SwitchTrace_Units()   // T-P45 (a)(e)(f)(h)(k)(l)
        {
            var w = await SetupAsync();
            var u = await _rig.KeysAsync("master-item-uom");
            var box = await UnitIdAsync(Admin, "BOX");
            var screw = await _rig.GetAsync(w.Screw);
            await OkAsync(await Admin.PutAsJsonAsync($"{Base}/records/{w.Screw}", new
            {
                values = new Dictionary<string, object>(), rowVersion = screw.GetProperty("rowVersion").GetString(),
                details = new Dictionary<string, object[]> { ["master-item-uom"] = [new { values = new Dictionary<string, object> { [u["單位"]] = box, [u["換算率"]] = 5 } }] }
            }));
            await Inv.OpeningAsync(_warehouse, w.Screw, 100);
            await Inv.OpeningAsync(_warehouse, w.Leg, 100);
            var wo = await WorkorderAsync(w.Table, 10);
            await OkAsync(await EditMaterialsAsync(wo, (null, new() { ["品項"] = w.Screw, ["應領量"] = 5 }, false)));
            await ReleaseAsync(wo);
            var screws = (await MaterialsAsync(wo)).Where(l => l.Item == w.Screw).OrderByDescending(l => l.N["應領量"]).ToList();
            var issue = await ConvertedAsync(wo, screws[0].Id, 10);
            await OkAsync(await PostIssueAsync(issue));
            await OkAsync(await PostIssueAsync(await ConvertedAsync(wo, screws[1].Id, 5)));
            async Task<(decimal?, decimal?)> IssuedAsync()
            {
                var rows = await MaterialsAsync(wo);
                return (rows.Single(r => r.Id == screws[0].Id).N["已領量"], rows.Single(r => r.Id == screws[1].Id).N["已領量"]);
            }

            // (a) 第二列只領 5，退 8 超過這一列（同品項合計 15 還夠）
            var over = await ManualIssueOk("退料", wo, new() { ["品項"] = w.Screw, ["數量"] = 8, ["退回的用料"] = screws[1].Id });
            (await OkAsync(await PostIssueAsync(over), HttpStatusCode.BadRequest)).Should().Contain("退料超過這一列的已領量");

            // (b) 同品項兩列用料，退料不選用料：可過帳，兩列的已領量都不變
            await OkAsync(await PostIssueAsync(await ManualIssueOk("退料", wo, new() { ["品項"] = w.Screw, ["數量"] = 1 })));
            (await IssuedAsync()).Should().Be((10m, 5m));

            // (e) 第一列退 4 後取消那張領料單
            await OkAsync(await PostIssueAsync(await ManualIssueOk("退料", wo, new() { ["品項"] = w.Screw, ["數量"] = 4, ["退回的用料"] = screws[0].Id })));
            await OkAsync(await Inv.TransitionAsync(Admin, await Inv.GetAsync(InventoryRig.Id(issue)), "issue", "已取消"), HttpStatusCode.BadRequest);
            (await IssuedAsync()).Should().Be((6m, 5m));

            // (f) 退回的用料選別張工令的列
            var other = await WorkorderAsync(w.Table, 10);
            await ReleaseAsync(other);
            var foreign = (await MaterialAsync(other, w.Screw)).Id;
            await OkAsync(await ManualIssueAsync("退料", wo, new() { ["品項"] = w.Screw, ["數量"] = 1, ["退回的用料"] = foreign }), HttpStatusCode.BadRequest);

            // (k) 退 1 箱（5 個）
            await OkAsync(await PostIssueAsync(await ManualIssueOk("退料", wo, new() { ["品項"] = w.Screw, ["數量"] = 1, ["單位"] = box, ["退回的用料"] = screws[0].Id })));
            (await IssuedAsync()).Should().Be((1m, 5m));

            // (h) 一次存檔清掉來源用料、改填退回的用料（品項不同），反方向也做一次；類型跟著換
            var leg = await MaterialAsync(wo, w.Leg);
            var draft = InventoryRig.Id(await ConvertedAsync(wo, leg.Id, 3));
            var l = await Inv.F("issue-line");
            await OkAsync(await EditIssueAsync(Admin, draft, new() { ["類型"] = await Inv.Opt("issue", "類型", "退料") }, new() { ["來源用料"] = null, ["退回的用料"] = screws[1].Id }));
            var line = await IssueLineAsync(draft);
            line.GetProperty(l["品項"]).GetInt64().Should().Be(w.Screw);
            line.GetProperty(l["換算率"]).GetDecimal().Should().Be(1m);
            await OkAsync(await EditIssueAsync(Admin, draft, new() { ["類型"] = await Inv.Opt("issue", "類型", "領料") }, new() { ["來源用料"] = leg.Id, ["退回的用料"] = null }));
            line = await IssueLineAsync(draft);
            line.GetProperty(l["品項"]).GetInt64().Should().Be(w.Leg);
            line.GetProperty(l["換算率"]).GetDecimal().Should().Be(1m);
        }

        /// <summary>T-P45 (l)：操作者看不到換算率，草稿可存、過帳 400，庫存與已領量不變。</summary>
        [Fact]
        public async Task TP45l_HiddenRatio_DraftSaves_PostingBlocked()   // T-P45 (l)
        {
            await _rig.OpenAsync("production", ("viewer", null), ("floor", "floor"), ("qa", "qa"), ("planner", "planner"));
            _inv = await InventoryRig.OpenAsync(Admin, purchase: false);
            _warehouse = await Inv.WarehouseAsync("WH-A", "主倉");
            await _rig.AddMemberAsync("生產查詢", Keeper);
            var u = await _rig.KeysAsync("master-item-uom");
            var box = await UnitIdAsync(Admin, "BOX");
            var screw = await ItemAsync(Admin, "螺絲包");
            var current = await _rig.GetAsync(screw);
            await OkAsync(await Admin.PutAsJsonAsync($"{Base}/records/{screw}", new
            {
                values = new Dictionary<string, object>(), rowVersion = current.GetProperty("rowVersion").GetString(),
                details = new Dictionary<string, object[]> { ["master-item-uom"] = [new { values = new Dictionary<string, object> { [u["單位"]] = box, [u["換算率"]] = 5 } }] }
            }));
            await Inv.OpeningAsync(_warehouse, screw, 50);
            var wo = await WorkorderAsync(await ItemAsync(Admin, "餐桌", supply: "自製"), 10);
            await OkAsync(await EditMaterialsAsync(wo, (null, new() { ["品項"] = screw, ["應領量"] = 10 }, false)));
            await ReleaseAsync(wo);
            var line = await MaterialAsync(wo, screw);
            await OkAsync(await PostIssueAsync(await ConvertedAsync(wo, line.Id, 10)));

            HideField(u["換算率"], [.. GroupKeysOf(Keeper)]);
            var keeper = _app.AsUser(Keeper);
            var (h, l) = (await Inv.F("issue"), await Inv.F("issue-line"));
            var draft = await R.OkAsync(await keeper.PostAsJsonAsync($"{Base}/modules/{Inv.Key("issue")}/records", new
            {
                values = new Dictionary<string, object?> { [h["類型"]] = await Inv.Opt("issue", "類型", "退料"), [h["倉庫"]] = _warehouse, [h["工令"]] = wo },
                details = new Dictionary<string, object[]> { [Inv.Key("issue-line")] = [new { values = new Dictionary<string, object?> { [l["品項"]] = screw, [l["數量"]] = 1, [l["單位"]] = box, [l["退回的用料"]] = line.Id } }] }
            }));
            var posted = await Inv.TransitionAsync(keeper, await Inv.GetAsync(InventoryRig.Id(draft)), "issue", "已過帳");
            (await OkAsync(posted, HttpStatusCode.BadRequest)).Should().Contain("庫存單位", "指出是庫存單位的數量算不出來（D-81：過帳事件先擋）");
            (await MaterialAsync(wo, screw)).N["已領量"].Should().Be(10m);
            (await Inv.BalanceAsync(screw, _warehouse)).Should().Be(40m);
        }

        // ---- T-P22、T-P23、T-P46 ----

        /// <summary>T-P22：物料表改成停用後重算結果相同；沒有工令修改權的人 403。T-P23 (c)：重算後暫停再發放，多佔的退回。</summary>
        [Fact]
        public async Task TP22_InactiveBom_NoEditRight_AndHoldReleaseAdjusts()   // T-P22、T-P23 (c)
        {
            var w = await SetupAsync(legStock: 100);
            var wo = await WorkorderAsync(w.Table, 12);
            await ReleaseAsync(wo);
            (await MaterialAsync(wo, w.Leg)).N["已預留"].Should().Be(48m);
            await OkAsync(await _rig.PutAsync(Admin, w.Bom, new() { [(await _rig.KeysAsync(Bom))["狀態"]] = await _rig.OptionAsync(Bom, "狀態", "停用") }));
            await OkAsync(await _rig.PutAsync(Admin, wo, new() { [(await _rig.KeysAsync(R.Workorder))["工令數量"]] = 5 }));
            await OkAsync(await ActionAsync(wo, Recalc, _app.AsUser("sales01")), HttpStatusCode.Forbidden);
            await OkAsync(await ActionAsync(wo, Recalc));
            (await MaterialAsync(wo, w.Leg)).N.Should().Contain("應領量", 20m).And.Contain("已預留", 48m);

            await OkAsync(await MoveAsync(wo, "暫停"));
            await OkAsync(await MoveAsync(wo, "已發放"));
            (await MaterialAsync(wo, w.Leg)).N["已預留"].Should().Be(20m);
        }

        /// <summary>T-P23：另一張訂單先預留 20 時只預留得到 30、缺 18；關掉 inv-wo-reserve 後發放不預留。</summary>
        [Fact]
        public async Task TP23_OrderHolds20_AndDisabledEventReservesNothing()   // T-P23
        {
            var w = await SetupAsync(sales: true);
            var brace = await ItemAsync(Admin, "加固桌腳", supply: "外購");
            await Inv.OpeningAsync(_warehouse, brace, 50);
            var (quote, line) = await _rig.ApprovedQuoteAsync(brace, 20);
            var order = R.Id(await _rig.QuoteToOrderAsync(quote, line, 20));
            await _rig.MoveAsync(order, R.Order, "狀態", "已確認");
            (await OrderLineNumAsync(order, "已預留")).Should().Be(20m);

            var wo = await WorkorderAsync(w.Table, 12);
            await OkAsync(await EditMaterialsAsync(wo, (null, new() { ["品項"] = brace, ["應領量"] = 48 }, false)));
            await ReleaseAsync(wo);
            (await MaterialAsync(wo, brace)).N.Should().Contain("已預留", 30m).And.Contain("缺量", 18m);
            (await OrderLineNumAsync(order, "已預留")).Should().Be(20m, "訂單的預留不受影響");

            await SetEventActiveAsync("inv-wo-reserve", false);
            await Inv.OpeningAsync(_warehouse, w.Leg, 100);
            var quiet = await WorkorderAsync(w.Table, 12);
            await ReleaseAsync(quiet);
            ((await MaterialAsync(quiet, w.Leg)).N["已預留"] ?? 0m).Should().Be(0m);
        }

        /// <summary>T-P46 (b)(c)：還有 18 支沒領的工令完工釋放、改回生產中重新預留 18；取消前已預留 18，取消後 0。</summary>
        [Fact]
        public async Task TP46_ReopenReserves18_CancelReleases18()   // T-P46 (b)(c)
        {
            var w = await SetupAsync(legStock: 100);
            var wo = await WorkorderAsync(w.Table, 12);
            await ReleaseAsync(wo);
            var leg = await MaterialAsync(wo, w.Leg);
            var issue = await ConvertedAsync(wo, leg.Id, 30);
            await OkAsync(await PostIssueAsync(issue));
            (await MaterialAsync(wo, w.Leg)).N["已預留"].Should().Be(18m);
            await OkAsync(await MoveAsync(wo, "生產中"));
            await OkAsync(await MoveAsync(wo, "完工"));
            (await MaterialAsync(wo, w.Leg)).N["已預留"].Should().Be(0m);
            await OkAsync(await MoveAsync(wo, "生產中"));
            (await MaterialAsync(wo, w.Leg)).N["已預留"].Should().Be(18m);

            await OkAsync(await Inv.TransitionAsync(Admin, await Inv.GetAsync(InventoryRig.Id(issue)), "issue", "已取消"));
            await OkAsync(await MoveAsync(wo, "暫停"));
            (await MaterialAsync(wo, w.Leg)).N["已預留"].Should().Be(18m);
            await OkAsync(await MoveAsync(wo, "已取消"));
            (await MaterialAsync(wo, w.Leg)).N["已預留"].Should().Be(0m);
        }

        // ---- T-P58 ----

        /// <summary>T-P58 第 1、7 步：讀不到已預留與預留帳的人經 API、MCP 改品項、經 API 刪列都 409，訊息有換料步驟、沒有數量（MCP 本來就不能刪明細列）；明細同步保留有預留的列。</summary>
        [Fact]
        public async Task TP58_HiddenReserved_Mcp_Blocked_SyncKeepsReservedRow()   // T-P58 1、7
        {
            var w = await SetupAsync(legStock: 100);
            var wo = await WorkorderAsync(w.Table, 12);
            await ReleaseAsync(wo);
            var leg = await MaterialAsync(wo, w.Leg);
            var substitute = await ItemAsync(Admin, "替代桌腳");
            var m = await _rig.KeysAsync(Mat);
            HideField(m["已預留"], [.. GroupKeysOf(Planner)]);
            HideField(m["缺量"], [.. GroupKeysOf(Planner)]);

            async Task<Dictionary<string, object[]>> RowAsync(bool delete)
            {
                var row = (await _rig.GetAsync(wo)).GetProperty("details").GetProperty(Mat).EnumerateArray().Single(x => R.Id(x) == leg.Id);
                var input = new Dictionary<string, object?>
                {
                    ["id"] = leg.Id, ["rowVersion"] = row.GetProperty("rowVersion").GetString(),
                    ["values"] = delete ? new Dictionary<string, object>() : new() { [m["品項"]] = substitute }
                };
                if (delete) input["_delete"] = true;   // MCP 不收這個鍵（不能刪明細列），只有 API 帶
                return new() { [Mat] = [input] };
            }
            var planner = _app.AsUser(Planner);
            foreach (var delete in new[] { false, true })
            {
                var body = await OkAsync(await planner.PutAsJsonAsync($"{Base}/records/{wo}", new
                {
                    values = new Dictionary<string, object>(), rowVersion = (await _rig.GetAsync(wo)).GetProperty("rowVersion").GetString(), details = await RowAsync(delete)
                }), HttpStatusCode.Conflict);
                body.Should().Contain("AllocationSourceInUse").And.Contain("還有佔用，").And.Contain("按「重新預留」").And.NotContain("48");
            }

            Mcp.McpTestKit.EnsureUser(_app, Planner, u => { u.IsDemoAccount = false; u.MustChangePassword = false; });
            Mcp.McpTestKit.EnableMcp(_app);
            var token = Mcp.McpTestKit.IssueToken(_app, Planner, McpScopes.Join([McpScopes.BusinessRead, McpScopes.BusinessWrite])).Raw;
            await using (var mcp = await Mcp.McpTestKit.ConnectAsync(_app, token))
            {
                var args = new Dictionary<string, object?>
                {
                    ["recordId"] = wo, ["rowVersion"] = (await _rig.GetAsync(wo)).GetProperty("rowVersion").GetString(), ["idempotencyKey"] = "k-" + Guid.NewGuid().ToString("N"),
                    ["values"] = new Dictionary<string, object>(), ["details"] = await RowAsync(false)
                };
                var result = (await mcp.CallToolAsync("update_record", JsonSerializer.Deserialize<Dictionary<string, object?>>(JsonSerializer.Serialize(args)))).StructuredContent!.Value;
                result.TryGetProperty("error", out var error).Should().BeTrue(result.GetRawText());
                R.Text(error.GetRawText()).Should().Contain("重新預留").And.NotContain("48");
            }

            // 物料表明細被拿掉（出廠流程走不到，直接改庫）：同步不刪被預留帳指到的列（K-05 有下游就保留，D-83），列與預留都不變
            var bomLine = (await _rig.GetAsync(w.Bom)).GetProperty("details").GetProperty(BomLine)[1].GetProperty("id").GetInt64();
            _rig.Db(db => { db.Set<Record>().Single(x => x.Id == bomLine).DeleteFlag = true; return 0; });
            await OkAsync(await ActionAsync(wo, Recalc));
            var kept = await MaterialAsync(wo, w.Leg);
            kept.Id.Should().Be(leg.Id);
            kept.N.Should().Contain("應領量", 48m).And.Contain("已預留", 48m);
        }
    }
}

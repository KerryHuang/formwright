using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using DynamicModules.Application.Dynamic.OpsService.Scheduling;
using DynamicModules.Domain.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.WebAPITests.Ops;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using static DynamicModules.WebAPITests.Dynamic.InventoryRig;
using R = DynamicModules.WebAPITests.Dynamic.SalesRig;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// s2g4b：重新預留（手動動作，T-G31）、自動補預留（排程，T-G32）、有預留的訂單進變更中與再確認調預留（T-G36～T-G40）。
/// </summary>
public partial class BuiltinReservationTests
{
    private const string ReserveNow = "inv-order-reserve-now", Rereserve = "inv-order-rereserve", ShipToReturn = "inv-shipment-to-sreturn";

    private async Task UpdateEventAsync(string key, Action<JsonObject> change)
    {
        var current = JsonNode.Parse((await JsonOf(await _admin.GetAsync($"{Base}/events/{key}"))).GetRawText())!.AsObject();
        var input = new JsonObject
        {
            ["key"] = key, ["name"] = current["name"]!.DeepClone(), ["sourceModuleKey"] = current["sourceModuleKey"]!.DeepClone(),
            ["active"] = current["active"]!.DeepClone(), ["definition"] = current["definition"]!.DeepClone()
        };
        change(input);
        var res = await _admin.PutAsJsonAsync($"{Base}/events/{key}", input);
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
    }

    private async Task<HttpResponseMessage> EnterChangingAsync(long order, string reason = "客戶改量")
    {
        var current = await _sales.GetAsync(order);
        return await _admin.PutAsJsonAsync($"{Base}/records/{order}", new
        {
            values = new Dictionary<string, object> { [(await _sales.KeysAsync(R.Order))["狀態"]] = await _sales.OptionAsync(R.Order, "狀態", "變更中") },
            rowVersion = current.GetProperty("rowVersion").GetString(),
            amendReason = reason,
        });
    }

    private async Task EnterChangingOkAsync(long order)
    {
        var res = await EnterChangingAsync(order);
        res.StatusCode.Should().Be(HttpStatusCode.OK, await Body(res));
    }

    /// <summary>改訂單明細與表頭（變更中）；<paramref name="lines"/> 每項是 (列 Id 或 null 新增, 箱數或 null 刪除)。</summary>
    private async Task EditOrderAsync(long order, IEnumerable<(long? Line, decimal? Boxes)> lines, Dictionary<string, object>? header = null)
    {
        var current = await _sales.GetAsync(order);
        var ol = await _sales.KeysAsync(R.OrderLine);
        var existing = current.GetProperty("details").GetProperty(R.OrderLine).EnumerateArray().ToDictionary(Id);
        var rows = lines.Select(x => x switch
        {
            (null, { } boxes) => (object)new { values = new Dictionary<string, object> { [ol["品項"]] = _water, [ol["單位"]] = _box, [ol["數量"]] = boxes, [ol["單價"]] = 480 } },
            ({ } id, null) => new { id, values = new Dictionary<string, object>(), rowVersion = existing[id].GetProperty("rowVersion").GetString(), _delete = true },
            ({ } id, { } boxes) => new { id, values = new Dictionary<string, object> { [ol["數量"]] = boxes }, rowVersion = existing[id].GetProperty("rowVersion").GetString() },
            _ => throw new ArgumentException("列與箱數不能都空"),
        }).ToArray();
        var res = await _admin.PutAsJsonAsync($"{Base}/records/{order}", new
        {
            values = header ?? new Dictionary<string, object>(),
            details = new Dictionary<string, object[]> { [R.OrderLine] = rows },
            rowVersion = current.GetProperty("rowVersion").GetString()
        });
        res.StatusCode.Should().Be(HttpStatusCode.OK, await Body(res));
    }

    private async Task ReconfirmOkAsync(long order)
    {
        var res = await MoveOrderAsync(order, "已確認");
        res.StatusCode.Should().Be(HttpStatusCode.OK, await Body(res));
    }

    private async Task<List<long>> LinesOfAsync(long order) =>
        (await _sales.GetAsync(order)).GetProperty("details").GetProperty(R.OrderLine).EnumerateArray().Select(Id).OrderBy(x => x).ToList();

    private async Task<long> TwoLineOrderAsync(decimal first, decimal second, long shipWarehouse)
    {
        var order = await OrderAsync(first, shipWarehouse);
        var current = await _sales.GetAsync(order);
        var ol = await _sales.KeysAsync(R.OrderLine);
        var res = await _admin.PutAsJsonAsync($"{Base}/records/{order}", new
        {
            values = new Dictionary<string, object>(),
            details = new Dictionary<string, object[]>
            {
                [R.OrderLine] = [new { values = new Dictionary<string, object> { [ol["品項"]] = _water, [ol["單位"]] = _box, [ol["數量"]] = second, [ol["單價"]] = 480 } }]
            },
            rowVersion = current.GetProperty("rowVersion").GetString()
        });
        res.StatusCode.Should().Be(HttpStatusCode.OK, await Body(res));
        await ReconfirmOkAsync(order);
        return order;
    }

    private Task<HttpResponseMessage> RunActionAsync(HttpClient c, long order, string eventKey) =>
        c.PostAsync($"{Base}/records/{order}/actions/{eventKey}", null);

    private static List<string> ActionsOf(JsonElement record) =>
        record.TryGetProperty("actions", out var a) && a.ValueKind == JsonValueKind.Array
            ? a.EnumerateArray().Select(x => x.GetProperty("event").GetString()!).ToList()
            : [];

    private T Db<T>(Func<DynamicDbContext, T> read)
    {
        using var scope = _app.Services.CreateScope();
        return read(scope.ServiceProvider.GetRequiredService<DynamicDbContext>());
    }

    private async Task SetOrderDateAsync(long order, DateOnly date)
    {
        var field = (await _sales.KeysAsync(R.Order))["訂單日期"];
        await using var scope = _app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
        var record = await db.Set<Domain.Entities.Dynamic.Record>().SingleAsync(r => r.Id == order);
        var values = JsonNode.Parse(record.ValuesJson)!.AsObject();
        values[field] = date.ToString("yyyy-MM-dd");
        record.ValuesJson = values.ToJsonString();
        await db.SaveChangesAsync();
    }

    [Trait("Category", "Postgres")]
    public sealed class Amend : BuiltinReservationTests
    {
        // ---- T-G31 ----

        [Fact]
        public async Task TG31_ReserveAgain_AfterReturn_FillsShort_NoEditRight403()
        {
            await SetupAsync();
            var main = await WarehouseAsync("WH-A", "主倉");
            await _rig.OpeningAsync(main, _water, 300);
            var order = await ConfirmedOrderAsync(10, main);
            var shipment = await ShipAsync(order, 8, main);
            var keeper = _app.AsUser(Keeper);
            var line = Id((await _rig.GetAsync(Id(shipment))).GetProperty("details").GetProperty(_rig.Key("shipment-line")).EnumerateArray().First());
            var ret = await R.OkAsync(await keeper.PostAsJsonAsync(R.ConvertUrl(Id(shipment), ShipToReturn), new { lines = new[] { new { sourceLineId = line, quantity = 1m } } }));
            await _rig.TransitionOk(keeper, await _rig.GetAsync(Id(ret)), "sreturn", "已過帳");

            (await ReservedAsync()).Should().Be(48m, "銷退不自動補預留");
            (await LineNumAsync(order, "缺量")).Should().Be(1m, "未出 3 箱、已預留 2 箱");
            ActionsOf(await _sales.GetAsync(order)).Should().Contain(ReserveNow, "管理員有修改權，看得到按鈕");
            ActionsOf(await JsonOf(await keeper.GetAsync($"{Base}/records/{order}"))).Should().BeEmpty("倉管只能看訂單");

            var denied = await RunActionAsync(keeper, order, ReserveNow);
            denied.StatusCode.Should().Be(HttpStatusCode.Forbidden, await Body(denied));
            (await ReservedAsync()).Should().Be(48m);

            var done = await RunActionAsync(_admin, order, ReserveNow);
            done.StatusCode.Should().Be(HttpStatusCode.OK, await Body(done));
            (await ReservedAsync()).Should().Be(72m, "補到未出 3 箱");
            (await LineNumAsync(order, "缺量")).Should().Be(0m);

            (await RunActionAsync(_admin, order, ReserveNow)).StatusCode.Should().Be(HttpStatusCode.OK, "已補足再按不重複佔用");
            (await ReservedAsync()).Should().Be(72m);
        }

        [Fact]
        public async Task TG31_ReserveAgain_WrongStateOrUnknownAction_Rejected()
        {
            await SetupAsync();
            var main = await WarehouseAsync("WH-A", "主倉");
            await _rig.OpeningAsync(main, _water, 300);
            var draft = await OrderAsync(10, main);

            ActionsOf(await _sales.GetAsync(draft)).Should().BeEmpty("草稿不在 from");
            (await RunActionAsync(_admin, draft, ReserveNow)).StatusCode.Should().Be(HttpStatusCode.Conflict);
            (await RunActionAsync(_admin, draft, ReserveEvent)).StatusCode.Should().Be(HttpStatusCode.NotFound, "不是手動動作");
            (await RunActionAsync(_admin, draft, "no-such-event")).StatusCode.Should().Be(HttpStatusCode.NotFound);
            (await ReservedAsync()).Should().Be(0m);
        }

        // ---- T-G32 ----

        [Fact]
        public async Task TG32_AutoReserve_OffByDefault_WhenOn_EarlierOrderDateFirst()
        {
            await SetupAsync();
            var main = await WarehouseAsync("WH-A", "主倉");
            var today = DateOnly.FromDateTime(DateTime.Today);
            _app.Clock.Fixed = today.ToDateTime(new TimeOnly(7, 0));
            var later = await ConfirmedOrderAsync(10, main);
            var earlier = await ConfirmedOrderAsync(10, main);
            // 訂單日期直接寫資料庫：後確認的那張訂單日期較早，驗證排序先看訂單日期、不是確認先後
            await SetOrderDateAsync(later, today.AddDays(-1));
            await SetOrderDateAsync(earlier, today.AddDays(-3));
            (await ReservedAsync()).Should().Be(0m, "確認時沒有庫存");
            await _rig.OpeningAsync(main, _water, 240);

            var clock = new ManualClock(DateTimeOffset.UtcNow);
            var job = _app.Services.GetServices<IScheduledJob>().Single(j => j.Key == "event.schedule");
            var runner = SchedulerTestKit.Runner(_app, clock, [job]);
            await runner.EnsureJobsAsync(CancellationToken.None);
            await runner.TickAsync(CancellationToken.None);

            (await ReservedAsync()).Should().Be(0m, "出廠停用，排程不跑");
            Db(db => db.Set<EventScheduleRun>().AsNoTracking().Any(r => r.EventKey == Rereserve)).Should().BeFalse();

            await UpdateEventAsync(Rereserve, e => e["active"] = true);
            clock.Advance(TimeSpan.FromMinutes(16));
            await runner.TickAsync(CancellationToken.None);

            (await LineNumAsync(earlier, "已預留")).Should().Be(10m, "訂單日期早的先拿");
            ((await LineNumAsync(later, "已預留")) ?? 0m).Should().Be(0m);
            var run = Db(db => db.Set<EventScheduleRun>().AsNoTracking().Single(r => r.EventKey == Rereserve));
            (run.Result, run.Processed, run.Failed, run.LastRunDate).Should().Be((EventScheduleRun.Succeeded, 2, 0, today));

            await _rig.OpeningAsync(main, _water, 240);
            clock.Advance(TimeSpan.FromMinutes(16));
            await runner.TickAsync(CancellationToken.None);
            ((await LineNumAsync(later, "已預留")) ?? 0m).Should().Be(0m, "同一天只跑一次");
        }

        [Fact]
        public async Task TG32_AutoReserve_BeforeAt_DoesNotRun_SameDateFallsBackToConfirmOrder()
        {
            await SetupAsync();
            var main = await WarehouseAsync("WH-A", "主倉");
            var today = DateOnly.FromDateTime(DateTime.Today);
            _app.Clock.Fixed = today.ToDateTime(new TimeOnly(5, 0));
            var first = await ConfirmedOrderAsync(10, main);
            var second = await ConfirmedOrderAsync(10, main);
            await _rig.OpeningAsync(main, _water, 240);
            await UpdateEventAsync(Rereserve, e => e["active"] = true);

            var clock = new ManualClock(DateTimeOffset.UtcNow);
            var runner = SchedulerTestKit.Runner(_app, clock, [_app.Services.GetServices<IScheduledJob>().Single(j => j.Key == "event.schedule")]);
            await runner.EnsureJobsAsync(CancellationToken.None);
            await runner.TickAsync(CancellationToken.None);
            (await ReservedAsync()).Should().Be(0m, "還沒到 06:00");

            _app.Clock.Fixed = today.ToDateTime(new TimeOnly(6, 30));
            clock.Advance(TimeSpan.FromMinutes(16));
            await runner.TickAsync(CancellationToken.None);
            (await LineNumAsync(first, "已預留")).Should().Be(10m, "同一天的訂單，先確認的先拿");
            ((await LineNumAsync(second, "已預留")) ?? 0m).Should().Be(0m);
        }

        [Fact]
        public async Task TG32_Designer_ChangesScheduleTime_InvalidTime400_KeepsOrderByAndAmend()
        {
            await SetupAsync();
            await UpdateEventAsync(Rereserve, e => { e["active"] = true; e["definition"]!["trigger"]!["at"] = "07:30"; });

            var saved = (await JsonOf(await _admin.GetAsync($"{Base}/events/{Rereserve}"))).GetProperty("definition");
            saved.GetProperty("trigger").GetProperty("at").GetString().Should().Be("07:30");
            saved.GetProperty("trigger").GetProperty("orderBy").GetArrayLength().Should().Be(1);
            saved.GetProperty("amend").GetProperty("mode").GetString().Should().Be("resync");

            var current = JsonNode.Parse((await JsonOf(await _admin.GetAsync($"{Base}/events/{Rereserve}"))).GetRawText())!.AsObject();
            current["definition"]!["trigger"]!["at"] = "25:00";
            var bad = await _admin.PutAsJsonAsync($"{Base}/events/{Rereserve}", new JsonObject
            {
                ["key"] = Rereserve, ["name"] = current["name"]!.DeepClone(), ["sourceModuleKey"] = current["sourceModuleKey"]!.DeepClone(),
                ["active"] = true, ["definition"] = current["definition"]!.DeepClone()
            });
            bad.StatusCode.Should().Be(HttpStatusCode.BadRequest, await Body(bad));
        }

        // ---- T-G36、T-G40 ----

        [Fact]
        public async Task TG36_TG40_ResyncDeclared_EnterChanging200_ReservationKept_WithoutAmend409()
        {
            await SetupAsync();
            var main = await WarehouseAsync("WH-A", "主倉");
            await _rig.OpeningAsync(main, _water, 600);
            var order = await ConfirmedOrderAsync(10, main);

            await EnterChangingOkAsync(order);
            (await StatusOfAsync(order)).Should().Be(await _sales.OptionAsync(R.Order, "狀態", "變更中"));
            (await ReservedAsync()).Should().Be(240m, "進入變更中預留不動（U-06）");
            (await LineNumAsync(order, "已預留")).Should().Be(10m);

            await UpdateReserveEventAsync(e => e["definition"]!.AsObject().Remove("amend"));
            (await JsonOf(await _admin.GetAsync($"{Base}/events/{ReserveEvent}"))).GetProperty("definition").GetProperty("amend").GetProperty("mode").GetString()
                .Should().Be("resync", "變更調和由積木包定義，設計器沒帶就保留");
            // 拿掉宣告只能從積木包（這裡直接改資料庫模擬）
            await using (var scope = _app.Services.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
                var ev = await db.Set<ModuleEvent>().SingleAsync(x => x.Key == ReserveEvent);
                ev.Definition = ev.Definition with { Amend = null };
                await db.SaveChangesAsync();
            }
            var other = await ConfirmedOrderAsync(5, main);
            var blocked = await EnterChangingAsync(other);
            var body = await Body(blocked);
            blocked.StatusCode.Should().Be(HttpStatusCode.Conflict, body);
            body.Should().Contain("AmendNotSupported");
        }

        // ---- T-G37 ----

        [Fact]
        public async Task TG37_Reconfirm_AddMore_Reduce_Zero_DeleteLine_AddLine_SwitchWarehouse()
        {
            await SetupAsync();
            var taipei = await WarehouseAsync("WH-TP", "台北倉");
            var taichung = await WarehouseAsync("WH-TC", "台中倉");
            await _rig.OpeningAsync(taipei, _water, 1000);
            await _rig.OpeningAsync(taichung, _water, 1000);
            var order = await TwoLineOrderAsync(10, 5, taipei);
            var lines = await LinesOfAsync(order);
            (await ReservedAsync(taipei)).Should().Be(360m);

            async Task Step(IEnumerable<(long?, decimal?)> edits, Dictionary<string, object>? header = null)
            {
                await EnterChangingOkAsync(order);
                await EditOrderAsync(order, edits, header);
                await ReconfirmOkAsync(order);
            }

            await Step([(lines[0], 12m)]);
            (await ReservedAsync(taipei)).Should().Be(408m, "第 1 列 10 → 12 補 2 箱");

            await Step([(lines[0], 6m)]);
            (await ReservedAsync(taipei)).Should().Be(264m, "12 → 6 釋放 6 箱");

            await Step([(lines[0], 0m)]);
            (await ReservedAsync(taipei)).Should().Be(120m, "改 0 全釋放，只剩第 2 列");

            await Step([(lines[1], null)]);
            (await ReservedAsync(taipei)).Should().Be(0m, "刪無下游的列釋放，不被預留帳擋");

            await Step([(null, 4m)]);
            (await ReservedAsync(taipei)).Should().Be(96m, "加列新佔用");

            await Step([], new() { [(await _sales.KeysAsync(R.Order))["出貨倉"]] = taichung });
            (await ReservedAsync(taipei)).Should().Be(0m, "舊倉全釋放");
            (await ReservedAsync(taichung)).Should().Be(96m, "新倉重佔");

            var f = await _rig.F("reserve");
            var page = await JsonOf(await _admin.GetAsync($"{Base}/modules/{Reserve}/records/paged?currentPage=1&pagesSize=200"));
            var releaseKind = await _sales.OptionAsync(Reserve, "類型", "釋放");
            var releases = page.GetProperty("items").EnumerateArray().Where(x => Num(x, f[ReserveQty]) < 0).ToList();
            releases.Should().NotBeEmpty().And.OnlyContain(x => x.GetProperty("values").GetProperty(f["類型"]).GetString() == releaseKind,
                "釋放列套 releaseSet 的類型＝釋放");
        }

        // ---- T-G38 ----

        [Fact]
        public async Task TG38_RejectMode_ReconfirmShort_Fails_StaysChanging_AmendmentOpen()
        {
            await SetupAsync();
            var main = await WarehouseAsync("WH-A", "主倉");
            await _rig.OpeningAsync(main, _water, 300);
            await UpdateReserveEventAsync(e => e["definition"]!["effects"]![0]!["onShort"] = "reject");
            var order = await ConfirmedOrderAsync(10, main);
            await EnterChangingOkAsync(order);
            await EditOrderAsync(order, [((await LinesOfAsync(order))[0], 20m)]);

            var res = await MoveOrderAsync(order, "已確認");

            var body = await Body(res);
            res.StatusCode.Should().Be(HttpStatusCode.Conflict, body);
            body.Should().Contain("AllocationShort");
            (await StatusOfAsync(order)).Should().Be(await _sales.OptionAsync(R.Order, "狀態", "變更中"));
            Db(db => db.Set<RecordAmendment>().AsNoTracking().Single(a => a.RecordId == order).ClosedTime).Should().BeNull("變更紀錄未結束");
            (await ReservedAsync()).Should().Be(240m, "整筆回滾");
        }

        // ---- T-G39 ----

        [Fact]
        public async Task TG39_ShipWhileChanging_ReleasesAsUsual_ReconfirmTargetsNewOpenQty()
        {
            await SetupAsync();
            var main = await WarehouseAsync("WH-A", "主倉");
            await _rig.OpeningAsync(main, _water, 600);
            var order = await ConfirmedOrderAsync(10, main);
            var keeper = _app.AsUser(Keeper);
            var converted = await keeper.PostAsJsonAsync(R.ConvertUrl(order, Conversion), new
            {
                values = new Dictionary<string, object> { [(await _rig.F("shipment"))["出庫倉"]] = main },
                lines = new[] { new { sourceLineId = await _sales.FirstOrderLineAsync(order), quantity = 8m } }
            });
            var shipment = Id(await R.OkAsync(converted));
            await EnterChangingOkAsync(order);

            await _rig.TransitionOk(keeper, await _rig.GetAsync(shipment), "shipment", "已出貨");
            (await ReservedAsync()).Should().Be(48m, "變更中過帳照常釋放 192");

            await EditOrderAsync(order, [((await LinesOfAsync(order))[0], 12m)]);
            await ReconfirmOkAsync(order);
            (await ReservedAsync()).Should().Be(96m, "新目標＝12 − 已出 8 ＝ 4 箱");
            (await LineNumAsync(order, "缺量")).Should().Be(0m);
        }
    }
}

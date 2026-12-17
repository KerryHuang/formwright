using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using static DynamicModules.WebAPITests.Dynamic.InventoryRig;
using R = DynamicModules.WebAPITests.Dynamic.SalesRig;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// s2g2 銷貨與採購退回（設計 2026-12-03-inventory-enhancement-design.md §7、§12.3；驗收 T-G12～T-G19）：
/// 退回轉換、退回量兩道守衛（轉換剩餘量、檢查 inv-*-within-source）、退回回寫已出貨量／已進貨量（履約多來源 C-11）、
/// 上游唯讀守衛第 5 種、退回單客戶／供應商和原單一致（header.same，C-18）、手動挑選原單明細（C-14）。
/// </summary>
public partial class BuiltinTraceTotalTests
{
    private const string ShipToReturn = "inv-shipment-to-sreturn", ReceiptToReturn = "inv-receipt-to-preturn", PoToReceipt = "inv-po-to-receipt";

    private static async Task<long> FirstLineAsync(InventoryRig rig, long header, string lineCode) =>
        Id((await rig.GetAsync(header)).GetProperty("details").GetProperty(rig.Key(lineCode)).EnumerateArray().OrderBy(Id).First());

    /// <summary>來源單據（出貨單或進貨單）第 1 列轉退回 <paramref name="qty"/>；回傳原始回應。</summary>
    private static async Task<HttpResponseMessage> ReturnByConversionAsync(HttpClient c, InventoryRig rig, long source, string sourceLine, string conversion, decimal qty) =>
        await c.PostAsJsonAsync(R.ConvertUrl(source, conversion), new { lines = new[] { new { sourceLineId = await FirstLineAsync(rig, source, sourceLine), quantity = qty } } });

    /// <summary>手動新增退回單：表頭往來對象與倉庫、一列挑原單明細 <paramref name="sourceLine"/>（其餘照 derive 帶入）。</summary>
    private static async Task<HttpResponseMessage> ReturnByPickAsync(HttpClient c, InventoryRig rig, string code, string partnerLabel, long partner,
        string whLabel, long warehouse, string pickLabel, long sourceLine, decimal qty)
    {
        var h = await rig.F(code);
        var l = await rig.F($"{code}-line");
        return await c.PostAsJsonAsync($"{Base}/modules/{rig.Key(code)}/records", new
        {
            values = new Dictionary<string, object> { [h[partnerLabel]] = partner, [h[whLabel]] = warehouse },
            details = new Dictionary<string, object[]>
            {
                [rig.Key($"{code}-line")] = [new { values = new Dictionary<string, object> { [l[pickLabel]] = sourceLine, [l["數量"]] = qty } }]
            }
        });
    }

    /// <summary>訂單 <paramref name="qty"/>、全數出貨過帳；回傳（訂單 Id、訂單列、出貨單 Id）。</summary>
    private async Task<(long Order, long Line, long Shipment)> ShippedOrderAsync(Setup s, decimal qty)
    {
        var (order, line) = await OrderAsync(s, qty);
        var shipment = await ShipAsync(s, R.Id(order), line, qty);
        return (R.Id(order), line, Id(shipment));
    }

    private async Task<string?> OrderStatusAsync(long order) => Str(await _sales.GetAsync(order), (await _sales.KeysAsync(R.Order))["狀態"]);

    /// <summary>把模組某欄位的可篩選、可排序關掉（欄位沒有索引），其餘照原設定存回。</summary>
    private async Task UnindexAsync(InventoryRig rig, string code, string label)
    {
        var key = (await rig.F(code))[label];
        var module = JsonNode.Parse(await (await _admin.GetAsync($"{Base}/modules/{rig.Key(code)}")).Content.ReadAsStringAsync())!;
        var (block, field) = module["blocks"]!.AsArray()
            .SelectMany(b => b!["fields"]!.AsArray().Select(f => (Block: b, Field: f!)))
            .Single(x => (string?)x.Field["key"] == key);
        var config = field["config"]!.DeepClone();
        config["isFilterable"] = false;
        config["isSortable"] = false;
        var put = await _admin.PutAsJsonAsync($"{Base}/fields/{field["id"]!.GetValue<long>()}", new
        {
            type = field["type"]!.GetValue<string>(), label = field["label"]!.DeepClone(), config, blockId = block!["id"]!.GetValue<long>()
        });
        put.StatusCode.Should().Be(HttpStatusCode.OK, await put.Content.ReadAsStringAsync());
    }

    /// <summary>在模組流程加一條 <paramref name="from"/> → <paramref name="to"/> 的轉移（群組沿用第一條轉移的），其餘照原設定存回。</summary>
    private async Task AddTransitionAsync(InventoryRig rig, string code, string from, string to)
    {
        var url = $"{Base}/modules/{rig.Key(code)}/workflow";
        var wf = JsonNode.Parse(await (await _admin.GetAsync(url)).Content.ReadAsStringAsync())!;
        var transitions = wf["transitions"]!.AsArray();
        var added = transitions[0]!.DeepClone();
        added["from"] = long.Parse((await rig.Opt(code, "狀態", from))["opt_".Length..]);
        added["to"] = long.Parse((await rig.Opt(code, "狀態", to))["opt_".Length..]);
        transitions.Add(added);
        var put = await _admin.PutAsync(url, new StringContent(wf.ToJsonString(), Encoding.UTF8, "application/json"));
        put.StatusCode.Should().Be(HttpStatusCode.OK, await put.Content.ReadAsStringAsync());
    }

    // ---- 採購退回（T-G16、T-G18 第 4 步、T-G19） ----

    private sealed record PoSetup(InventoryRig Rig, long Main, long Item, long Supplier, long Po, long PoLine);

    private async Task<PoSetup> ConfirmedPoAsync(InventoryRig rig, decimal qty, bool withInventory = true)
    {
        var main = withInventory ? await rig.WarehouseAsync("WH-A", "主倉") : 0;
        var supplier = await rig.SupplierAsync("晨曦供應");
        var item = await rig.ItemAsync("六角螺絲", price: 10);
        var po = await rig.ConfirmPoAsync(_admin, await rig.PoDraftAsync(supplier, item, qty), _admin, "admin");
        return new PoSetup(rig, main, item, supplier, Id(po), Id(po.GetProperty("details").GetProperty(rig.Key("po-line"))[0]));
    }

    private async Task<decimal?> ReceivedAsync(PoSetup p) =>
        Num((await p.Rig.GetAsync(p.Po)).GetProperty("details").GetProperty(p.Rig.Key("po-line"))[0], (await p.Rig.F("po-line"))["已進貨量"]);

    private async Task<decimal> PoRemainingAsync(PoSetup p)
    {
        var res = await _admin.GetAsync($"{Base}/records/{p.Po}/conversions");
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        return (await JsonOf(res)).EnumerateArray().Single(x => x.GetProperty("key").GetString() == PoToReceipt)
            .GetProperty("lines").EnumerateArray().Single(l => l.GetProperty("lineId").GetInt64() == p.PoLine).GetProperty("remaining").GetDecimal();
    }

    private async Task<long> ReceiveAsync(PoSetup p, decimal qty)
    {
        var keeper = _app.AsUser(Keeper);
        var receipt = await R.OkAsync(await _admin.PostAsJsonAsync(R.ConvertUrl(p.Po, PoToReceipt), new
        {
            values = new Dictionary<string, object> { [(await p.Rig.F("receipt"))["入庫倉"]] = p.Main },
            lines = new[] { new { sourceLineId = p.PoLine, quantity = qty } }
        }));
        await p.Rig.TransitionOk(keeper, await p.Rig.GetAsync(Id(receipt)), "receipt", "已過帳");
        return Id(receipt);
    }

    private async Task EnterChangingAsync(long order, string reason)
    {
        var current = await _sales.GetAsync(order);
        var enter = await _admin.PutAsJsonAsync($"{Base}/records/{order}", new
        {
            values = new Dictionary<string, object> { [(await _sales.KeysAsync(R.Order))["狀態"]] = await _sales.OptionAsync(R.Order, "狀態", "變更中") },
            rowVersion = current.GetProperty("rowVersion").GetString(),
            amendReason = reason,
        });
        enter.StatusCode.Should().Be(HttpStatusCode.OK, await BodyOf(enter));
        (await OrderStatusAsync(order)).Should().Be(await _sales.OptionAsync(R.Order, "狀態", "變更中"));
    }

    [Trait("Category", "Postgres")]
    public sealed class Returns1 : BuiltinTraceTotalTests
    {
        [Fact]
        public async Task TG12_SalesReturnPosted_DeliveredDrops_RemainingBack_StockBack()   // T-G12
        {
            var s = await OpenAsync(inventory: true);
            var rig = s.Rig!;
            var keeper = _app.AsUser(Keeper);
            var (order, line, shipment) = await ShippedOrderAsync(s, 10);
            (await OrderStatusAsync(order)).Should().Be(await _sales.OptionAsync(R.Order, "狀態", "已出貨"));

            var ret = await R.OkAsync(await ReturnByConversionAsync(keeper, rig, shipment, "shipment-line", ShipToReturn, 3));
            var h = await rig.F("sreturn");
            var l = await rig.F("sreturn-line");
            Ref(ret, h["原出貨單"]).Should().Be(shipment);
            Ref(ret, h["客戶"]).Should().Be(s.Customer);
            Ref(ret, h["入庫倉"]).Should().Be(s.Main, "入庫倉預設原出貨倉");
            var retLine = (await rig.GetAsync(Id(ret))).GetProperty("details").GetProperty(rig.Key("sreturn-line"))[0];
            Ref(retLine, l["來源訂單明細"]).Should().Be(line, "整合欄位 derivedFrom：隨原出貨明細帶出訂單明細");
            Ref(retLine, l["品項"]).Should().Be(s.A100);
            (await LineQtyAsync(order, "已出貨量")).Should().Be(10m, "草稿不計");

            await rig.TransitionOk(keeper, await rig.GetAsync(Id(ret)), "sreturn", "已過帳");
            (await LineQtyAsync(order, "已出貨量")).Should().Be(7m, "已出貨量是淨額：出貨 10 − 銷退 3");
            (await RemainingAsync(order, line)).Should().Be(3m, "fulfills 佔量把銷退算成負的其他來源");
            (await rig.BalanceAsync(s.A100, s.Main)).Should().Be(3m, "期初 10 − 出貨 10 ＋ 銷退 3");
            (await OrderStatusAsync(order)).Should().Be(await _sales.OptionAsync(R.Order, "狀態", "已確認"), "已出貨量不足，自動轉移退回已確認（s2e §4.9）");
        }

        [Fact]
        public async Task TG13_OverReturn_ConversionRemaining400_Pick409_ToleranceRaisedStillCheck400_CancelledNotCounted()   // T-G13
        {
            var s = await OpenAsync(inventory: true);
            var rig = s.Rig!;
            var keeper = _app.AsUser(Keeper);
            var (_, _, shipment) = await ShippedOrderAsync(s, 10);
            var draft = await R.OkAsync(await ReturnByConversionAsync(keeper, rig, shipment, "shipment-line", ShipToReturn, 3));   // 已退 3（草稿）

            // 1. 轉換剩餘量 7：再轉 8 → 轉換時就擋（400 lines[0].quantity，偏差：設計寫 409；寫入後的 409 ConversionOverSource 見第 2 步）
            var over = await ReturnByConversionAsync(keeper, rig, shipment, "shipment-line", ShipToReturn, 8);
            var overBody = await BodyOf(over);
            over.StatusCode.Should().Be(HttpStatusCode.BadRequest, overBody);
            overBody.Should().Contain("轉換數量超過剩餘量");

            // 2. 手動挑選 8：寫入後的轉換數量階段（Order 9，帳本依明細追溯計入手選列）先於檢查擋下 → 409（偏差：設計寫 400）
            var shipLine = await FirstLineAsync(rig, shipment, "shipment-line");
            var picked = await ReturnByPickAsync(keeper, rig, "sreturn", "客戶", s.Customer, "入庫倉", s.Main, "原出貨明細", shipLine, 8);
            picked.StatusCode.Should().Be(HttpStatusCode.Conflict, await BodyOf(picked));

            // 3. 設計器把退回轉換比例改 10%（上限 11）：轉換放行 3＋8，檢查 inv-sreturn-within-source 擋 → 400
            await ToleranceKit.SetAsync(_admin, ShipToReturn, 10);
            var raised = await ReturnByConversionAsync(keeper, rig, shipment, "shipment-line", ShipToReturn, 8);
            var body = await BodyOf(raised);
            raised.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
            body.Should().Contain("退回量 11 超過原單數量 10");
            // 手動挑選同樣被檢查擋
            var pickedRaised = await ReturnByPickAsync(keeper, rig, "sreturn", "客戶", s.Customer, "入庫倉", s.Main, "原出貨明細", shipLine, 8);
            (await BodyOf(pickedRaised)).Should().Contain("退回量 11 超過原單數量 10");

            // 已取消的退回不計（檢查排除表頭在取消類狀態的列）：取消草稿 3 後可退滿 10
            await rig.TransitionOk(keeper, await rig.GetAsync(Id(draft)), "sreturn", "已取消");
            var full = await ReturnByConversionAsync(keeper, rig, shipment, "shipment-line", ShipToReturn, 10);
            full.StatusCode.Should().Be(HttpStatusCode.Created, await BodyOf(full));
        }

        [Fact]
        public async Task TG14_ShipmentWithLiveReturn_CannotCancel_ThenCancelReturn_ThenAllowed()   // T-G14
        {
            var s = await OpenAsync(inventory: true);
            var rig = s.Rig!;
            var keeper = _app.AsUser(Keeper);
            var manager = _app.AsUser(Manager);
            var (_, _, shipment) = await ShippedOrderAsync(s, 10);
            var ret = await R.OkAsync(await ReturnByConversionAsync(keeper, rig, shipment, "shipment-line", ShipToReturn, 3));

            var blocked = await rig.TransitionAsync(manager, await rig.GetAsync(shipment), "shipment", "已取消");
            blocked.StatusCode.Should().Be(HttpStatusCode.Conflict, await BodyOf(blocked));

            await rig.TransitionOk(keeper, await rig.GetAsync(Id(ret)), "sreturn", "已取消");
            await rig.TransitionOk(manager, await rig.GetAsync(shipment), "shipment", "已取消");
        }

        [Fact]
        public async Task TG15_CompletedOrder_ReturnPost409_ReopenThenPostOk_StaysConfirmed()   // T-G15（U-01）
        {
            var s = await OpenAsync(inventory: true);
            var rig = s.Rig!;
            var keeper = _app.AsUser(Keeper);
            var (order, _, shipment) = await ShippedOrderAsync(s, 10);
            await _sales.MoveAsync(order, R.Order, "狀態", "已完成");
            var orderNo = Str(await _sales.GetAsync(order), (await _sales.KeysAsync(R.Order))["訂單號"])!;
            var ret = await R.OkAsync(await ReturnByConversionAsync(keeper, rig, shipment, "shipment-line", ShipToReturn, 3));

            var locked = await rig.TransitionAsync(keeper, await rig.GetAsync(Id(ret)), "sreturn", "已過帳");
            var body = await BodyOf(locked);
            locked.StatusCode.Should().Be(HttpStatusCode.Conflict, body);
            body.Should().Contain("上游單據已結案：").And.Contain(orderNo).And.Contain("已出貨量");
            (await LineQtyAsync(order, "已出貨量")).Should().Be(10m);

            await _sales.MoveAsync(order, R.Order, "狀態", "已確認", _app.AsUser(Manager));
            await rig.TransitionOk(keeper, await rig.GetAsync(Id(ret)), "sreturn", "已過帳");
            (await LineQtyAsync(order, "已出貨量")).Should().Be(7m);
            (await OrderStatusAsync(order)).Should().Be(await _sales.OptionAsync(R.Order, "狀態", "已確認"));
        }

        [Fact]
        public async Task TG17_ReturnThenTolerance_NetIs95_ReduceTo91Ok_90Conflict()   // T-G17（§12.3 減量下限讀含退回的佔量）
        {
            var s = await OpenAsync(inventory: true);
            var rig = s.Rig!;
            var keeper = _app.AsUser(Keeper);
            await rig.OpeningAsync(s.Main, s.A100, 200);
            var (o, line) = await OrderAsync(s, 100, tolerance: 5);
            var order = R.Id(o);
            var shipment = Id(await ShipAsync(s, order, line, 105));
            var ret = await R.OkAsync(await ReturnByConversionAsync(keeper, rig, shipment, "shipment-line", ShipToReturn, 10));
            await rig.TransitionOk(keeper, await rig.GetAsync(Id(ret)), "sreturn", "已過帳");

            (await LineQtyAsync(order, "已出貨量")).Should().Be(95m, "淨額 105 − 10");
            (await OrderStatusAsync(order)).Should().Be(await _sales.OptionAsync(R.Order, "狀態", "已確認"));
            await EnterChangingAsync(order, "客戶退貨後減量");   // 有預留事實，減量走變更中（s2g4 §12）
            (await SetLineAsync(_admin, order, "數量", 91)).StatusCode.Should().Be(HttpStatusCode.OK, "91 × 1.05 = 95.55 ≥ 95");
            var below = await SetLineAsync(_admin, order, "數量", 90);
            below.StatusCode.Should().Be(HttpStatusCode.Conflict, await BodyOf(below));
        }

        [Fact]
        public async Task TG17_InChanging_ReduceTo91Ok_90Conflict_DataUnchanged()   // T-G17 §12.3 指定的變更流程（審查 S1）
        {
            var s = await OpenAsync(inventory: true);
            var rig = s.Rig!;
            var keeper = _app.AsUser(Keeper);
            await rig.OpeningAsync(s.Main, s.A100, 200);
            var (o, line) = await OrderAsync(s, 100, tolerance: 5);
            var order = R.Id(o);
            var shipment = Id(await ShipAsync(s, order, line, 105));
            var ret = await R.OkAsync(await ReturnByConversionAsync(keeper, rig, shipment, "shipment-line", ShipToReturn, 10));
            await rig.TransitionOk(keeper, await rig.GetAsync(Id(ret)), "sreturn", "已過帳");

            await EnterChangingAsync(order, "客戶退貨後減量");

            (await SetLineAsync(_admin, order, "數量", 91)).StatusCode.Should().Be(HttpStatusCode.OK, "91 × 1.05 = 95.55 ≥ 淨額 95");
            var below = await SetLineAsync(_admin, order, "數量", 90);
            below.StatusCode.Should().Be(HttpStatusCode.Conflict, await BodyOf(below));
            (await LineQtyAsync(order, "數量")).Should().Be(91m, "被擋後資料不變");
            (await LineQtyAsync(order, "已出貨量")).Should().Be(95m);
            (await OrderStatusAsync(order)).Should().Be(await _sales.OptionAsync(R.Order, "狀態", "變更中"));
        }
    }

    [Trait("Category", "Postgres")]
    public sealed class Returns2 : BuiltinTraceTotalTests
    {
        [Fact]
        public async Task TG18_ReturnCustomerMustMatchSource_PickMismatch400_EditMismatch400_ShippedSourceReadOnly()   // T-G18（C-18）
        {
            var s = await OpenAsync(inventory: true);
            var rig = s.Rig!;
            var keeper = _app.AsUser(Keeper);
            var other = await PartnerAsync(_admin, "遠岫貿易");
            var (_, _, shipment) = await ShippedOrderAsync(s, 10);
            var shipLine = await FirstLineAsync(rig, shipment, "shipment-line");
            var h = await rig.F("sreturn");

            // 1. 手動挑選別家客戶的出貨明細 → 400
            var picked = await ReturnByPickAsync(keeper, rig, "sreturn", "客戶", other, "入庫倉", s.Main, "原出貨明細", shipLine, 1);
            var body = await BodyOf(picked);
            picked.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
            body.Should().Contain("不能選為原出貨明細", "s3c3 K-07：挑選條件比對本單客戶（linePick.match），先於表頭一致（header.same）擋下");
            // 同客戶手動挑選可以，並照 derive 帶入品項
            var ok = await R.OkAsync(await ReturnByPickAsync(keeper, rig, "sreturn", "客戶", s.Customer, "入庫倉", s.Main, "原出貨明細", shipLine, 1));
            Ref((await rig.GetAsync(Id(ok))).GetProperty("details").GetProperty(rig.Key("sreturn-line"))[0], (await rig.F("sreturn-line"))["品項"]).Should().Be(s.A100);

            // 2. 經轉換建立的退回單改客戶 → 400，錯誤掛在客戶欄位。客戶是退回明細挑選條件（linePick.match）的依據，#516 平台重驗先擋
            //    （明細的原出貨明細不再符合）；套件 header.same 的「必須和原單相同」由 IntegrationConversionHeaderSameTests.HeaderSame_TargetMismatch400_*（平台）
            //    與本檔 T-G18 第 4 步（採退手動挑別家供應商的進貨明細，沒有 match、由套件 header.same 擋）覆蓋
            var ret = await rig.GetAsync(Id(await R.OkAsync(await ReturnByConversionAsync(keeper, rig, shipment, "shipment-line", ShipToReturn, 2))));
            var edit = await keeper.PutAsJsonAsync($"{Base}/records/{Id(ret)}", new
            {
                values = new Dictionary<string, object> { [h["客戶"]] = other }, rowVersion = ret.GetProperty("rowVersion").GetString()
            });
            body = await BodyOf(edit);
            edit.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
            (await JsonOf(edit)).GetProperty("errors").TryGetProperty(h["客戶"], out _).Should().BeTrue(body);
            body.Should().Contain("不再符合挑選條件");

            // 3. 原單有未取消退回時改客戶：內建出貨單已出貨是唯讀，先被唯讀擋下（409 HeaderSameLocked 由 IntegrationConversionTests.HeaderSame_* 以可編輯原單驗）
            var sh = await rig.F("shipment");
            var shipped = await rig.GetAsync(shipment);
            var change = await _admin.PutAsJsonAsync($"{Base}/records/{shipment}", new
            {
                values = new Dictionary<string, object> { [sh["客戶"]] = other }, rowVersion = shipped.GetProperty("rowVersion").GetString()
            });
            change.IsSuccessStatusCode.Should().BeFalse(await BodyOf(change));
            // 設計器整份存回轉換（沒改 same）時保留 header.same
            var conversion = await ToleranceKit.ConversionAsync(_admin, ShipToReturn);
            (await _admin.PutAsync($"{Base}/conversions/{ShipToReturn}", new StringContent(conversion.ToJsonString(), Encoding.UTF8, "application/json")))
                .StatusCode.Should().Be(HttpStatusCode.OK);
            // 驗確切欄位集合（第四輪建議 2）：銷退客戶的 header.same 宣告仍在，不只筆數
            (await ToleranceKit.ConversionAsync(_admin, ShipToReturn))["definition"]!["header"]!["same"]!.AsArray().Select(n => $"f_{(long)n!}")
                .Should().BeEquivalentTo([h["客戶"], h["幣別"]], "設計器存檔保留 header.same（客戶與幣別）");
        }

        [Fact]
        public async Task CancelledReturn_NotCounted_EvenWhenHeaderStatusHasNoIndex()   // 審查 M5
        {
            var s = await OpenAsync(inventory: true);
            var rig = s.Rig!;
            var keeper = _app.AsUser(Keeper);
            await UnindexAsync(rig, "sreturn", "狀態");
            var (_, _, shipment) = await ShippedOrderAsync(s, 10);
            var cancelled = await R.OkAsync(await ReturnByConversionAsync(keeper, rig, shipment, "shipment-line", ShipToReturn, 3));
            await rig.TransitionOk(keeper, await rig.GetAsync(Id(cancelled)), "sreturn", "已取消");

            // 取消的 3 不計：退滿 10 並過帳都過得了檢查 inv-sreturn-within-source
            var full = await R.OkAsync(await ReturnByConversionAsync(keeper, rig, shipment, "shipment-line", ShipToReturn, 10));
            await rig.TransitionOk(keeper, await rig.GetAsync(Id(full)), "sreturn", "已過帳");
            // 沒取消的照算：比例放寬到 10% 後再轉 1，檢查仍擋（11 > 10）
            await ToleranceKit.SetAsync(_admin, ShipToReturn, 10);
            var over = await ReturnByConversionAsync(keeper, rig, shipment, "shipment-line", ShipToReturn, 1);
            var body = await BodyOf(over);
            over.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
            body.Should().Contain("退回量 11 超過原單數量 10");
        }

        [Fact]
        public async Task RestoringCancelledReturn_RechecksItsLines_OverReturnBlocked()   // 審查 M2
        {
            var s = await OpenAsync(inventory: true);
            var rig = s.Rig!;
            var keeper = _app.AsUser(Keeper);
            await AddTransitionAsync(rig, "sreturn", "已取消", "草稿");
            await ToleranceKit.SetAsync(_admin, ShipToReturn, 10);   // 轉換剩餘量放寬到 11，只剩檢查這道
            var (_, _, shipment) = await ShippedOrderAsync(s, 10);
            var first = await R.OkAsync(await ReturnByConversionAsync(keeper, rig, shipment, "shipment-line", ShipToReturn, 3));
            await rig.TransitionOk(keeper, await rig.GetAsync(Id(first)), "sreturn", "已取消");
            await R.OkAsync(await ReturnByConversionAsync(keeper, rig, shipment, "shipment-line", ShipToReturn, 8));

            // 只改表頭狀態把取消的 3 還原：明細沒寫入，仍要重驗明細的退回量檢查（3 ＋ 8 ＝ 11 > 10）
            var restored = await rig.TransitionAsync(keeper, await rig.GetAsync(Id(first)), "sreturn", "草稿");
            var body = await BodyOf(restored);
            restored.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
            body.Should().Contain("退回量 11 超過原單數量 10");
            Str(await rig.GetAsync(Id(first)), (await rig.F("sreturn"))["狀態"]).Should().Be(await rig.Opt("sreturn", "狀態", "已取消"), "被擋後整筆回滾");
        }

        [Fact]
        public async Task CancellingHeader_DoesNotRecheckLines_LowerBoundCheckCannotBlockCancel()   // 審查 N1（主控裁決 fix2：只在還原時重驗）
        {
            var s = await OpenAsync(inventory: true);
            var rig = s.Rig!;
            var keeper = _app.AsUser(Keeper);
            // 銷退明細加「每張至少一列」的下限檢查（依表頭分組 count ≥ 1）
            var module = JsonNode.Parse(await (await _admin.GetAsync($"{Base}/modules/{rig.Key("sreturn-line")}")).Content.ReadAsStringAsync())!;
            var detailId = module["blocks"]!.AsArray().SelectMany(b => b!["fields"]!.AsArray())
                .Single(f => (string?)f!["config"]?["relation"] == "detail")!["id"]!.GetValue<long>();
            var created = await _admin.PostAsJsonAsync($"{Base}/checks", new
            {
                key = "sreturn-at-least-one-line", name = new Dictionary<string, string> { ["zh-TW"] = "至少一列" }, moduleKey = rig.Key("sreturn-line"), active = true,
                definition = new Dictionary<string, object>
                {
                    ["function"] = "count", ["groupBy"] = new[] { detailId }, ["assert"] = new { op = "gte", limit = new { @const = 1 } },
                    ["message"] = new Dictionary<string, string> { ["zh-TW"] = "每張至少一列" }
                }
            });
            created.StatusCode.Should().Be(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());

            var (_, _, shipment) = await ShippedOrderAsync(s, 10);
            var draft = await R.OkAsync(await ReturnByConversionAsync(keeper, rig, shipment, "shipment-line", ShipToReturn, 3));
            var cancel = await rig.TransitionAsync(keeper, await rig.GetAsync(Id(draft)), "sreturn", "已取消");
            cancel.StatusCode.Should().Be(HttpStatusCode.OK, await BodyOf(cancel));
            Str(await rig.GetAsync(Id(draft)), (await rig.F("sreturn"))["狀態"]).Should().Be(await rig.Opt("sreturn", "狀態", "已取消"));
        }

        [Fact]
        public async Task TG16_PurchaseReturn_ReceivedDrops_RemainingBack_ClosedPoStillPostable()   // T-G16（D-10）
        {
            var p = await ConfirmedPoAsync(await InventoryRig.OpenAsync(_admin), 100);
            var keeper = _app.AsUser(Keeper);
            var receipt = await ReceiveAsync(p, 100);
            (await ReceivedAsync(p)).Should().Be(100m);

            var ret = await R.OkAsync(await ReturnByConversionAsync(keeper, p.Rig, receipt, "receipt-line", ReceiptToReturn, 20));
            var h = await p.Rig.F("preturn");
            Ref(ret, h["供應商"]).Should().Be(p.Supplier);
            Ref(ret, h["出庫倉"]).Should().Be(p.Main);
            Ref((await p.Rig.GetAsync(Id(ret))).GetProperty("details").GetProperty(p.Rig.Key("preturn-line"))[0], (await p.Rig.F("preturn-line"))["來源採購明細"])
                .Should().Be(p.PoLine);
            await p.Rig.TransitionOk(keeper, await p.Rig.GetAsync(Id(ret)), "preturn", "已過帳");
            (await ReceivedAsync(p)).Should().Be(80m);
            (await PoRemainingAsync(p)).Should().Be(20m, "fulfills 佔量把採退算成負的其他來源");
            (await p.Rig.BalanceAsync(p.Item, p.Main)).Should().Be(80m);

            // 採購單已結案（唯讀、不鎖下游）：採退照常過帳，採購單維持已結案
            await p.Rig.TransitionOk(_admin, await p.Rig.GetAsync(p.Po), "po", "已結案");
            var more = await R.OkAsync(await ReturnByConversionAsync(keeper, p.Rig, receipt, "receipt-line", ReceiptToReturn, 10));
            await p.Rig.TransitionOk(keeper, await p.Rig.GetAsync(Id(more)), "preturn", "已過帳");
            (await ReceivedAsync(p)).Should().Be(70m);
            Str(await p.Rig.GetAsync(p.Po), (await p.Rig.F("po"))["狀態"]).Should().Be(await p.Rig.Opt("po", "狀態", "已結案"));

            // T-G18 第 4 步：採退手動挑選別家供應商的進貨明細 → 400
            var other = await PartnerAsync(_admin, "遠岫供應", "供應商");
            var picked = await ReturnByPickAsync(keeper, p.Rig, "preturn", "供應商", other, "出庫倉", p.Main, "原進貨明細",
                await FirstLineAsync(p.Rig, receipt, "receipt-line"), 1);
            var body = await BodyOf(picked);
            picked.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
            body.Should().Contain("供應商必須和原單相同");
            // 採退超過原進貨量（100 − 已退 30 = 70）→ 轉換時擋
            var over = await ReturnByConversionAsync(keeper, p.Rig, receipt, "receipt-line", ReceiptToReturn, 71);
            (await BodyOf(over)).Should().Contain("轉換數量超過剩餘量");
            over.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        }

        [Fact]
        public async Task TG19_PurchaseOnly_ManualReceivedBaseline_ThenOpenInventory_RemainingDeducts()   // T-G19
        {
            var p = await ConfirmedPoAsync(await InventoryRig.OpenAsync(_admin, inventory: false), 100, withInventory: false);
            var po = await p.Rig.GetAsync(p.Po);
            var row = po.GetProperty("details").GetProperty(p.Rig.Key("po-line"))[0];
            var put = await _admin.PutAsJsonAsync($"{Base}/records/{p.Po}", new
            {
                values = new { }, rowVersion = po.GetProperty("rowVersion").GetString(),
                details = new Dictionary<string, object[]>
                {
                    [p.Rig.Key("po-line")] = [new { id = p.PoLine, rowVersion = row.GetProperty("rowVersion").GetString(), values = new Dictionary<string, object> { [(await p.Rig.F("po-line"))["已進貨量"]] = 30 } }]
                }
            });
            put.StatusCode.Should().Be(HttpStatusCode.OK, await BodyOf(put));
            (await ReceivedAsync(p)).Should().Be(30m, "只開採購時可手記基準量");

            var opened = await _admin.PostAsJsonAsync($"{Apps}/packages/inventory/open", GroupMap);
            opened.StatusCode.Should().Be(HttpStatusCode.Created, await opened.Content.ReadAsStringAsync());
            (await PoRemainingAsync(p)).Should().Be(70m, "轉進貨剩餘量扣基準量");
        }
    }
}

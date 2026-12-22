using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Acting;
using DynamicModules.Application.Dynamic.ConversionService.Commands.ConvertRecord;
using DynamicModules.Application.Dynamic.ConversionService.Data;
using DynamicModules.Application.Dynamic.ConversionService.Queries.GetRecordConversions;
using DynamicModules.Application.Dynamic.RecordService.Commands.UpdateRecord;
using DynamicModules.Application.Dynamic.RecordService.Data;
using DynamicModules.Application.Dynamic.RecordService.Queries.GetRecord;
using FluentAssertions;

namespace DynamicModules.ApplicationTests.Dynamic.Demo;

/// <summary>
/// pb3 的出貨示範（設計 D-15）：由已確認的銷售訂單轉出貨（分批、部分、取消重轉、只轉實物列、帶送貨地址），
/// 以及走查 PB3-04、09、11、13、13A、16、23、27、30 要用的記錄。訂單靠備註辨認。
/// </summary>
[Collection(DemoGeneratedCollection.Name)]
public class ShipmentScenarioTests(DemoGeneratedFixture fx)
{
    private const string OrderToShipment = "inv-order-to-shipment";

    private sealed record Doc(DynamicRecordResponse Record, string Status, List<DynamicRecordResponse> Lines);

    private async Task<List<Doc>> Docs(string module, string user = "admin")
    {
        var status = await fx.Key(module, "狀態");
        var labels = (await fx.Module(module)).Blocks.SelectMany(b => b.Fields).Single(f => f.Key == status).Options
            .ToDictionary(o => o.Value, o => o.Label.Resolve("zh-TW"));
        var docs = new List<Doc>();
        foreach (var row in await fx.Records(module, user))
        {
            var record = (DynamicRecordResponse)(await fx.As("admin", new GetRecordRequest(row.Id))).Data!;
            docs.Add(new Doc(record, labels[DemoGeneratedFixture.Text(record, status)!],
                [.. record.Details![$"{module}-line"].OrderBy(l => l.Id)]));
        }
        return docs;
    }

    private static long? Number(DynamicRecordResponse r, string key) =>
        r.Values.GetValueOrDefault(key) is { ValueKind: JsonValueKind.Number } v ? v.GetInt64() : null;

    private static decimal Decimal(DynamicRecordResponse r, string key) => r.Values[key]!.Value.GetDecimal();

    /// <summary>備註 → 訂單（備註只有出貨情境建的訂單有，而且每張不同）。</summary>
    private async Task<Dictionary<string, Doc>> RemarkedOrders()
    {
        var remark = await fx.Key("sales-order", "備註");
        return (await Docs("sales-order")).Where(o => !string.IsNullOrEmpty(DemoGeneratedFixture.Text(o.Record, remark)))
            .ToDictionary(o => DemoGeneratedFixture.Text(o.Record, remark)!);
    }

    private async Task<List<Doc>> ShipmentsOf(Doc order)
    {
        var from = await fx.Key("inv-shipment", "來源訂單");
        return [.. (await Docs("inv-shipment")).Where(s => Number(s.Record, from) == order.Record.Id).OrderBy(s => s.Record.Id)];
    }

    private async Task<List<ConversionLineStatus>> Remaining(Doc order, string user = "keeper01") =>
        Conversion(await Conversions(order, user)).Lines!;

    private async Task<List<ConversionAvailability>> Conversions(Doc order, string user = "keeper01") =>
        (List<ConversionAvailability>)(await fx.As(user, new GetRecordConversionsRequest(order.Record.Id))).Data!;

    private static ConversionAvailability Conversion(List<ConversionAvailability> all) => all.Single(c => c.Key == OrderToShipment);

    /// <summary>明細列的（品號, 數量）。</summary>
    private async Task<List<(string No, decimal Qty)>> Lines(Doc doc, string lineModule)
    {
        var item = await fx.Key(lineModule, "品項");
        var qty = await fx.Key(lineModule, "數量");
        var no = await fx.Key("master-item", "品號");
        var items = (await fx.Records("master-item")).ToDictionary(i => i.Id, i => DemoGeneratedFixture.Text(i, no)!);
        return [.. doc.Lines.Select(l => (items[Number(l, item)!.Value], Decimal(l, qty)))];
    }

    private async Task<decimal> MainStock(string itemNo)
    {
        var no = await fx.Key("master-item", "品號");
        var item = (await fx.Records("master-item")).Single(i => DemoGeneratedFixture.Text(i, no) == itemNo).Id;
        var name = await fx.Key("inv-warehouse", "名稱");
        var warehouse = (await fx.Records("inv-warehouse")).Single(w => DemoGeneratedFixture.Text(w, name) == "主倉").Id;
        var itemKey = await fx.Key("inv-move", "品項");
        var warehouseKey = await fx.Key("inv-move", "倉庫");
        var qty = await fx.Key("inv-move", "數量（庫存單位，入正出負）");
        // 庫存異動可能超過一頁，直接讀資料庫
        return (await DemoDb.Records(fx.Host.Db.Context, "inv-move"))
            .Select(r => JsonDocument.Parse(r.ValuesJson).RootElement)
            .Where(v => v.GetProperty(itemKey).GetInt64() == item && v.GetProperty(warehouseKey).GetInt64() == warehouse)
            .Sum(v => v.GetProperty(qty).GetDecimal());
    }

    [Fact]
    public async Task Demo_ShipmentsFromOrders()
    {
        // PB3-30
        fx.Generated();
        var from = await fx.Key("inv-shipment", "來源訂單");
        var shipments = (await Docs("inv-shipment")).Where(s => Number(s.Record, from) is not null).ToList();
        shipments.Count.Should().BeGreaterThanOrEqualTo(7);
        var cancelled = shipments.Where(s => s.Status == "已取消").Should().ContainSingle().Subject;

        var orders = await RemarkedOrders();
        var redo = orders["出貨後取消、重新出貨"];
        Number(cancelled.Record, from).Should().Be(redo.Record.Id);
        (await ShipmentsOf(redo)).Select(s => s.Status).Should().Equal("已取消", "已出貨");
        redo.Status.Should().Be("已出貨", "重新出完後系統自動轉已出貨（s2e-b1）");
        (await Remaining(redo)).Should().ContainSingle().Which.Remaining.Should().Be(0);

        foreach (var remark in new[] { "分兩批出貨（第一單）", "分兩批出貨（第二單）" })
        {
            var order = orders[remark];
            order.Status.Should().Be("已出貨", remark);
            (await ShipmentsOf(order)).Select(s => s.Status).Should().Equal(["已出貨", "已出貨"], remark);
            (await Remaining(order)).Should().OnlyContain(l => l.Remaining == 0, remark);
        }

        var partial = orders["部分出貨，餘量待出"];
        partial.Status.Should().Be("已確認");
        (await Remaining(partial)).Should().ContainSingle().Which.Should().Match<ConversionLineStatus>(l => l.Converted > 0 && l.Remaining > 0);
        // fl1 T-AN19：部分出貨那張已出貨後補了簽收單與簽收日期；分兩批的出貨單留著未回
        var returnedKey = await fx.Key("inv-shipment", "簽收單已回收");
        var signedShip = (await ShipmentsOf(partial)).Should().ContainSingle().Subject;
        signedShip.Record.Values[returnedKey]!.Value.ValueKind.Should().Be(JsonValueKind.True);
        DemoGeneratedFixture.Text(signedShip.Record, await fx.Key("inv-shipment", "簽收日期")).Should().NotBeNullOrEmpty();
        (await ShipmentsOf(orders["分兩批出貨（第一單）"])).Select(x => x.Record.Values.GetValueOrDefault(returnedKey)?.ValueKind).Should().NotContain(JsonValueKind.True);

        var service = orders["含安裝服務，實物出貨、服務開票"];
        service.Status.Should().Be("已出貨", "實物出貨＋服務列開票 1（s3c4）→ 全部足量自動轉已出貨（s2e-b1）");
        (await Lines(service, "sales-order-line")).Select(l => l.No).Should().Contain("SV-001").And.HaveCount(2);
        var shipped = (await ShipmentsOf(service)).Should().ContainSingle().Subject;
        shipped.Status.Should().Be("已出貨");
        (await Lines(shipped, "inv-shipment-line")).Should().ContainSingle().Which.No.Should().NotBe("SV-001");

        var addressed = (await ShipmentsOf(orders["指定送中部廠"])).Should().ContainSingle().Subject;
        addressed.Status.Should().Be("已出貨");
        addressed.Record.References[await fx.Key("inv-shipment", "送貨地址")].Title.Should().Be("中部廠");
        DemoGeneratedFixture.Text(addressed.Record, await fx.Key("inv-shipment", "送貨地址內容")).Should().Be("示範市工業一路 10 號");

        // 短交結案（s2e-b1）：訂 10、出 6，主管結案
        var shortClosed = orders["短交結案：訂 10、出 6"];
        shortClosed.Status.Should().Be("已完成");
        Decimal(shortClosed.Lines[0], await fx.Key("sales-order-line", "已出貨量")).Should().Be(6m);
    }

    [Fact]
    public async Task Demo_EveryShippedOrCompletedOrder_IsFullyDelivered()
    {
        // s2e-b1 §7.1：每張已出貨、已完成的訂單都有實際的履約（短交結案那張除外）；沒有訂單停在已出貨卻有列不足量
        fx.Generated();
        var qty = await fx.Key("sales-order-line", "數量");
        var delivered = await fx.Key("sales-order-line", "已出貨量");
        var remark = await fx.Key("sales-order", "備註");
        var orders = (await Docs("sales-order")).Where(o => o.Status is "已出貨" or "已完成"
            && DemoGeneratedFixture.Text(o.Record, remark)?.StartsWith("短交結案", StringComparison.Ordinal) != true).ToList();
        orders.Should().NotBeEmpty();
        foreach (var o in orders)
            o.Lines.Should().OnlyContain(l => l.Values.ContainsKey(delivered) && l.Values[delivered] != null
                && Decimal(l, delivered) >= Decimal(l, qty), $"{o.Record.Title}（{o.Status}）");
    }

    [Fact]
    public async Task Demo_SeedsForWalkthrough()
    {
        fx.Generated();
        var orders = await RemarkedOrders();
        var customer = await fx.Key("sales-order", "客戶");
        var partnerName = await fx.Key("master-partner", "名稱");
        var dawn = (await fx.Records("master-partner")).Single(p => DemoGeneratedFixture.Text(p, partnerName) == "晨曦機械").Id;

        // PB3-09：晨曦機械 A-100×5 單價 120＋安裝服務×1，未轉
        var untouched = orders["含安裝服務，尚未轉出貨"];
        untouched.Status.Should().Be("已確認");
        Number(untouched.Record, customer).Should().Be(dawn);
        (await Lines(untouched, "sales-order-line")).Should().Equal(("A-100", 5m), ("SV-001", 1m));
        Decimal(untouched.Lines[0], await fx.Key("sales-order-line", "單價")).Should().Be(120m);
        (await ShipmentsOf(untouched)).Should().BeEmpty();
        (await Remaining(untouched)).Should().ContainSingle().Which.Remaining.Should().Be(5);
        (await MainStock("A-100")).Should().BeGreaterThanOrEqualTo(5);

        // PB3-13：草稿訂單看得到轉換但不能按
        var draft = orders["尚未確認，不能轉出貨"];
        draft.Status.Should().Be("草稿");
        Conversion(await Conversions(draft)).Should()
            .Match<ConversionAvailability>(c => !c.Allowed && c.Reason == "來源單據目前的狀態不能轉換");

        // PB3-13A：A-100×5 已出貨 3，訂單仍是已確認
        var partly = orders["A-100 先出 3 個"];
        partly.Status.Should().Be("已確認");
        partly.Record.CreatedUserId.Should().Be("sales01");
        (await Lines(partly, "sales-order-line")).Should().Equal(("A-100", 5m));
        (await ShipmentsOf(partly)).Should().ContainSingle().Which.Status.Should().Be("已出貨");
        (await Remaining(partly)).Should().ContainSingle().Which.Remaining.Should().Be(2);

        // PB3-23：晨曦機械選中部廠、未轉
        var addressed = orders["指定送中部廠，尚未轉出貨"];
        addressed.Status.Should().Be("已確認");
        Number(addressed.Record, customer).Should().Be(dawn);
        addressed.Record.References[await fx.Key("sales-order", "送貨地址")].Title.Should().Be("中部廠");
        DemoGeneratedFixture.Text(addressed.Record, await fx.Key("sales-order", "收件人")).Should().Be("林志明");
        (await Lines(addressed, "sales-order-line")).Should().Equal(("A-100", 2m));
        (await ShipmentsOf(addressed)).Should().BeEmpty();

        // PB3-11：主倉 A-200 只有 2，A-200×3 已轉出草稿出貨單
        (await MainStock("A-200")).Should().Be(2);
        var shortage = orders["法蘭墊片庫存不足"];
        shortage.Status.Should().Be("已確認");
        var blocked = (await ShipmentsOf(shortage)).Should().ContainSingle().Subject;
        blocked.Status.Should().Be("草稿");
        (await Lines(blocked, "inv-shipment-line")).Should().Equal(("A-200", 3m));

        // 其他出貨單都在走查用訂單建好之前完成建立（走查只看增減）
        var from = await fx.Key("inv-shipment", "來源訂單");
        var walkthrough = new[] { untouched, draft, partly, addressed, shortage };
        var first = walkthrough.Min(o => o.Record.CreatedTime);
        var walkthroughIds = walkthrough.Select(o => o.Record.Id).ToHashSet();
        (await Docs("inv-shipment")).Where(s => Number(s.Record, from) is not { } id || !walkthroughIds.Contains(id))
            .Should().OnlyContain(s => s.Record.CreatedTime < first);

        // PB3-04：已確認採購單 A-100×10＋安裝服務×1，未轉；PB3-27：草稿採購單含 A-100
        var pos = await Docs("pur-po");
        var withA100 = new List<(Doc Po, List<(string No, decimal Qty)> Lines)>();
        foreach (var po in pos)
            if (await Lines(po, "pur-po-line") is var lines && lines.Any(l => l.No == "A-100")) withA100.Add((po, lines));
        withA100.Select(p => p.Po.Status).Should().BeEquivalentTo(["已確認", "草稿"]);
        var confirmed = withA100.Single(p => p.Po.Status == "已確認");
        confirmed.Lines.Should().Equal(("A-100", 10m), ("SV-001", 1m));
        var receiptFrom = await fx.Key("inv-receipt", "來源採購單");
        (await fx.Records("inv-receipt")).Should().NotContain(r => Number(r, receiptFrom) == confirmed.Po.Record.Id);
        withA100.Single(p => p.Po.Status == "草稿").Lines.Should().ContainSingle();

        // A-200 不進期初盤點：異動只有那一張盤點調整與沒過帳的出貨單，所以主倉以外沒有庫存
        var itemNo = await fx.Key("master-item", "品號");
        var gasket = (await fx.Records("master-item")).Single(i => DemoGeneratedFixture.Text(i, itemNo) == "A-200");
        DemoGeneratedFixture.Text(gasket, await fx.Key("master-item", "名稱")).Should().Be("法蘭墊片");
        var moveItem = await fx.Key("inv-move", "品項");
        (await DemoDb.Records(fx.Host.Db.Context, "inv-move"))
            .Count(r => JsonDocument.Parse(r.ValuesJson).RootElement.GetProperty(moveItem).GetInt64() == gasket.Id).Should().Be(1);
    }

    [Fact]
    public async Task Demo_OrderWithDeactivatedAddress_ConvertsWithNotice()
    {
        // #178 D-10、RGB-11：訂單選了東部倉，之後東部倉停用；倉管轉出貨單成功、送貨地址留白並提示、地址文字照帶
        fx.Generated();
        var order = (await RemarkedOrders())["指定送東部倉，地址之後停用"];
        order.Status.Should().Be("已確認");
        order.Record.References[await fx.Key("sales-order", "送貨地址")].Title.Should().Be("東部倉");
        (await ShipmentsOf(order)).Should().BeEmpty();
        var name = await fx.Key("master-address", "名稱");
        var east = (await fx.Records("master-address")).Single(a => DemoGeneratedFixture.Text(a, name) == "東部倉");
        DemoGeneratedFixture.Text(east, await fx.Key("master-address", "狀態")).Should().Be(await fx.Opt("master-address", "狀態", "停用"));
        var warehouseName = await fx.Key("inv-warehouse", "名稱");
        var main = (await fx.Records("inv-warehouse")).Single(w => DemoGeneratedFixture.Text(w, warehouseName) == "主倉").Id;

        // 鍵要在切成倉管身分之前取（讀模組定義用目前身分）
        var warehouseKey = await fx.Key("inv-shipment", "出庫倉");
        var addressKey = await fx.Key("inv-shipment", "送貨地址");
        var textKey = await fx.Key("inv-shipment", "送貨地址內容");

        await using var host = await DemoSnapshot.CreateHostAsync();
        using var _ = ActingScope.Begin("keeper01");
        var result = await host.Send(new ConvertRecordRequest(order.Record.Id, OrderToShipment, null,
            new() { [warehouseKey] = JsonSerializer.SerializeToElement(main) },
            [new ConvertLineInput(order.Lines.Single().Id, 2)]));

        result.IsSuccess.Should().BeTrue(result.Message + string.Join(";", result.Errors.SelectMany(e => e.Value)));
        var converted = (ConvertedRecordResponse)result.Data!;
        converted.Notices.Should().Equal("送貨地址東部倉目前的狀態不能選，沒有帶到出貨單");
        (converted.Values.GetValueOrDefault(addressKey) is { ValueKind: not JsonValueKind.Null }).Should().BeFalse();
        DemoGeneratedFixture.Text(converted, textKey).Should().Be("示範市港口路 7 號");
    }

    [Fact]
    public async Task Demo_ShortageShipment_CannotBePosted()
    {
        // PB3-11：會寫入的嘗試用自己的一份複本，不污染其他測試共用的結果
        fx.Generated();
        var draft = (await ShipmentsOf((await RemarkedOrders())["法蘭墊片庫存不足"])).Should().ContainSingle().Subject;
        var status = await fx.Key("inv-shipment", "狀態");
        var shipped = await fx.Opt("inv-shipment", "狀態", "已出貨");

        await using var host = await DemoSnapshot.CreateHostAsync();
        using var _ = ActingScope.Begin("keeper01");
        var result = await host.Send(new UpdateRecordRequest(draft.Record.Id,
            new() { [status] = JsonSerializer.SerializeToElement(shipped) }, draft.Record.RowVersion));

        result.IsSuccess.Should().BeFalse();
        (result.Message + string.Join(";", result.Errors.SelectMany(e => e.Value))).Should().Contain("庫存不足，不能出庫");
    }

    /// <summary>docs/demo.md §20 第 3 步（#51）：數量改成庫存夠的 2 就能出貨。</summary>
    [Fact]
    public async Task Demo_ShortageShipment_ReducedToStock_CanBePosted()
    {
        fx.Generated();
        var draft = (await ShipmentsOf((await RemarkedOrders())["法蘭墊片庫存不足"])).Should().ContainSingle().Subject;
        var status = await fx.Key("inv-shipment", "狀態");
        var shipped = await fx.Opt("inv-shipment", "狀態", "已出貨");
        var qty = await fx.Key("inv-shipment-line", "數量");

        await using var host = await DemoSnapshot.CreateHostAsync();
        using var _ = ActingScope.Begin("keeper01");
        var full = (DynamicRecordResponse)(await host.Send(new GetRecordRequest(draft.Record.Id))).Data!;
        var line = full.Details!["inv-shipment-line"].Single();
        var reduced = await host.Send(new UpdateRecordRequest(full.Id, [], full.RowVersion, new()
        {
            ["inv-shipment-line"] = [new DetailRowInput(line.Id, new() { [qty] = JsonSerializer.SerializeToElement(2) }, line.RowVersion)]
        }));
        reduced.IsSuccess.Should().BeTrue(reduced.Message + string.Join(";", reduced.Errors.SelectMany(e => e.Value)));
        var result = await host.Send(new UpdateRecordRequest(full.Id,
            new() { [status] = JsonSerializer.SerializeToElement(shipped) }, ((DynamicRecordResponse)reduced.Data!).RowVersion));

        result.IsSuccess.Should().BeTrue(result.Message + string.Join(";", result.Errors.SelectMany(e => e.Value)));
    }

    [Fact]
    public async Task Demo_KeeperHasSalesAndPurchaseViewer()
    {
        // PB3-16 前置：倉管讀得到訂單與採購單（含單價）、不能改，可以轉出貨與進貨
        fx.Generated();
        foreach (var (module, lineModule) in new[] { ("sales-order", "sales-order-line"), ("pur-po", "pur-po-line") })
        {
            var records = await fx.Records(module, "keeper01");
            records.Should().NotBeEmpty(module);
            var full = (DynamicRecordResponse)(await fx.As("keeper01", new GetRecordRequest(records[0].Id))).Data!;
            full.Details![lineModule][0].Values.Should().ContainKey(await fx.Key(lineModule, "單價"));

            await using var host = await DemoSnapshot.CreateHostAsync();
            using var _ = ActingScope.Begin("keeper01");
            ServiceResult edit = await host.Send(new UpdateRecordRequest(full.Id, [], full.RowVersion));
            edit.IsForbidden.Should().BeTrue(module);
        }
        var untouched = (await RemarkedOrders())["含安裝服務，尚未轉出貨"];
        Conversion(await Conversions(untouched)).Allowed.Should().BeTrue();
    }
}

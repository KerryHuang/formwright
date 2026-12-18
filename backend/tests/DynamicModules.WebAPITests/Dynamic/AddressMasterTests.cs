using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using static DynamicModules.WebAPITests.Dynamic.InventoryRig;
using R = DynamicModules.WebAPITests.Dynamic.SalesRig;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// pb3 送貨地址（設計 2026-11-29-pb3-purchase-inventory-design.md D-09～D-11、TD-03）：共用主檔 address、訂單與出貨單的送貨地址
/// （上層過濾＋參照守衛、帶值快照、一次性地址）、訂單轉出貨帶過去（地址改屬別家時留白並提示、不被主檔現值覆蓋），以及開啟預覽的群組名稱。
/// 倉管 floor01 屬庫存倉管（加上銷售查詢），與 <see cref="OrderToShipmentTests"/> 同一組設定。
/// </summary>
public abstract class AddressMasterTests : IDisposable
{
    private const string Address = "master-address", Partner = BuiltInMasterTests.Partner, Conversion = "inv-order-to-shipment";
    private static readonly object NoGroups = new { groupMap = new Dictionary<string, object>() };
    private readonly TestApp _app = new();
    private readonly R _sales;
    private readonly HttpClient _admin;

    public AddressMasterTests()
    {
        _sales = new R(_app);
        _admin = _sales.Admin;
    }

    public void Dispose() => _app.Dispose();

    private sealed record Setup(InventoryRig? Rig, long Main, long A100, long Dawn, long Vision);

    /// <summary>開銷售（<paramref name="inventory"/> 為 true 時再開庫存，倉管加進銷售查詢，主倉 A-100 期初 10）；客戶晨曦機械、遠見電子。</summary>
    private async Task<Setup> OpenAsync(bool inventory = true)
    {
        await _sales.OpenAsync("sales");
        InventoryRig? rig = null;
        long main = 0;
        var a100 = 0L;
        if (inventory)
        {
            rig = await InventoryRig.OpenAsync(_admin, purchase: false);
            await _sales.AddMemberAsync("銷售查詢", Keeper);
            main = await rig.WarehouseAsync("WH-A", "主倉");
        }
        a100 = await ApiTestKit.ItemAsync(_admin, "六角螺絲", no: "A-100", price: 100, cost: 80, unit: "盒");
        if (rig is not null) await rig.OpeningAsync(main, a100, 10);
        return new Setup(rig, main, a100, await PartnerAsync(_admin, "晨曦機械"), await PartnerAsync(_admin, "遠見電子"));
    }

    private async Task<string> AddressOpt(string label) =>
        (await _sales.FieldsAsync(Address)).Single(f => f.GetProperty("label").GetProperty("zh-TW").GetString() == "狀態")
            .GetProperty("options").EnumerateArray()
            .Single(o => o.GetProperty("label").GetProperty("zh-TW").GetString() == label).GetProperty("value").GetString()!;

    private async Task<long> AddressAsync(string name, long partner, string address, string? recipient = null, string? phone = null)
    {
        var a = await _sales.KeysAsync(Address);
        var values = new Dictionary<string, object> { [a["名稱"]] = name, [a["往來對象"]] = partner, [a["地址"]] = address };
        if (recipient is not null) values[a["收件人"]] = recipient;
        if (phone is not null) values[a["電話"]] = phone;
        return R.Id(await R.OkAsync(await _admin.PostAsJsonAsync($"{Base}/modules/{Address}/records", new { values })));
    }

    private async Task UpdateAddressAsync(long id, Dictionary<string, object?> values) =>
        await R.OkAsync(await _sales.PutAsync(_admin, id, values), HttpStatusCode.OK);

    /// <summary>晨曦機械「中部廠」「南部倉」、遠見電子「北部倉」（D-15 的 Demo 資料）。</summary>
    private async Task<(long Central, long South, long North)> AddressesAsync(Setup s) =>
        (await AddressAsync("中部廠", s.Dawn, "示範市工業一路 10 號", "林志明", "02-5550-0101"),
         await AddressAsync("南部倉", s.Dawn, "示範市倉儲路 5 號", "陳美玲", "02-5550-0202"),
         await AddressAsync("北部倉", s.Vision, "示範市科學路 3 號", "黃俊傑", "02-5550-0303"));

    private async Task<HttpResponseMessage> PostOrderAsync(long customer, long? shipAddress, string? shipToAddress = null, long? item = null)
    {
        var o = await _sales.KeysAsync(R.Order);
        var ol = await _sales.KeysAsync(R.OrderLine);
        var values = new Dictionary<string, object> { [o["客戶"]] = customer };
        if (shipAddress is { } addr) values[o["送貨地址"]] = addr;
        if (shipToAddress is not null) values[o["送貨地址內容"]] = shipToAddress;
        return await _admin.PostAsJsonAsync($"{Base}/modules/{R.Order}/records", new
        {
            values,
            details = item is { } i
                ? new Dictionary<string, object[]> { [R.OrderLine] = [new { values = new Dictionary<string, object> { [ol["品項"]] = i, [ol["數量"]] = 2, [ol["單價"]] = 120 } }] }
                : null
        });
    }

    /// <summary>已確認訂單（一列 A-100 數量 2）；回傳訂單與第一列。</summary>
    private async Task<(JsonElement Order, long Line)> ConfirmedOrderAsync(Setup s, long? shipAddress, string? shipToAddress = null)
    {
        var created = await R.OkAsync(await PostOrderAsync(s.Dawn, shipAddress, shipToAddress, s.A100));
        await _sales.MoveAsync(R.Id(created), R.Order, "狀態", "已確認");
        var order = await _sales.GetAsync(R.Id(created));
        return (order, R.Id(order.GetProperty("details").GetProperty(R.OrderLine)[0]));
    }

    /// <summary>倉管轉出貨（出庫倉主倉、數量 2）；回傳轉換回應本文（含 notices）與存好的出貨單。</summary>
    private async Task<(JsonElement Body, JsonElement Shipment)> ConvertAsync(Setup s, JsonElement order, long line)
    {
        var h = await s.Rig!.F("shipment");
        var body = await R.OkAsync(await _app.AsUser(Keeper).PostAsJsonAsync(R.ConvertUrl(R.Id(order), Conversion), new
        {
            values = new Dictionary<string, object> { [h["出庫倉"]] = s.Main },
            lines = new[] { new { sourceLineId = line, quantity = 2m } }
        }));
        return (body, await s.Rig.GetAsync(R.Id(body)));
    }

    private static async Task<Dictionary<string, string[]>> Errors(HttpResponseMessage res)
    {
        var body = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
        return JsonDocument.Parse(body).RootElement.GetProperty("errors").EnumerateObject()
            .ToDictionary(e => e.Name, e => e.Value.EnumerateArray().Select(x => x.GetString()!).ToArray());
    }

    private async Task<int> CountAsync(string module) =>
        (await JsonOf(await _admin.GetAsync($"{Base}/modules/{module}/records/light"))).GetProperty("total").GetInt32();

    private static string[] Notices(JsonElement body) =>
        body.GetProperty("notices").EnumerateArray().Select(x => x.GetString()!).ToArray();

    public sealed class Part1 : AddressMasterTests
    {
        // ---- 主檔與開關組合（PB3-03、14、18）----

        [Fact]
        public async Task Catalog_AddressMaster_OpensWithSalesOrInventory()
        {
            // PB3-03、PB3-14 後半、開關組合表：送貨地址隨銷售或庫存自動開啟，只開採購、只開生產時沒有
            foreach (var (id, expected) in new[] { ("sales", true), ("inventory", true), ("purchase", false), ("production", false) })
            {
                using var rig = new SharedMasterRig();
                var preview = await R.OkAsync(await rig.Admin.PostAsJsonAsync($"{R.Apps}/packages/{id}/preview", NoGroups), HttpStatusCode.OK);
                preview.GetProperty("masters").EnumerateArray().Any(m => m.GetProperty("id").GetString() == "address").Should().Be(expected, id);
                await rig.OpenOkAsync(id, NoGroups);
                if (expected)
                {
                    rig.StatusOf("address").Should().Be(Domain.Entities.Dynamic.AppStatus.Open, id);
                    (await rig.Admin.GetAsync($"{Base}/modules/{Address}")).StatusCode.Should().Be(HttpStatusCode.OK, id);
                }
                else rig.StatusOf("address").Should().BeNull(id);
            }
        }

        [Fact]
        public async Task SalesOnly_OrderHasAddressFields()
        {
            // PB3-14 後半：只開銷售時訂單照樣能選送貨地址
            var s = await OpenAsync(inventory: false);
            var (central, _, _) = await AddressesAsync(s);

            var created = await R.OkAsync(await PostOrderAsync(s.Dawn, central));

            var o = await _sales.KeysAsync(R.Order);
            Ref(created, o["送貨地址"]).Should().Be(central);
        }

        [Fact]
        public async Task PartnerPage_AddressTab_NoInventoryBlock()
        {
            // PB3-18 後端
            var s = await OpenAsync();
            var (central, south, _) = await AddressesAsync(s);

            var tabs = await R.OkAsync(await _admin.GetAsync($"{Base}/records/{s.Dawn}/related"), HttpStatusCode.OK);
            var tab = tabs.EnumerateArray().Single(t => t.GetProperty("moduleKey").GetString() == Address);
            tab.GetProperty("moduleName").GetProperty("zh-TW").GetString().Should().Be("送貨地址");
            tab.GetProperty("fieldLabel").GetProperty("zh-TW").GetString().Should().Be("往來對象");
            var listed = await R.OkAsync(
                await _admin.GetAsync($"{Base}/records/{s.Dawn}/related/{tab.GetProperty("fieldId").GetInt64()}/paged?page=1&size=20"), HttpStatusCode.OK);
            listed.GetProperty("items").EnumerateArray().Select(R.Id).Should().BeEquivalentTo([central, south]);

            var schema = await JsonOf(await _admin.GetAsync($"{Base}/modules/{Partner}"));
            var blocks = schema.GetProperty("blocks").EnumerateArray().Select(b => b.GetProperty("label").GetProperty("zh-TW").GetString()).ToList();
            blocks.Should().NotContain(["庫存", "進銷存"]);
            (await FieldsByLabel(_admin, Partner)).Keys.Should().NotContain("出貨地址");
        }

        // ---- 訂單的送貨地址（PB3-19～22）----

        [Fact]
        public async Task Order_AddressPicker_ParentFiltered_FillsSnapshot()
        {
            // PB3-19 後端：挑選框只列本客戶的地址；選中部廠後三個文字欄位由帶值填入
            var s = await OpenAsync();
            var (central, south, _) = await AddressesAsync(s);
            var o = await _sales.KeysAsync(R.Order);

            var page = await JsonOf(await _admin.GetAsync(
                $"{Base}/modules/{Address}/records/light?sourceModule={R.Order}&sourceField={o["送貨地址"]}&parentValue={s.Dawn}"));
            page.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("title").GetString()).Should().BeEquivalentTo(["中部廠", "南部倉"]);
            _ = south;

            var created = await R.OkAsync(await PostOrderAsync(s.Dawn, central));
            var values = created;
            Ref(values, o["送貨地址"]).Should().Be(central);
            Str(values, o["收件人"]).Should().Be("林志明");
            Str(values, o["收件電話"]).Should().Be("02-5550-0101");
            Str(values, o["送貨地址內容"]).Should().Be("示範市工業一路 10 號");
        }

        [Fact]
        public async Task Order_InactiveAddress_NotPickable()
        {
            // PB3-19A 後端：停用的南部倉不在挑選框
            var s = await OpenAsync();
            var (_, south, _) = await AddressesAsync(s);
            var a = await _sales.KeysAsync(Address);
            await UpdateAddressAsync(south, new() { [a["狀態"]] = await AddressOpt("停用") });
            var o = await _sales.KeysAsync(R.Order);

            var page = await JsonOf(await _admin.GetAsync(
                $"{Base}/modules/{Address}/records/light?sourceModule={R.Order}&sourceField={o["送貨地址"]}&parentValue={s.Dawn}"));

            page.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("title").GetString()).Should().Equal("中部廠");
        }

        [Fact]
        public async Task Order_InactiveAddress_Rejected_OldValueKept()
        {
            // PB3-19B
            var s = await OpenAsync();
            var (_, south, _) = await AddressesAsync(s);
            var draft = await R.OkAsync(await PostOrderAsync(s.Dawn, south));   // S-5：停用前就選了南部倉
            var a = await _sales.KeysAsync(Address);
            await UpdateAddressAsync(south, new() { [a["狀態"]] = await AddressOpt("停用") });
            var o = await _sales.KeysAsync(R.Order);
            var before = await CountAsync(R.Order);

            (await Errors(await PostOrderAsync(s.Dawn, south)))[o["送貨地址"]].Should().Equal("目標記錄的狀態不符，不能選");
            (await CountAsync(R.Order)).Should().Be(before);

            var edited = await R.OkAsync(await _sales.PutAsync(_admin, R.Id(draft), new() { [o["備註"]] = "改備註" }), HttpStatusCode.OK);
            Ref(edited, o["送貨地址"]).Should().Be(south);
        }
    }

    public sealed class Part2 : AddressMasterTests
    {
        [Fact]
        public async Task Order_OtherPartnersAddress_Rejected()
        {
            // PB3-21
            var s = await OpenAsync();
            var (_, _, north) = await AddressesAsync(s);
            var o = await _sales.KeysAsync(R.Order);
            var before = await CountAsync(R.Order);

            (await Errors(await PostOrderAsync(s.Dawn, north)))[o["送貨地址"]].Should().Equal("送貨地址必須屬於本單的客戶");
            (await CountAsync(R.Order)).Should().Be(before);
        }

        [Fact]
        public async Task Order_OneOffAddress_Saves()
        {
            // PB3-22：不選送貨地址，直接填一次性地址
            var s = await OpenAsync();
            var o = await _sales.KeysAsync(R.Order);

            var created = await R.OkAsync(await PostOrderAsync(s.Dawn, null, "示範市展覽館 B 館"));

            var values = created;
            Ref(values, o["送貨地址"]).Should().BeNull();
            Str(values, o["送貨地址內容"]).Should().Be("示範市展覽館 B 館");
        }

        // ---- 轉出貨（PB3-23～26）----

        [Fact]
        public async Task OrderToShipment_CopiesAddress()
        {
            // PB3-23 後端
            var s = await OpenAsync();
            var (central, _, _) = await AddressesAsync(s);
            var (order, line) = await ConfirmedOrderAsync(s, central);

            var (body, shipment) = await ConvertAsync(s, order, line);

            Notices(body).Should().BeEmpty();
            var h = await s.Rig!.F("shipment");
            Ref(shipment, h["送貨地址"]).Should().Be(central);
            Str(shipment, h["收件人"]).Should().Be("林志明");
            Str(shipment, h["收件電話"]).Should().Be("02-5550-0101");
            Str(shipment, h["送貨地址內容"]).Should().Be("示範市工業一路 10 號");
        }

        [Fact]
        public async Task ShipmentPrint_HasShipTo()
        {
            // PB3-23 後端：列印的出貨單印出收件人、收件電話、送貨地址內容
            await OpenAsync();

            var res = await _admin.GetAsync($"{R.Apps}/inventory/export");
            res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
            var sheet = JsonNode.Parse(await res.Content.ReadAsStringAsync())!["printTemplates"]!.AsArray()
                .Single(t => (string?)t!["code"] == "inv-ship-sheet")!;
            sheet["body"]!.GetValue<string>().Should().Contain("{{shipToName}}").And.Contain("{{shipToPhone}}").And.Contain("{{shipToAddress}}")
                .And.Contain("收件人").And.Contain("收件電話").And.Contain("送貨地址");
        }

        [Fact]
        public async Task OrderToShipment_OneOffAddress()
        {
            // PB3-24
            var s = await OpenAsync();
            var (order, line) = await ConfirmedOrderAsync(s, null, "示範市展覽館 B 館");

            var (_, shipment) = await ConvertAsync(s, order, line);

            var h = await s.Rig!.F("shipment");
            Ref(shipment, h["送貨地址"]).Should().BeNull();
            Str(shipment, h["送貨地址內容"]).Should().Be("示範市展覽館 B 館");
        }
    }

    public sealed class Part3 : AddressMasterTests
    {
        [Fact]
        public async Task OrderToShipment_AddressMoved_BlankWithNotice()
        {
            // PB3-25：中部廠改屬遠見電子後轉出貨，送貨地址留白並提示，文字照訂單
            var s = await OpenAsync();
            var (central, _, _) = await AddressesAsync(s);
            var (order, line) = await ConfirmedOrderAsync(s, central);
            var a = await _sales.KeysAsync(Address);
            await UpdateAddressAsync(central, new() { [a["往來對象"]] = s.Vision });

            var (body, shipment) = await ConvertAsync(s, order, line);

            Notices(body).Should().Equal("送貨地址中部廠已不屬於晨曦機械，沒有帶到出貨單");
            var h = await s.Rig!.F("shipment");
            Ref(shipment, h["送貨地址"]).Should().BeNull();
            Ref(shipment, h["客戶"]).Should().Be(s.Dawn);
            Str(shipment, h["送貨地址內容"]).Should().Be("示範市工業一路 10 號");
        }

        [Fact]
        public async Task OrderToShipment_AddressDeactivatedAfterOrder_BlankWithNotice()
        {
            // #178 RGB-01、RGB-02：訂單選了南部倉，之後南部倉停用；轉出貨時參照守衛不符的複製值留白建立並提示，文字快照照帶
            var s = await OpenAsync();
            var (_, south, _) = await AddressesAsync(s);
            var (order, line) = await ConfirmedOrderAsync(s, south);
            var (second, secondLine) = await ConfirmedOrderAsync(s, south);
            var a = await _sales.KeysAsync(Address);
            await UpdateAddressAsync(south, new() { [a["狀態"]] = await AddressOpt("停用") });

            var (body, shipment) = await ConvertAsync(s, order, line);

            Notices(body).Should().Equal("送貨地址南部倉目前的狀態不能選，沒有帶到出貨單");
            var h = await s.Rig!.F("shipment");
            Ref(shipment, h["送貨地址"]).Should().BeNull();
            Ref(shipment, h["客戶"]).Should().Be(s.Dawn);
            Str(shipment, h["送貨地址內容"]).Should().Be("示範市倉儲路 5 號", "文字快照不跟著參照清空");
            shipment.GetProperty("details").GetProperty(s.Rig.Key("shipment-line")).EnumerateArray().Should().ContainSingle()
                .Which.GetProperty("values").GetProperty((await s.Rig.F("shipment-line"))["數量"]).GetDecimal().Should().Be(2m);

            var english = _app.AsUser(Keeper);
            english.DefaultRequestHeaders.Add("X-Locale", "en-US");
            var translated = await R.OkAsync(await english.PostAsJsonAsync(R.ConvertUrl(R.Id(second), Conversion), new
            {
                values = new Dictionary<string, object> { [h["出庫倉"]] = s.Main },
                lines = new[] { new { sourceLineId = secondLine, quantity = 2m } }
            }));
            Notices(translated).Should().ContainSingle().Which.Should().Contain("南部倉 is not in a selectable status, so it was not carried over to ");
        }

        [Fact]
        public async Task OrderToShipment_InactiveAddressSentByTheUser_Rejected()
        {
            // #178 RGB-03：使用者自己送的值照驗
            var s = await OpenAsync();
            var (_, south, _) = await AddressesAsync(s);
            var (order, line) = await ConfirmedOrderAsync(s, south);
            var a = await _sales.KeysAsync(Address);
            await UpdateAddressAsync(south, new() { [a["狀態"]] = await AddressOpt("停用") });
            var h = await s.Rig!.F("shipment");
            var before = await CountAsync(s.Rig.Key("shipment"));

            var rejected = await _app.AsUser(Keeper).PostAsJsonAsync(R.ConvertUrl(R.Id(order), Conversion), new
            {
                values = new Dictionary<string, object> { [h["出庫倉"]] = s.Main, [h["送貨地址"]] = south },
                lines = new[] { new { sourceLineId = line, quantity = 2m } }
            });

            (await Errors(rejected))[h["送貨地址"]].Should().Equal("目標記錄的狀態不符，不能選");
            (await CountAsync(s.Rig.Key("shipment"))).Should().Be(before);
        }

        [Fact]
        public async Task OrderToShipment_SnapshotNotOverwritten()
        {
            // PB3-26、TD-03：出貨單的帶值在轉換建立時也會跑，但複製來的文字不是空的，default 模式不覆寫成主檔現值
            var s = await OpenAsync();
            var (_, south, _) = await AddressesAsync(s);
            var (order, line) = await ConfirmedOrderAsync(s, south);
            var a = await _sales.KeysAsync(Address);
            await UpdateAddressAsync(south, new() { [a["地址"]] = "示範市新倉路 8 號", [a["收件人"]] = "新收件人", [a["電話"]] = "07-0000-0000" });

            var (body, shipment) = await ConvertAsync(s, order, line);

            Notices(body).Should().BeEmpty();
            var h = await s.Rig!.F("shipment");
            Ref(shipment, h["送貨地址"]).Should().Be(south);
            Str(shipment, h["送貨地址內容"]).Should().Be("示範市倉儲路 5 號");
            Str(shipment, h["收件人"]).Should().Be("陳美玲");
            Str(shipment, h["收件電話"]).Should().Be("02-5550-0202");
        }

        // ---- 群組名稱（PB3-29）----

        [Fact]
        public async Task OpenSalesPurchaseInventory_GroupNames_NoClash()
        {
            // PB3-29：空資料庫依序預覽開啟銷售、採購、庫存，群組名逐字照設計；全部照「新建」開啟沒有同名錯誤
            // （測試資料庫的種子群組有同代號的 sales，預覽會建議對應；這裡刻意全部新建，驗的是名稱不撞）
            using var rig = new SharedMasterRig();
            var expected = new Dictionary<string, string[]>
            {
                ["sales"] = ["銷售業務", "銷售主管", "銷售查詢"],
                ["purchase"] = ["請購人員", "採購人員", "採購主管", "採購查詢"],   // s4p1 加請購人員
                ["inventory"] = ["庫存採購", "庫存倉管", "庫存主管", "庫存查詢"]
            };
            foreach (var (id, names) in expected)
            {
                var preview = await R.OkAsync(await rig.Admin.PostAsJsonAsync($"{R.Apps}/packages/{id}/preview", NoGroups), HttpStatusCode.OK);
                preview.GetProperty("errors").GetArrayLength().Should().Be(0, id);
                var groups = preview.GetProperty("groups").EnumerateArray().ToList();
                groups.Select(g => g.GetProperty("name").GetProperty("zh-TW").GetString()).Should().Equal(names, id);
                var masters = preview.GetProperty("masters").EnumerateArray().Where(m => m.GetProperty("action").GetString() == "open").ToList();
                if (id == "sales")
                    masters.Single(m => m.GetProperty("id").GetString() == "address").GetProperty("groups").EnumerateArray()
                        .Select(g => g.GetProperty("name").GetProperty("zh-TW").GetString()).Should().Equal("送貨地址管理員");
                else masters.Should().BeEmpty(id);

                await rig.OpenOkAsync(id, new
                {
                    groupMap = groups.ToDictionary(g => g.GetProperty("code").GetString()!, _ => (object)new { mode = "create" }),
                    masters = masters.ToDictionary(m => m.GetProperty("id").GetString()!, m => m.GetProperty("groups").EnumerateArray()
                        .ToDictionary(g => g.GetProperty("code").GetString()!, _ => (object)new { mode = "create" }))
                });
            }
            rig.Db(db => db.Set<Domain.Entities.Dynamic.PermissionGroup>().AsEnumerable().Count(g => g.NameI18n.Resolve("zh-TW") == "送貨地址管理員")).Should().Be(1);
        }
    }
}

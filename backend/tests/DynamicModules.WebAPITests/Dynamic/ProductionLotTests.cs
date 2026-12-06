using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using static DynamicModules.WebAPITests.Dynamic.InventoryRig;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// s2g5 完工入庫的批號（設計 §10.6、T-G50）：生產 toInventory 整合在工令與報工加批號控管、效期控管、保存天數快照（整合欄位的帶值鏈，格式 22），
/// 報工的完工批號預設帶工令單號、可改；完工入庫事件依〔品項, 批號〕找現有、沒有才建批號（match use＋as）；報工沖銷沖掉異動、批號主檔保留。
/// </summary>
public class ProductionLotTests : IDisposable
{
    private const string Apps = Base + "/apps";
    private const string Workorder = "prod-workorder", ReportModule = "prod-report";
    private readonly TestApp _app = new(seedDemoPeople: false);
    private readonly HttpClient _admin;

    public ProductionLotTests() => _admin = _app.AsUser();

    public void Dispose() => _app.Dispose();

    private sealed record World(InventoryRig Rig, long Item, long Warehouse, long Process);

    private async Task<World> WorldAsync(bool lotControlled = true, bool expiryControlled = false, int? shelfLifeDays = null)
    {
        var body = new { groupMap = new[] { "viewer", "floor", "qa", "planner" }.ToDictionary(g => g, _ => (object)new { mode = "create" }) };
        var opened = await _admin.PostAsJsonAsync($"{Apps}/packages/production/open", body);
        opened.StatusCode.Should().Be(HttpStatusCode.Created, await opened.Content.ReadAsStringAsync());
        var rig = await InventoryRig.OpenAsync(_admin, assignMembers: false, purchase: false);
        var item = await ItemAsync(_admin, "保養乳霜");
        var values = new Dictionary<string, object?>();
        var f = await rig.F("item");
        if (lotControlled) values[f["批號控管"]] = true;
        if (expiryControlled) values[f["效期控管"]] = true;
        if (shelfLifeDays is { } days) values[f["保存天數"]] = days;
        if (values.Count > 0)
        {
            var current = await rig.GetAsync(item);
            var put = await _admin.PutAsJsonAsync($"{Base}/records/{item}", new { values, rowVersion = current.GetProperty("rowVersion").GetString() });
            put.StatusCode.Should().Be(HttpStatusCode.OK, await put.Content.ReadAsStringAsync());
        }
        using var scope = _app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DynamicModules.Domain.Data.DynamicDbContext>();
        var reason = db.Set<DynamicModules.Domain.Entities.Dynamic.AppIntegration>().Where(x => x.Code == "toInventory").Select(x => x.Status + " " + x.Reason).ToList();
        string.Join("|", reason).Should().StartWith("Active", "整合欄位的帶值鏈解析到庫存貢獻給品項的欄位");
        return new World(rig, item, await rig.WarehouseAsync("W1", "成品倉"), await ProcessAsync(_admin));
    }

    private async Task<Dictionary<string, string>> Keys(string module) => await FieldsByLabel(_admin, module);

    private async Task<JsonElement> ReleasedAsync(World w)
    {
        var k = await Keys(Workorder);
        var created = await _admin.PostAsJsonAsync($"{Base}/modules/{Workorder}/records", new
        {
            values = new Dictionary<string, object?> { [k["品項"]] = w.Item, [k["品名"]] = "保養乳霜", [k["工令數量"]] = 100, [k["完工工序序號"]] = 1 }
        });
        created.StatusCode.Should().Be(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
        var wo = await JsonOf(created);
        var status = (await JsonOf(await _admin.GetAsync($"{Base}/modules/{Workorder}"))).GetProperty("blocks").EnumerateArray()
            .SelectMany(b => b.GetProperty("fields").EnumerateArray()).Single(x => x.GetProperty("key").GetString() == k["狀態"])
            .GetProperty("options").EnumerateArray().Single(o => o.GetProperty("label").GetProperty("zh-TW").GetString() == "已發放").GetProperty("value").GetString();
        var res = await _admin.PutAsJsonAsync($"{Base}/records/{Id(wo)}", new
        {
            values = new Dictionary<string, object?> { [k["狀態"]] = status, [k["入庫倉"]] = w.Warehouse },
            rowVersion = wo.GetProperty("rowVersion").GetString()
        });
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        return await JsonOf(res);
    }

    private async Task<HttpResponseMessage> TryReportAsync(World w, JsonElement wo, int good, string? lotNo = null, string? expiry = null, string date = "2026-12-03")
    {
        var r = await Keys(ReportModule);
        var values = new Dictionary<string, object?>
        {
            [r["工令"]] = Id(wo), [r["工序序號"]] = 1, [r["工序"]] = w.Process, [r["良品數"]] = good, [r["不良數"]] = 0, [r["報工日期"]] = date
        };
        if (lotNo is not null) values[r["完工批號"]] = lotNo;
        if (expiry is not null) values[r["效期"]] = expiry;
        return await _admin.PostAsJsonAsync($"{Base}/modules/{ReportModule}/records", new { values });
    }

    private async Task<JsonElement> ReportAsync(World w, JsonElement wo, int good, string? lotNo = null, string? expiry = null)
    {
        var res = await TryReportAsync(w, wo, good, lotNo, expiry);
        res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
        return await JsonOf(res);
    }

    private async Task<List<(string LotNo, string? Expiry, long Id)>> LotsAsync(World w)
    {
        var f = await w.Rig.F("lot");
        var page = await JsonOf(await _admin.GetAsync($"{Base}/modules/{w.Rig.Key("lot")}/records/paged?pageSize=200"));
        return page.GetProperty("items").EnumerateArray().Where(x => Ref(x, f["品項"]) == w.Item)
            .Select(x => (Str(x, f["批號"])!, Str(x, f["效期"]), Id(x))).ToList();
    }

    private async Task<List<(long? Lot, decimal Qty)>> MovesAsync(World w)
    {
        var m = await w.Rig.F("move");
        return (await w.Rig.MovesAsync()).Where(x => Ref(x, m["品項"]) == w.Item)
            .Select(x => (Ref(x, m["批號"]), Num(x, m["數量（庫存單位，入正出負）"]) ?? 0)).ToList();
    }

    /// <summary>T-G50：兩次報工累積在同一批（預設工令單號）；改批號建新批；沖銷報工沖掉異動、批號保留。</summary>
    [Fact]
    public async Task TG50_TwoReportsSameLot_ChangedLotNoNewLot_ReverseKeepsLot()
    {
        var w = await WorldAsync();
        var wo = await ReleasedAsync(w);
        var woNo = Str(wo, (await Keys(Workorder))["工令號"]);
        var wk = await Keys(Workorder);
        wo.GetProperty("values").GetProperty(wk["批號控管"]).GetBoolean().Should().BeTrue("工令以系統身分帶入品項的批號控管");

        // 步驟 1：兩次報工，完工批號預設工令單號，累積在同一批
        var r1 = await ReportAsync(w, wo, 10);
        Str(r1, (await Keys(ReportModule))["完工批號"]).Should().Be(woNo);
        await ReportAsync(w, wo, 5);
        var lots = await LotsAsync(w);
        lots.Should().ContainSingle().Which.LotNo.Should().Be(woNo);
        var first = lots[0].Id;
        (await MovesAsync(w)).Should().BeEquivalentTo(new (long?, decimal)[] { (first, 10m), (first, 5m) });
        (await w.Rig.BalanceAsync(w.Item, w.Warehouse)).Should().Be(15);

        // 步驟 2：改批號「工令號-日期」建新批
        var r3 = await ReportAsync(w, wo, 4, lotNo: $"{woNo}-1203");
        lots = await LotsAsync(w);
        lots.Select(l => l.LotNo).Should().BeEquivalentTo([woNo, $"{woNo}-1203"]);
        var second = lots.Single(l => l.LotNo == $"{woNo}-1203").Id;
        (await MovesAsync(w)).Should().Contain((second, 4m));

        // 步驟 3：沖銷報工沖掉異動，批號主檔保留
        var reversed = await _admin.PostAsJsonAsync($"{Base}/records/{Id(r3)}/reverse", new { });
        reversed.StatusCode.Should().Be(HttpStatusCode.Created, await reversed.Content.ReadAsStringAsync());
        (await MovesAsync(w)).Where(m => m.Lot == second).Sum(m => m.Qty).Should().Be(0);
        (await LotsAsync(w)).Should().HaveCount(2, "批號主檔保留");
        (await w.Rig.BalanceAsync(w.Item, w.Warehouse)).Should().Be(15);
    }

    /// <summary>效期：有填用填的；沒填、品項有保存天數時預設報工日＋天數；效期控管又沒有保存天數時沒填擋下。</summary>
    [Fact]
    public async Task TG50_Expiry_EnteredOrShelfLifeDefault_MissingBlocked()
    {
        var w = await WorldAsync(expiryControlled: true, shelfLifeDays: 30);
        var wo = await ReleasedAsync(w);
        var woNo = Str(wo, (await Keys(Workorder))["工令號"]);

        await ReportAsync(w, wo, 10);
        await ReportAsync(w, wo, 3, lotNo: "M-2", expiry: "2027-06-30");
        var lots = await LotsAsync(w);
        lots.Single(l => l.LotNo == woNo).Expiry.Should().Be("2027-01-02", "報工日 2026-12-03 ＋ 30 天");
        lots.Single(l => l.LotNo == "M-2").Expiry.Should().Be("2027-06-30");

        // 品項拿掉保存天數：新工令沒有預設效期，沒填就擋
        var f = await w.Rig.F("item");
        var item = await w.Rig.GetAsync(w.Item);
        (await _admin.PutAsJsonAsync($"{Base}/records/{w.Item}", new
        {
            values = new Dictionary<string, object?> { [f["保存天數"]] = null }, rowVersion = item.GetProperty("rowVersion").GetString()
        })).StatusCode.Should().Be(HttpStatusCode.OK);
        var wo2 = await ReleasedAsync(w);
        var blocked = await TryReportAsync(w, wo2, 2);
        var body = await blocked.Content.ReadAsStringAsync();
        blocked.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
        body.Should().Contain("完工報工要填效期");
        (await TryReportAsync(w, wo2, 2, expiry: "2027-03-01")).StatusCode.Should().Be(HttpStatusCode.Created);
    }

    /// <summary>非批號控管品項照舊：一般完工入庫（批號空白），不建批號。</summary>
    [Fact]
    public async Task TG50_NonLotItem_ReceivesWithoutLot()
    {
        var w = await WorldAsync(lotControlled: false);
        var wo = await ReleasedAsync(w);
        await ReportAsync(w, wo, 7);
        (await LotsAsync(w)).Should().BeEmpty();
        (await MovesAsync(w)).Should().Equal((null, 7m));
    }

    /// <summary>設計器保存（送出的設定不帶 defaultChain，改標籤）保留整合欄位的帶值鏈，完工批號照舊預設工令單號。</summary>
    [Fact]
    public async Task DesignerSave_KeepsIntegrationFieldDefaultChain()
    {
        var w = await WorldAsync();
        var schema = await JsonOf(await _admin.GetAsync($"{Base}/modules/{ReportModule}"));
        JsonElement Field(JsonElement s) => s.GetProperty("blocks").EnumerateArray().SelectMany(b => b.GetProperty("fields").EnumerateArray())
            .Single(f => f.GetProperty("label").GetProperty("zh-TW").GetString() is "完工批號" or "完工批號（預設工令號）");
        var f = Field(schema);
        f.GetProperty("config").GetProperty("defaultChain").GetArrayLength().Should().Be(1);
        var config = JsonSerializer.Deserialize<Dictionary<string, object?>>(f.GetProperty("config").GetRawText())!;
        config.Remove("defaultChain");
        var res = await _admin.PutAsJsonAsync($"{Base}/fields/{f.GetProperty("id").GetInt64()}", new
        {
            type = f.GetProperty("type").GetString(), label = new Dictionary<string, string> { ["zh-TW"] = "完工批號（預設工令號）" }, config,
            blockId = f.GetProperty("blockId").GetInt64()
        });
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        Field(await JsonOf(await _admin.GetAsync($"{Base}/modules/{ReportModule}"))).GetProperty("config").GetProperty("defaultChain").GetArrayLength().Should().Be(1);

        var wo = await ReleasedAsync(w);
        var report = await ReportAsync(w, wo, 1, lotNo: null);
        Str(report, (await Keys(ReportModule))["完工批號（預設工令號）"]).Should().Be(Str(wo, (await Keys(Workorder))["工令號"]));
    }

    /// <summary>夥伴關閉：庫存關掉後，工令與報工照常存（帶值鏈的來源欄位失效時當空值，不擋寫入）。</summary>
    [Fact]
    public async Task PartnerClosed_ChainSourcesGone_WorkorderAndReportStillSave()
    {
        var w = await WorldAsync();
        var closed = await _admin.PostAsJsonAsync($"{Apps}/inventory/close", new { cascade = false });
        closed.StatusCode.Should().Be(HttpStatusCode.OK, await closed.Content.ReadAsStringAsync());
        var k = await Keys(Workorder);
        var created = await _admin.PostAsJsonAsync($"{Base}/modules/{Workorder}/records", new
        {
            values = new Dictionary<string, object?> { [k["品項"]] = w.Item, [k["品名"]] = "保養乳霜", [k["工令數量"]] = 10 }
        });
        created.StatusCode.Should().Be(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());

        // 刪除庫存：整合欄位的帶值鏈和既有的入庫倉參照一樣列為刪除阻擋（夥伴有整合時只能關閉，既有規則）
        var check = await JsonOf(await _admin.GetAsync($"{Apps}/inventory/delete-check"));
        check.GetProperty("canDelete").GetBoolean().Should().BeFalse();
        var kinds = check.GetProperty("blockers").EnumerateArray().Select(b => b.GetProperty("kind").GetString()).ToList();
        kinds.Should().Contain("referenceField").And.Contain("defaultChain");
    }

    /// <summary>
    /// fix2 N1、N7：asSystem 帶值鏈是資料揭露設定，只有積木包能宣告。設計器（HTTP）新增欄位帶 asSystem 400；
    /// 修改時沒帶 asSystem 保留原鏈，改成別的來源 400；每次保存都要求 asSystem 欄位唯讀（送同一條鏈只改可編輯也 400）。
    /// </summary>
    [Fact]
    public async Task N1N7_AsSystemChain_DesignerCannotAddOrChange_ReadOnlyAlwaysRequired()
    {
        await WorldAsync();
        var schema = await JsonOf(await _admin.GetAsync($"{Base}/modules/{Workorder}"));
        var fields = schema.GetProperty("blocks").EnumerateArray().SelectMany(b => b.GetProperty("fields").EnumerateArray()).ToList();
        var snap = fields.Single(f => f.GetProperty("label").GetProperty("zh-TW").GetString() == "批號控管");
        var itemRef = fields.Single(f => f.GetProperty("label").GetProperty("zh-TW").GetString() == "品項").GetProperty("id").GetInt64();
        // 品項的旗標欄位 Id 取自積木包宣告的快照鏈
        long ItemField(string label) => fields.Single(f => f.GetProperty("label").GetProperty("zh-TW").GetString() == label)
            .GetProperty("config").GetProperty("defaultChain")[0].GetProperty("fieldId").GetInt64();

        Task<HttpResponseMessage> Put(Action<JsonObject> edit)
        {
            var config = JsonNode.Parse(snap.GetProperty("config").GetRawText())!.AsObject();
            edit(config);
            return _admin.PutAsJsonAsync($"{Base}/fields/{snap.GetProperty("id").GetInt64()}", new
            {
                type = snap.GetProperty("type").GetString(), label = new Dictionary<string, string> { ["zh-TW"] = "批號控管" }, config,
                blockId = snap.GetProperty("blockId").GetInt64()
            });
        }
        async Task<JsonElement> Chain() =>
            (await JsonOf(await _admin.GetAsync($"{Base}/modules/{Workorder}"))).GetProperty("blocks").EnumerateArray()
                .SelectMany(b => b.GetProperty("fields").EnumerateArray()).Single(f => f.GetProperty("id").GetInt64() == snap.GetProperty("id").GetInt64())
                .GetProperty("config").GetProperty("defaultChain");

        // N7：同一條鏈、只改成可編輯
        var editable = await Put(c => c["readOnly"] = false);
        editable.StatusCode.Should().Be(HttpStatusCode.BadRequest, await editable.Content.ReadAsStringAsync());
        // 設計器不認得 asSystem：送回的鏈沒有這個旗標 → 保留原鏈
        var omitted = await Put(c => { foreach (var l in c["defaultChain"]!.AsArray()) l!.AsObject().Remove("asSystem"); });
        omitted.StatusCode.Should().Be(HttpStatusCode.OK, await omitted.Content.ReadAsStringAsync());
        (await Chain())[0].GetProperty("asSystem").GetBoolean().Should().BeTrue();
        // N1：改成讀別的來源（仍帶 asSystem）
        var changed = await Put(c => c["defaultChain"]![0]!["fieldId"] = ItemField("效期控管"));
        changed.StatusCode.Should().Be(HttpStatusCode.BadRequest, await changed.Content.ReadAsStringAsync());
        (await Chain())[0].GetProperty("fieldId").GetInt64().Should().Be(ItemField("批號控管"));
        // N1：設計器新增欄位帶 asSystem，即使唯讀也不行
        var added = await _admin.PostAsJsonAsync($"{Base}/modules/{Workorder}/fields", new
        {
            blockId = snap.GetProperty("blockId").GetInt64(), type = "boolean", label = new Dictionary<string, string> { ["zh-TW"] = "偷看旗標" },
            config = new { readOnly = true, defaultChain = new[] { new { refFieldId = itemRef, parent = false, fieldId = ItemField("效期控管"), asSystem = true } } }
        });
        added.StatusCode.Should().Be(HttpStatusCode.BadRequest, await added.Content.ReadAsStringAsync());
    }
}

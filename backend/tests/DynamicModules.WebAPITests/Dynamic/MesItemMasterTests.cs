using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DynamicModules.Domain.Data;
using DynamicModules.Domain.Entities.Dynamic;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>MES 改用主檔品項（apps/production.app.json，共用主檔設計 §11.2；方法名前綴 P0_n 是驗收案例編號）。</summary>
public class MesItemMasterTests : IDisposable
{
    private const string Apps = Base + "/apps";
    private readonly TestApp _app = new(seedDemoPeople: false, fileDatabase: true);
    private readonly HttpClient _admin;

    public MesItemMasterTests() => _admin = _app.AsUser();

    public void Dispose() => _app.Dispose();

    private static async Task Open(HttpClient admin, string id)
    {
        string[] groups = id switch
        {
            "production" => ["viewer", "floor", "qa", "planner"],
            "crm" => ["sales", "manager"],
            "sales" => ["sales", "manager", "viewer"],
            _ => ["buyer", "keeper", "manager"]
        };
        var res = await admin.PostAsJsonAsync($"{Apps}/packages/{id}/open",
            new { groupMap = groups.ToDictionary(g => g, _ => (object)new { mode = "create" }) });
        res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
    }

    private static long Id(JsonElement record) => record.GetProperty("id").GetInt64();

    private static string? Str(JsonElement record, string key) =>
        record.GetProperty("values").TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static decimal? Num(JsonElement record, string key) =>
        record.GetProperty("values").TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDecimal() : null;

    private async Task<JsonElement> Get(long id) => await JsonOf(await _admin.GetAsync($"{Base}/records/{id}"));

    private async Task<HttpResponseMessage> Post(string module, Dictionary<string, object> byLabel)
    {
        var f = await FieldsByLabel(_admin, module);
        return await _admin.PostAsJsonAsync($"{Base}/modules/{module}/records", new { values = byLabel.ToDictionary(v => f[v.Key], v => v.Value) });
    }

    private static async Task<JsonElement> Created(HttpResponseMessage res)
    {
        res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
        return await JsonOf(res);
    }

    // ---- P0-3 ----

    public static TheoryData<string> Orders => new()
    {
        "crm,production,inventory", "crm,inventory,production", "production,crm,inventory",
        "production,inventory,crm", "inventory,crm,production", "inventory,production,crm"
    };

    [Theory]
    [MemberData(nameof(Orders))]
    public async Task P0_3_OpenOrder_DoesNotChangeItemFields(string order)
    {
        foreach (var id in order.Split(',')) await Open(_admin, id);

        using var scope = _app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
        var module = db.Set<Module>().Single(m => m.Key == ItemModule);
        var blocks = db.Set<Block>().Where(b => b.ModuleId == module.Id).OrderBy(b => b.Sequence).ToList();
        var fields = blocks.Select(b => db.Set<Field>().Where(f => f.BlockId == b.Id && f.Status == FieldStatus.Active).OrderBy(f => f.Sequence)
            .ToList().Select(f => f.LabelI18n.Resolve("zh-TW")).ToList()).ToList();

        blocks.Select(b => b.LabelI18n.Resolve("zh-TW")).Should().Equal("基本資料", "庫存");
        fields[0].Should().Equal("品號", "名稱", "品項類型", "分類", "庫存單位", "預設採購單位", "預設銷售單位", "參考售價（每預設銷售單位）", "進價（每預設採購單位）", "供應方式", "所屬款式", "啟用");
        fields[1].Should().Equal("批號控管", "效期控管", "快到期提醒天數", "保存天數");   // s4p1 安全庫存拿掉，改由採購貢獻的最低量取代（D-06）
    }

    // ---- P0-8、P0-11 ----

    [Fact]
    public async Task P0_8_WorkOrderAndLines_SnapshotTheItem()
    {
        await Open(_admin, "production");
        var item = await ItemAsync(_admin, "示範品", "A-100", price: 100, cost: 60, unit: "個");

        var wo = await Created(await Post("prod-workorder", new() { ["品項"] = item, ["工令數量"] = 5 }));
        var w = await FieldsByLabel(_admin, "prod-workorder");
        Str(wo, w["品號"]).Should().Be("A-100");
        Str(wo, w["品名"]).Should().Be("示範品");
        Num(wo, w["單位"]).Should().Be(await ApiTestKit.UnitIdAsync(_admin), "工令單位帶品項的庫存單位");
        var renamed = await _admin.PutAsJsonAsync($"{Base}/records/{Id(wo)}", new
        {
            values = new Dictionary<string, object> { [w["品名"]] = "示範品（藍）" }, rowVersion = wo.GetProperty("rowVersion").GetString()
        });
        renamed.StatusCode.Should().Be(HttpStatusCode.OK, await renamed.Content.ReadAsStringAsync());
        var saved = await Get(Id(wo));
        Str(saved, w["品號"]).Should().Be("A-100");
        Str(saved, w["品名"]).Should().Be("示範品（藍）");

        // pb2 起報價、訂單在銷售積木包，明細的品項快照照舊
        await Open(_admin, "sales");
        var customer = await PartnerAsync(_admin, "宏達科技", owner: ""); // 本測試沒有種子人員
        var (line, l) = await HeaderWithLine("sales-order", customer, "sales-order-line", new() { ["品項"] = item, ["數量"] = 2 });
        Str(line, l["品號"]).Should().Be("A-100");
        Str(line, l["品名"]).Should().Be("示範品");
        Num(line, l["單位"]).Should().Be(await ApiTestKit.UnitIdAsync(_admin), "單位帶品項的庫存單位");
        Num(line, l["單價"]).Should().Be(100m);

        var (quoteLine, q) = await HeaderWithLine("sales-quote", customer, "sales-quote-line",
            new() { ["品號"] = "X-1", ["品名"] = "手打品", ["數量"] = 1, ["單位"] = await ApiTestKit.UnitIdAsync(_admin) });
        Str(quoteLine, q["品號"]).Should().Be("X-1");
        Num(quoteLine, q["品項"]).Should().BeNull();
    }

    /// <summary>一張只填客戶的表頭加一列明細；回傳存好的那列與明細的欄位對照。</summary>
    private async Task<(JsonElement Line, Dictionary<string, string> Fields)> HeaderWithLine(
        string header, long customer, string lineModule, Dictionary<string, object> lineValues)
    {
        var h = await FieldsByLabel(_admin, header);
        var l = await FieldsByLabel(_admin, lineModule);
        var doc = await Created(await _admin.PostAsJsonAsync($"{Base}/modules/{header}/records", new
        {
            values = new Dictionary<string, object> { [h["客戶"]] = customer },
            details = new Dictionary<string, object[]> { [lineModule] = [new { values = lineValues.ToDictionary(v => l[v.Key], v => v.Value) }] }
        }));
        return (doc.GetProperty("details").GetProperty(lineModule)[0], l);
    }

    [Fact]
    public async Task P0_11_WorkOrder_RejectsServiceItems_AndRequiresAnItem()
    {
        await Open(_admin, "production");
        var part = await ItemAsync(_admin, "示範品", "A-100");
        var service = await ItemAsync(_admin, "安裝服務", "S-1", type: "服務");
        var w = await FieldsByLabel(_admin, "prod-workorder");

        var guarded = await Post("prod-workorder", new() { ["品項"] = service, ["工令數量"] = 1 });
        guarded.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await JsonOf(guarded)).GetProperty("errors").TryGetProperty(w["品項"], out _).Should().BeTrue(await guarded.Content.ReadAsStringAsync());

        var missing = await Post("prod-workorder", new() { ["品名"] = "沒選品項", ["工令數量"] = 1 });
        missing.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await JsonOf(missing)).GetProperty("errors").EnumerateObject().Select(e => e.Name).Should().Equal(w["品項"]);

        await Created(await Post("prod-workorder", new() { ["品項"] = part, ["工令數量"] = 1 }));
    }
}

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DynamicModules.Domain.Data;
using DynamicModules.Domain.Entities.Dynamic;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>三個內建應用程式（客戶開發、生產、庫存）彼此獨立：只開其中一個、兩個、三個都能用；關掉一個，其他的與既有資料不受影響。</summary>
public class AppCombinationTests : IDisposable
{
    private const string Apps = Base + "/apps";
    private readonly TestApp _app = new();
    private readonly HttpClient _admin;

    public AppCombinationTests() => _admin = _app.AsUser();

    public void Dispose() => _app.Dispose();

    private Dictionary<string, long> GroupIds()
    {
        using var scope = _app.Services.CreateScope();
        return scope.ServiceProvider.GetRequiredService<DynamicDbContext>().Set<PermissionGroup>().ToDictionary(g => g.Key, g => g.Id);
    }

    private object MapOf(params (string Code, string Group)[] map)
    {
        var ids = GroupIds();
        return new { groupMap = map.ToDictionary(m => m.Code, m => (object)new { mode = "map", groupId = ids[m.Group] }) };
    }

    private async Task<JsonElement> Open(string id)
    {
        var body = id switch
        {
            "production" => MapOf(("viewer", "sales"), ("floor", "floor"), ("qa", "qa"), ("planner", "planner")),
            "crm" => MapOf(("sales", "sales"), ("manager", "sales-manager")),
            _ => MapOf(("buyer", "purchasing"), ("keeper", "warehouse"), ("manager", "ops-manager"))
        };
        var res = await _admin.PostAsJsonAsync($"{Apps}/packages/{id}/open", body);
        res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
        return await JsonOf(res);
    }

    private static string KeyOf(JsonElement app, string code) =>
        app.GetProperty("modules").EnumerateArray().Single(m => m.GetProperty("code").GetString() == code).GetProperty("key").GetString()!;

    private async Task<string> FieldKey(string moduleKey, string label)
    {
        var module = await JsonOf(await _admin.GetAsync($"{Base}/modules/{moduleKey}"));
        return module.GetProperty("blocks").EnumerateArray().SelectMany(b => b.GetProperty("fields").EnumerateArray())
            .Single(f => f.GetProperty("label").GetProperty("zh-TW").GetString() == label).GetProperty("key").GetString()!;
    }

    /// <summary>在共用主檔品項新增一筆（品號沒有預設值，每次給一個）。</summary>
    private async Task<HttpResponseMessage> CreateItem(string name) =>
        await _admin.PostAsJsonAsync($"{Base}/modules/{ItemModule}/records", new
        {
            values = new Dictionary<string, object?>
            {
                [await FieldKey(ItemModule, "品號")] = "T-" + Guid.NewGuid().ToString("N")[..8],
                [await FieldKey(ItemModule, "名稱")] = name,
                [await FieldKey(ItemModule, "庫存單位")] = await ApiTestKit.UnitIdAsync(_admin)
            }
        });

    private async Task<HttpResponseMessage> CreateWarehouse(JsonElement inventory, string code, string name)
    {
        var key = KeyOf(inventory, "warehouse");
        return await _admin.PostAsJsonAsync($"{Base}/modules/{key}/records",
            new { values = new Dictionary<string, object?> { [await FieldKey(key, "倉庫代號")] = code, [await FieldKey(key, "名稱")] = name } });
    }

    private async Task<int> Count(string moduleKey) =>
        (await JsonOf(await _admin.GetAsync($"{Base}/modules/{moduleKey}/records/paged?currentPage=1&pagesSize=50"))).GetProperty("totalCount").GetInt32();

    private async Task<HashSet<string>> MenuKeys() =>
        (await JsonOf(await _admin.GetAsync($"{Base}/menu"))).EnumerateArray().Select(i => i.GetProperty("key").GetString()!).ToHashSet();

    [Fact]
    public async Task MesOnly_OpensAndCreatesNothingOfTheOthers()
    {
        var mes = await Open("production");

        var menu = await MenuKeys();
        menu.Should().Contain(KeyOf(mes, "workorder")).And.OnlyContain(k => !k.StartsWith("inv-"));
        (await _admin.GetAsync($"{Base}/modules/inv-warehouse")).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task InventoryOnly_OpensAndWorksWithoutMes()
    {
        await Open("inventory");

        (await CreateItem("示範品項")).StatusCode.Should().Be(HttpStatusCode.Created);
        (await MenuKeys()).Should().OnlyContain(k => !k.StartsWith("mes-") && !k.StartsWith("prod-"));
    }

    [Fact]
    public async Task AllThree_OpenTogether_AndEachKeepsItsOwnModulesReportsAndCodes()
    {
        var crm = await Open("crm");
        var mes = await Open("production");
        var inv = await Open("inventory");

        var keys = new[] { crm, mes, inv }.SelectMany(a => a.GetProperty("modules").EnumerateArray().Select(m => m.GetProperty("key").GetString()!)).ToList();
        keys.Should().OnlyHaveUniqueItems("模組鍵不重複");
        var apps = await JsonOf(await _admin.GetAsync(Apps));
        apps.EnumerateArray().Select(a => a.GetProperty("key").GetString()).Should()
            .BeEquivalentTo(["crm", "production", "inventory", "partner", "contact", "item", "address", "currency"], "用到的共用主檔隨應用程式自動開啟（送貨地址隨庫存，pb3 D-09；幣別隨庫存，txh）");

        // 事件、檢查、列印範本、轉換的代碼全站不重複（各套件用 mes-／inv-／crm- 前綴）
        var catalog = _app.Services.GetRequiredService<DynamicModules.Application.Dynamic.AppService.AppCatalog>();
        var codes = catalog.BuiltIns.SelectMany(p => (p.Events ?? []).Select(e => e.Code)
            .Concat((p.Checks ?? []).Select(c => c.Code)).Concat((p.PrintTemplates ?? []).Select(t => t.Code))
            .Concat((p.Conversions ?? []).Select(c => c.Code))).ToList();
        codes.Should().OnlyHaveUniqueItems();
    }

    [Fact]
    public async Task ClosingOne_LeavesTheOthersWritable_AndItsOwnDataReadable_AndReopenKeepsIt()
    {
        var mes = await Open("production");
        var inv = await Open("inventory");
        (await CreateItem("示範品項")).StatusCode.Should().Be(HttpStatusCode.Created);
        (await CreateWarehouse(inv, "WH-1", "主倉")).StatusCode.Should().Be(HttpStatusCode.Created);

        (await _admin.PostAsJsonAsync($"{Apps}/production/close", new { cascade = false })).EnsureSuccessStatusCode();

        // 庫存不受影響，MES 的模組唯讀
        (await CreateItem("關閉後新增的品項")).StatusCode.Should().Be(HttpStatusCode.Created);
        (await Count(ItemModule)).Should().Be(2);
        var woKey = KeyOf(mes, "workorder");
        (await _admin.GetAsync($"{Base}/modules/{woKey}/records/paged?currentPage=1&pagesSize=10")).StatusCode.Should().Be(HttpStatusCode.OK);
        var blocked = await _admin.PostAsJsonAsync($"{Base}/modules/{woKey}/records", new { values = new Dictionary<string, object?>() });
        ((int)blocked.StatusCode).Should().BeInRange(400, 499);

        (await _admin.PostAsync($"{Apps}/production/reopen", null)).EnsureSuccessStatusCode();
        (await Count(ItemModule)).Should().Be(2);
    }

    [Fact]
    public async Task ClosingInventory_LeavesMesWritable()
    {
        var mes = await Open("production");
        var inv = await Open("inventory");
        (await _admin.PostAsJsonAsync($"{Apps}/inventory/close", new { cascade = false })).EnsureSuccessStatusCode();

        // 生產自己的模組照常可寫（pb4 起設備搬到設備保養，改用工序主檔示範）
        var key = KeyOf(mes, "process");
        var process = await _admin.PostAsJsonAsync($"{Base}/modules/{key}/records", new
        {
            values = new Dictionary<string, object?> { [await FieldKey(key, "代碼")] = "P-1", [await FieldKey(key, "名稱")] = "沖壓" }
        });
        process.StatusCode.Should().Be(HttpStatusCode.Created, await process.Content.ReadAsStringAsync());
        // 品項主檔 MES 還在用、照常可寫；庫存自己的模組唯讀
        (await CreateItem("MES 還在用的品項")).StatusCode.Should().Be(HttpStatusCode.Created);
        ((int)(await CreateWarehouse(inv, "WH-9", "不該成功")).StatusCode).Should().BeInRange(400, 499);
    }
}

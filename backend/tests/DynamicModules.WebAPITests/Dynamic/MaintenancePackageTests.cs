using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using DynamicModules.Domain.Data;
using DynamicModules.Domain.Entities.Dynamic;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// pb4 設備主檔 equipment 與設備保養 maintenance（D-03～D-05、D-19 的 TD-03）：只開設備保養時設備主檔自動開啟、
/// 保養欄位由設備保養貢獻；報修與保養的規則照生產現況搬過來；範本（測試用 tpl-asset）也能替設備主檔貢獻欄位，
/// 關閉後凍結、刪除後授權移除；關閉設備保養後保養區塊唯讀保留。
/// </summary>
public class MaintenancePackageTests : IDisposable
{
    private const string Apps = Base + "/apps";
    private const string Equipment = "master-equipment", Repair = "maint-repair", Care = "maint-care";
    private readonly TestApp _app = new();
    private readonly HttpClient _admin;

    public MaintenancePackageTests() => _admin = _app.AsUser();

    public void Dispose() => _app.Dispose();

    private Dictionary<string, long> GroupIds()
    {
        using var scope = _app.Services.CreateScope();
        return scope.ServiceProvider.GetRequiredService<DynamicDbContext>().Set<PermissionGroup>().ToDictionary(g => g.Key, g => g.Id);
    }

    /// <summary>開啟輔助（照 AppCombinationTests.Open 的 MapOf）：群組對照到測試種子群組，設備主檔的 steward 對到 mis。</summary>
    private async Task<JsonElement> Open(string id, params (string Code, string Group)[] map)
    {
        var ids = GroupIds();
        if (map.Length == 0 && id == "maintenance") map = [("maint", "maint"), ("floor", "floor")];
        var body = new
        {
            groupMap = map.ToDictionary(m => m.Code, m => (object)new { mode = "map", groupId = ids[m.Group] }),
            masters = new Dictionary<string, object>
            {
                ["equipment"] = new Dictionary<string, object> { ["steward"] = new { mode = "map", groupId = ids["mis"] } }
            }
        };
        var res = await _admin.PostAsJsonAsync($"{Apps}/packages/{id}/open", body);
        res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
        return await JsonOf(res);
    }

    private async Task ImportAssetTemplate()
    {
        var res = await _admin.PostAsync($"{Apps}/packages/import",
            new StringContent(AppTestPackagesAsset.Template(), Encoding.UTF8, "application/json"));
        res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
    }

    /// <summary>匯入並開啟 tpl-asset，asset 對到 <paramref name="group"/>。</summary>
    private async Task OpenAsset(string group = "design")
    {
        await ImportAssetTemplate();
        await Open(AppTestPackagesAsset.Id, ("asset", group));
    }

    private async Task Close(string id) =>
        (await _admin.PostAsJsonAsync($"{Apps}/{id}/close", new { cascade = false })).StatusCode.Should().Be(HttpStatusCode.OK);

    private async Task DeleteApp(string id)
    {
        var preview = await _admin.DeleteAsync($"{Apps}/{id}?purged=-1");
        var check = await JsonOf(preview);
        preview.StatusCode.Should().Be(HttpStatusCode.Conflict, check.ToString());
        check.GetProperty("canDelete").GetBoolean().Should().BeTrue(check.ToString());
        var res = await _admin.DeleteAsync($"{Apps}/{id}?purged={check.GetProperty("purgedTotal").GetInt32()}");
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
    }

    private async Task<string> AppStatus(string key) =>
        (await JsonOf(await _admin.GetAsync(Apps))).EnumerateArray()
            .Single(a => a.GetProperty("key").GetString() == key).GetProperty("status").GetString()!;

    private async Task<List<JsonElement>> Blocks(string moduleKey) =>
        [.. (await JsonOf(await _admin.GetAsync($"{Base}/modules/{moduleKey}"))).GetProperty("blocks").EnumerateArray()];

    private static List<string> Labels(JsonElement block) =>
        [.. block.GetProperty("fields").EnumerateArray().Select(f => f.GetProperty("label").GetProperty("zh-TW").GetString()!)];

    private async Task<string> Option(string moduleKey, string field, string option) =>
        (await Blocks(moduleKey)).SelectMany(b => b.GetProperty("fields").EnumerateArray())
            .Single(f => f.GetProperty("label").GetProperty("zh-TW").GetString() == field).GetProperty("options").EnumerateArray()
            .Single(o => o.GetProperty("label").GetProperty("zh-TW").GetString() == option).GetProperty("value").GetString()!;

    private Task<HttpResponseMessage> Post(string moduleKey, Dictionary<string, object?> values) =>
        _admin.PostAsJsonAsync($"{Base}/modules/{moduleKey}/records", new { values });

    private static async Task<JsonElement> Ok(HttpResponseMessage res, HttpStatusCode expected = HttpStatusCode.Created)
    {
        res.StatusCode.Should().Be(expected, await res.Content.ReadAsStringAsync());
        return await JsonOf(res);
    }

    private static long Id(JsonElement record) => record.GetProperty("id").GetInt64();

    private async Task<JsonElement> Get(long id) => await Ok(await _admin.GetAsync($"{Base}/records/{id}"), HttpStatusCode.OK);

    private async Task<HttpResponseMessage> Put(long id, Dictionary<string, object?> values)
    {
        var current = await Get(id);
        return await _admin.PutAsJsonAsync($"{Base}/records/{id}", new { values, rowVersion = current.GetProperty("rowVersion").GetString() });
    }

    private static string Text(string body) => System.Text.RegularExpressions.Regex.Unescape(body);

    private static async Task<Dictionary<string, string[]>> Errors(HttpResponseMessage res)
    {
        var body = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
        return JsonDocument.Parse(body).RootElement.GetProperty("errors").EnumerateObject()
            .ToDictionary(p => p.Name, p => p.Value.EnumerateArray().Select(e => e.GetString()!).ToArray());
    }

    /// <summary>設備：設備編號、名稱，加上額外欄位（標籤 → 值）。</summary>
    private async Task<JsonElement> CreateEquipment(string no, string name, params (string Label, object? Value)[] extra)
    {
        var k = await FieldsByLabel(_admin, Equipment);
        var values = new Dictionary<string, object?> { [k["設備編號"]] = no, [k["名稱"]] = name };
        foreach (var (label, value) in extra) values[k[label]] = value;
        return await Ok(await Post(Equipment, values));
    }

    /// <summary>報修單：報修日期 <paramref name="reportDate"/>，狀態預設待處理。</summary>
    private async Task<JsonElement> CreateRepair(long equipment, DateOnly reportDate)
    {
        var r = await FieldsByLabel(_admin, Repair);
        return await Ok(await Post(Repair, new()
        {
            [r["設備"]] = equipment, [r["申請人"]] = "admin", [r["報修日期"]] = Iso(reportDate), [r["故障說明"]] = "空壓機漏氣"
        }));
    }

    private static string Iso(DateOnly d) => d.ToString("yyyy-MM-dd");

    private static DateOnly Today => DateOnly.FromDateTime(DateTime.Today);

    /// <summary>設備主檔模組權限裡群組 <paramref name="groupId"/> 那一列的權限（權限 API 列出所有群組，沒授權的整列 false）。</summary>
    private async Task<JsonElement> GrantOf(long groupId) =>
        (await JsonOf(await _admin.GetAsync($"{Base}/modules/{Equipment}/permissions"))).GetProperty("groups").EnumerateArray()
            .Single(g => g.GetProperty("groupId").GetInt64() == groupId).GetProperty("privileges");

    // PB4-02
    [Fact]
    public async Task MaintenanceOnly_EquipmentMasterOpens()
    {
        await Open("maintenance");

        (await AppStatus("equipment")).Should().Be("Open");
        var blocks = await Blocks(Equipment);
        blocks.Select(b => b.GetProperty("label").GetProperty("zh-TW").GetString()).Should().Equal("基本資料", "設備保養");
        Labels(blocks[0]).Should().BeEquivalentTo("設備編號", "名稱", "類別", "型號", "序號", "放置地點", "啟用");
        Labels(blocks[1]).Should().BeEquivalentTo("上次保養日", "保養週期（天）", "累計運轉時數");

        await CreateEquipment("EQ-001", "空壓機", ("類別", await Option(Equipment, "類別", "生產設備")), ("保養週期（天）", 30));
    }

    // PB4-03 後端
    [Fact]
    public async Task Equipment_NoMissing_Required()
    {
        await Open("maintenance");
        var k = await FieldsByLabel(_admin, Equipment);

        var errors = await Errors(await Post(Equipment, new() { [k["名稱"]] = "堆高機" }));

        errors[k["設備編號"]].Should().Contain("此欄位必填");
    }

    // PB4-04 後端
    [Fact]
    public async Task Equipment_CycleOptional_CareCycleRequired()
    {
        await Open("maintenance");
        var equipment = await CreateEquipment("EQ-901", "測試用輸送帶");
        var c = await FieldsByLabel(_admin, Care);
        var values = new Dictionary<string, object?> { [c["設備"]] = Id(equipment), [c["保養日期"]] = Iso(Today) };

        var errors = await Errors(await Post(Care, values));
        errors[c["保養週期（天）"]].Should().Contain("此欄位必填");

        values[c["保養週期（天）"]] = 30;
        var care = await Ok(await Post(Care, values));
        care.GetProperty("values").GetProperty(c["下次保養日"]).GetString().Should().StartWith(Iso(Today.AddDays(30)));
    }

    // PB4-05 後端
    [Fact]
    public async Task Repair_CloseRequiresResolution_ThenReadOnly()
    {
        await Open("maintenance");
        var equipment = await CreateEquipment("EQ-002", "沖床");
        var repair = Id(await CreateRepair(Id(equipment), Today));
        var r = await FieldsByLabel(_admin, Repair);
        var working = await Option(Repair, "狀態", "處理中");
        var closed = await Option(Repair, "狀態", "結案");
        await Ok(await Put(repair, new() { [r["狀態"]] = working }), HttpStatusCode.OK);

        var errors = await Errors(await Put(repair, new() { [r["狀態"]] = closed }));
        errors[r["處理說明"]].Should().Contain("此欄位必填");
        errors[r["完成日期"]].Should().Contain("此欄位必填");
        (await Get(repair)).GetProperty("values").GetProperty(r["狀態"]).GetString().Should().Be(working);

        await Ok(await Put(repair, new() { [r["狀態"]] = closed, [r["處理說明"]] = "更換密封圈", [r["完成日期"]] = Iso(Today) }), HttpStatusCode.OK);
        var locked = await Put(repair, new() { [r["故障說明"]] = "改寫說明" });
        locked.StatusCode.Should().Be(HttpStatusCode.BadRequest, await locked.Content.ReadAsStringAsync());
        (await Get(repair)).GetProperty("values").GetProperty(r["故障說明"]).GetString().Should().Be("空壓機漏氣");
    }

    // PB4-06 後端
    [Fact]
    public async Task Repair_FinishBeforeReport_Rejected()
    {
        await Open("maintenance");
        var equipment = await CreateEquipment("EQ-003", "研磨機");
        var repair = Id(await CreateRepair(Id(equipment), Today));
        var r = await FieldsByLabel(_admin, Repair);

        var res = await Put(repair, new() { [r["完成日期"]] = Iso(Today.AddDays(-1)) });

        res.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        Text(await res.Content.ReadAsStringAsync()).Should().Contain("完成日期不得早於報修日期");
        var values = (await Get(repair)).GetProperty("values");
        (values.TryGetProperty(r["完成日期"], out var finish) ? finish.ValueKind : JsonValueKind.Null).Should().Be(JsonValueKind.Null, "完成日期沒有存進去");
    }

    // PB4-07
    [Fact]
    public async Task Equipment_WithRepair_CannotDelete()
    {
        await Open("maintenance");
        var equipment = Id(await CreateEquipment("EQ-002", "沖床"));
        await CreateRepair(equipment, Today);

        var current = await Get(equipment);
        var res = await _admin.DeleteAsync($"{Base}/records/{equipment}?rowVersion={current.GetProperty("rowVersion").GetString()}");

        res.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await JsonOf(res)).GetProperty("message").GetString().Should().Be("還有其他資料參照這筆記錄，不能刪除");
        (await _admin.GetAsync($"{Base}/records/{equipment}")).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    /// <summary>
    /// 原 MesFlowTests.MesAlone_EquipmentIsItsOwnModule_RepairAndCarePickEquipmentRecords（s2d-0）搬過來：設備改成共用主檔（pb4 D-03、D-05），
    /// 報修與保養的設備參照指向主檔；設備保養人員、報修人員都挑得到設備，標題樣板 {no} {name} 用編號或名稱都找得到。
    /// </summary>
    [Fact]
    public async Task RepairAndCare_PickEquipmentMasterRecords()
    {
        await Open("maintenance");
        var maint = _app.AsUser("maint01"); var floor = _app.AsUser("floor01");
        var k = await FieldsByLabel(_admin, Equipment);
        var created = await maint.PostAsJsonAsync($"{Base}/modules/{Equipment}/records",
            new { values = new Dictionary<string, object?> { [k["設備編號"]] = "EQ-01", [k["名稱"]] = "測試車床", [k["保養週期（天）"]] = 30 } });
        var equip = await Ok(created);

        foreach (var (module, user) in new[] { (Repair, floor), (Care, maint) })
        {
            var schema = await JsonOf(await user.GetAsync($"{Base}/modules/{module}/schema"));
            var reference = schema.GetProperty("blocks").EnumerateArray().SelectMany(b => b.GetProperty("fields").EnumerateArray())
                .Single(f => f.GetProperty("label").GetProperty("zh-TW").GetString() == "設備").GetProperty("reference");
            reference.GetProperty("kind").GetString().Should().Be("module");
            reference.GetProperty("key").GetString().Should().Be(Equipment);
            foreach (var keyword in new[] { "車床", "EQ-01" })
            {
                var light = await JsonOf(await user.GetAsync($"{Base}{reference.GetProperty("lightUrl").GetString()}?keyword={keyword}"));
                light.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("key").GetString()).Should().ContainSingle($"{module} {keyword}")
                    .Which.Should().Be(Id(equip).ToString());
                light.GetProperty("items")[0].GetProperty("title").GetString().Should().Be("EQ-01 測試車床");
            }
        }

        var r = await FieldsByLabel(_admin, Repair);
        var repair = await Ok(await floor.PostAsJsonAsync($"{Base}/modules/{Repair}/records",
            new { values = new Dictionary<string, object?> { [r["設備"]] = Id(equip), [r["申請人"]] = "floor01", [r["故障說明"]] = "油壓管漏油" } }));
        (await JsonOf(await floor.GetAsync($"{Base}/records/{Id(repair)}"))).GetProperty("references").GetProperty(r["設備"])
            .GetProperty("title").GetString().Should().Be("EQ-01 測試車床");
    }

    // PB4-25（TD-03 開啟與關閉）
    [Fact]
    public async Task TemplateContribution_FrozenAfterClose()
    {
        await OpenAsset();
        (await AppStatus("equipment")).Should().Be("Open");
        var e3 = Id(await CreateEquipment("EQ-003", "影印機", ("取得日期", "2026-01-15"), ("取得成本", 48000)));

        await Open("maintenance");
        await Close(AppTestPackagesAsset.Id);
        var k = await FieldsByLabel(_admin, Equipment);
        var res = await Put(e3, new() { [k["取得成本"]] = 50000 });

        res.StatusCode.Should().Be(HttpStatusCode.Conflict);
        Text(await res.Content.ReadAsStringAsync()).Should().Contain("欄位「取得成本」屬於已關閉的積木包「資產測試」，不能修改");
        var values = (await Get(e3)).GetProperty("values");
        values.GetProperty(k["取得日期"]).GetString().Should().StartWith("2026-01-15");
        values.GetProperty(k["取得成本"]).GetDecimal().Should().Be(48000);
    }

    // TD-03 的刪除
    [Fact]
    public async Task TemplateDeleted_ContributionGrantsRemoved()
    {
        var ga = GroupIds()["design"];
        var u = _app.AsUser("designer01");
        await OpenAsset("design");
        await CreateEquipment("EQ-005", "投影機");
        (await u.GetAsync($"{Base}/modules/{Equipment}/records/paged?currentPage=1&pagesSize=20")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await JsonOf(await u.GetAsync($"{Base}/modules/{Equipment}/schema"))).GetProperty("blocks").EnumerateArray()
            .Select(b => b.GetProperty("label").GetProperty("zh-TW").GetString()).Should().Contain("資產");

        (await GrantOf(ga)).GetProperty("read").GetBoolean().Should().BeTrue("開啟時 asset 對到 GA，貢獻帶進主檔的讀權");

        await Open("maintenance");
        await Close(AppTestPackagesAsset.Id);
        await DeleteApp(AppTestPackagesAsset.Id);

        (await AppStatus("equipment")).Should().Be("Open");
        (await u.GetAsync($"{Base}/modules/{Equipment}/records/paged?currentPage=1&pagesSize=20")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await GrantOf(ga)).GetProperty("read").GetBoolean().Should().BeFalse("刪除後貢獻的授權移除");
        (await GrantOf(ga)).GetProperty("isEmpty").GetBoolean().Should().BeTrue("GA 對設備主檔已沒有任何權限");
        (await _app.AsUser("maint01").GetAsync($"{Base}/modules/{Equipment}/records/paged?currentPage=1&pagesSize=20"))
            .StatusCode.Should().Be(HttpStatusCode.OK, "設備保養的群組照常讀得到");
    }

    // PB4-26
    [Fact]
    public async Task MaintenanceClosed_CareBlockFrozen()
    {
        await Open("maintenance");
        await OpenAsset();
        var e4 = Id(await CreateEquipment("EQ-004", "包裝機", ("上次保養日", "2026-11-01")));

        await Close("maintenance");

        (await AppStatus("equipment")).Should().Be("Open", "tpl-asset 還在用設備主檔");
        var k = await FieldsByLabel(_admin, Equipment);
        (await Get(e4)).GetProperty("values").GetProperty(k["上次保養日"]).GetString().Should().StartWith("2026-11-01");
        var res = await Put(e4, new() { [k["上次保養日"]] = "2026-11-20" });
        res.StatusCode.Should().Be(HttpStatusCode.Conflict);
        Text(await res.Content.ReadAsStringAsync()).Should().Contain("欄位「上次保養日」屬於已關閉的積木包「設備保養」，不能修改");
        (await Get(e4)).GetProperty("values").GetProperty(k["上次保養日"]).GetString().Should().StartWith("2026-11-01");
    }
}

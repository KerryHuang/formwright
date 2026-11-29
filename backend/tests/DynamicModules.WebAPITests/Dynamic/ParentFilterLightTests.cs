using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DynamicModules.Domain.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.TestSupport;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>rf1 RF-02、RF-10：挑選清單依上層目前的值篩選；沒帶、讀不到或設定失效一律空清單。</summary>
[Trait("Category", "Postgres")]
public class ParentFilterLightTests : IDisposable
{
    private readonly ParentFilterRig _rig = new();
    private long _alpha, _beta, _a1, _a2, _b1, _free;

    public void Dispose() => _rig.Dispose();

    private async Task Seed(string? package = null)
    {
        await _rig.Open(package);
        await _rig.SetStandardFilters();
        _alpha = await _rig.CreateFirm("甲公司");
        _beta = await _rig.CreateFirm("乙公司");
        _a1 = await _rig.CreatePerson("甲一", _alpha);
        _a2 = await _rig.CreatePerson("甲二", _alpha);
        _b1 = await _rig.CreatePerson("乙一", _beta);
        _free = await _rig.CreatePerson("無公司", null);
    }

    private async Task<(HttpStatusCode Status, List<string> Titles, int Total)> Light(
        string source, string label, string? parent, HttpClient? client = null, string extra = "")
    {
        var query = $"?sourceModule={source}&sourceField={await _rig.Key(source, label)}" + (parent is null ? "" : $"&parentValue={parent}") + extra;
        var res = await (client ?? _rig.Admin).GetAsync($"{Base}/modules/pick-person/records/light{query}");
        if (res.StatusCode != HttpStatusCode.OK) return (res.StatusCode, [], 0);
        var page = await JsonOf(res);
        return (res.StatusCode, page.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("title").GetString()!).ToList(),
            page.GetProperty("total").GetInt32());
    }

    [Fact]
    public async Task ListsOnlyCandidatesOfTheParent_WithKeywordAndPaging()
    {
        await Seed();
        var alpha = await Light("pick-order", "聯絡人", _alpha.ToString());
        alpha.Status.Should().Be(HttpStatusCode.OK);
        alpha.Titles.Should().BeEquivalentTo("甲一", "甲二");
        alpha.Total.Should().Be(2);
        (await Light("pick-order", "聯絡人", _beta.ToString())).Titles.Should().Equal("乙一");
        (await Light("pick-order", "聯絡人", _alpha.ToString(), extra: "&keyword=二")).Titles.Should().Equal("甲二");
        (await Light("pick-order", "聯絡人", _alpha.ToString(), extra: "&keyword=乙")).Total.Should().Be(0);
        var second = await Light("pick-order", "聯絡人", _alpha.ToString(), extra: "&page=2&size=1");
        second.Total.Should().Be(2);
        second.Titles.Should().HaveCount(1);
        // 明細（表頭過濾）同一套
        (await Light("pick-row", "收件人", _beta.ToString())).Titles.Should().Equal("乙一");
        // 對照：不帶來源參數照舊列全部（列表篩選、報表條件）
        var all = await JsonOf(await _rig.Admin.GetAsync($"{Base}/modules/pick-person/records/light"));
        all.GetProperty("total").GetInt32().Should().Be(4);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("abc")]
    [InlineData("-1")]
    [InlineData("999999")]
    public async Task WithoutAUsableParentValue_ListsNothing(string? parent)
    {
        await Seed();
        var res = await Light("pick-order", "聯絡人", parent);
        res.Status.Should().Be(HttpStatusCode.OK);
        res.Titles.Should().BeEmpty();
        res.Total.Should().Be(0);
    }

    [Fact]
    public async Task ParentTheCallerCannotRead_LooksLikeAMissingOne()
    {
        await Seed();
        var salesId = (await JsonOf(await _rig.Admin.GetAsync($"{Base}/groups"))).EnumerateArray()
            .Single(g => g.GetProperty("key").GetString() == "sales").GetProperty("id").GetInt64();
        async Task Grant(string module, string scope, bool add = false) => (await _rig.Admin.PutAsJsonAsync($"{Base}/modules/{module}/permissions", new
        {
            groups = new[] { new { groupId = salesId, privileges = new { read = true, add, edit = false, delete = false, printExport = false, pricing = false, approve = false }, scope } },
            users = Array.Empty<object>(), fields = Array.Empty<object>(), options = Array.Empty<object>()
        })).StatusCode.Should().Be(HttpStatusCode.OK);
        await Grant("pick-order", "all");
        await Grant("pick-person", "all");
        var sales = _rig.App.AsUser("sales01");

        var noModule = await Light("pick-order", "聯絡人", _alpha.ToString(), sales);
        noModule.Status.Should().Be(HttpStatusCode.OK);
        noModule.Total.Should().Be(0, "讀不到公司模組");

        await Grant("pick-firm", "own", add: true);
        var notOwn = await Light("pick-order", "聯絡人", _alpha.ToString(), sales);
        var missing = await Light("pick-order", "聯絡人", "999999", sales);
        notOwn.Total.Should().Be(0, "公司存在但不在資料範圍");
        (notOwn.Status, notOwn.Total).Should().Be((missing.Status, missing.Total));

        await Grant("pick-firm", "all");
        (await Light("pick-order", "聯絡人", _alpha.ToString(), sales)).Titles.Should().BeEquivalentTo(["甲一", "甲二"], "對照：讀得到就照常篩");
    }

    [Fact]
    public async Task BrokenConfiguration_ListsNothing()
    {
        await Seed();
        // 停用比對欄位：和停用上層欄位一樣 fail closed
        (await _rig.Admin.PutAsJsonAsync($"{Base}/fields/{await _rig.Id("pick-person", "所屬公司")}/status", new { status = "inactive" }))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        (await Light("pick-order", "聯絡人", _alpha.ToString())).Total.Should().Be(0);

        (await _rig.Admin.PutAsJsonAsync($"{Base}/fields/{await _rig.Id("pick-person", "所屬公司")}/status", new { status = "active" }))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        (await _rig.Admin.PutAsJsonAsync($"{Base}/fields/{await _rig.Id("pick-order", "客戶")}/status", new { status = "inactive" }))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        (await Light("pick-order", "聯絡人", _alpha.ToString())).Total.Should().Be(0);
    }

    [Fact]
    public async Task CombinesWithTheTargetStateGuard()
    {
        await Seed();
        // 人員加一個狀態欄位，聯絡人同時要求「在職」
        var block = (await _rig.Module("pick-person")).GetProperty("blocks")[0].GetProperty("id").GetInt64();
        var added = await _rig.Admin.PostAsJsonAsync($"{Base}/modules/pick-person/fields",
            new { blockId = block, type = "enum", label = new Dictionary<string, string> { ["zh-TW"] = "狀態" }, config = new { } });
        added.StatusCode.Should().Be(HttpStatusCode.Created, await added.Content.ReadAsStringAsync());
        var statusId = (await JsonOf(added)).GetProperty("id").GetInt64();
        var statusKey = await _rig.Key("pick-person", "狀態");
        async Task<long> Option(string name)
        {
            var res = await _rig.Admin.PostAsJsonAsync($"{Base}/fields/{statusId}/options", new { label = new Dictionary<string, string> { ["zh-TW"] = name } });
            res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
            return (await JsonOf(res)).GetProperty("id").GetInt64();
        }
        var active = await Option("在職");
        await Option("離職");
        (await _rig.Put(_a1, new() { [statusKey] = $"opt_{active}" })).StatusCode.Should().Be(HttpStatusCode.OK);
        (await _rig.Put(_b1, new() { [statusKey] = $"opt_{active}" })).StatusCode.Should().Be(HttpStatusCode.OK);
        var contactId = await _rig.Id("pick-order", "聯絡人");
        var contact = await _rig.Field("pick-order", "聯絡人");
        var config = JsonSerializer.Deserialize<Dictionary<string, object?>>(contact.GetProperty("config").GetRawText())!;
        config["refGuard"] = new { fieldId = statusId, optionIds = new[] { active } };
        var saved = await _rig.Admin.PutAsJsonAsync($"{Base}/fields/{contactId}", new
        {
            type = "reference", label = new Dictionary<string, string> { ["zh-TW"] = "聯絡人" },
            blockId = contact.GetProperty("blockId").GetInt64(), config
        });
        saved.StatusCode.Should().Be(HttpStatusCode.OK, await saved.Content.ReadAsStringAsync());

        (await Light("pick-order", "聯絡人", _alpha.ToString())).Titles.Should().Equal("甲一");
        (await Light("pick-order", "聯絡人", null)).Total.Should().Be(0);
    }

    [Fact]
    public async Task Schema_TellsTheFormWhichFieldToWatch()
    {
        await Seed();
        var schema = await JsonOf(await _rig.Admin.GetAsync($"{Base}/modules/pick-order/schema"));
        var customer = await _rig.Key("pick-order", "客戶");
        var contact = await _rig.Key("pick-order", "聯絡人");
        JsonElement Reference(IEnumerable<JsonElement> fields, string key) =>
            fields.Single(f => f.GetProperty("key").GetString() == key).GetProperty("reference");
        var header = schema.GetProperty("blocks").EnumerateArray().SelectMany(b => b.GetProperty("fields").EnumerateArray()).ToList();
        var own = Reference(header, contact);
        own.GetProperty("pickUrl").GetString().Should().Be($"/modules/pick-person/records/light?sourceModule=pick-order&sourceField={contact}");
        own.GetProperty("parent").GetProperty("field").GetString().Should().Be(customer);
        (own.GetProperty("parent").TryGetProperty("scope", out var scope) && scope.ValueKind != JsonValueKind.Null).Should().BeFalse();
        own.GetProperty("parent").GetProperty("label").GetProperty("zh-TW").GetString().Should().Be("客戶");
        var row = Reference(schema.GetProperty("details")[0].GetProperty("fields").EnumerateArray(), await _rig.Key("pick-row", "收件人"));
        row.GetProperty("parent").GetProperty("field").GetString().Should().Be(customer);
        row.GetProperty("parent").GetProperty("scope").GetString().Should().Be("header");

        var preview = await JsonOf(await _rig.Admin.GetAsync($"{Base}/modules/pick-order/schema/preview"));
        var previewed = Reference(preview.GetProperty("blocks").EnumerateArray().SelectMany(b => b.GetProperty("fields").EnumerateArray()), contact);
        (previewed.TryGetProperty("parent", out var p) && p.ValueKind != JsonValueKind.Null).Should().BeFalse("預覽列全部可讀記錄");
        (previewed.TryGetProperty("pickUrl", out var u) && u.ValueKind != JsonValueKind.Null).Should().BeFalse();
    }

    /// <summary>R1：上層欄位對呼叫端隱藏時，直接帶有效的 parentValue 也不列（schema 省略資訊不能代替授權）。</summary>
    [Theory]
    [InlineData("pick-order", "聯絡人")]
    [InlineData("pick-row", "收件人")]
    public async Task HiddenParentField_ListsNothing_EvenWithAValidParentValue(string module, string label)
    {
        await Seed();
        await _rig.GrantSales("pick-firm");
        await _rig.GrantSales("pick-person");
        await _rig.GrantSales("pick-order");
        var sales = _rig.App.AsUser("sales01");
        (await Light(module, label, _alpha.ToString(), sales)).Titles.Should().BeEquivalentTo(["甲一", "甲二"], "對照：看得到上層就照常篩");

        await _rig.GrantSales("pick-order", "客戶");
        var hidden = await Light(module, label, _alpha.ToString(), sales);
        hidden.Status.Should().Be(HttpStatusCode.OK);
        hidden.Total.Should().Be(0);
        hidden.Titles.Should().BeEmpty();
    }
}

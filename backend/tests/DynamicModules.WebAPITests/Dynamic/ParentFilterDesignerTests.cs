using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DynamicModules.TestSupport;
using FluentAssertions;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>rf1 RF-07：設計器新增／修改參照欄位時擋錯誤的上層過濾設定。</summary>
[Trait("Category", "Postgres")]
public class ParentFilterDesignerTests : IDisposable
{
    private readonly ParentFilterRig _rig = new();

    public void Dispose() => _rig.Dispose();

    private static async Task Rejected(HttpResponseMessage res, string message)
    {
        var body = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
        var errors = JsonDocument.Parse(body).RootElement.ToString();
        errors.Should().Contain("Config.ParentFilter");
        System.Text.RegularExpressions.Regex.Unescape(errors).Should().Contain(message);
    }

    private static async Task Ok(HttpResponseMessage res) =>
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());

    [Fact]
    public async Task ValidFilters_AreSaved_IncludingTheHeaderScopeOnADetail_AndCanBeRemoved()
    {
        await _rig.Open();
        await _rig.SetStandardFilters();

        var contact = (await _rig.Field("pick-order", "聯絡人")).GetProperty("config").GetProperty("parentFilter");
        contact.GetProperty("sourceFieldId").GetInt64().Should().Be(await _rig.Id("pick-order", "客戶"));
        contact.GetProperty("targetFieldId").GetInt64().Should().Be(await _rig.Id("pick-person", "所屬公司"));
        (await _rig.Field("pick-row", "收件人")).GetProperty("config").GetProperty("parentFilter").GetProperty("scope").GetString().Should().Be("header");

        await Ok(await _rig.SetFilter("pick-order", "聯絡人", null));
        var after = (await _rig.Field("pick-order", "聯絡人")).GetProperty("config");
        (after.TryGetProperty("parentFilter", out var gone) && gone.ValueKind != JsonValueKind.Null).Should().BeFalse();
    }

    [Fact]
    public async Task NewReferenceField_CanCarryAFilter_AndABadOneIsRejected()
    {
        await _rig.Open();
        var block = (await _rig.Module("pick-order")).GetProperty("blocks")[0].GetProperty("id").GetInt64();
        async Task<HttpResponseMessage> Add(object filter) => await _rig.Admin.PostAsJsonAsync($"{Base}/modules/pick-order/fields", new
        {
            blockId = block, type = "reference", label = new Dictionary<string, string> { ["zh-TW"] = "第二聯絡人" },
            config = new { refTarget = new { kind = "module", key = "pick-person" }, parentFilter = filter }
        });

        await Rejected(await Add(await _rig.Filter("pick-order", "主旨", "pick-person", "所屬公司")), "上層欄位");
        var created = await Add(await _rig.Filter("pick-order", "客戶", "pick-person", "所屬公司"));
        created.StatusCode.Should().Be(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Source_MustBeAnotherActiveReferenceOfThisModule()
    {
        await _rig.Open();
        // 不是參照欄位
        await Rejected(await _rig.SetFilter("pick-order", "聯絡人", await _rig.Filter("pick-order", "主旨", "pick-person", "所屬公司")), "上層欄位");
        // 別的模組的欄位
        await Rejected(await _rig.SetFilter("pick-order", "聯絡人", await _rig.Filter("pick-person", "所屬公司", "pick-person", "所屬公司")), "上層欄位");
        // 下層欄位自己
        await Rejected(await _rig.SetFilter("pick-order", "聯絡人", await _rig.Filter("pick-order", "聯絡人", "pick-person", "所屬公司")), "上層欄位");
        // 明細模組自己的表頭欄位（新增表頭時還沒有表頭 Id）
        await Rejected(await _rig.SetFilter("pick-row", "收件人", await _rig.Filter("pick-row", "訂貨單", "pick-person", "所屬公司")), "上層欄位");
        // 表頭欄位沒標 scope、非明細模組標 header、不認得的 scope
        await Rejected(await _rig.SetFilter("pick-row", "收件人", await _rig.Filter("pick-order", "客戶", "pick-person", "所屬公司")), "上層欄位");
        await Rejected(await _rig.SetFilter("pick-order", "聯絡人", await _rig.Filter("pick-order", "客戶", "pick-person", "所屬公司", "header")), "上層欄位");
        await Rejected(await _rig.SetFilter("pick-order", "聯絡人", await _rig.Filter("pick-order", "客戶", "pick-person", "所屬公司", "other")), "上層欄位");

        var off = await _rig.Admin.PutAsJsonAsync($"{Base}/fields/{await _rig.Id("pick-order", "客戶")}/status", new { status = "inactive" });
        await Ok(off);
        await Rejected(await _rig.SetFilter("pick-order", "聯絡人", await _rig.Filter("pick-order", "客戶", "pick-person", "所屬公司")), "上層欄位");
    }

    [Fact]
    public async Task Target_MustBeAnActiveReferenceOfTheCandidateModule_PointingWhereTheSourcePoints()
    {
        await _rig.Open();
        // 不在候選模組
        await Rejected(await _rig.SetFilter("pick-order", "聯絡人", await _rig.Filter("pick-order", "客戶", "pick-order", "客戶")), "比對欄位");
        // 不是參照欄位
        await Rejected(await _rig.SetFilter("pick-order", "聯絡人", await _rig.Filter("pick-order", "客戶", "pick-person", "姓名")), "比對欄位");
        // 兩邊參照目標不同
        await Rejected(await _rig.SetFilter("pick-order", "聯絡人", await _rig.Filter("pick-order", "客戶", "pick-person", "常用貨品")), "參照的對象不同");

        await Ok(await _rig.Admin.PutAsJsonAsync($"{Base}/fields/{await _rig.Id("pick-person", "所屬公司")}/status", new { status = "inactive" }));
        await Rejected(await _rig.SetFilter("pick-order", "聯絡人", await _rig.Filter("pick-order", "客戶", "pick-person", "所屬公司")), "比對欄位");
    }

    [Fact]
    public async Task OnlyReferenceFieldsOfAModuleTarget_AndNotTheDetailLink_CanBeFiltered()
    {
        await _rig.Open();
        await Rejected(await _rig.SetFilter("pick-order", "備註", await _rig.Filter("pick-order", "客戶", "pick-person", "所屬公司")), "上層過濾");
        await Rejected(await _rig.SetFilter("pick-row", "訂貨單", await _rig.Filter("pick-row", "收件人", "pick-order", "客戶")), "上層過濾");
    }

    [Fact]
    public async Task Cycles_AreRejected_BothDirectAndThroughAChain()
    {
        await _rig.Open();
        // 三個互相可比對的參照欄位：都指向人員，比對欄位是人員的「推薦人」（也指向人員）
        var personBlock = (await _rig.Module("pick-person")).GetProperty("blocks")[0].GetProperty("id").GetInt64();
        var orderBlock = (await _rig.Module("pick-order")).GetProperty("blocks")[0].GetProperty("id").GetInt64();
        async Task Add(string module, long block, string label) => (await _rig.Admin.PostAsJsonAsync($"{Base}/modules/{module}/fields", new
        {
            blockId = block, type = "reference", label = new Dictionary<string, string> { ["zh-TW"] = label },
            config = new { refTarget = new { kind = "module", key = "pick-person" } }
        })).StatusCode.Should().Be(HttpStatusCode.Created);
        await Add("pick-person", personBlock, "推薦人");
        foreach (var label in new[] { "甲", "乙", "丙" }) await Add("pick-order", orderBlock, label);
        async Task<HttpResponseMessage> Depend(string child, string parent) =>
            await _rig.SetFilter("pick-order", child, await _rig.Filter("pick-order", parent, "pick-person", "推薦人"));

        await Ok(await Depend("乙", "甲"));
        await Rejected(await Depend("甲", "乙"), "循環");
        await Ok(await Depend("丙", "乙"));
        await Rejected(await Depend("甲", "丙"), "循環");
    }

    [Fact]
    public async Task Messages_FollowTheRequestLocale()
    {
        await _rig.Open();
        var english = _rig.App.AsUser();
        english.DefaultRequestHeaders.Add("X-Locale", "en-US");
        var id = await _rig.Id("pick-order", "聯絡人");
        var res = await english.PutAsJsonAsync($"{Base}/fields/{id}", new
        {
            type = "reference", label = new Dictionary<string, string> { ["zh-TW"] = "聯絡人" },
            blockId = (await _rig.Module("pick-order")).GetProperty("blocks")[0].GetProperty("id").GetInt64(),
            config = new
            {
                refTarget = new { kind = "module", key = "pick-person" },
                parentFilter = await _rig.Filter("pick-order", "客戶", "pick-person", "常用貨品")
            }
        });
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await res.Content.ReadAsStringAsync()).Should().Contain("reference different");
    }

    [Fact]
    public async Task DeletingAFieldTheFilterUses_IsBlocked()
    {
        await _rig.Open();
        await _rig.SetStandardFilters();
        foreach (var (module, label) in new[] { ("pick-person", "所屬公司"), ("pick-order", "客戶") })
        {
            var id = await _rig.Id(module, label);
            await Ok(await _rig.Admin.PutAsJsonAsync($"{Base}/fields/{id}/status", new { status = "inactive" }));
            var check = await _rig.Admin.GetAsync($"{Base}/fields/{id}/delete-check");
            check.StatusCode.Should().Be(HttpStatusCode.OK);
            var blockers = (await JsonOf(check)).GetProperty("blockers").EnumerateArray().ToList();
            blockers.Should().Contain(b => b.GetProperty("kind").GetString() == "parentFilter", label);
        }
    }

    /// <summary>上層與比對欄位只支援動態模組：參照外部既有實體的欄位不能當上層（套件格式無法表達）。</summary>
    [Fact]
    public async Task EntityReferences_CannotBeTheParent()
    {
        using var rig = new ParentFilterRig(Mcp.McpTestKit.NewApp(services: s => s.AddTestEntities()));
        await rig.Open();
        async Task Add(string module, string label) => (await rig.Admin.PostAsJsonAsync($"{Base}/modules/{module}/fields", new
        {
            blockId = (await rig.Module(module)).GetProperty("blocks")[0].GetProperty("id").GetInt64(), type = "reference",
            label = new Dictionary<string, string> { ["zh-TW"] = label },
            config = new { refTarget = new { kind = "entity", key = TestEntityProvider.Key } }
        })).StatusCode.Should().Be(HttpStatusCode.Created);
        await Add("pick-order", "外部上層");
        await Add("pick-person", "外部比對");
        await Rejected(await rig.SetFilter("pick-order", "聯絡人", await rig.Filter("pick-order", "外部上層", "pick-person", "外部比對")), "上層欄位");
    }
}

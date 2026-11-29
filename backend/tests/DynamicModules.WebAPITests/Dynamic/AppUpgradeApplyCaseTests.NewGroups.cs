using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using DynamicModules.Domain.Entities.Dynamic;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;

namespace DynamicModules.WebAPITests.Dynamic;

public partial class AppUpgradeApplyCaseTests
{
    private static void AddGroup(JsonNode p, string code, string name) =>
        p["groups"]!.AsArray().Add(new JsonObject { ["code"] = code, ["name"] = Zh(name) });

    private static JsonNode CustomerFlow(params string[] transitions) => JsonNode.Parse($$"""
        [ { "module": "customer", "statusField": "status", "initial": "lead",
            "states": [ { "option": "lead" }, { "option": "active" }, { "option": "dormant" } ],
            "transitions": [ {{string.Join(",", transitions)}} ] } ]
        """)!;

    private const string ToActive = """{ "from": "lead", "to": "active", "groups": ["sales"] }""";
    private const string ToDormant = """{ "from": "active", "to": "dormant", "groups": ["audit"] }""";

    private Dictionary<string, long?> BaselineGroups() => Query((db, _) => JsonSerializer.Deserialize<Dictionary<string, long?>>(
        db.Set<AppBaseline>().Single(x => x.AppId == db.Set<App>().Single(a => a.Key == Key).Id).GroupMapJson)!);

    private int GroupCount() => Query((db, _) => db.Set<PermissionGroup>().Count());

    /// <summary>
    /// #95 S9：選了「建立新群組」的代號，只有這次勾選的項目用得到才建；用到 audit 的項目沒勾 → 不建、基準記成略過。
    /// support 由各種項目用到：新模組權限、新欄位的欄位例外、新選項的選項範圍、新報表分享、既有流程上的新轉移。
    /// </summary>
    [Theory]
    [InlineData("module:visit")]
    [InlineData("field:customer.tier")]
    [InlineData("option:customer.vip")]
    [InlineData("report:byStatus")]
    [InlineData("transition:customer:active>dormant")]
    public async Task CreateGroups_OnlyThoseUsedBySelectedItems_S9(string picked)
    {
        var v1 = V1();
        v1["workflows"] = CustomerFlow(ToActive);
        (await Import(v1)).StatusCode.Should().Be(HttpStatusCode.Created);
        var open = await _admin.PostAsJsonAsync($"{Apps}/packages/{Key}/open",
            new { groupMap = new Dictionary<string, object> { ["sales"] = new { mode = "create" }, ["salesLead"] = new { mode = "create" } } });
        open.StatusCode.Should().Be(HttpStatusCode.Created, await open.Content.ReadAsStringAsync());
        var uses = picked.Split(':')[0];
        await NewVersionAsync(p =>
        {
            AddGroup(p, "support", "客服專員");
            AddGroup(p, "audit", "稽核專員");
            // 只有 picked 那一類用 support，其他一律用 audit；audit 的項目都不勾
            string G(string section) => section == uses ? "support" : "audit";
            p["modules"]!.AsArray().Add(Visit(G("module")));
            FieldsOf(p, "customer").Add(Tier());
            p["fieldAccess"]!.AsArray().Add(new JsonObject { ["field"] = "customer.tier", ["group"] = G("field"), ["access"] = "hidden" });
            FieldNode(p, "customer", "status")["options"]!.AsArray().Add(JsonNode.Parse("""{ "code": "vip", "label": { "zh-TW": "重要" }, "color": null }"""));
            p["optionScopes"]!.AsArray().Add(new JsonObject { ["option"] = "customer.vip", ["groups"] = new JsonArray(G("option")) });
            p["reports"] = new JsonArray(Report("byStatus", CountMain, G("report")));
            p["workflows"] = CustomerFlow(ToActive, ToDormant.Replace("audit", G("transition")));
        });
        var before = GroupCount();

        var preview = await PreviewAsync();
        var res = await ApplyAsync(Token(preview), [picked]);
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());

        GroupCount().Should().Be(before + 1, "只建 support");
        var map = BaselineGroups();
        map["support"].Should().NotBeNull();
        map["audit"].Should().BeNull("沒用到的記成略過");
    }

    /// <summary>#95 S9：用到新群組的新轉移沒勾 → 群組記成略過；下次預覽仍列出這個群組讓管理員重新對應，轉移不會就此消失。</summary>
    [Fact]
    public async Task SkippedGroupUsedOnlyByAnUntickedTransition_IsListedAgain_S9()
    {
        var v1 = V1();
        v1["workflows"] = CustomerFlow(ToActive);
        (await Import(v1)).StatusCode.Should().Be(HttpStatusCode.Created);
        var open = await _admin.PostAsJsonAsync($"{Apps}/packages/{Key}/open",
            new { groupMap = new Dictionary<string, object> { ["sales"] = new { mode = "create" }, ["salesLead"] = new { mode = "create" } } });
        open.StatusCode.Should().Be(HttpStatusCode.Created, await open.Content.ReadAsStringAsync());
        void Change11(JsonNode p)
        {
            AddGroup(p, "audit", "稽核專員");
            p["workflows"] = CustomerFlow(ToActive, ToDormant);
            FieldNode(p, "customer", "phone")["label"]!["en-US"] = "Phone";
        }
        await NewVersionAsync(Change11);
        var before = GroupCount();
        await ApplyOkAsync(Token(await PreviewAsync()), "field:customer.phone");
        GroupCount().Should().Be(before);

        var next = V1();
        next["manifest"]!["version"] = "1.2.0";
        Change11(next);
        (await Import(next)).StatusCode.Should().Be(HttpStatusCode.OK);
        var again = await PreviewAsync();
        Choices(again)["audit"].Mode.Should().Be("skip");
        var create = new Dictionary<string, object> { ["audit"] = new { mode = "create" } };
        var mapped = await PreviewAsync(new { groupMap = create });
        Item(mapped, "transition:customer:active>dormant").GetProperty("applicable").GetBoolean().Should().BeTrue();

        // 第二次套用：這次選建立，群組建起來、轉移寫的是它
        var res = await ApplyAsync(Token(mapped), ["transition:customer:active>dormant"], create);
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        GroupCount().Should().Be(before + 1);
        TransitionGroups("active", "dormant").Should().Equal(GroupOf("audit"));
    }

    private List<long> TransitionGroups(string from, string to) => Query((db, b) =>
    {
        var module = db.Set<Module>().Single(m => m.Key == "crm-customer").Id;
        var workflow = db.Set<Workflow>().Single(w => w.ModuleId == module);
        return workflow.Transitions.Single(t => t.From == b.Options[$"customer.{from}"] && t.To == b.Options[$"customer.{to}"])
            .GroupIds.ToList();
    });

    private async Task OpenWithWorkflowAsync()
    {
        var v1 = V1();
        v1["workflows"] = CustomerFlow(ToActive);
        (await Import(v1)).StatusCode.Should().Be(HttpStatusCode.Created);
        var open = await _admin.PostAsJsonAsync($"{Apps}/packages/{Key}/open",
            new { groupMap = new Dictionary<string, object> { ["sales"] = new { mode = "create" }, ["salesLead"] = new { mode = "create" } } });
        open.StatusCode.Should().Be(HttpStatusCode.Created, await open.Content.ReadAsStringAsync());
    }

    private List<long> TierGroups() => Query((db, b) =>
        db.Set<FieldPermission>().Where(x => x.FieldId == b.Fields["customer.tier"]).Select(x => x.GroupId).ToList());

    /// <summary>#95 S9：新建的群組真的寫進模組權限、欄位例外、選項範圍、報表分享與轉移（不是只建群組、記進基準）。</summary>
    [Fact]
    public async Task CreatedGroup_IsWhatPermissionsScopesSharesAndTransitionsReference_S9()
    {
        await OpenWithWorkflowAsync();
        await NewVersionAsync(p =>
        {
            AddGroup(p, "support", "客服專員");
            p["modules"]!.AsArray().Add(Visit("support"));
            FieldsOf(p, "customer").Add(Tier());
            p["fieldAccess"]!.AsArray().Add(new JsonObject { ["field"] = "customer.tier", ["group"] = "support", ["access"] = "hidden" });
            FieldNode(p, "customer", "status")["options"]!.AsArray().Add(JsonNode.Parse("""{ "code": "vip", "label": { "zh-TW": "重要" }, "color": null }"""));
            p["optionScopes"]!.AsArray().Add(new JsonObject { ["option"] = "customer.vip", ["groups"] = new JsonArray("support") });
            p["reports"] = new JsonArray(Report("byStatus", CountMain, "support"));
            p["workflows"] = CustomerFlow(ToActive, ToDormant.Replace("audit", "support"));
        });

        await ApplyOkAsync(Token(await PreviewAsync()),
            "module:visit", "field:customer.tier", "option:customer.vip", "report:byStatus", "transition:customer:active>dormant");

        var support = GroupOf("support");
        Query((db, _) =>
        {
            var program = db.Set<Module>().Single(m => m.Key == "crm-visit").ProgramCode;
            return db.Set<GroupProgramPrivilege>().Where(x => x.ProgramCode == program && x.CanRead).Select(x => x.GroupId).ToList();
        }).Should().Contain(support);
        TierGroups().Should().Equal(support);
        Query((db, b) => db.Set<FieldOptionScope>().Where(x => x.OptionId == b.Options["customer.vip"]).Select(x => x.GroupId).ToList())
            .Should().Equal(support);
        Query((db, _) =>
        {
            var report = db.Set<App>().Include(a => a.Reports).Single(a => a.Key == Key).Reports.Single().ReportId;
            return db.Set<ReportShare>().Where(x => x.ReportId == report).Select(x => x.GroupId).ToList();
        }).Should().Equal(support);
        TransitionGroups("active", "dormant").Should().Equal(support);
    }

    /// <summary>#95 S9：勾報表時相依的新欄位一起帶入（更新頁自動勾上），那個欄位用到的群組也建；沒帶到的不建。</summary>
    [Fact]
    public async Task DependencyBroughtAlong_ItsGroupIsCreated_S9()
    {
        await OpenAsync();
        await NewVersionAsync(p =>
        {
            AddGroup(p, "support", "客服專員");
            AddGroup(p, "audit", "稽核專員");
            FieldsOf(p, "customer").Add(Tier());
            p["fieldAccess"]!.AsArray().Add(new JsonObject { ["field"] = "customer.tier", ["group"] = "support", ["access"] = "hidden" });
            p["modules"]!.AsArray().Add(Visit("audit"));
            p["reports"] = new JsonArray(Report("byTier", SumTier, "sales"));
        });
        var before = GroupCount();
        var preview = await PreviewAsync();
        var depends = Item(preview, "report:byTier").GetProperty("dependsOn").EnumerateArray().Select(x => x.GetString()!).ToList();
        depends.Should().Contain("field:customer.tier");

        await ApplyOkAsync(Token(preview), [.. depends, "report:byTier"]);

        GroupCount().Should().Be(before + 1);
        TierGroups().Should().Equal(GroupOf("support"));
        BaselineGroups()["audit"].Should().BeNull();
    }

    /// <summary>#95 S9：勾新區塊時，底下不另列的新欄位跟著建，欄位用到的群組也建。</summary>
    [Fact]
    public async Task FieldInsideANewBlock_ItsGroupIsCreated_S9()
    {
        await OpenAsync();
        await NewVersionAsync(p =>
        {
            AddGroup(p, "support", "客服專員");
            ModuleNode(p, "customer")["blocks"]!.AsArray().Add(new JsonObject { ["code"] = "extra", ["label"] = Zh("延伸"), ["fields"] = new JsonArray(Tier()) });
            p["fieldAccess"]!.AsArray().Add(new JsonObject { ["field"] = "customer.tier", ["group"] = "support", ["access"] = "hidden" });
        });
        var before = GroupCount();

        await ApplyOkAsync(Token(await PreviewAsync()), "block:customer.extra");

        GroupCount().Should().Be(before + 1);
        TierGroups().Should().Equal(GroupOf("support"));
    }
}

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DynamicModules.Application.Dynamic.AppService.Integrations;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.ValueObjects;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using static DynamicModules.WebAPITests.Dynamic.TraceTotalRig;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using P = DynamicModules.WebAPITests.Dynamic.AppTestPackagesTraceTotal;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// 自動轉移的套件層（s2e 設計 §4.9；T-B1(1)(2)、T-B2(9)、T-B9）：擁有者 test-tt-owner 改用格式 16、委託單 open ⇄ full 依交付量自動轉移。
/// 和銷售無關的模組跑同一組機制（鐵則 3）。
/// </summary>
public partial class TraceTotalPackageTests
{
    private async Task<string> PlanStateAsync(long planId)
    {
        var head = await FieldsByLabel(_admin, P.Plan);
        var v = (await JsonOf(await _admin.GetAsync($"{Base}/records/{planId}"))).GetProperty("values").GetProperty(head["status"]).GetString()!;
        var optionId = long.Parse(v[4..]);
        var fieldKey = head["status"];
        var ordered = Db(db =>
        {
            var fieldId = db.Set<Field>().Single(f => f.Key == fieldKey).Id;
            return db.Set<FieldOption>().Where(o => o.FieldId == fieldId).OrderBy(o => o.Sequence).ThenBy(o => o.Id).Select(o => o.Id).ToList();
        });
        return new[] { "open", "full", "done" }[ordered.IndexOf(optionId)];
    }

    private async Task<JsonElement[]> PlanStatusHistoryAsync(long planId)
    {
        var head = await FieldsByLabel(_admin, P.Plan);
        var items = (await JsonOf(await _admin.GetAsync($"{Base}/records/{planId}/history?currentPage=1&pagesSize=100"))).GetProperty("items").EnumerateArray();
        return items.Where(h => h.TryGetProperty("fieldKey", out var k) && k.GetString() == head["status"]).ToArray();
    }

    [Fact]
    public async Task TB9_NonSalesPackage_AutoTransitionFollowsPartnerPosting()
    {
        await SetupAsync(owner: P.OwnerAutoPackage());
        var p = await PlanAsync(2);
        var hand = await HandAsync(p.Line, 2);
        (await PlanStateAsync(p.Id)).Should().Be("full");
        var row = (await PlanStatusHistoryAsync(p.Id)).First();
        row.GetProperty("cause").GetString().Should().Be("autoTransition");
        row.GetProperty("trigger").GetProperty("recordId").GetInt64().Should().Be(hand);
        (await SetHandStatusAsync(hand, "void")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await PlanStateAsync(p.Id)).Should().Be("open");
        // 匯出再匯入：auto 原樣保留
        var exported = await (await _admin.GetAsync($"{Apps}/{P.Owner}/export")).Content.ReadAsStringAsync();
        exported.Should().Contain("\"auto\"").And.Contain("plan-line.got");
    }

    [Fact]
    public async Task TB2_9_OwnerClosed_NoMove_ReopenMovesWithCauseAppReopen()
    {
        await SetupAsync(owner: P.OwnerAutoPackage());
        var p = await PlanAsync(2);
        var draft = await HandAsync(p.Line, 2, post: false);
        await CloseAsync(P.Owner);
        (await SetHandStatusAsync(draft, "posted")).StatusCode.Should().Be(HttpStatusCode.OK);
        var res = await ReopenAsync(P.Owner);
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        (await PlanStateAsync(p.Id)).Should().Be("full");
        var row = (await PlanStatusHistoryAsync(p.Id)).First();
        row.GetProperty("cause").GetString().Should().Be("appReopen");
        row.TryGetProperty("trigger", out var t).Should().BeFalse(t.ToString());
    }

    [Fact]
    public async Task TB1_1_Format15WithAuto_400()
    {
        (await RejectedAsync(P.OwnerAutoPackage(formatVersion: 15))).Should().Contain("formatVersion 16 才支援 auto");
    }

    [Theory]
    [InlineData("""{ "lines": "plan-line", "match": "some", "field": "plan-line.got", "op": "gte", "compareTo": { "field": "plan-line.qty" } }""", "match")]
    [InlineData("""{ "lines": "plan-line", "match": "all", "field": "plan-line.got", "op": "lt", "compareTo": { "field": "plan-line.qty" } }""", "op")]
    [InlineData("""{ "lines": "plan-line", "match": "all", "field": "plan-line.qty", "op": "gte", "compareTo": { "value": 0 } }""", "field")]
    [InlineData("""{ "lines": "plan-line", "match": "all", "field": "plan-line.got", "op": "gte", "compareTo": { "field": "plan-line.qty", "value": 1 } }""", "compareTo")]
    [InlineData("""{ "lines": "plan", "match": "all", "field": "plan-line.got", "op": "gte", "compareTo": { "value": 1 } }""", "lines")]
    public async Task TB1_2_AutoDeclaration_Invalid_400(string auto, string where)
    {
        (await RejectedAsync(P.OwnerAutoPackage(auto: auto))).Should().Contain($"].auto.{where}");
    }

    [Theory]
    [InlineData(""", { "from": "full", "to": "open", "groups": [] }""", "full → open")]       // 有 to → from 手動轉移
    [InlineData(""", { "from": "done", "to": "full", "groups": [] }""", "以 full 為目標")]   // 另有以 to 為目標的轉移
    public async Task TB1_2_AutoPairRules_400(string extra, string expected)
    {
        (await RejectedAsync(P.OwnerAutoPackage(extraTransitions: extra))).Should().Contain(expected);
    }

    [Fact]
    public async Task TB1_2_AutoWithGroups_400()
    {
        var json = P.Swap(P.OwnerAutoPackage(), """{ "from": "open", "to": "full", "groups": [],""", """{ "from": "open", "to": "full", "groups": ["x"],""");
        (await RejectedAsync(json)).Should().Contain("自動轉移不收 groups 與 approval");
    }

    [Fact]
    public async Task TB1_2_SourceStateModuleHasAuto_IntegrationBlocked()   // 驗證第 3 條（跨積木包，整合安裝時）
    {
        await SetupAsync();
        await SetIntegrationAsync(false);
        // 模擬交付單的狀態機被別的版本宣告了自動轉移（設計器做不到，直接改庫）
        Db(db =>
        {
            var hand = db.Set<Module>().Single(m => m.Key == P.Hand);
            var line = db.Set<Module>().Single(m => m.Key == P.HandLine);
            var qty = db.Set<Field>().First(f => f.ModuleId == line.Id && f.Type == FieldType.Decimal);
            var wf = db.Set<Workflow>().Single(w => w.ModuleId == hand.Id);
            wf.Transitions = [.. wf.Transitions.Select(t => t.From == wf.InitialOptionId && t == wf.Transitions[0]
                ? t with { Auto = new AutoTransitionRule(line.Id, AutoTransitionRule.All, qty.Id, AutoTransitionRule.Gt, null, 0) } : t)];
            return 0;
        });
        await _admin.PutAsJsonAsync($"{Apps}/{P.Partner}/integrations/{P.Integration}", new { enabled = true });
        var row = Row();
        row.Status.Should().Be(IntegrationStatus.Blocked);
        row.Reason.Should().Contain("與自動轉移衝突").And.Contain(P.Hand);
    }
}

public partial class TraceTotalPackageTests
{
    private const string DefaultAuto = """{ "lines": "plan-line", "match": "all", "field": "plan-line.got", "op": "gte", "compareTo": { "field": "plan-line.qty" } }""";

    /// <summary>升級某個積木包：<paramref name="pick"/> 從可套用項目裡挑要勾的（null＝全部可套用的）。回升級回應與預覽。</summary>
    private async Task<(HttpResponseMessage Res, JsonElement Preview)> UpgradeAppAsync(string appId, string json, Func<string, bool>? pick = null)
    {
        var imported = await ImportAsync(json);
        imported.IsSuccessStatusCode.Should().BeTrue(await imported.Content.ReadAsStringAsync());
        return await UpgradeToCandidateAsync(appId, pick);
    }

    private async Task<(HttpResponseMessage Res, JsonElement Preview)> UpgradeToCandidateAsync(string appId, Func<string, bool>? pick = null)
    {
        var preview = await JsonOf(await _admin.PostAsJsonAsync($"{Apps}/{appId}/upgrade/preview", new { }));
        var items = preview.GetProperty("items").EnumerateArray().Where(i => i.GetProperty("applicable").GetBoolean())
            .Select(i => i.GetProperty("id").GetString()!).Where(id => pick?.Invoke(id) ?? true).ToArray();
        var res = await _admin.PostAsJsonAsync($"{Apps}/{appId}/upgrade", new { token = preview.GetProperty("token").GetString(), items });
        return (res, preview);
    }

    [Fact]
    public async Task TB1_UpgradeAddsAutoWithNewCompareField_TransitionDependsOnField_UncheckedBlocked()   // 審查 5
    {
        var manual = P.Swap(P.OwnerAutoPackage(), $", \"auto\": {DefaultAuto}", "");
        await SetupAsync(owner: manual);
        var v2 = P.Swap(P.OwnerAutoPackage(version: "1.1.0",
                auto: """{ "lines": "plan-line", "match": "all", "field": "plan-line.got", "op": "gte", "compareTo": { "field": "plan-line.target" } }"""),
            """{ "code": "qty", "type": "decimal", "label": { "zh-TW": "qty" }, "config": { "scale": 3 } },""",
            """{ "code": "qty", "type": "decimal", "label": { "zh-TW": "qty" }, "config": { "scale": 3 } }, { "code": "target", "type": "decimal", "label": { "zh-TW": "target" }, "config": { "scale": 3 } },""");
        var transition = "transition:plan:open>full";
        var (res, preview) = await UpgradeAppAsync(P.Owner, v2, id => id == transition);
        var item = preview.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("id").GetString() == transition);
        item.GetProperty("dependsOn").EnumerateArray().Select(d => d.GetString()).Should().Contain(d => d!.Contains("plan-line.target"), item.ToString());
        (await StatusBodyAsync(res, HttpStatusCode.BadRequest)).Should().Contain(transition);
        Db(db => db.Set<Workflow>().AsNoTracking().Single(w => w.ModuleId == db.Set<Module>().Single(m => m.Key == P.Plan).Id).Transitions.Count(t => t.Auto != null))
            .Should().Be(0, "沒有套用、也沒有降成手動");
    }
}

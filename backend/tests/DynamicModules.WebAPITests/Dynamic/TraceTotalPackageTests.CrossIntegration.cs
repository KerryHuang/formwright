using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using DynamicModules.TestSupport;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using P = DynamicModules.WebAPITests.Dynamic.AppTestPackagesTraceTotal;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// 跨整合的批次邊界（s2e §4.9「整批完成後統一跑」，複審 R9）：同一次升級兩個整合各讓一張表頭自動轉移，
/// 檢查只在整個升級請求的重算與轉移都寫完後跑一次；中途（只轉了一張）的狀態不算數。
/// </summary>
public partial class TraceTotalPackageTests
{
    /// <summary>
    /// 兩個整合的來源積木包：fromPlan 只帶交付明細（got 只算 <paramref name="handStates"/>），fromPlan2 帶作業（made，
    /// <paramref name="taskGot"/> 時作業金額也計入 got）。
    /// </summary>
    private static string TwoIntegrationPartner(string version, string handStates, bool taskGot)
    {
        var root = JsonNode.Parse(P.PartnerPackage(version: version, traceTotals: $$"""
            [ { "target": "{{P.Owner}}/plan-line.got", "module": "hand-line", "trace": "hand-line.planLine", "sum": "hand-line.qty", "states": [{{handStates}}] } ]
            """))!;
        var integrations = root["integrations"]!.AsArray();
        var first = integrations[0]!;
        var fields = first["fields"]!.AsArray();
        var taskFields = fields.Where(f => f!["module"]!.GetValue<string>() == "task").ToList();
        foreach (var f in taskFields) fields.Remove(f);
        var traceTotals = new JsonArray(JsonNode.Parse($$"""{ "target": "{{P.Owner}}/plan-line.made", "module": "task", "trace": "task.planLine", "sum": "task.amount" }"""));
        if (taskGot) traceTotals.Add(JsonNode.Parse($$"""{ "target": "{{P.Owner}}/plan-line.got", "module": "task", "trace": "task.planLine", "sum": "task.amount" }"""));
        integrations.Add(new JsonObject
        {
            ["code"] = Integration2,
            ["name"] = new JsonObject { ["zh-TW"] = "作業履約" },
            ["with"] = first["with"]!.DeepClone(),
            ["fields"] = new JsonArray(taskFields.Select(f => f!.DeepClone()).ToArray()),
            ["traceTotals"] = traceTotals
        });
        return root.ToJsonString();
    }

    private static string TwoIntegrationOwner() => P.Swap(P.OwnerAutoPackage(),
        $$"""[ { "app": "{{P.Partner}}", "integration": "{{P.Integration}}" } ]""",
        $$"""[ { "app": "{{P.Partner}}", "integration": "{{P.Integration}}" }, { "app": "{{P.Partner}}", "integration": "{{Integration2}}" } ]""");

    /// <summary>
    /// 表頭 A 由 fromPlan（已交付的交付單）到 full、B 只有作業停在 open；檢查「full 的筆數恰好 1」。
    /// 升級後 fromPlan 只算草稿（A 退回 open），<paramref name="swap"/> 時 fromPlan2 的作業也計入 got（B 到 full）。
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task R9_UpgradeTwoIntegrations_SwapOpenFull_CheckedOnceAfterWholeRequest(bool swap)
    {
        await SetupAsync(owner: TwoIntegrationOwner(), partner: TwoIntegrationPartner("1.0.0", "\"posted\"", taskGot: false));
        (await _admin.PutAsJsonAsync($"{Apps}/{P.Partner}/integrations/{Integration2}", new { enabled = true })).StatusCode.Should().Be(HttpStatusCode.OK);
        var (fieldId, _, options) = PlanStatus();
        var a = await PlanAsync(2);
        var b = await PlanAsync(2);
        await HandAsync(a.Line, 2);
        await TaskAsync(b.Line, 2);
        (await PlanStateAsync(a.Id)).Should().Be("full");
        (await PlanStateAsync(b.Id)).Should().Be("open");
        var key = "chk-" + Guid.NewGuid().ToString("N")[..8];
        var created = await _admin.PostAsJsonAsync($"{Base}/checks", new
        {
            key, name = new Dictionary<string, string> { ["zh-TW"] = key }, moduleKey = P.Plan, active = true,
            definition = new
            {
                where = new { all = new object[] { new { field = fieldId, op = "eq", value = $"opt_{options["full"]}" } } },
                function = "count", assert = new { op = "eq", limit = new { @const = 1 } },
                message = new Dictionary<string, string> { ["zh-TW"] = "恰好一張足量" }
            }
        });
        created.StatusCode.Should().Be(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
        var beforeA = await SnapAsync(a);
        var beforeB = await SnapAsync(b);

        var res = await UpgradePartnerRawAsync(TwoIntegrationPartner("1.1.0", "\"draft\"", taskGot: swap));
        var body = await res.Content.ReadAsStringAsync();
        if (swap)
        {
            res.StatusCode.Should().Be(HttpStatusCode.OK, body);
            body.Should().NotContain("恰好一張足量");
            (await PlanStateAsync(a.Id)).Should().Be("open");
            (await PlanStateAsync(b.Id)).Should().Be("full");
            Db(db => db.Set<Domain.Entities.Dynamic.App>().Single(x => x.Key == P.Partner).PackageVersion).Should().Be("1.1.0");
        }
        else
        {
            res.StatusCode.Should().Be(HttpStatusCode.Conflict, body);
            body.Should().Contain("恰好一張足量");
            (await SnapAsync(a)).Should().Be(beforeA);
            (await SnapAsync(b)).Should().Be(beforeB);
        }
    }

    /// <summary>
    /// 複審 R9-a：同一張表頭在兩個整合間往返（fromPlan 讓 H full→open、fromPlan2 再讓它 open→full），fromPlan2 重算後
    /// 登記存檔失敗、回滾到它的 savepoint 並標 Blocked。資料庫裡 H 停在 open，寫入日誌也要撤回 fromPlan2 的項目，
    /// 否則合併成 full→full、檢查「open 筆數 ≤ 0」被跳過。應整筆 409 回滾。
    /// </summary>
    [Fact]
    public async Task R9a_SameHeaderRoundTripAcrossIntegrations_LaterOneRolledBack_StillChecked_409()
    {
        await SetupAsync(owner: TwoIntegrationOwner(), partner: TwoIntegrationPartner("1.0.0", "\"posted\"", taskGot: false));
        (await _admin.PutAsJsonAsync($"{Apps}/{P.Partner}/integrations/{Integration2}", new { enabled = true })).StatusCode.Should().Be(HttpStatusCode.OK);
        var (fieldId, _, options) = PlanStatus();
        var h = await PlanAsync(2);
        await TaskAsync(h.Line, 2);   // 作業只能挑進行中的委託單，先建
        await HandAsync(h.Line, 2);
        (await PlanStateAsync(h.Id)).Should().Be("full");
        var key = "chk-" + Guid.NewGuid().ToString("N")[..8];
        var created = await _admin.PostAsJsonAsync($"{Base}/checks", new
        {
            key, name = new Dictionary<string, string> { ["zh-TW"] = key }, moduleKey = P.Plan, active = true,
            definition = new
            {
                where = new { all = new object[] { new { field = fieldId, op = "eq", value = $"opt_{options["open"]}" } } },
                function = "count", assert = new { op = "lte", limit = new { @const = 0 } },
                message = new Dictionary<string, string> { ["zh-TW"] = "不能有進行中" }
            }
        });
        created.StatusCode.Should().Be(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());

        // 夾具：fromPlan2 調和時登記新的 got 來源（ItemsJson 首次出現 got）存檔報錯，模擬重算之後才發生的可恢復 DB 錯誤
        var trigger = "trg_" + Guid.NewGuid().ToString("N")[..8];
        Db(db => db.Database.ExecuteSqlRaw(TestDatabase.IsPostgres
            ? $$"""
              CREATE FUNCTION {{trigger}}_fn() RETURNS trigger AS $$ BEGIN RAISE EXCEPTION 'injected'; END $$ LANGUAGE plpgsql;
              CREATE TRIGGER {{trigger}} BEFORE UPDATE ON "Dynamic_AppIntegration" FOR EACH ROW
                WHEN (NEW."Code" = '{{Integration2}}' AND strpos(NEW."ItemsJson", 'plan-line.got') > 0 AND strpos(OLD."ItemsJson", 'plan-line.got') = 0) EXECUTE FUNCTION {{trigger}}_fn();
              """
            : $"""
              CREATE TRIGGER {trigger} BEFORE UPDATE ON "Dynamic_AppIntegration"
                WHEN NEW."Code" = '{Integration2}' AND instr(NEW."ItemsJson", 'plan-line.got') > 0 AND instr(OLD."ItemsJson", 'plan-line.got') = 0 BEGIN SELECT RAISE(ABORT, 'injected'); END;
              """));
        try
        {
            var before = await SnapAsync(h);
            var res = await UpgradePartnerRawAsync(TwoIntegrationPartner("1.1.0", "\"draft\"", taskGot: true));
            var body = await res.Content.ReadAsStringAsync();
            res.StatusCode.Should().Be(HttpStatusCode.Conflict, body);
            body.Should().Contain("不能有進行中");
            (await SnapAsync(h)).Should().Be(before);
            (await PlanStateAsync(h.Id)).Should().Be("full");
        }
        finally
        {
            Db(db => db.Database.ExecuteSqlRaw(TestDatabase.IsPostgres
                ? $"DROP TRIGGER {trigger} ON \"Dynamic_AppIntegration\"; DROP FUNCTION {trigger}_fn();"
                : $"DROP TRIGGER {trigger};"));
        }
    }
}

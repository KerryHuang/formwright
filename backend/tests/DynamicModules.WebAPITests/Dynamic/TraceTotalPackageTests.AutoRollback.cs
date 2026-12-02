using System.Net;
using System.Net.Http.Json;
using DynamicModules.Domain.Entities.Dynamic;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using P = DynamicModules.WebAPITests.Dynamic.AppTestPackagesTraceTotal;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// 管線外自動轉移失敗的整筆回滾（s2e 設計 §4.9「管線外的失敗傳遞」；T-B2(14)(15)，審查 1）：
/// 重開、升級、刪除積木包三個入口 × 狀態寫入失敗／表頭簽核中／寫入後檢查違規，都回 409，
/// 來源、版號、積木包狀態、履約值、表頭狀態與歷程全數回滾。
/// </summary>
public partial class TraceTotalPackageTests
{
    public enum AutoFailure { WriteFails, ApprovalPending, CheckViolated }

    private (long FieldId, long ModuleId, Dictionary<string, long> Options) PlanStatus() => Db(db =>
    {
        var module = db.Set<Module>().AsNoTracking().Single(m => m.Key == P.Plan);
        var field = db.Set<Field>().AsNoTracking().Single(f => f.ModuleId == module.Id && f.Type == FieldType.Enum);
        var ids = db.Set<FieldOption>().AsNoTracking().Where(o => o.FieldId == field.Id).OrderBy(o => o.Sequence).ThenBy(o => o.Id).Select(o => o.Id).ToList();
        return (field.Id, module.Id, new Dictionary<string, long> { ["open"] = ids[0], ["full"] = ids[1], ["done"] = ids[2] });
    });

    /// <summary>讓表頭 <paramref name="headerId"/> 從 <paramref name="from"/> 自動轉到 <paramref name="to"/> 時失敗。</summary>
    private async Task InjectAsync(AutoFailure failure, long headerId, string from, string to)
    {
        var (fieldId, moduleId, options) = PlanStatus();
        switch (failure)
        {
            case AutoFailure.WriteFails:   // 目標選項停用：狀態寫入驗證失敗
                Db(db => db.Set<FieldOption>().Single(o => o.Id == options[to]).Active = false);
                break;
            case AutoFailure.ApprovalPending:
                Db(db => db.Set<ApprovalInstance>().Add(new ApprovalInstance
                {
                    RecordId = headerId, ModuleId = moduleId, FromOptionId = options[from], ToOptionId = options["done"],
                    Status = ApprovalInstanceStatus.Pending, TitleSnapshot = "PL-1", SubmittedTime = DateTime.Now, RowVersion = "x",
                    OperationId = Guid.NewGuid().ToString()
                }));
                break;
            case AutoFailure.CheckViolated:   // 「狀態是 to 的筆數 ≤ 0」
                var key = "chk-" + Guid.NewGuid().ToString("N")[..8];
                var created = await _admin.PostAsJsonAsync($"{Base}/checks", new
                {
                    key, name = new Dictionary<string, string> { ["zh-TW"] = key }, moduleKey = P.Plan, active = true,
                    definition = new
                    {
                        where = new { all = new object[] { new { field = fieldId, op = "eq", value = $"opt_{options[to]}" } } },
                        function = "count", assert = new { op = "lte", limit = new { @const = 0 } },
                        message = new Dictionary<string, string> { ["zh-TW"] = "不能自動轉" }
                    }
                });
                created.StatusCode.Should().Be(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
                break;
        }
    }

    private sealed record Snapshot(string State, decimal? Got, int History, string OwnerVersion, string PartnerVersion,
        AppStatus OwnerStatus, AppStatus? PartnerStatus, string SourceStates, int Sources);

    private async Task<Snapshot> SnapAsync(PlanDoc p) => new(
        await PlanStateAsync(p.Id), await SavedAsync(p, "got"), (await PlanStatusHistoryAsync(p.Id)).Length,
        Db(db => db.Set<App>().AsNoTracking().Single(a => a.Key == P.Owner).PackageVersion),
        Db(db => db.Set<App>().AsNoTracking().SingleOrDefault(a => a.Key == P.Partner)?.PackageVersion ?? ""),
        Db(db => db.Set<App>().AsNoTracking().Single(a => a.Key == P.Owner).Status),
        Db(db => db.Set<App>().AsNoTracking().SingleOrDefault(a => a.Key == P.Partner)?.Status),
        Db(db => string.Join("|", db.Set<TraceTotalSource>().AsNoTracking().OrderBy(s => s.Id).ToList().Select(s => string.Join(",", s.States)))),
        Sources());

    private static async Task Expect409Async(HttpResponseMessage res, AutoFailure failure)
    {
        var body = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(HttpStatusCode.Conflict, body);
        if (failure == AutoFailure.ApprovalPending) body.Should().Contain("正在簽核");
        if (failure == AutoFailure.CheckViolated) body.Should().Contain("不能自動轉");
    }

    [Theory]
    [InlineData(AutoFailure.WriteFails)]
    [InlineData(AutoFailure.ApprovalPending)]
    [InlineData(AutoFailure.CheckViolated)]
    public async Task TB2_14_Reopen_AutoTransitionFails_409_WholeRollback(AutoFailure failure)
    {
        await SetupAsync(owner: P.OwnerAutoPackage());
        var p = await PlanAsync(2);
        var draft = await HandAsync(p.Line, 2, post: false);
        if (failure == AutoFailure.CheckViolated) await InjectAsync(failure, p.Id, "open", "full");
        await CloseAsync(P.Owner);
        (await SetHandStatusAsync(draft, "posted")).StatusCode.Should().Be(HttpStatusCode.OK);
        if (failure != AutoFailure.CheckViolated) await InjectAsync(failure, p.Id, "open", "full");
        var before = await SnapAsync(p);

        await Expect409Async(await ReopenAsync(P.Owner), failure);
        var after = await SnapAsync(p);
        after.Should().Be(before);
        after.OwnerStatus.Should().Be(AppStatus.Closed);
        after.State.Should().Be("open");
    }

    private string PartnerDraftCounts(string version) => P.PartnerPackage(version: version, traceTotals: $$"""
        [ { "target": "{{P.Owner}}/plan-line.got", "module": "hand-line", "trace": "hand-line.planLine", "sum": "hand-line.qty", "states": ["draft"] },
          { "target": "{{P.Owner}}/plan-line.made", "module": "task", "trace": "task.planLine", "sum": "task.amount" } ]
        """);

    private async Task<HttpResponseMessage> UpgradePartnerRawAsync(string json)
    {
        var imported = await ImportAsync(json);
        imported.IsSuccessStatusCode.Should().BeTrue(await imported.Content.ReadAsStringAsync());
        var preview = await JsonOf(await _admin.PostAsJsonAsync($"{Apps}/{P.Partner}/upgrade/preview", new { }));
        var items = preview.GetProperty("items").EnumerateArray().Where(i => i.GetProperty("applicable").GetBoolean())
            .Select(i => i.GetProperty("id").GetString()).ToArray();
        return await _admin.PostAsJsonAsync($"{Apps}/{P.Partner}/upgrade", new { token = preview.GetProperty("token").GetString(), items });
    }

    [Theory]
    [InlineData(AutoFailure.WriteFails)]
    [InlineData(AutoFailure.ApprovalPending)]
    [InlineData(AutoFailure.CheckViolated)]
    public async Task TB2_15_Upgrade_AutoTransitionFails_409_WholeRollback(AutoFailure failure)
    {
        await SetupAsync(owner: P.OwnerAutoPackage());
        var p = await PlanAsync(2);
        await HandAsync(p.Line, 2);
        (await PlanStateAsync(p.Id)).Should().Be("full");
        await InjectAsync(failure, p.Id, "full", "open");
        var before = await SnapAsync(p);

        // 新版只算草稿：已交付的 2 不再計入 → 重算退回 open，自動轉移失敗
        await Expect409Async(await UpgradePartnerRawAsync(PartnerDraftCounts("1.1.0")), failure);
        var after = await SnapAsync(p);
        after.Should().Be(before);
        after.PartnerVersion.Should().Be("1.0.0");
        after.State.Should().Be("full");
    }

    [Theory]
    [InlineData(AutoFailure.WriteFails)]
    [InlineData(AutoFailure.ApprovalPending)]
    [InlineData(AutoFailure.CheckViolated)]
    public async Task TB2_15_DeletePartner_AutoTransitionFails_409_WholeRollback(AutoFailure failure)
    {
        await SetupAsync(owner: P.OwnerAutoPackage());
        var p = await PlanAsync(2);
        await HandAsync(p.Line, 2);
        SoftDelete(P.Hand, P.HandLine);   // 夾具：單據直接標刪除，刪積木包時重算才歸零
        await CloseAsync(P.Partner);
        (await PlanStateAsync(p.Id)).Should().Be("full");
        await InjectAsync(failure, p.Id, "full", "open");
        var before = await SnapAsync(p);

        var check = await JsonOf(await _admin.GetAsync($"{Apps}/{P.Partner}/delete-check"));
        await Expect409Async(await _admin.DeleteAsync($"{Apps}/{P.Partner}?purged={check.GetProperty("purgedTotal").GetInt32()}"), failure);
        var after = await SnapAsync(p);
        after.Should().Be(before);
        after.PartnerStatus.Should().Be(AppStatus.Closed);
        after.Sources.Should().BeGreaterThan(0);
    }

    [Fact]
    public async Task TB2_15_Upgrade_Succeeds_MovesBackWithCauseRecompute()
    {
        await SetupAsync(owner: P.OwnerAutoPackage());
        var p = await PlanAsync(2);
        await HandAsync(p.Line, 2);
        var res = await UpgradePartnerRawAsync(PartnerDraftCounts("1.1.0"));
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        (await PlanStateAsync(p.Id)).Should().Be("open");
        (await PlanStatusHistoryAsync(p.Id)).First().GetProperty("cause").GetString().Should().Be("recompute");
    }

    /// <summary>
    /// T-B2(17)(18)：重開時整批重算的兩張表頭交換 open／full。檢查「full 的筆數 ≤ 1」中途（先轉的那張到 full 時）會是 2，
    /// 整批寫完才檢查所以合法；不交換（只多一張到 full）則最終違規，整筆 409 回滾。
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TB2_17_18_Reopen_BatchSwapOpenFull_CheckedAfterWholeBatch(bool swap)
    {
        await SetupAsync(owner: P.OwnerAutoPackage());
        var (fieldId, _, options) = PlanStatus();
        var p1 = await PlanAsync(2);
        var p2 = await PlanAsync(2);
        var d1 = await HandAsync(p1.Line, 2, post: false);
        var h2 = await HandAsync(p2.Line, 2);
        (await PlanStateAsync(p1.Id)).Should().Be("open");
        (await PlanStateAsync(p2.Id)).Should().Be("full");
        var key = "chk-" + Guid.NewGuid().ToString("N")[..8];
        var created = await _admin.PostAsJsonAsync($"{Base}/checks", new
        {
            key, name = new Dictionary<string, string> { ["zh-TW"] = key }, moduleKey = P.Plan, active = true,
            definition = new
            {
                where = new { all = new object[] { new { field = fieldId, op = "eq", value = $"opt_{options["full"]}" } } },
                function = "count", assert = new { op = "lte", limit = new { @const = 1 } },
                message = new Dictionary<string, string> { ["zh-TW"] = "同時只能一張足量" }
            }
        });
        created.StatusCode.Should().Be(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());

        await CloseAsync(P.Owner);
        (await SetHandStatusAsync(d1, "posted")).StatusCode.Should().Be(HttpStatusCode.OK);
        if (swap) (await SetHandStatusAsync(h2, "draft")).StatusCode.Should().Be(HttpStatusCode.OK);
        var before1 = await SnapAsync(p1);
        var before2 = await SnapAsync(p2);

        var res = await ReopenAsync(P.Owner);
        if (swap)
        {
            res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
            (await PlanStateAsync(p1.Id)).Should().Be("full");
            (await PlanStateAsync(p2.Id)).Should().Be("open");
            foreach (var id in new[] { p1.Id, p2.Id })
                (await PlanStatusHistoryAsync(id)).First().GetProperty("cause").GetString().Should().Be("appReopen");
        }
        else
        {
            var body = await res.Content.ReadAsStringAsync();
            res.StatusCode.Should().Be(HttpStatusCode.Conflict, body);
            body.Should().Contain("同時只能一張足量");
            (await SnapAsync(p1)).Should().Be(before1);
            (await SnapAsync(p2)).Should().Be(before2);
        }
    }
}

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DynamicModules.Domain.Entities.Dynamic;
using FluentAssertions;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using P = DynamicModules.WebAPITests.Dynamic.AppTestPackagesTraceTotal;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// 管線外自動轉移的寫入後檢查批次邊界（s2e 設計 §4.9「管線外的狀態後檢查」；T-B2(17)(18)，票 #209）：
/// 以升級入口（單次整批重算）驗：整批寫完才檢查、處理順序不影響結果；轉移前的組（歸零、離開 where）也驗；
/// 不擴掃與本批無關的舊違規組；檢查準備或評估回 Failure（不是 Violation）同樣整筆 409 回滾。
/// 夥伴升級成「只算草稿」：已交付的表頭 full → open、只有草稿的表頭 open → full。
/// </summary>
public partial class TraceTotalPackageTests
{
    /// <summary>在委託單上建一個啟用中的檢查；<paramref name="where"/> null＝不限，<paramref name="groupByStatus"/> 以狀態分組。</summary>
    private async Task<string> PlanCheckAsync(string? whereOption, bool groupByStatus, string function, string op, int limit, string message)
    {
        var (fieldId, _, options) = PlanStatus();
        var key = "chk-" + Guid.NewGuid().ToString("N")[..8];
        var definition = new Dictionary<string, object>
        {
            ["function"] = function, ["assert"] = new { op, limit = new { @const = limit } },
            ["message"] = new Dictionary<string, string> { ["zh-TW"] = message }
        };
        if (whereOption is not null)
            definition["where"] = new { all = new object[] { new { field = fieldId, op = "eq", value = $"opt_{options[whereOption]}" } } };
        if (groupByStatus) definition["groupBy"] = new[] { fieldId };
        var created = await _admin.PostAsJsonAsync($"{Base}/checks", new
        {
            key, name = new Dictionary<string, string> { ["zh-TW"] = key }, moduleKey = P.Plan, active = true, definition
        });
        created.StatusCode.Should().Be(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
        return key;
    }

    /// <summary>一張委託單（qty 2）＋一張交付單 2：<paramref name="posted"/> 時已交付（表頭 full），否則草稿（表頭 open）。</summary>
    private async Task<PlanDoc> PlanWithHandAsync(bool posted)
    {
        var p = await PlanAsync(2);
        await HandAsync(p.Line, 2, post: posted);
        (await PlanStateAsync(p.Id)).Should().Be(posted ? "full" : "open");
        return p;
    }

    private Task<HttpResponseMessage> UpgradeToDraftCountsAsync() => UpgradePartnerRawAsync(PartnerDraftCounts("1.1.0"));

    private async Task Expect409RolledBackAsync(HttpResponseMessage res, string message, params (PlanDoc Plan, Snapshot Before)[] plans)
    {
        var body = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(HttpStatusCode.Conflict, body);
        body.Should().Contain(message);
        foreach (var (plan, before) in plans) (await SnapAsync(plan)).Should().Be(before);
        Db(db => db.Set<App>().Single(a => a.Key == P.Partner).PackageVersion).Should().Be("1.0.0");
    }

    /// <summary>
    /// T-B2(17)：升級一次整批重算，一張 open → full、另一張 full → open，檢查「full 的筆數 ≤ 1」。
    /// 表頭依 Id 處理：<paramref name="upFirst"/> 時先轉上去的那張 Id 較小，中途 full 會是 2；兩種順序整批寫完都合法。
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TB2_17_Upgrade_BatchSwapOpenFull_AnyOrder_Succeeds(bool upFirst)
    {
        await SetupAsync(owner: P.OwnerAutoPackage());
        var first = await PlanWithHandAsync(posted: !upFirst);
        var second = await PlanWithHandAsync(posted: upFirst);
        var (up, down) = upFirst ? (first, second) : (second, first);
        first.Id.Should().BeLessThan(second.Id, "表頭依 Id 處理，first 先轉");
        await PlanCheckAsync("full", groupByStatus: false, "count", "lte", 1, "同時只能一張已交齊");

        var res = await UpgradeToDraftCountsAsync();
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        (await PlanStateAsync(up.Id)).Should().Be("full");
        (await PlanStateAsync(down.Id)).Should().Be("open");
        foreach (var id in new[] { up.Id, down.Id })
            (await PlanStatusHistoryAsync(id)).First().GetProperty("cause").GetString().Should().Be("recompute");
    }

    /// <summary>T-B2(17) 反面：多一張 open → full，整批最終 full 是 2 → 409，套件版號、來源、履約值、狀態、歷程全部回滾。</summary>
    [Fact]
    public async Task TB2_17_Upgrade_FinalCountViolated_409_WholeRollback()
    {
        await SetupAsync(owner: P.OwnerAutoPackage());
        var a = await PlanWithHandAsync(posted: false);
        var b = await PlanWithHandAsync(posted: true);
        var c = await PlanWithHandAsync(posted: false);
        await PlanCheckAsync("full", groupByStatus: false, "count", "lte", 1, "同時只能一張已交齊");
        var before = new[] { (a, await SnapAsync(a)), (b, await SnapAsync(b)), (c, await SnapAsync(c)) };

        await Expect409RolledBackAsync(await UpgradeToDraftCountsAsync(), "同時只能一張已交齊", before);
    }

    /// <summary>T-B2(18)(a)：以狀態分組、每組至少一張；唯一的 full 退回 open → full 組歸零（轉移前的組）→ 409 回滾。</summary>
    [Fact]
    public async Task TB2_18a_Upgrade_BeforeGroupEmptied_409_WholeRollback()
    {
        await SetupAsync(owner: P.OwnerAutoPackage());
        var open = await PlanAsync(2);
        var full = await PlanWithHandAsync(posted: true);
        await PlanCheckAsync(null, groupByStatus: true, "count", "gte", 1, "每個狀態至少一張");
        var before = new[] { (open, await SnapAsync(open)), (full, await SnapAsync(full)) };

        await Expect409RolledBackAsync(await UpgradeToDraftCountsAsync(), "每個狀態至少一張", before);
    }

    /// <summary>T-B2(18)(b)：檢查 where 只看 full、至少一張；記錄退回 open 離開 where，寫後沒有組，原組仍要驗 → 409 回滾。</summary>
    [Fact]
    public async Task TB2_18b_Upgrade_RecordLeavesWhere_OriginalGroupChecked_409()
    {
        await SetupAsync(owner: P.OwnerAutoPackage());
        var full = await PlanWithHandAsync(posted: true);
        await PlanCheckAsync("full", groupByStatus: false, "count", "gte", 1, "至少要有一張已交齊");
        var before = await SnapAsync(full);

        await Expect409RolledBackAsync(await UpgradeToDraftCountsAsync(), "至少要有一張已交齊", (full, before));
    }

    /// <summary>
    /// T-B2(18)(c)：以狀態分組、每組至多一張；本來就有兩張 done（舊違規組）。本批只動 full → open（兩邊的組都合法），
    /// done 組不屬於本批、不被擴掃 → 升級成功。
    /// </summary>
    [Fact]
    public async Task TB2_18c_Upgrade_UnrelatedViolatingGroup_NotSwept()
    {
        await SetupAsync(owner: P.OwnerAutoPackage());
        var closed = new List<PlanDoc>();
        foreach (var _ in new[] { 1, 2 })
        {
            closed.Add(await PlanAsync(2));
            (await SetStatusAsync(P.Plan, ["open", "full", "done"], closed[^1].Id, "done")).StatusCode.Should().Be(HttpStatusCode.OK);
        }
        var closedBefore = new List<Snapshot>();
        foreach (var c in closed) closedBefore.Add(await SnapAsync(c));
        var full = await PlanWithHandAsync(posted: true);
        await PlanCheckAsync(null, groupByStatus: true, "count", "lte", 1, "每個狀態至多一張");

        var res = await UpgradeToDraftCountsAsync();
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        (await PlanStateAsync(full.Id)).Should().Be("open");
        for (var i = 0; i < closed.Count; i++)
        {
            (await PlanStateAsync(closed[i].Id)).Should().Be("done");
            (await PlanStatusHistoryAsync(closed[i].Id)).Length.Should().Be(closedBefore[i].History, "舊違規組的記錄不被本批改動");
        }
    }

    public enum CheckFailure { PrepareInvalidWhere, TooManyGroups, EvaluateIncomplete }

    /// <summary>
    /// 檢查回 Failure（不是 Violation）也算自動轉移失敗 → 409 回滾：條件已不可用（準備失敗）、牽涉組數超過政策上限（CheckStage 的組數守衛）、
    /// 求值時索引不完整（<c>CheckEvaluator.EvaluateAsync</c> 回 Failure）。檢查本身都不會違規（≥ 0）。
    /// </summary>
    [Theory]
    [InlineData(CheckFailure.PrepareInvalidWhere, "條件已不可用")]
    [InlineData(CheckFailure.TooManyGroups, "檢查組數超過 1")]
    [InlineData(CheckFailure.EvaluateIncomplete, "存檔檢查的索引不完整")]
    public async Task TB2_15_Upgrade_CheckReturnsFailure_409_WholeRollback(CheckFailure failure, string message)
    {
        await SetupAsync(owner: P.OwnerAutoPackage());
        var full = await PlanWithHandAsync(posted: true);
        if (failure == CheckFailure.PrepareInvalidWhere)
        {
            var key = await PlanCheckAsync("full", groupByStatus: false, "count", "gte", 0, "不會違規");
            // 夾具：where 改指不存在的欄位（設計器擋得住，直接改庫模擬定義失效）
            Db(db =>
            {
                var check = db.Set<ModuleCheck>().Single(c => c.Key == key);
                check.Definition = check.Definition with
                {
                    Where = JsonDocument.Parse("""{ "all": [ { "field": 987654321, "op": "eq", "value": "x" } ] }""").RootElement.Clone()
                };
                return 0;
            });
        }
        else if (failure == CheckFailure.EvaluateIncomplete)
        {
            var key = await PlanCheckAsync(null, groupByStatus: true, "count", "gte", 0, "不會違規");   // 以狀態分組，狀態欄位才建索引列
            // 夾具：改成加總狀態欄位（設計器擋得住）。狀態的索引列沒有 ScaledValue，聚合的 MissingScaled > 0 → 評估回「索引不完整」
            var (statusId, _, _) = PlanStatus();
            Db(db =>
            {
                var check = db.Set<ModuleCheck>().Single(c => c.Key == key);
                check.Definition = check.Definition with { Function = "sum", FieldId = statusId };
                return 0;
            });
        }
        else
        {
            await PlanCheckAsync(null, groupByStatus: true, "count", "gte", 0, "不會違規");   // full → open：前後兩組 > 上限 1
            (await _admin.PutAsJsonAsync($"{Base}/system/policies/check.maxGroupsPerWrite", new { value = 1 })).EnsureSuccessStatusCode();
        }
        var before = await SnapAsync(full);

        await Expect409RolledBackAsync(await UpgradeToDraftCountsAsync(), message, (full, before));
    }
}

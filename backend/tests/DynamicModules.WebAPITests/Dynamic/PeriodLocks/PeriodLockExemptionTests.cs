using System.Net;
using System.Net.Http.Json;
using DynamicModules.WebAPITests.Dynamic.AutoTransition;
using FluentAssertions;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Dynamic.PeriodLocks;

/// <summary>
/// T-PL7（s3b 設計 §4.4 放行、U-06）：鎖定期間的單據，履約欄位（計算欄位）更新與依它推動的自動轉移放行，其他欄位照擋。
/// 夾具沿用自動轉移的被追溯單 tgt（開立 → 完成），tgt 多一個日期欄位當依據；出貨單 ship 不在鎖定組。
/// </summary>
[Trait("Category", "Postgres")]
public sealed class PeriodLockExemptionTests(TestApp app) : IClassFixture<TestApp>
{
    private readonly AutoTransitionRig _rig = new(app);
    private TraceTotalRig T => _rig.Trace;

    [Fact]
    public async Task TPL7_TraceTotalAndAutoTransition_Exempt_OtherFieldsBlocked()
    {
        var a = await _rig.SetupAsync();
        var r = a.R;
        var date = await AddField(T.Admin, r.Tgt, "date");
        var h = await T.TargetAsync(r, 10);
        await TraceTotalRig.OkAsync(await T.SetAsync(h.Id, new Dictionary<string, object?> { [date.Key] = "2020-10-15" }));
        var code = "t-" + Guid.NewGuid().ToString("N")[..8];
        (await T.Admin.PostAsJsonAsync($"{Base}/period-locks", new
        {
            code, name = new Dictionary<string, string> { ["zh-TW"] = "沖帳月結" },
            members = new[] { new { module = r.Tgt, dateField = date.Key, openStates = Array.Empty<long>() } },
            lockGroups = Array.Empty<long>(), unlockGroups = Array.Empty<long>(), allowOpenRecords = false,
        })).StatusCode.Should().Be(HttpStatusCode.Created);
        var group = (await JsonOf(await T.Admin.GetAsync($"{Base}/period-locks"))).GetProperty("groups").EnumerateArray()
            .Single(g => g.GetProperty("code").GetString() == code);
        (await T.Admin.PutAsJsonAsync($"{Base}/period-locks/{code}/through",
            new { through = "2020-10-31", reason = (string?)null, rowVersion = group.GetProperty("rowVersion").GetString() })).EnsureSuccessStatusCode();
        var before = await T.GetAsync(h.Id);

        // 12 月的出貨單（不在鎖定組）過帳沖滿 → 鎖定期間的 tgt 履約量更新、自動轉「完成」
        await T.ShipOkAsync(r, r.Posted, (h.Lines[0], 10));
        (await T.SavedAsync(r, h.Id, h.Lines[0], r.Got)).Should().Be(10);
        (await _rig.StateAsync(a, h.Id)).Should().Be(a.Done);
        (await T.GetAsync(h.Id)).GetProperty("values").GetProperty(date.Key).GetString().Should().Be("2020-10-15");
        (await T.GetAsync(h.Id)).GetProperty("values").GetProperty(r.TgtTitle).GetString()
            .Should().Be(before.GetProperty("values").GetProperty(r.TgtTitle).GetString());

        // 其他欄位照擋
        (await T.SetAsync(h.Id, new Dictionary<string, object?> { [r.TgtTitle] = "改" })).StatusCode.Should().Be(HttpStatusCode.Conflict);
    }
}

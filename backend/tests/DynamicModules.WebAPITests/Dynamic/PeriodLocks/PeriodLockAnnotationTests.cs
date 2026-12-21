using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Dynamic.PeriodLocks;

/// <summary>
/// T-AN9（fl1 §4.5，Q1 使用者裁決：月結後照樣能補）：期間鎖定後，標了入帳後仍可補的欄位照樣能改，其他欄位照擋。
/// 單據另設過帳事件（產生連動記錄＝已記帳），證明事實鎖與期間鎖定兩道閘門同時在時，可補欄位兩邊都放行。
/// </summary>
[Trait("Category", "Postgres")]
public sealed class PeriodLockAnnotationTests(TestApp app) : IClassFixture<TestApp>
{
    private readonly PeriodLockRig _rig = new(app);
    private HttpClient Admin => _rig.Admin;

    [Fact]
    public async Task TAn9_AnnotationFieldIsWritableAfterPeriodLock_OtherFieldsStillLocked()
    {
        var d = await _rig.SetupAsync(allowOpen: true);
        var filed = await AddField(Admin, d.Key, "boolean", new { editableAfterBooking = true });
        var log = await CreateModule(Admin);
        await Activate(Admin, log);
        var logTitleId = (await JsonOf(await Admin.GetAsync($"{Base}/modules/{log}"))).GetProperty("titleFieldId").GetInt64();
        var ev = await Admin.PostAsJsonAsync($"{Base}/events", new
        {
            key = "an9-" + Guid.NewGuid().ToString("N")[..6], name = new Dictionary<string, string> { ["zh-TW"] = "過帳" }, sourceModuleKey = d.Key, active = true,
            definition = new
            {
                trigger = new { on = "transition", toState = d.Posted },
                effects = new[] { new { code = "post", kind = "create", targetModuleKey = log, set = new[] { new { to = logTitleId, @const = "x" } } } },
            },
        });
        ev.StatusCode.Should().Be(HttpStatusCode.Created, await ev.Content.ReadAsStringAsync());
        var id = await _rig.DocAsync(d, "2020-10-15", d.Posted);
        (await _rig.GetAsync(id)).GetProperty("frozenByEffects").GetBoolean().Should().BeTrue();
        await _rig.LockAsync(d, "2020-10-31");

        var ok = await _rig.SetAsync(id, new() { [filed.Key] = true });
        ok.StatusCode.Should().Be(HttpStatusCode.OK, await ok.Content.ReadAsStringAsync());
        (await _rig.GetAsync(id)).GetProperty("values").GetProperty(filed.Key).GetBoolean().Should().BeTrue();

        (await PeriodLockRig.ConflictMessageAsync(await _rig.SetAsync(id, new() { [d.Note] = "改備註" }))).Should().NotBeNullOrEmpty();
        (await _rig.GetAsync(id)).GetProperty("values").TryGetProperty(d.Note, out _).Should().BeFalse();
    }

    /// <summary>沒有連動記錄（只有期間鎖定）時也一樣：豁免只看欄位標記，不另設常數。</summary>
    [Fact]
    public async Task TAn9_WithoutEffects_AnnotationStillExemptFromPeriodLock()
    {
        var d = await _rig.SetupAsync(allowOpen: true);
        var filed = await AddField(Admin, d.Key, "boolean", new { editableAfterBooking = true });
        var id = await _rig.DocAsync(d, "2020-10-15", d.Posted);
        await _rig.LockAsync(d, "2020-10-31");

        (await _rig.SetAsync(id, new() { [filed.Key] = true })).StatusCode.Should().Be(HttpStatusCode.OK);
        (await PeriodLockRig.ConflictMessageAsync(await _rig.SetAsync(id, new() { [d.Note] = "改備註", [filed.Key] = false })))
            .Should().Contain("所屬期間已鎖定", "混改一般欄位整筆擋");
        (await _rig.GetAsync(id)).GetProperty("values").GetProperty(filed.Key).GetBoolean().Should().BeTrue();
    }
}

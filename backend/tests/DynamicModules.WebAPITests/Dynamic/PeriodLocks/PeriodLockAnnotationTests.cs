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

    /// <summary>sales01 只經這個群組能讀、能改這個模組，<paramref name="hidden"/> 對它隱藏。</summary>
    private async Task<HttpClient> EditorHidingAsync(string module, long hidden)
    {
        var res = await Admin.PostAsJsonAsync($"{Base}/admin/groups", new { name = "補註記測試-" + Guid.NewGuid().ToString("N")[..6], locale = "zh-TW" });
        res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
        var group = (await JsonOf(res)).GetProperty("id").GetInt64();
        (await Admin.PutAsJsonAsync($"{Base}/admin/groups/{group}/members", new { userIds = new[] { "sales01" } })).EnsureSuccessStatusCode();
        var grant = await Admin.PutAsJsonAsync($"{Base}/modules/{module}/permissions", new
        {
            groups = new[] { new { groupId = group, privileges = new { read = true, add = true, edit = true, delete = false, printExport = false, pricing = false, approve = false }, scope = "all" } },
            users = Array.Empty<object>(),
            fields = new[] { new { fieldId = hidden, groupId = group, access = "hidden" } },
            options = Array.Empty<object>()
        });
        grant.StatusCode.Should().Be(HttpStatusCode.OK, await grant.Content.ReadAsStringAsync());
        return _rig.App.AsUser("sales01");
    }

    /// <summary>
    /// 審查 P1-01：請求帶了看不到的欄位，鎖的回答不能隨它的保存值不同（否則能反推隱藏值）。
    /// 兩張單隱藏欄位分別存 true、false，同一個請求（補註記＋隱藏欄位 true）兩張的回應要一樣，隱藏欄位都不被改。
    /// </summary>
    [Fact]
    public async Task P1_01_HiddenFieldInTheRequest_DoesNotChangeThePeriodLockAnswer()
    {
        var d = await _rig.SetupAsync(allowOpen: true);
        var filed = await AddField(Admin, d.Key, "boolean", new { editableAfterBooking = true });
        var secret = await AddField(Admin, d.Key, "boolean");
        var a = await _rig.DocAsync(d, "2020-10-15", d.Posted);
        var b = await _rig.DocAsync(d, "2020-10-15", d.Posted);
        (await _rig.SetAsync(a, new() { [secret.Key] = true })).StatusCode.Should().Be(HttpStatusCode.OK);
        (await _rig.SetAsync(b, new() { [secret.Key] = false })).StatusCode.Should().Be(HttpStatusCode.OK);
        await _rig.LockAsync(d, "2020-10-31");
        var editor = await EditorHidingAsync(d.Key, secret.Id);

        var ra = await _rig.SetAsync(a, new() { [filed.Key] = true, [secret.Key] = true }, editor);
        var rb = await _rig.SetAsync(b, new() { [filed.Key] = true, [secret.Key] = true }, editor);

        rb.StatusCode.Should().Be(ra.StatusCode, await rb.Content.ReadAsStringAsync());
        ra.StatusCode.Should().Be(HttpStatusCode.OK, "看不到的欄位當作沒送，只剩補註記");
        (await _rig.GetAsync(b)).GetProperty("values").GetProperty(secret.Key).GetBoolean().Should().BeFalse("隱藏欄位不被改");
    }

    /// <summary>審查 P1-01：已記帳且在取消類狀態，看不到的註記欄位不論保存值都不回「已取消的單據不能補註記欄位」。</summary>
    [Fact]
    public async Task P1_01_HiddenAnnotationInCancelledBookedDoc_SameAnswerForBothStoredValues()
    {
        var d = await _rig.SetupAsync(allowOpen: true);
        var secret = await AddField(Admin, d.Key, "boolean", new { editableAfterBooking = true });
        var log = await CreateModule(Admin);
        await Activate(Admin, log);
        var logTitleId = (await JsonOf(await Admin.GetAsync($"{Base}/modules/{log}"))).GetProperty("titleFieldId").GetInt64();
        var ev = await Admin.PostAsJsonAsync($"{Base}/events", new
        {
            key = "p101-" + Guid.NewGuid().ToString("N")[..6], name = new Dictionary<string, string> { ["zh-TW"] = "過帳" }, sourceModuleKey = d.Key, active = true,
            definition = new
            {
                trigger = new { on = "transition", toState = d.Posted },
                effects = new[] { new { code = "post", kind = "create", targetModuleKey = log, set = new[] { new { to = logTitleId, @const = "x" } } } },
            },
        });
        ev.StatusCode.Should().Be(HttpStatusCode.Created, await ev.Content.ReadAsStringAsync());
        var a = await _rig.DocAsync(d, "2020-12-15");
        var b = await _rig.DocAsync(d, "2020-12-15");
        (await _rig.SetAsync(a, new() { [secret.Key] = true })).StatusCode.Should().Be(HttpStatusCode.OK);
        foreach (var id in new[] { a, b })
        {
            (await _rig.SetAsync(id, new() { [d.Status] = $"opt_{d.Posted}" })).StatusCode.Should().Be(HttpStatusCode.OK);
            (await _rig.SetAsync(id, new() { [d.Status] = $"opt_{d.Cancel}" })).StatusCode.Should().Be(HttpStatusCode.OK);
        }
        var editor = await EditorHidingAsync(d.Key, secret.Id);

        var ra = await _rig.SetAsync(a, new() { [secret.Key] = true }, editor);
        var rb = await _rig.SetAsync(b, new() { [secret.Key] = true }, editor);

        rb.StatusCode.Should().Be(ra.StatusCode, await rb.Content.ReadAsStringAsync());
        (await rb.Content.ReadAsStringAsync()).Should().NotContain("不能補註記欄位");
        (await _rig.GetAsync(b)).GetProperty("values").TryGetProperty(secret.Key, out _).Should().BeFalse("隱藏欄位不被改");
    }
}

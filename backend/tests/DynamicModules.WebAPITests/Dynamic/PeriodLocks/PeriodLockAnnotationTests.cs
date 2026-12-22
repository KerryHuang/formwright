using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DynamicModules.Domain.Data;
using DynamicModules.TestSupport;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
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

    private T Query<T>(Func<DynamicDbContext, T> read)
    {
        using var scope = _rig.App.Services.CreateScope();
        return read(scope.ServiceProvider.GetRequiredService<DynamicDbContext>());
    }

    /// <summary>直接改保存值，模擬「記帳當時算好、現在重算會不同」的已固定資料。</summary>
    private void Tamper(long id, string key, string json)
    {
        using var scope = _rig.App.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
        var row = db.Set<DynamicModules.Domain.Entities.Dynamic.Record>().Single(x => x.Id == id);
        var values = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(row.ValuesJson)!;
        values[key] = JsonDocument.Parse(json).RootElement.Clone();
        row.ValuesJson = JsonSerializer.Serialize(values);
        db.SaveForTests();
    }

    private sealed record Fixed(PeriodLockRig.Doc D, long Id, long LineId, string Qty, string Memo, string Amount, string X2, string Twice, string Log);

    /// <summary>
    /// 期間鎖定的單據（沒有事實鎖）：可補欄位「數量註記」（數字）與「簽收人」（文字）；表頭公式 x2＝金額×2，明細公式 twice＝{$parent.x2}×2；
    /// 沒指定監看的更新事件寫一筆紀錄。鎖定後把 x2、twice 改成 999、1998，模擬記帳當時的值與現在重算不同。
    /// </summary>
    private async Task<Fixed> FixedAsync()
    {
        var d = await _rig.SetupAsync(allowOpen: true);
        var qty = await AddField(Admin, d.Key, "decimal", new { editableAfterBooking = true });
        var memo = await AddField(Admin, d.Key, "text", new { editableAfterBooking = true });
        var amount = await AddField(Admin, d.Key, "decimal");
        var x2 = await AddField(Admin, d.Key, "formula", new { formula = $"{{{amount.Id}}} * 2", resultType = "number" });
        var twice = await AddField(Admin, d.Line, "formula", new { formula = $"{{$parent.{x2.Id}}} * 2", resultType = "number" });
        var log = await CreateModule(Admin);
        await Activate(Admin, log);
        var logTitleId = (await JsonOf(await Admin.GetAsync($"{Base}/modules/{log}"))).GetProperty("titleFieldId").GetInt64();
        var id = await _rig.DocAsync(d, "2020-10-15", d.Posted, 1);
        (await _rig.SetAsync(id, new() { [amount.Key] = 10, [qty.Key] = 10 })).StatusCode.Should().Be(HttpStatusCode.OK);
        var ev = await Admin.PostAsJsonAsync($"{Base}/events", new
        {
            key = "r4-" + Guid.NewGuid().ToString("N")[..6], name = new Dictionary<string, string> { ["zh-TW"] = "任何修改" }, sourceModuleKey = d.Key, active = true,
            definition = new
            {
                trigger = new { on = "update" },
                effects = new[] { new { code = "any", kind = "create", targetModuleKey = log, set = new[] { new { to = logTitleId, @const = "u" } } } },
            },
        });
        ev.StatusCode.Should().Be(HttpStatusCode.Created, await ev.Content.ReadAsStringAsync());
        await _rig.LockAsync(d, "2020-10-31");
        var lineId = (await _rig.GetAsync(id)).GetProperty("details").GetProperty(d.Line)[0].GetProperty("id").GetInt64();
        Tamper(id, x2.Key, "999");
        Tamper(lineId, twice.Key, "1998");
        return new Fixed(d, id, lineId, qty.Key, memo.Key, amount.Key, x2.Key, twice.Key, log);
    }

    private (string Header, string Line, string LineVersion, int Logs) Snapshot(Fixed f) => Query(db =>
    {
        var rows = db.Set<DynamicModules.Domain.Entities.Dynamic.Record>();
        var logModule = db.Set<DynamicModules.Domain.Entities.Dynamic.Module>().Single(m => m.Key == f.Log).Id;
        var line = rows.Single(x => x.Id == f.LineId);
        return (rows.Single(x => x.Id == f.Id).ValuesJson, line.ValuesJson, line.RowVersion, rows.Count(x => x.ModuleId == logModule && !x.DeleteFlag));
    });

    /// <summary>
    /// fl1 第三次複審 R4：期間鎖入口與純補註記用同一套差異判斷——等值請求（10.000 對 10、空字串對沒有值、整份原值重送）不算補註記，
    /// 整筆 409，表頭、明細、公式、事件都不動。
    /// </summary>
    [Fact]
    public async Task R4_EqualValueResends_AreNotAnnotationEdits_AndChangeNothing()
    {
        var f = await FixedAsync();
        var before = Snapshot(f);
        var whole = (await _rig.GetAsync(f.Id)).GetProperty("values").EnumerateObject()
            .ToDictionary(p => p.Name, p => (object?)p.Value.Clone());

        foreach (var values in new Dictionary<string, object?>[]
                 {
                     new() { [f.Qty] = 10.000m },
                     new() { [f.Memo] = "" },
                     whole,
                 })
        {
            var res = await _rig.SetAsync(f.Id, values);
            (await PeriodLockRig.ConflictMessageAsync(res)).Should().Contain("所屬期間已鎖定");
            var after = Snapshot(f);
            after.Should().Be(before, "等值請求不產生任何資料變更");
        }
    }

    /// <summary>
    /// fl1 第三次複審 R2、R4：期間鎖定的單只補註記（另帶等值的一般欄位 10.000），表頭公式、明細公式（{$parent}）都保留保存值，
    /// 明細列版本不變，也不觸發沒指定監看的更新事件。
    /// </summary>
    [Fact]
    public async Task R2_R4_AnnotationWithEqualGeneralField_KeepsHeaderAndDetailSnapshots()
    {
        var f = await FixedAsync();
        var before = Snapshot(f);

        var res = await _rig.SetAsync(f.Id, new() { [f.Amount] = 10.000m, [f.Qty] = 11 });

        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        var after = Snapshot(f);
        var header = JsonDocument.Parse(after.Header).RootElement;
        header.GetProperty(f.Qty).GetDecimal().Should().Be(11);
        header.GetProperty(f.X2).GetDecimal().Should().Be(999, "表頭公式不重算");
        after.Line.Should().Be(before.Line, "明細公式不因表頭重算而改寫");
        after.LineVersion.Should().Be(before.LineVersion);
        after.Logs.Should().Be(before.Logs, "只補註記不觸發更新事件");
    }
}

using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Dynamic.PeriodLocks;

/// <summary>
/// fl1 審查 N2：期間鎖定後，補註記的豁免只看整份請求——同一個請求夾帶明細的履約人工輸入（手記）就不豁免，
/// 表頭註記、履約值、基準量全部不變。只有期間鎖、期間鎖加事實鎖（已記帳）兩種都驗。夾具沿用 <see cref="TraceTotalRig"/>（got 可手記）。
/// </summary>
[Trait("Category", "Postgres")]
public sealed class PeriodLockTraceAnnotationTests(TestApp app) : IClassFixture<TestApp>
{
    private readonly TraceTotalRig _rig = new(app);
    private HttpClient Admin => _rig.Admin;

    private static Dictionary<string, string> Zh(string s) => new() { ["zh-TW"] = s };

    private sealed record Setup(TraceTotalRig.Rig R, TraceTotalRig.Head T, string Filed, string Date, string Code);

    private async Task<Setup> SetupAsync(bool booked)
    {
        var r = await _rig.SetupAsync();
        var date = await AddField(Admin, r.Tgt, "date");
        var filed = await AddField(Admin, r.Tgt, "boolean", new { editableAfterBooking = true });
        if (booked)
        {
            var log = await CreateModule(Admin);
            await Activate(Admin, log);
            var logTitleId = (await JsonOf(await Admin.GetAsync($"{Base}/modules/{log}"))).GetProperty("titleFieldId").GetInt64();
            var ev = await Admin.PostAsJsonAsync($"{Base}/events", new
            {
                key = "n2-" + Guid.NewGuid().ToString("N")[..6], name = Zh("建立即記帳"), sourceModuleKey = r.Tgt, active = true,
                definition = new
                {
                    trigger = new { on = "create" },
                    effects = new[] { new { code = "post", kind = "create", targetModuleKey = log, set = new[] { new { to = logTitleId, @const = "x" } } } },
                },
            });
            ev.StatusCode.Should().Be(HttpStatusCode.Created, await ev.Content.ReadAsStringAsync());
        }
        var t = await _rig.TargetAsync(r, 10);
        (await _rig.SetAsync(t.Id, new() { [date.Key] = "2020-10-15" })).StatusCode.Should().Be(booked ? HttpStatusCode.Conflict : HttpStatusCode.OK);
        if (booked)
            _rig.Db(db =>
            {
                // 已記帳的單改不了日期：直接寫保存值，模擬建立當時就落在鎖定期間
                var row = db.Set<DynamicModules.Domain.Entities.Dynamic.Record>().Single(x => x.Id == t.Id);
                row.ValuesJson = row.ValuesJson.TrimEnd('}') + $",\"{date.Key}\":\"2020-10-15\"}}";
            });
        (await _rig.GetAsync(t.Id)).GetProperty("frozenByEffects").GetBoolean().Should().Be(booked);
        var code = "n2-" + Guid.NewGuid().ToString("N")[..8];
        var group = await Admin.PostAsJsonAsync($"{Base}/period-locks", new
        {
            code, name = Zh("履約月結"), members = new[] { new { module = r.Tgt, dateField = date.Key, openStates = new[] { r.Open } } },
            lockGroups = Array.Empty<long>(), unlockGroups = Array.Empty<long>(), allowOpenRecords = true,
        });
        group.StatusCode.Should().Be(HttpStatusCode.Created, await group.Content.ReadAsStringAsync());
        var rowVersion = (await GetOkAsync(app, Admin, $"{Base}/period-locks")).GetProperty("groups").EnumerateArray()
            .Single(g => g.GetProperty("code").GetString() == code).GetProperty("rowVersion").GetString();
        (await Admin.PutAsJsonAsync($"{Base}/period-locks/{code}/through", new { through = "2020-10-31", reason = (string?)null, rowVersion }))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        return new Setup(r, t, filed.Key, date.Key, code);
    }

    /// <summary>表頭補註記＋明細手記同一個請求。</summary>
    private async Task<HttpResponseMessage> MixedAsync(Setup s)
    {
        var record = await _rig.GetAsync(s.T.Id);
        var line = record.GetProperty("details").GetProperty(s.R.TgtLine).EnumerateArray().Single();
        return await Admin.PutAsJsonAsync($"{Base}/records/{s.T.Id}", new
        {
            values = new Dictionary<string, object?> { [s.Filed] = true },
            rowVersion = TraceTotalRig.Rv(record),
            details = new Dictionary<string, object[]>
            {
                [s.R.TgtLine] = [new { id = s.T.Lines[0], rowVersion = TraceTotalRig.Rv(line), values = new Dictionary<string, object?> { [s.R.Got] = 6 } }]
            },
        });
    }

    private async Task AssertUnchangedAsync(Setup s)
    {
        (await _rig.GetAsync(s.T.Id)).GetProperty("values").TryGetProperty(s.Filed, out _).Should().BeFalse("表頭註記不寫");
        (await _rig.SavedAsync(s.R, s.T.Id, s.T.Lines[0], s.R.Got) ?? 0).Should().Be(0, "履約值不變");
        _rig.Baseline(s.T.Lines[0], s.R.GotId).Should().BeNull("基準量不寫");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task N2_AnnotationWithManualTraceInput_RejectedUnderPeriodLock(bool booked)
    {
        var s = await SetupAsync(booked);

        var res = await MixedAsync(s);

        (await PeriodLockRig.ConflictMessageAsync(res)).Should().Contain("所屬期間已鎖定");
        await AssertUnchangedAsync(s);

        // 只補註記照樣可以（Q1：月結後照樣能補）
        (await _rig.SetAsync(s.T.Id, new() { [s.Filed] = true })).StatusCode.Should().Be(HttpStatusCode.OK);
        (await _rig.GetAsync(s.T.Id)).GetProperty("values").GetProperty(s.Filed).GetBoolean().Should().BeTrue();
    }

    /// <summary>單獨送明細手記（沒有註記）本來就擋；確認後盾也擋（入口豁免只給純註記請求）。</summary>
    [Fact]
    public async Task N2_ManualTraceInputAlone_StillRejectedUnderPeriodLock()
    {
        var s = await SetupAsync(booked: false);

        var res = await _rig.SetLinesAsync(s.T.Id, s.R.TgtLine, (s.T.Lines[0], new Dictionary<string, object?> { [s.R.Got] = 6 }));

        (await PeriodLockRig.ConflictMessageAsync(res)).Should().Contain("所屬期間已鎖定");
        await AssertUnchangedAsync(s);
    }
}

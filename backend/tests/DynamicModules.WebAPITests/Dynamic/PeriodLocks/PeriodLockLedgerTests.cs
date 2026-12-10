using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Dynamic.PeriodLocks;

/// <summary>
/// 沖銷鎖定期間的紀錄（s3b 設計 §4.9、U-07；驗收 T-PL8 第 1、2 步）：原紀錄的依據日期在鎖定期間時，沖銷紀錄改填今天（營運時區）；
/// 手動把日期改回鎖定期間照擋。第 3 步（報工沖銷的庫存異動）用到生產與庫存積木包的鎖定組，見 PeriodLockInventoryTests。
/// </summary>
[Trait("Category", "Postgres")]
public sealed class PeriodLockLedgerTests : IDisposable
{
    private readonly TestApp _app = new();
    private readonly HttpClient _admin;

    public PeriodLockLedgerTests()
    {
        _app.Clock.Fixed = new DateTime(2020, 12, 5, 10, 0, 0);
        _admin = _app.AsUser();
    }

    public void Dispose() => _app.Dispose();

    private sealed record Ledger(string Module, string Title, string Date, string Qty, string Code);

    private async Task<Ledger> SetupAsync()
    {
        var module = await CreateModule(_admin);
        var rev = await AddField(_admin, module, "reference", new { refTarget = new { kind = "module", key = module }, readOnly = true });
        var date = await AddField(_admin, module, "date");
        var qty = await AddField(_admin, module, "decimal");
        await Activate(_admin, module);
        _app.GrantBusinessGroups(module);
        (await _admin.PutAsJsonAsync($"{Base}/modules/{module}/ledger",
            new { reversalFieldId = rev.Id, negate = new[] { qty.Id }, swap = Array.Empty<long[]>(), confirmFreeze = false }))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        var code = "l-" + Guid.NewGuid().ToString("N")[..8];
        (await _admin.PostAsJsonAsync($"{Base}/period-locks", new
        {
            code, name = new Dictionary<string, string> { ["zh-TW"] = "帳務月結" }, members = new[] { new { module, dateField = date.Key, openStates = Array.Empty<long>() } },
            lockGroups = Array.Empty<long>(), unlockGroups = Array.Empty<long>(), allowOpenRecords = true,
        })).StatusCode.Should().Be(HttpStatusCode.Created);
        return new Ledger(module, await TitleKey(_admin, module), date.Key, qty.Key, code);
    }

    private async Task<long> EntryAsync(Ledger l, string date)
    {
        var res = await _admin.PostAsJsonAsync($"{Base}/modules/{l.Module}/records",
            new { values = new Dictionary<string, object> { [l.Title] = "帳", [l.Date] = date, [l.Qty] = 5 } });
        res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
        return (await JsonOf(res)).GetProperty("id").GetInt64();
    }

    private async Task ThroughAsync(Ledger l, string? through, string? reason = null)
    {
        var list = await JsonOf(await _admin.GetAsync($"{Base}/period-locks"));
        var rowVersion = list.GetProperty("groups").EnumerateArray().Single(g => g.GetProperty("code").GetString() == l.Code).GetProperty("rowVersion").GetString();
        var res = await _admin.PutAsJsonAsync($"{Base}/period-locks/{l.Code}/through", new { through, reason, rowVersion });
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
    }

    private Task<HttpResponseMessage> ReverseAsync(long id, Dictionary<string, object?> values) =>
        _admin.PostAsJsonAsync($"{Base}/records/{id}/reverse", new { values });

    [Fact]
    public async Task TPL8_1_ReverseLockedEntry_MirrorDateBecomesToday()
    {
        var l = await SetupAsync();
        var entry = await EntryAsync(l, "2020-10-15");
        await ThroughAsync(l, "2020-10-31");

        var res = await ReverseAsync(entry, []);
        res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
        var mirror = await JsonOf(res);
        mirror.GetProperty("values").GetProperty(l.Date).GetString().Should().Be("2020-12-05", "原日期在鎖定期間，改填營運時區的今天");
    }

    /// <summary>沖銷對話框顯示伺服器實際會採用的日期（s3b1 審查建議）：記錄的 ledger 資訊帶 reverseDates，開放期間的不帶。</summary>
    [Fact]
    public async Task RecordLedger_ReverseDates_ShowTodayOnlyForLockedEntries()
    {
        var l = await SetupAsync();
        var locked = await EntryAsync(l, "2020-10-15");
        var open = await EntryAsync(l, "2020-11-15");
        await ThroughAsync(l, "2020-10-31");
        // 同一個依據欄位也在另一個已鎖定的鎖定組：只列一次
        var other = l with { Code = "l-" + Guid.NewGuid().ToString("N")[..8] };
        (await _admin.PostAsJsonAsync($"{Base}/period-locks", new
        {
            code = other.Code, name = new Dictionary<string, string> { ["zh-TW"] = "另一組" },
            members = new[] { new { module = l.Module, dateField = l.Date, openStates = Array.Empty<long>() } },
            lockGroups = Array.Empty<long>(), unlockGroups = Array.Empty<long>(), allowOpenRecords = true,
        })).StatusCode.Should().Be(HttpStatusCode.Created);
        await ThroughAsync(other, "2020-10-31");

        var info = await JsonOf(await _admin.GetAsync($"{Base}/records/{locked}/ledger"));
        var date = info.GetProperty("reverseDates").EnumerateArray().Should().ContainSingle().Subject;
        date.GetProperty("field").GetString().Should().Be(l.Date);
        date.GetProperty("value").GetString().Should().Be("2020-12-05");
        var openInfo = await JsonOf(await _admin.GetAsync($"{Base}/records/{open}/ledger"));
        (openInfo.TryGetProperty("reverseDates", out var none) && none.ValueKind != System.Text.Json.JsonValueKind.Null).Should().BeFalse();
    }

    [Fact]
    public async Task TPL8_2_ReverseWithDateOverriddenIntoLockedPeriod_Is400()
    {
        var l = await SetupAsync();
        await ThroughAsync(l, "2020-10-31");
        await ThroughAsync(l, "2020-09-30", "補登 10/16 的紀錄");
        var entry = await EntryAsync(l, "2020-10-16");
        await ThroughAsync(l, "2020-10-31");

        var res = await ReverseAsync(entry, new() { [l.Date] = "2020-10-31" });
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest, await res.Content.ReadAsStringAsync());
        (await res.Content.ReadAsStringAsync()).Should().Contain("帳務月結");
    }

    [Fact]
    public async Task ReverseOpenPeriodEntry_KeepsOriginalDate()
    {
        var l = await SetupAsync();
        var entry = await EntryAsync(l, "2020-11-15");
        await ThroughAsync(l, "2020-10-31");

        var mirror = await JsonOf(await ReverseAsync(entry, []));
        mirror.GetProperty("values").GetProperty(l.Date).GetString().Should().Be("2020-11-15", "原日期不在鎖定期間就照舊鏡像");
    }
}

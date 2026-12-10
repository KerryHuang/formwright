using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Dynamic.PeriodLocks;

/// <summary>
/// 期間鎖定的測試套件（s3b 設計「驗收」前言，與業務無關）：表頭「單據」有日期 docDate、狀態 草稿／過帳／取消、備註、附件；
/// 明細「單據明細」有數量；鎖定組 <see cref="Code"/> 含單據，未完成狀態是草稿。日期一律用 2020 年，鎖定日不會晚於今天。
/// </summary>
public sealed class PeriodLockRig(TestApp app)
{
    public HttpClient Admin { get; } = app.AsUser("admin");
    public TestApp App => app;

    public sealed record Doc(
        string Code, string Key, string Line, string Title, string Date, long DateId, string Status, long Draft, long Posted, long Cancel,
        string Note, long NoteId, long AttachId, string LineTitle, string Qty, long QtyId);

    private static Dictionary<string, string> Zh(string s) => new() { ["zh-TW"] = s };

    public async Task<long> OptionAsync(long fieldId, string label) =>
        (await JsonOf(await Admin.PostAsJsonAsync($"{Base}/fields/{fieldId}/options", new { label = Zh(label), color = (string?)null })))
        .GetProperty("id").GetInt64();

    /// <summary>建模組、狀態流程、鎖定組（不鎖）。lockGroups／unlockGroups 是使用者群組 Id。</summary>
    public async Task<Doc> SetupAsync(long[]? lockGroups = null, long[]? unlockGroups = null, bool allowOpen = false)
    {
        var key = await CreateModule(Admin);
        var line = await CreateModule(Admin);
        var date = await AddField(Admin, key, "date");
        var status = await AddField(Admin, key, "enum");
        var draft = await OptionAsync(status.Id, "草稿");
        var posted = await OptionAsync(status.Id, "過帳");
        var cancel = await OptionAsync(status.Id, "取消");
        var note = await AddField(Admin, key, "text");
        var attach = await AddField(Admin, key, "attachment");
        await AddField(Admin, line, "reference", new { refTarget = new { kind = "module", key }, relation = "detail" });
        var qty = await AddField(Admin, line, "decimal", new { scale = 0 });
        foreach (var m in new[] { key, line }) await Activate(Admin, m);
        foreach (var m in new[] { key, line }) app.GrantBusinessGroups(m);
        var wf = await Admin.PutAsJsonAsync($"{Base}/modules/{key}/workflow", new
        {
            statusFieldId = status.Id, initialOptionId = draft,
            states = new object[] { new { optionId = draft }, new { optionId = posted }, new { optionId = cancel, readOnly = true, cancelled = true } },
            transitions = new object[]
            {
                new { from = draft, to = posted, groupIds = Array.Empty<long>() }, new { from = posted, to = cancel, groupIds = Array.Empty<long>() },
                new { from = draft, to = cancel, groupIds = Array.Empty<long>() }
            }
        });
        wf.StatusCode.Should().Be(HttpStatusCode.OK, await wf.Content.ReadAsStringAsync());
        var code = "t-" + Guid.NewGuid().ToString("N")[..8];
        var res = await Admin.PostAsJsonAsync($"{Base}/period-locks", new
        {
            code, name = Zh("測試月結"), members = new[] { new { module = key, dateField = date.Key, openStates = new[] { draft } } },
            lockGroups = lockGroups ?? [], unlockGroups = unlockGroups ?? [], allowOpenRecords = allowOpen,
        });
        res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
        return new Doc(code, key, line, await TitleKey(Admin, key), date.Key, date.Id, status.Key, draft, posted, cancel, note.Key, note.Id, attach.Id,
            await TitleKey(Admin, line), qty.Key, qty.Id);
    }

    public Task<HttpResponseMessage> CreateAsync(Doc d, string? date, long? state = null, params decimal[] lines) =>
        CreateAsAsync(Admin, d, date, state, lines);

    public static Task<HttpResponseMessage> CreateAsAsync(HttpClient client, Doc d, string? date, long? state = null, params decimal[] lines) =>
        client.PostAsJsonAsync($"{Base}/modules/{d.Key}/records", new
        {
            values = new Dictionary<string, object?> { [d.Title] = "D", [d.Date] = date, [d.Status] = $"opt_{state ?? d.Draft}" },
            details = new Dictionary<string, object[]>
            {
                [d.Line] = lines.Select(q => (object)new { values = new Dictionary<string, object> { [d.LineTitle] = "L", [d.Qty] = q } }).ToArray()
            }
        });

    /// <summary>建一筆單據（草稿建立，需要時再轉移到 <paramref name="state"/>），回 Id。</summary>
    public async Task<long> DocAsync(Doc d, string? date, long? state = null, params decimal[] lines)
    {
        var res = await CreateAsync(d, date, null, lines);
        res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
        var id = (await JsonOf(res)).GetProperty("id").GetInt64();
        if (state is { } s && s != d.Draft)
            (await SetAsync(id, new() { [d.Status] = $"opt_{s}" })).StatusCode.Should().Be(HttpStatusCode.OK);
        return id;
    }

    public async Task<JsonElement> GetAsync(long id) => await GetOkAsync(app, Admin, $"{Base}/records/{id}");

    public static string Rv(JsonElement r) => r.GetProperty("rowVersion").GetString()!;

    public async Task<HttpResponseMessage> SetAsync(long id, Dictionary<string, object?> values, HttpClient? client = null) =>
        await (client ?? Admin).PutAsJsonAsync($"{Base}/records/{id}", new { values, rowVersion = Rv(await GetAsync(id)) });

    public async Task<HttpResponseMessage> SetLinesAsync(long headerId, string line, params (long Id, Dictionary<string, object?>? Values)[] changes)
    {
        var record = await GetAsync(headerId);
        var existing = record.GetProperty("details").GetProperty(line).EnumerateArray().ToDictionary(x => x.GetProperty("id").GetInt64());
        var rows = changes.Select(ch => ch.Id == 0
            ? (object)new { values = ch.Values }
            : ch.Values is null
                ? new { id = ch.Id, rowVersion = Rv(existing[ch.Id]), _delete = true }
                : new { id = ch.Id, rowVersion = Rv(existing[ch.Id]), values = ch.Values }).ToArray();
        return await Admin.PutAsJsonAsync($"{Base}/records/{headerId}",
            new { values = new { }, rowVersion = Rv(record), details = new Dictionary<string, object[]> { [line] = rows } });
    }

    public async Task<JsonElement> GroupAsync(Doc d, HttpClient? client = null) =>
        (await GetOkAsync(app, client ?? Admin, $"{Base}/period-locks")).GetProperty("groups").EnumerateArray()
        .Single(g => g.GetProperty("code").GetString() == d.Code);

    public async Task<HttpResponseMessage> ThroughAsync(Doc d, string? through, string? reason = null, HttpClient? client = null)
    {
        var rowVersion = (await GroupAsync(d)).GetProperty("rowVersion").GetString();
        return await (client ?? Admin).PutAsJsonAsync($"{Base}/period-locks/{d.Code}/through", new { through, reason, rowVersion });
    }

    public async Task LockAsync(Doc d, string through)
    {
        var res = await ThroughAsync(d, through);
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
    }

    public async Task UnlockAsync(Doc d, string? through)
    {
        var res = await ThroughAsync(d, through, "測試解鎖");
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
    }

    public static async Task<string> ConflictMessageAsync(HttpResponseMessage res)
    {
        var body = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(HttpStatusCode.Conflict, body);
        return JsonSerializer.Deserialize<JsonElement>(body).GetProperty("message").GetString()!;
    }

    public static async Task<string> ErrorAsync(HttpResponseMessage res, string key)
    {
        var body = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
        return JsonSerializer.Deserialize<JsonElement>(body).GetProperty("errors").GetProperty(key)[0].GetString()!;
    }
}

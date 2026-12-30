using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DynamicModules.Domain.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.TestSupport;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using Record = DynamicModules.Domain.Entities.Dynamic.Record;

namespace DynamicModules.WebAPITests.Dynamic.Restore;

/// <summary>已刪除記錄測試共用的操作（階段 5 設計 §8；與業務無關的自建模組）。</summary>
public sealed class RestoreRig(TestApp app)
{
    public HttpClient Admin { get; } = app.AsUser("admin");
    public TestApp App => app;

    public static Dictionary<string, string> Zh(string s) => new() { ["zh-TW"] = s };

    /// <summary>自建模組：Key、標題欄位鍵、依名稱取得其他欄位鍵。</summary>
    public sealed record Mod(string Key, string Title);

    public async Task<Mod> ModuleAsync()
    {
        var key = await CreateModule(Admin);
        return new Mod(key, await TitleKey(Admin, key));
    }

    public async Task OpenAsync(params Mod[] modules)
    {
        foreach (var m in modules) await Activate(Admin, m.Key);
        foreach (var m in modules) app.GrantBusinessGroups(m.Key);
    }

    /// <summary>參照欄位；<paramref name="onDelete"/> 是 restrict、setNull、cascade，null 用預設。</summary>
    public async Task<(long Id, string Key)> RefAsync(Mod holder, Mod target, string? onDelete = null, bool detail = false)
    {
        var refTarget = new { kind = "module", key = target.Key };
        var f = await AddField(Admin, holder.Key, "reference", detail ? new { refTarget, relation = "detail" } : new { refTarget, onDelete = onDelete ?? "restrict" });
        return (f.Id, f.Key);
    }

    public async Task<long> AddAsync(Mod m, string title, params (string Key, object? Value)[] values)
    {
        var body = new Dictionary<string, object?> { [m.Title] = title };
        foreach (var (key, value) in values) body[key] = value;
        var res = await Admin.PostAsJsonAsync($"{Base}/modules/{m.Key}/records", new { values = body });
        res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
        return (await JsonOf(res)).GetProperty("id").GetInt64();
    }

    public async Task<JsonElement> GetAsync(long id) => await GetOkAsync(app, Admin, $"{Base}/records/{id}");

    public static JsonElement? Value(JsonElement record, string key) =>
        record.GetProperty("values").TryGetProperty(key, out var v) && v.ValueKind != JsonValueKind.Null ? v : null;

    public async Task SetAsync(long id, params (string Key, object? Value)[] values)
    {
        var res = await TrySetAsync(id, values);
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
    }

    public async Task<HttpResponseMessage> TrySetAsync(long id, params (string Key, object? Value)[] values) =>
        await Admin.PutAsJsonAsync($"{Base}/records/{id}",
            new { values = values.ToDictionary(v => v.Key, v => v.Value), rowVersion = (await GetAsync(id)).GetProperty("rowVersion").GetString() });

    public async Task DeleteAsync(long id, HttpClient? client = null)
    {
        var rv = Uri.EscapeDataString((await GetAsync(id)).GetProperty("rowVersion").GetString()!);
        var res = await (client ?? Admin).DeleteAsync($"{Base}/records/{id}?rowVersion={rv}");
        res.IsSuccessStatusCode.Should().BeTrue(await res.Content.ReadAsStringAsync());
    }

    public static string Bin(string moduleKey) => $"{Base}/modules/{moduleKey}/deleted-batches";

    public Task<JsonElement> BinAsync(string moduleKey, HttpClient? client = null) => GetOkAsync(app, client ?? Admin, Bin(moduleKey));

    /// <summary>根記錄最近一次的刪除批次（直接讀庫，回收區列不出來的也拿得到）。</summary>
    public RecordDeleteBatch Batch(long rootId) =>
        Query(db => db.Set<RecordDeleteBatch>().AsNoTracking().Where(b => b.RootRecordId == rootId).OrderByDescending(b => b.Id).First());

    public Task<HttpResponseMessage> RestoreAsync(RecordDeleteBatch batch, HttpClient? client = null, string? rowVersion = null) =>
        (client ?? Admin).PostAsJsonAsync($"{Base}/deleted-batches/{batch.Id}/restore", new { rowVersion = rowVersion ?? batch.RowVersion });

    public Task<HttpResponseMessage> RestoreAsync(long rootId, HttpClient? client = null) => RestoreAsync(Batch(rootId), client);

    public async Task<JsonElement> RestoreOkAsync(long rootId, HttpClient? client = null)
    {
        var res = await RestoreAsync(rootId, client);
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        return await JsonOf(res);
    }

    /// <summary>被擋：狀態碼、代碼（null 不驗）都對，而且整批不變、沒有「還原」歷程。</summary>
    public async Task<string> RejectedAsync(long rootId, HttpStatusCode status, string? code = null, HttpClient? client = null)
    {
        var batch = Batch(rootId);
        var before = Members(batch.Id);
        var res = await RestoreAsync(batch, client);
        var body = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(status, body);
        var json = JsonSerializer.Deserialize<JsonElement>(body);
        if (code is not null) json.GetProperty("code").GetString().Should().Be(code, body);
        Members(batch.Id).Should().Equal(before, "被擋的還原整批不變");
        Query(db => db.Set<RecordHistory>().Any(h => h.RecordId == rootId && h.Operation == RecordHistoryOperation.Restore)).Should().BeFalse();
        Batch(rootId).RestoredUtc.Should().BeNull();
        return json.TryGetProperty("message", out var m) ? m.GetString()! : body;
    }

    /// <summary>批次目前的成員：Id 與版本。</summary>
    public List<(long Id, string RowVersion)> Members(long batchId) => Query(db => db.Set<Record>().AsNoTracking()
        .Where(r => r.DeleteBatchId == batchId && r.DeleteFlag).OrderBy(r => r.Id).ToList()).Select(r => (r.Id, r.RowVersion)).ToList();

    public T Query<T>(Func<DynamicDbContext, T> read)
    {
        using var scope = app.Services.CreateScope();
        return read(scope.ServiceProvider.GetRequiredService<DynamicDbContext>());
    }

    public void Change(Action<DynamicDbContext> change)
    {
        using var scope = app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
        change(db);
        db.SaveForTests();
    }

    public async Task<long> GroupAsync(string key) =>
        (await JsonOf(await Admin.GetAsync($"{Base}/groups"))).EnumerateArray()
        .Single(g => g.GetProperty("key").GetString() == key).GetProperty("id").GetInt64();

    public static object Priv(bool read = true, bool edit = true, bool delete = false) =>
        new { read, add = true, edit, delete, printExport = false, pricing = false, approve = false };

    /// <summary>整份覆寫模組的群組權限；scope 是 own、group、all。</summary>
    public async Task PermissionsAsync(string moduleKey, (string Group, object Privileges, string Scope)[] groups, params object[] fields)
    {
        var rows = new List<object>();
        foreach (var (group, privileges, scope) in groups) rows.Add(new { groupId = await GroupAsync(group), privileges, scope });
        var res = await Admin.PutAsJsonAsync($"{Base}/modules/{moduleKey}/permissions",
            new { groups = rows, users = Array.Empty<object>(), fields, options = Array.Empty<object>() });
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
    }

    public async Task<long> OptionAsync(long fieldId, string label) =>
        (await JsonOf(await Admin.PostAsJsonAsync($"{Base}/fields/{fieldId}/options", new { label = Zh(label), color = (string?)null })))
        .GetProperty("id").GetInt64();

    public async Task PostOkAsync(string url, object body)
    {
        var res = await Admin.PostAsJsonAsync(url, body);
        res.IsSuccessStatusCode.Should().BeTrue(await res.Content.ReadAsStringAsync());
    }

    public async Task PutOkAsync(string url, object body)
    {
        var res = await Admin.PutAsJsonAsync(url, body);
        res.IsSuccessStatusCode.Should().BeTrue(await res.Content.ReadAsStringAsync());
    }

    /// <summary>跨記錄唯一檢查：依 <paramref name="fieldId"/> 分組，每組最多一筆。</summary>
    public Task UniqueAsync(Mod m, long fieldId, string message) => PostOkAsync($"{Base}/checks", new
    {
        key = "chk-" + Guid.NewGuid().ToString("N")[..8], name = Zh("不可重複"), moduleKey = m.Key, active = true,
        definition = new
        {
            groupBy = new[] { fieldId }, function = "count", fieldId = (long?)null, where = (object?)null,
            assert = new { op = "lte", limit = new { @const = 1, field = (long?)null, via = (long?)null } }, message = Zh(message)
        }
    });

    /// <summary>來源記錄（<paramref name="on"/> 是 create、update 或 transition）觸發時在 <paramref name="log"/> 建一筆。</summary>
    public Task LogEventAsync(Mod source, Mod log, string on, long? toState = null, string? key = null) => PostOkAsync($"{Base}/events", new
    {
        key = key ?? "evt-" + Guid.NewGuid().ToString("N")[..8], name = Zh("記一筆"), sourceModuleKey = source.Key, active = true,
        definition = new
        {
            trigger = new { on, fromStates = (long[]?)null, toState, watch = (long[]?)null }, when = (object?)null,
            effects = new[]
            {
                new
                {
                    code = "log", kind = "create", targetModuleKey = log.Key,
                    set = new[] { new { to = long.Parse(log.Title[2..]), @const = "記錄", allowHiddenSource = false } }
                }
            }
        }
    });

    /// <summary>單據（草稿 → 完成 → 作廢，完成可退回草稿）；完成時自動建一張帶一列明細的發票，作廢時沖銷它。</summary>
    public sealed record Posting(Mod Doc, string Status, long Draft, long Done, long Void, Mod Invoice, Mod InvoiceLine, string CancelEvent);

    public async Task<Posting> PostingAsync()
    {
        var (doc, invoice, line) = (await ModuleAsync(), await ModuleAsync(), await ModuleAsync());
        var status = await AddField(Admin, doc.Key, "enum");
        var (draft, done, @void) = (await OptionAsync(status.Id, "草稿"), await OptionAsync(status.Id, "完成"), await OptionAsync(status.Id, "作廢"));
        await RefAsync(line, invoice, detail: true);
        await OpenAsync(line, invoice, doc);
        object T(long from, long to) => new { from, to, groupIds = Array.Empty<long>() };
        await PutOkAsync($"{Base}/modules/{doc.Key}/workflow", new
        {
            statusFieldId = status.Id, initialOptionId = draft, states = new object[] { new { optionId = draft }, new { optionId = done }, new { optionId = @void } },
            transitions = new[] { T(draft, done), T(done, draft), T(done, @void) }
        });
        object Const(Mod m, string text) => new { to = long.Parse(m.Title[2..]), @const = text, allowHiddenSource = false };
        var post = "post-" + Guid.NewGuid().ToString("N")[..8];
        object On(long to) => new { on = "transition", fromStates = (long[]?)null, toState = to, watch = (long[]?)null };
        await PostOkAsync($"{Base}/events", new
        {
            key = post, name = Zh("開發票"), sourceModuleKey = doc.Key, active = true,
            definition = new
            {
                trigger = On(done), when = (object?)null,
                effects = new[]
                {
                    new
                    {
                        code = "post", kind = "create", targetModuleKey = invoice.Key, set = new[] { Const(invoice, "發票") },
                        lines = new[] { new { moduleKey = line.Key, each = (string?)null, set = new[] { Const(line, "一列") } } }
                    }
                }
            }
        });
        await PostOkAsync($"{Base}/events", new
        {
            key = post + "-undo", name = Zh("作廢發票"), sourceModuleKey = doc.Key, active = true,
            definition = new
            {
                trigger = On(@void), when = (object?)null,
                effects = new[] { new { code = "undo", kind = "reverse", targetModuleKey = invoice.Key, ofEvent = post, ofEffect = "post" } }
            }
        });
        return new Posting(doc, status.Key, draft, done, @void, invoice, line, post + "-undo");
    }

    /// <summary>模組目前唯一一筆未刪除的記錄。</summary>
    public long Single(Mod m) => Query(db => db.Set<Record>().Single(r => !r.DeleteFlag && r.ModuleId == db.Set<Module>().Single(x => x.Key == m.Key).Id).Id);

    public async Task<int> CountAsync(Mod m) =>
        (await GetOkAsync(app, Admin, $"{Base}/modules/{m.Key}/records/paged?currentPage=1&pagesSize=1")).GetProperty("totalCount").GetInt32();

    public List<AuditLogEntry> Audits(string action, long recordId) =>
        Query(db => db.Set<AuditLogEntry>().AsNoTracking().Where(a => a.Action == action && a.TargetId == recordId.ToString()).ToList());
}

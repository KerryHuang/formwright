using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DynamicModules.Domain.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.ValueObjects;
using DynamicModules.TestSupport;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// 履約欄位核心的夾具（s2e 設計 §4.4；與業務無關的模組）：被追溯單 tgt（狀態 開立／結案〔唯讀〕）＋明細 tgtLine（列次、qty、
/// done〔manual none、min = got〕、got〔manual baseline、max = qty〕）；來源單 ship（狀態 草稿／過帳／作廢〔取消類〕）＋明細 shipLine
/// （trace 可手選追溯 → tgtLine、qty）；作業 job（trace → tgtLine、amount，沒有狀態機）。
/// 設計器不能宣告履約欄位與來源，直接改庫（等同積木包宣告與整合安裝的結果）：來源 S1 = shipLine.qty 經 trace 計入 got（只算過帳，狀態看表頭）；
/// S2 = job.amount 經 trace 計入 done（未取消都算）。來源列沒有所屬整合（AppId 0），所以沒有 Active 來源，got 可手記。
/// </summary>
public sealed class TraceTotalRig(TestApp app)
{
    public HttpClient Admin { get; } = app.AsUser("admin");
    public TestApp App => app;

    public sealed record Rig(
        string Tgt, string TgtLine, long TgtLineModuleId, string TgtStatus, long Open, long Closed,
        long QtyId, string Qty, long DoneId, string Done, long GotId, string Got,
        string Ship, string ShipLine, string ShipStatus, long Draft, long Posted, long Void, string ShipTrace, string ShipQty, long ShipQtyId,
        string Job, string JobTrace, string JobAmount, long JobAmountId, long S1, long S2, string TgtTitle, string ShipTitle, string JobTitle, string TgtLineTitle, string ShipLineTitle);

    private static Dictionary<string, string> Zh(string s) => new() { ["zh-TW"] = s };

    private async Task<long> OptionAsync(long fieldId, string label) =>
        (await JsonOf(await Admin.PostAsJsonAsync($"{Base}/fields/{fieldId}/options", new { label = Zh(label), color = (string?)null })))
        .GetProperty("id").GetInt64();

    public void Db(Action<DynamicDbContext> change)
    {
        using var scope = app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
        change(db);
        db.SaveForTests();
    }

    public T Query<T>(Func<DynamicDbContext, T> read)
    {
        using var scope = app.Services.CreateScope();
        return read(scope.ServiceProvider.GetRequiredService<DynamicDbContext>());
    }

    public async Task<Rig> SetupAsync()
    {
        var tgt = await CreateModule(Admin);
        var tgtLine = await CreateModule(Admin);
        var ship = await CreateModule(Admin);
        var shipLine = await CreateModule(Admin);
        var job = await CreateModule(Admin);

        var tStatus = await AddField(Admin, tgt, "enum");
        var open = await OptionAsync(tStatus.Id, "開立");
        var closed = await OptionAsync(tStatus.Id, "結案");
        await AddField(Admin, tgtLine, "reference", new { refTarget = new { kind = "module", key = tgt }, relation = "detail" });
        await AddField(Admin, tgtLine, "autonumber", new { format = "{0}", scope = "parent" });
        var qty = await AddField(Admin, tgtLine, "decimal", new { scale = 3 });
        var done = await AddField(Admin, tgtLine, "decimal", new { scale = 3, readOnly = true });
        var got = await AddField(Admin, tgtLine, "decimal", new { scale = 3, readOnly = true });

        var sStatus = await AddField(Admin, ship, "enum");
        var draft = await OptionAsync(sStatus.Id, "草稿");
        var posted = await OptionAsync(sStatus.Id, "過帳");
        var @void = await OptionAsync(sStatus.Id, "作廢");
        await AddField(Admin, shipLine, "reference", new { refTarget = new { kind = "module", key = ship }, relation = "detail" });
        var shipTrace = await AddField(Admin, shipLine, "reference", new { refTarget = new { kind = "module", key = tgt }, readOnly = true });
        var shipQty = await AddField(Admin, shipLine, "decimal", new { scale = 3 });

        var jobTrace = await AddField(Admin, job, "reference", new { refTarget = new { kind = "module", key = tgt }, readOnly = true });
        var jobAmount = await AddField(Admin, job, "decimal", new { scale = 3 });

        foreach (var m in new[] { tgt, tgtLine, ship, shipLine, job }) await Activate(Admin, m);
        foreach (var m in new[] { tgt, tgtLine, ship, shipLine, job }) app.GrantBusinessGroups(m);
        await OkAsync(await Admin.PutAsJsonAsync($"{Base}/modules/{tgt}/workflow", new
        {
            statusFieldId = tStatus.Id, initialOptionId = open,
            states = new object[] { new { optionId = open }, new { optionId = closed, readOnly = true } },
            transitions = new object[] { new { from = open, to = closed, groupIds = Array.Empty<long>() }, new { from = closed, to = open, groupIds = Array.Empty<long>() } }
        }));
        await OkAsync(await Admin.PutAsJsonAsync($"{Base}/modules/{ship}/workflow", new
        {
            statusFieldId = sStatus.Id, initialOptionId = draft,
            states = new object[] { new { optionId = draft }, new { optionId = posted }, new { optionId = @void, readOnly = true, cancelled = true } },
            transitions = new object[]
            {
                new { from = draft, to = posted, groupIds = Array.Empty<long>() }, new { from = posted, to = draft, groupIds = Array.Empty<long>() },
                new { from = draft, to = @void, groupIds = Array.Empty<long>() }, new { from = posted, to = @void, groupIds = Array.Empty<long>() }
            }
        }));

        long s1 = 0, s2 = 0;
        Db(db =>
        {
            var ids = db.Set<Module>().Where(m => m.Key == tgtLine || m.Key == ship || m.Key == shipLine || m.Key == job)
                .ToDictionary(m => m.Key, m => m.Id);
            void Pick(long fieldId)
            {
                var f = db.Set<Field>().Single(x => x.Id == fieldId);
                f.Config = f.Config with
                {
                    ReadOnly = false, RefTarget = new ReferenceTarget(ReferenceTarget.ModuleKind, tgtLine), Relation = ReferenceRelation.LineTrace,
                    LinePick = new LinePickConfig(null, null)
                };
            }
            Pick(shipTrace.Id);
            Pick(jobTrace.Id);
            var gotField = db.Set<Field>().Single(x => x.Id == got.Id);
            gotField.Config = gotField.Config with { TraceTotal = new TraceTotalConfig(TraceTotalConfig.Baseline, qty.Id, null, [new("test-src", "x")]) };
            var doneField = db.Set<Field>().Single(x => x.Id == done.Id);
            doneField.Config = doneField.Config with { TraceTotal = new TraceTotalConfig(TraceTotalConfig.None, null, got.Id, [new("test-src", "x")]) };
            var a = new TraceTotalSource
            {
                TargetFieldId = got.Id, TargetModuleId = ids[tgtLine], IntegrationCode = "x", SourceModuleId = ids[shipLine], TraceFieldId = shipTrace.Id,
                SumFieldId = shipQty.Id, StatesMode = TraceTotalSource.Explicit, States = [posted], StateModuleId = ids[ship], CreatedUserId = "test"
            };
            var b = new TraceTotalSource
            {
                TargetFieldId = done.Id, TargetModuleId = ids[tgtLine], IntegrationCode = "x", SourceModuleId = ids[job], TraceFieldId = jobTrace.Id,
                SumFieldId = jobAmount.Id, StatesMode = TraceTotalSource.NonCancelled, StateModuleId = ids[job], CreatedUserId = "test"
            };
            db.Set<TraceTotalSource>().AddRange(a, b);
            db.SaveForTests();
            (s1, s2) = (a.Id, b.Id);
        });
        var tgtLineId = Query(db => db.Set<Module>().Single(m => m.Key == tgtLine).Id);
        return new Rig(tgt, tgtLine, tgtLineId, tStatus.Key, open, closed, qty.Id, qty.Key, done.Id, done.Key, got.Id, got.Key,
            ship, shipLine, sStatus.Key, draft, posted, @void, shipTrace.Key, shipQty.Key, shipQty.Id,
            job, jobTrace.Key, jobAmount.Key, jobAmount.Id, s1, s2, await TitleKey(Admin, tgt), await TitleKey(Admin, ship), await TitleKey(Admin, job),
            await TitleKey(Admin, tgtLine), await TitleKey(Admin, shipLine));
    }

    public sealed record Head(long Id, long[] Lines);

    /// <summary>被追溯單：每列數量。</summary>
    public async Task<Head> TargetAsync(Rig r, params decimal[] qtys)
    {
        var res = await Admin.PostAsJsonAsync($"{Base}/modules/{r.Tgt}/records", new
        {
            values = new Dictionary<string, object> { [r.TgtTitle] = "T", [r.TgtStatus] = $"opt_{r.Open}" },
            details = new Dictionary<string, object[]>
            {
                [r.TgtLine] = qtys.Select(q => (object)new { values = new Dictionary<string, object> { [r.TgtLineTitle] = "L", [r.Qty] = q } }).ToArray()
            }
        });
        res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
        var body = await JsonOf(res);
        return new Head(body.GetProperty("id").GetInt64(),
            body.GetProperty("details").GetProperty(r.TgtLine).EnumerateArray().Select(x => x.GetProperty("id").GetInt64()).OrderBy(x => x).ToArray());
    }

    /// <summary>來源單：先建草稿（新增只能用起始狀態），狀態不是草稿時再轉移；回最後一個回應。</summary>
    public async Task<HttpResponseMessage> ShipAsync(Rig r, long status, params (long Line, decimal Qty)[] lines)
    {
        var res = await Admin.PostAsJsonAsync($"{Base}/modules/{r.Ship}/records", new
        {
            values = new Dictionary<string, object> { [r.ShipTitle] = "S", [r.ShipStatus] = $"opt_{r.Draft}" },
            details = new Dictionary<string, object[]>
            {
                [r.ShipLine] = lines.Select(l => (object)new { values = new Dictionary<string, object> { [r.ShipLineTitle] = "SL", [r.ShipTrace] = l.Line, [r.ShipQty] = l.Qty } }).ToArray()
            }
        });
        if (res.StatusCode != HttpStatusCode.Created) return res;
        var id = LastShipId = (await JsonOf(res)).GetProperty("id").GetInt64();
        if (status == r.Draft) return res;
        var moved = await SetAsync(id, new Dictionary<string, object?> { [r.ShipStatus] = $"opt_{status}" });
        return moved.StatusCode == HttpStatusCode.OK ? res : moved;
    }

    /// <summary>最近一次 <see cref="ShipAsync"/> 建立的來源單（轉移失敗時查它）。</summary>
    public long LastShipId { get; private set; }

    public async Task<long> ShipOkAsync(Rig r, long status, params (long Line, decimal Qty)[] lines)
    {
        var res = await ShipAsync(r, status, lines);
        if (res.StatusCode != HttpStatusCode.Created) res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        return LastShipId;
    }

    public Task<HttpResponseMessage> JobAsync(Rig r, long line, decimal amount) =>
        Admin.PostAsJsonAsync($"{Base}/modules/{r.Job}/records", new
        {
            values = new Dictionary<string, object> { [r.JobTitle] = "J", [r.JobTrace] = line, [r.JobAmount] = amount }
        });

    public async Task<JsonElement> GetAsync(long id) => await JsonOf(await Admin.GetAsync($"{Base}/records/{id}"));

    public static string Rv(JsonElement r) => r.GetProperty("rowVersion").GetString()!;

    public Task<HttpResponseMessage> SetAsync(long id, Dictionary<string, object?> values) => SetAsync(id, values, null);

    public async Task<HttpResponseMessage> SetAsync(long id, Dictionary<string, object?> values, HttpClient? client)
    {
        var record = await GetAsync(id);
        return await (client ?? Admin).PutAsJsonAsync($"{Base}/records/{id}", new { values, rowVersion = Rv(record) });
    }

    /// <summary>改明細列：(列 Id, 值) 或刪列（values 為 null）。</summary>
    public Task<HttpResponseMessage> SetLinesAsync(long headerId, string lineModule, params (long Id, Dictionary<string, object?>? Values)[] changes) =>
        SetLinesAsAsync(Admin, headerId, lineModule, changes);

    public async Task<HttpResponseMessage> SetLinesAsAsync(HttpClient client, long headerId, string lineModule, params (long Id, Dictionary<string, object?>? Values)[] changes)
    {
        var record = await JsonOf(await client.GetAsync($"{Base}/records/{headerId}"));
        var existing = record.GetProperty("details").GetProperty(lineModule).EnumerateArray().ToDictionary(x => x.GetProperty("id").GetInt64());
        var rows = changes.Select(ch => ch.Values is null
            ? (object)new { id = ch.Id, rowVersion = Rv(existing[ch.Id]), _delete = true }
            : new { id = ch.Id, rowVersion = Rv(existing[ch.Id]), values = ch.Values }).ToArray();
        return await client.PutAsJsonAsync($"{Base}/records/{headerId}",
            new { values = new { }, rowVersion = Rv(record), details = new Dictionary<string, object[]> { [lineModule] = rows } });
    }

    /// <summary>被追溯列保存的值（沒有值回 null）。</summary>
    public async Task<decimal?> SavedAsync(Rig r, long headerId, long lineId, string key)
    {
        var line = (await GetAsync(headerId)).GetProperty("details").GetProperty(r.TgtLine).EnumerateArray().Single(x => x.GetProperty("id").GetInt64() == lineId);
        return line.GetProperty("values").TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDecimal() : null;
    }

    public decimal? Baseline(long lineId, long fieldId) =>
        Query(db => db.Set<TraceTotalBaseline>().Where(b => b.RecordId == lineId && b.FieldId == fieldId).Select(b => (decimal?)b.Qty).FirstOrDefault());

    public static async Task OkAsync(HttpResponseMessage res) =>
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());

    public static async Task<string> StatusBodyAsync(HttpResponseMessage res, HttpStatusCode expected)
    {
        var body = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(expected, body);
        return body;
    }
}

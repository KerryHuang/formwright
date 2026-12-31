using System.Data.Common;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DynamicModules.Domain.Entities.Dynamic;
using FluentAssertions;
using Microsoft.EntityFrameworkCore.Diagnostics;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using Record = DynamicModules.Domain.Entities.Dynamic.Record;

namespace DynamicModules.WebAPITests.Dynamic.Restore;

/// <summary>#594：還原預覽的參照標題依目標一次查回，查詢次數不隨明細列數成長；看得到、看不到、已不在的結果不變。</summary>
[Trait("Category", "Postgres")]
public sealed class RestorePreviewCostTests : IDisposable
{
    private readonly TestApp _app = new();
    private readonly Counter _count = new();
    private readonly RestoreRig _rig;

    public RestorePreviewCostTests()
    {
        _app.Interceptors.Add(_count);
        _rig = new RestoreRig(_app);
    }

    public void Dispose() => _app.Dispose();

    private sealed class Counter : DbCommandInterceptor
    {
        private int _count;
        public int Count => _count;
        public void Reset() => Interlocked.Exchange(ref _count, 0);

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken ct = default)
        {
            Interlocked.Increment(ref _count);
            return ValueTask.FromResult(result);
        }
    }

    [Fact]
    public async Task 列數增加_查詢次數不變_參照狀態不變()
    {
        var (head, line, item, secret) = (await _rig.ModuleAsync(), await _rig.ModuleAsync(), await _rig.ModuleAsync(), await _rig.ModuleAsync());
        await _rig.RefAsync(line, head, detail: true);
        var ofItem = await _rig.RefAsync(line, item);
        var ofSecret = await _rig.RefAsync(line, secret);
        var ofDepartment = await AddField(_rig.Admin, line.Key, "reference", new { refTarget = new { kind = "entity", key = "department" } });
        await _rig.OpenAsync(head, line, item, secret);
        await _rig.PermissionsAsync(head.Key, [("sales", RestoreRig.Priv(delete: true), "all")]);
        await _rig.PermissionsAsync(item.Key, [("sales", RestoreRig.Priv(), "own")]);
        await _rig.PermissionsAsync(secret.Key, []);
        var sales = _app.AsUser("sales03");
        var department = new Department { Code = "cost", NameI18n = new([KeyValuePair.Create("zh-TW", "倉儲部")]), CreatedUserId = "admin" };
        _rig.Change(db => db.Set<Department>().Add(department));

        // 每列各指不同的品項：第一列已被移除、第二列在資料範圍外，其餘看得到
        async Task<(long Doc, long[] Items)> DocAsync(int lines)
        {
            var items = new long[lines];
            for (var i = 0; i < lines; i++) items[i] = await _rig.AddAsync(item, $"品項{i}");
            _rig.Change(db => { foreach (var r in db.Set<Record>().Where(r => items.Contains(r.Id)).ToList().Where(r => r.Id != items[1])) r.OwnerUserId = r.CreatedUserId = "sales03"; });
            var hidden = await _rig.AddAsync(secret, "機密");
            var res = await _rig.Admin.PostAsJsonAsync($"{Base}/modules/{head.Key}/records", new
            {
                values = new Dictionary<string, object?> { [head.Title] = "單" },
                details = new Dictionary<string, object[]>
                {
                    [line.Key] = [.. items.Select(i => (object)new { values = new Dictionary<string, object>
                        { [line.Title] = "列", [ofItem.Key] = i, [ofSecret.Key] = hidden, [ofDepartment.Key] = department.Id.ToString() } })]
                }
            });
            res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
            var doc = (await JsonOf(res)).GetProperty("id").GetInt64();
            await _rig.DeleteAsync(doc);
            _rig.Change(db => db.Set<Record>().Single(r => r.Id == items[0]).DeleteFlag = true);
            return (doc, items);
        }
        async Task<(int Count, List<JsonElement> References)> PreviewAsync(long doc)
        {
            var url = $"{Base}/deleted-batches/{_rig.Batch(doc).Id}";
            await GetOkAsync(_app, sales, url);   // 排除第一次載入的快取
            _count.Reset();
            var body = await GetOkAsync(_app, sales, url);
            return (_count.Count, body.GetProperty("record").GetProperty("details").GetProperty(line.Key).EnumerateArray().Select(x => x.GetProperty("references")).ToList());
        }

        var few = await PreviewAsync((await DocAsync(3)).Doc);
        var large = await DocAsync(12);
        var many = await PreviewAsync(large.Doc);

        static (string State, string? Title) Info(JsonElement refs, string key) => (refs.GetProperty(key).GetProperty("state").GetString()!,
            refs.GetProperty(key).TryGetProperty("title", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null);
        many.References.Should().HaveCount(12);
        many.References.Select(r => Info(r, ofItem.Key)).Should().Equal(Enumerable.Range(0, 12).Select(i =>
            i == 0 ? ("missing", (string?)null) : i == 1 ? ("restricted", null) : ("ok", $"品項{i}")));
        many.References.Select(r => Info(r, ofSecret.Key)).Distinct().Should().Equal(("restricted", (string?)null));
        many.References.Select(r => Info(r, ofDepartment.Key)).Distinct().Should().Equal(("ok", "倉儲部"));
        many.Count.Should().Be(few.Count, "3 列與 12 列");
    }
}

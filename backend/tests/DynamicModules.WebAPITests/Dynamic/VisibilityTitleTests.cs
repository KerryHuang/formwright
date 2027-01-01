using System.Data.Common;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.ValueObjects;
using DynamicModules.TestSupport;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using L = DynamicModules.WebAPITests.Dynamic.AppTestPackagesLookup;
using Record = DynamicModules.Domain.Entities.Dynamic.Record;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// 參照與標題經讀者關卡（vg1 設計 U4）：每條路徑一列，標題欄位隱藏（VG-51）、目標在範圍外／已刪除／不存在（VG-52）、查詢次數不隨筆數成長（設計第 10 節）。
/// 情境：單據 doc 過帳時每列各產生一筆 log、取消時各產生一筆沖銷；品項 thing 參照單位 measure。
/// </summary>
[Trait("Category", "Postgres")]
public sealed class VisibilityTitleTests : PartnerEventTestKit
{
    private const string Reader = "sales01", Group = "sales";

    /// <summary>讀者所在、<see cref="PartnerEventTestKit.Grant"/> 會授權的群組；範圍取聯集，要一起收窄才有效。</summary>
    private static readonly string[] Groups = [Group, "inv-viewer"];

    private void OwnOnly(string module)
    {
        foreach (var group in Groups) VisibilityTestKit.OwnOnly(App, module, group);
    }

    private readonly Counter _count;
    private readonly Xunit.Abstractions.ITestOutputHelper _output;
    private readonly HttpClient _reader;

    public VisibilityTitleTests(Xunit.Abstractions.ITestOutputHelper output) : this(new Counter(), output) { }

    private VisibilityTitleTests(Counter count, Xunit.Abstractions.ITestOutputHelper output) : base(app => app.Interceptors.Add(count)) =>
        (_count, _output, _reader) = (count, output, App.AsUser(Reader));

    private sealed class Counter : DbCommandInterceptor
    {
        private int _count;
        public int Take() => Interlocked.Exchange(ref _count, 0);

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken ct = default)
        {
            Interlocked.Increment(ref _count);
            return base.ReaderExecutingAsync(command, eventData, result, ct);
        }
    }

    /// <summary>一條路徑：讀的網址、標題來自哪個模組的哪個欄位、目標記錄、回應裡標題的位置。</summary>
    private sealed record Rig(string Url, string Module, string TitleLabel, long Target, Func<JsonElement, string?> Title, HttpMethod? Method = null);

    private async Task SetupAsync()
    {
        var doc = L.Node(L.DocApp());
        var log = doc["modules"]!.AsArray().Single(m => (string)m!["code"]! == "log")!;
        log["blocks"]![0]!["fields"]!.AsArray().Add(JsonNode.Parse(
            """{ "code": "reverses", "type": "reference", "label": { "zh-TW": "reverses" }, "config": { "readOnly": true, "refTarget": { "kind": "module", "key": "log" } } }"""));
        doc["ledgers"] = JsonNode.Parse("""[ { "module": "log", "reversalField": "log.reverses", "negate": ["log.qty"], "swap": [] } ]""");
        doc["events"]!.AsArray().Add(JsonNode.Parse($$"""
            { "code": "lk-doc-undo", "name": { "zh-TW": "取消沖銷" }, "active": true, "source": "doc",
              "trigger": { "on": "transition", "from": ["posted"], "to": "cancelled" },
              "effects": [ { "code": "undo", "kind": "reverse", "target": "log", "ofEvent": "{{L.PostEvent}}", "ofEffect": "post" } ] }
            """));
        await L.ImportBothAsync(Admin, doc: doc.ToJsonString());
        Grant(L.Measure, L.Thing, L.Doc, L.Log);
    }

    private async Task<(long Id, long Measure)> ThingAsync(string name, string measure = "單位甲")
    {
        var unit = await CreateAsync(L.Measure, new() { ["code"] = measure, ["name"] = measure, ["places"] = 0 });
        return (await CreateAsync(L.Thing, new() { ["name"] = name, ["baseMeasure"] = unit }), unit);
    }

    /// <summary>過帳的單據，<paramref name="lines"/> 列各產生一筆 log。</summary>
    private async Task<(long Doc, List<long> Logs)> PostAsync(long thing, string no, int lines = 1)
    {
        var before = Rows(L.Log).Select(r => r.Id).ToHashSet();
        var doc = await CreateAsync(L.Doc, new() { ["no"] = no },
            new() { [L.Line] = Enumerable.Range(1, lines).Select(i => new Dictionary<string, object?> { ["thing"] = thing, ["qty"] = i }).ToList() });
        (await SetStatusAsync(L.Doc, doc, "posted")).StatusCode.Should().Be(HttpStatusCode.OK);
        return (doc, Rows(L.Log).Select(r => r.Id).Where(id => !before.Contains(id)).Order().ToList());
    }

    private async Task<Rig> RigAsync(string path)
    {
        await SetupAsync();
        var (thing, unit) = await ThingAsync("品項一");
        var baseMeasure = await KeyAsync(L.Thing, "baseMeasure");
        string? Ref(JsonElement record) => Str(record.GetProperty("references").GetProperty(baseMeasure), "title");
        switch (path)
        {
            case "reference": return new($"records/{thing}", L.Measure, "name", unit, Ref);
            case "reference-list":
                return new($"modules/{L.Thing}/records/paged?pagesSize=50", L.Measure, "name", unit, x => Ref(x.GetProperty("items")[0]));
            case "light":
                return new($"modules/{L.Measure}/records/light?ids={unit}", L.Measure, "name", unit,
                    x => x.GetProperty("items").EnumerateArray().Select(i => Str(i, "title")).SingleOrDefault());
            case "delete":
                var version = (await RecordAsync(unit)).GetProperty("rowVersion").GetString();
                return new($"records/{unit}?rowVersion={Uri.EscapeDataString(version!)}", L.Thing, "name", thing,
                    x => Str(x.GetProperty("references")[0], "title"), HttpMethod.Delete);
        }
        var (doc, logs) = await PostAsync(thing, "單號一");
        switch (path)
        {
            case "origin": return new($"records/{logs[0]}", L.Doc, "no", doc, x => Str(x.GetProperty("origin"), "title"));
            case "effects":
                return new($"records/{doc}/effects", L.Log, "docNo", logs[0], x => x.GetProperty("items").EnumerateArray().Select(i => Str(i, "title")).SingleOrDefault());
            case "ledger":
                (await SetStatusAsync(L.Doc, doc, "cancelled")).StatusCode.Should().Be(HttpStatusCode.OK);
                var reversal = Rows(L.Log).Select(r => r.Id).Single(id => id != logs[0]);
                VisibilityTestKit.OwnedBy(App, Reader, logs[0]);
                return new($"records/{logs[0]}/ledger", L.Log, "docNo", reversal, x => x.TryGetProperty("reversedBy", out var r) && r.ValueKind == JsonValueKind.Object ? Str(r, "title") : null);
            case "task" or "task-list":
                var created = await Admin.PostAsJsonAsync($"{Base}/records/{doc}/tasks", new { title = "跟進", assigneeUserId = Reader });
                var id = (await JsonOf(created)).GetProperty("id").GetInt64();
                return path == "task" ? new($"tasks/{id}", L.Doc, "no", doc, x => Str(x.GetProperty("record"), "title"))
                    : new("tasks?tab=assigned&filter=all&currentPage=1&pagesSize=20", L.Doc, "no", doc, x => Str(x.GetProperty("items")[0].GetProperty("record"), "title"));
            default: throw new ArgumentOutOfRangeException(nameof(path), path, null);
        }
    }

    private static string? Str(JsonElement x, string name) =>
        x.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && v.GetString() is { Length: > 0 } text ? text : null;

    private async Task<(JsonElement Body, string? Title)> ReadAsync(Rig rig, HttpClient? client = null)
    {
        var res = await (client ?? _reader).SendAsync(new HttpRequestMessage(rig.Method ?? HttpMethod.Get, $"{Base}/{rig.Url}"));
        var text = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(rig.Method is null ? HttpStatusCode.OK : HttpStatusCode.Conflict, text);
        var body = JsonDocument.Parse(text).RootElement;
        return (body, rig.Title(body));
    }

    [Theory]
    [InlineData("reference")]
    [InlineData("reference-list")]
    [InlineData("light")]
    [InlineData("origin")]
    [InlineData("effects")]
    [InlineData("ledger")]
    [InlineData("task")]
    [InlineData("task-list")]
    [InlineData("delete")]
    public async Task VG51_Hidden_title_is_not_shown_on_any_path(string path)
    {
        var rig = await RigAsync(path);
        var title = (await ReadAsync(rig)).Title;
        title.Should().NotBeNull("對照：標題看得到時照常帶出");

        VisibilityTestKit.HideField(App, long.Parse((await KeyAsync(rig.Module, rig.TitleLabel))[2..]), Group);

        if (path == "light")
        {
            // 標題看不到就沒得挑，整個選擇器照舊拒絕
            (await _reader.GetAsync($"{Base}/{rig.Url}")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        }
        else (await ReadAsync(rig)).Title.Should().BeNull();
        if (path != "task-list") (await ReadAsync(rig, Admin)).Title.Should().Be(title, "看得到的人不變");   // 清單是「指派給我」，管理員的沒有這一筆
    }

    /// <summary>範圍外的目標：各路徑都不帶標題，也不說那是哪一筆；移回範圍內就照常。</summary>
    [Theory]
    [InlineData("reference")]
    [InlineData("reference-list")]
    [InlineData("light")]
    [InlineData("origin")]
    [InlineData("effects")]
    [InlineData("ledger")]
    [InlineData("task")]
    [InlineData("task-list")]
    [InlineData("delete")]
    public async Task VG52_Target_outside_the_scope_has_no_title_on_any_path(string path)
    {
        var rig = await RigAsync(path);
        var title = (await ReadAsync(rig)).Title;
        OwnOnly(rig.Module);

        var (body, hidden) = await ReadAsync(rig);
        hidden.Should().BeNull(body.ToString());
        if (path == "effects") body.GetProperty("hiddenCount").GetInt32().Should().Be(1, "只說有看不到的");
        if (path == "ledger") (body.TryGetProperty("reversedBy", out var by) && by.ValueKind != JsonValueKind.Null).Should().BeFalse("看不到的沖銷單不列");
        if (path == "origin") body.GetProperty("origin").EnumerateObject().Where(p => p.Value.ValueKind != JsonValueKind.Null).Select(p => p.Name).Should().Equal("readable");

        VisibilityTestKit.OwnedBy(App, Reader, rig.Target);
        (await ReadAsync(rig)).Title.Should().Be(title);
    }

    [Theory]
    [InlineData("reference", "outside", "restricted")]
    [InlineData("reference", "deleted", "missing")]
    [InlineData("reference", "absent", "missing")]
    [InlineData("reference-list", "outside", "restricted")]
    [InlineData("reference-list", "deleted", "missing")]
    [InlineData("reference-list", "absent", "missing")]
    public async Task VG52_Reference_state_tells_outside_from_missing(string path, string target, string state)
    {
        var rig = await RigAsync(path);
        OwnOnly(L.Measure);
        var key = await KeyAsync(L.Thing, "baseMeasure");
        if (target == "deleted")
        {
            VisibilityTestKit.OwnedBy(App, Reader, rig.Target);
            VisibilityTestKit.Db(App, db => db.Set<Record>().Single(x => x.Id == rig.Target).DeleteFlag = true);
        }
        if (target == "absent") VisibilityTestKit.SetValue(App, Rows(L.Thing).Single().Id, key, 999_999_999);

        var body = (await ReadAsync(rig)).Body;
        var reference = (path == "reference" ? body : body.GetProperty("items")[0]).GetProperty("references").GetProperty(key);
        reference.GetProperty("state").GetString().Should().Be(state);
        Str(reference, "title").Should().BeNull();
    }

    /// <summary>
    /// 每條路徑 2 筆與 40 筆的查詢次數相同；先只有 2 筆時量一次，再補到 40 筆量第二次，兩次都驗回應真的有那麼多筆、各自指向不同的目標。
    /// <paramref name="limit"/> 是搬進關卡之前的程式跑同一支測試的實測，搬完不能變多（只算 EF 的查詢，SQLite）。
    /// 事件結果逐筆查「是不是沖銷」是原有的做法，每多一筆多 <paramref name="perRow"/> 次；關卡自己的查詢仍不隨筆數成長。
    /// scoped：讀者對目標模組只看得到自己的，走帶範圍的那條路。
    /// </summary>
    [Theory]
    [InlineData("reference-list", false, 29, 0)]
    [InlineData("reference-list", true, 29, 0)]
    [InlineData("light", false, 16, 0)]
    [InlineData("light", true, 16, 0)]
    [InlineData("effects", false, 45, 2)]
    [InlineData("effects", true, 47, 1)]
    [InlineData("task-list", false, 47, 0)]
    [InlineData("task-list", true, 51, 0)]
    [InlineData("origin", false, 94, 0)]
    [InlineData("origin", true, 94, 0)]
    [InlineData("ledger", false, 31, 0)]
    [InlineData("ledger", true, 31, 0)]
    [InlineData("csv", false, 40, 0)]
    [InlineData("csv", true, 40, 0)]
    [InlineData("report-export", false, 90, 0)]
    [InlineData("report-export", true, 90, 0)]
    public async Task U4_Query_count_does_not_grow_with_the_number_of_targets(string path, bool scoped, int limit, int perRow)
    {
        const int Few = 2, Many = 40;
        await SetupAsync();
        var (thing, _) = await ThingAsync("品項一", "少單位一0");
        var target = path switch { "reference-list" or "light" or "csv" or "report-export" => L.Measure, "effects" or "ledger" => L.Log, _ => L.Doc };
        if (scoped) OwnOnly(target);
        var few = await CountAsync("少", Few);
        var many = await CountAsync("多", Many);
        _output.WriteLine($"{path} scoped={scoped} {Few} 筆 {few}、{Many} 筆 {many}");
        many.Should().BeLessThanOrEqualTo(few + perRow * (Many - Few), "查詢次數不隨筆數成長");
        if (!TestDatabase.IsPostgres) few.Should().BeLessThanOrEqualTo(limit, "不比搬進關卡之前多");

        async Task<int> CountAsync(string name, int n)
        {
            var url = await UrlAsync(name, n);
            VisibilityTestKit.Db(App, db =>
            {
                var module = db.Set<Module>().Single(m => m.Key == target).Id;
                foreach (var row in db.Set<Record>().Where(r => r.ModuleId == module).ToList()) row.OwnerUserId = Reader;
            });
            (await _reader.GetAsync($"{Base}/{url}")).StatusCode.Should().Be(HttpStatusCode.OK);   // 先跑一次，排除第一次載入的快取
            _count.Take();
            var res = await _reader.GetAsync($"{Base}/{url}");
            var count = _count.Take();
            count.Should().BePositive("攔截器要真的掛在這個請求上");
            res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
            await ShouldCarryAsync(res, n);
            return count;
        }

        // 回應真的有 n 筆、標題各自不同；來源與流水帳一次只讀一筆，n 是同一張單據底下的列數
        async Task ShouldCarryAsync(HttpResponseMessage res, int n)
        {
            if (path == "report-export")
            {
                using var book = new ClosedXML.Excel.XLWorkbook(new MemoryStream(await res.Content.ReadAsByteArrayAsync()));
                // 每個單位一列（標題列、合計列沒有單位名稱），集合要和建的資料一致
                book.Worksheets.SelectMany(w => w.RowsUsed()).Select(r => string.Join('|', r.CellsUsed().Select(c => c.GetString())))
                    .Where(t => t.Contains("單位")).Select(t => t.Split('|').Single(c => c.Contains("單位"))).Should().BeEquivalentTo(Units(await KeyAsync(L.Thing, "baseMeasure")));
                return;
            }
            var text = await res.Content.ReadAsStringAsync();
            if (path == "csv")
            {
                var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries).Skip(1).ToList();
                lines.Should().HaveCount(n, "資料列數，不含標題列");
                lines.Select(l => System.Text.RegularExpressions.Regex.Matches(l, "[少多]單位[一\\d]+").Single().Value).Should().BeEquivalentTo(Units(await KeyAsync(L.Thing, "baseMeasure")));
                return;
            }
            var body = JsonDocument.Parse(text).RootElement;
            if (path is "origin" or "ledger")
            {
                (path == "origin" ? Str(body.GetProperty("origin"), "title") : Str(body.GetProperty("reversedBy"), "title")).Should().NotBeNull();
                return;
            }
            var key = await KeyAsync(L.Thing, "baseMeasure");
            var items = body.GetProperty("items").EnumerateArray().ToList();
            items.Should().HaveCount(n);
            var seen = items.Select(i => path switch
            {
                "reference-list" => Str(i.GetProperty("references").GetProperty(key), "title"),
                "task-list" => Str(i.GetProperty("record"), "title"),
                "effects" => Str(i, "title") is null ? null : i.GetProperty("targetRecordId").ToString(),
                _ => Str(i, "title"),
            }).ToList();
            seen.Should().NotContainNulls().And.OnlyHaveUniqueItems();
        }

        // 品項指到的單位標題，每個品項各指一個不同的
        List<string> Units(string key)
        {
            List<string> titles = [];
            VisibilityTestKit.Db(App, db =>
            {
                var (things, units) = (db.Set<Module>().Single(m => m.Key == L.Thing).Id, db.Set<Module>().Single(m => m.Key == L.Measure).Id);
                var names = db.Set<Record>().Where(r => r.ModuleId == units).ToDictionary(r => r.Id, r => r.Title);
                titles = db.Set<Record>().Where(r => r.ModuleId == things && !r.DeleteFlag).AsEnumerable()
                    .Select(r => names[JsonDocument.Parse(r.ValuesJson).RootElement.GetProperty(key).GetInt64()]).ToList();
            });
            titles.Should().OnlyHaveUniqueItems();
            return titles;
        }

        async Task<long> ReportAsync(string name)
        {
            var field = new { source = "main", fieldId = long.Parse((await KeyAsync(L.Thing, "baseMeasure"))[2..]), viaFieldId = (long?)null };
            var created = await _reader.PostAsJsonAsync($"{Base}/reports", new
            {
                name, definition = new Dictionary<string, object?>
                {
                    ["version"] = 1, ["mainModuleKey"] = L.Thing, ["child"] = null, ["columns"] = Array.Empty<object>(),
                    ["groups"] = new object[] { new { field, bucket = (string?)null } },
                    ["measures"] = new object[] { new { id = "m1", kind = "countMain", field = (object?)null, condition = (object?)null } },
                    ["filters"] = new object[] { new { field, op = "isNotEmpty", value = (object?)null } },
                    ["primaryDateField"] = null, ["dateRange"] = null, ["sort"] = Array.Empty<object>(), ["viz"] = "table",
                }
            });
            created.StatusCode.Should().Be(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
            return (await JsonOf(created)).GetProperty("id").GetInt64();
        }

        async Task<string> UrlAsync(string name, int n)
        {
            switch (path)
            {
                case "light":
                    for (var i = Rows(L.Measure).Count; i < n; i++) await CreateAsync(L.Measure, new() { ["code"] = $"{name}{i}", ["name"] = $"{name}單位{i}", ["places"] = 0 });
                    return $"modules/{L.Measure}/records/light?size={n}";
                case "reference-list" or "csv" or "report-export":
                    for (var i = Rows(L.Thing).Count; i < n; i++) await ThingAsync($"{name}{i}", $"{name}單位{i}");
                    return path switch
                    {
                        "csv" => $"modules/{L.Thing}/export?format=csv",
                        "report-export" => $"reports/{await ReportAsync(name)}/export",
                        _ => $"modules/{L.Thing}/records/paged?pagesSize={n}",
                    };
                case "task-list":
                    for (var i = Rows(L.Doc).Count; i < n; i++)
                    {
                        var doc = await CreateAsync(L.Doc, new() { ["no"] = $"{name}{i}" });
                        (await Admin.PostAsJsonAsync($"{Base}/records/{doc}/tasks", new { title = name, assigneeUserId = Reader })).StatusCode.Should().Be(HttpStatusCode.Created);
                    }
                    return $"tasks?tab=assigned&filter=all&currentPage=1&pagesSize={n}";
            }
            var (id, logs) = await PostAsync(thing, name, n);
            if (path == "ledger") (await SetStatusAsync(L.Doc, id, "cancelled")).StatusCode.Should().Be(HttpStatusCode.OK);
            return path switch { "effects" => $"records/{id}/effects", "origin" => $"records/{logs[0]}", _ => $"records/{logs[0]}/ledger" };
        }
    }

    /// <summary>
    /// 刪除預覽要確認每一筆連帶清空的來源讀者都看得到：同一個來源模組一次查完，次數不隨來源筆數成長；有任何一筆看不到仍整次拒絕。
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task U4R2_Delete_preview_checks_all_sources_in_one_query(bool scoped)
    {
        await SetupAsync();
        VisibilityTestKit.Db(App, db =>
        {
            foreach (var field in db.Set<Field>().ToList().Where(f => f.Config.RefTarget?.Key == L.Measure && f.Config.OnDelete != ReferenceOnDelete.SetNull))
                field.Config = field.Config with { OnDelete = ReferenceOnDelete.SetNull, Required = false };
        });
        if (scoped) OwnOnly(L.Thing);
        var key = await KeyAsync(L.Thing, "baseMeasure");
        var things = new List<long>();
        async Task<(int Count, bool Ok)> PreviewAsync(int n)
        {
            var unit = await CreateAsync(L.Measure, new() { ["code"] = $"U{n}", ["name"] = $"單位{n}", ["places"] = 0 });
            things.Clear();
            for (var i = 0; i < n; i++) things.Add(await CreateAsync(L.Thing, new() { ["name"] = $"品項{n}-{i}", ["baseMeasure"] = unit }));
            VisibilityTestKit.OwnedBy(App, Reader, [.. things]);
            await SendAsync(unit);
            _count.Take();
            var result = await SendAsync(unit);
            return (_count.Take(), result.IsSuccess);
        }
        async Task<DynamicModules.Application.Common.ServiceResult> SendAsync(long unit)
        {
            using var acting = DynamicModules.Application.Common.Acting.ActingScope.Begin(Reader);
            using var services = App.Services.CreateScope();
            return await services.ServiceProvider.GetRequiredService<MediatR.ISender>()
                .Send(new DynamicModules.Application.Dynamic.RecordService.Commands.DeleteRecord.PreviewDeleteRecordRequest(unit, null));
        }

        var few = await PreviewAsync(2);
        var many = await PreviewAsync(40);
        _output.WriteLine($"刪除預覽 scoped={scoped} 2 筆 {few.Count}、40 筆 {many.Count}");
        (few.Ok, many.Ok).Should().Be((true, true));
        // 清空前要逐筆判斷來源的狀態鎖與記帳（TouchesLockedRecordAsync，照真實值的既有做法），只准它隨筆數成長
        many.Count.Should().BeLessThanOrEqualTo(few.Count + 2 * 38, "揭露判斷不隨筆數成長");

        if (!scoped) return;
        VisibilityTestKit.OwnedBy(App, "admin", things[^1]);
        var unitId = Rows(L.Thing).Single(r => r.Id == things[0]).Values.GetProperty(key).GetInt64();
        (await SendAsync(unitId)).IsForbidden.Should().BeTrue("有一筆看不到就整次拒絕");
    }

    /// <summary>
    /// 直接量揭露判斷本身：表頭、明細、子表來源，同一欄位多筆、同一筆不同欄位，查詢次數只看有幾個來源模組，不隨筆數成長；
    /// 空集合不查；最後一筆看不到就整批不成立，其餘照樣列得出來。
    /// </summary>
    [Theory]
    [InlineData(L.Thing, 1)]
    [InlineData(L.ThingAlt, 1)]
    [InlineData(L.Line, 2)]
    public async Task U4R3_Delete_source_disclosure_queries_do_not_grow_with_rows(string source, int fieldsPerRow)
    {
        await SetupAsync();
        foreach (var module in new[] { L.Thing, L.Doc }) OwnOnly(module);
        var (thing, unit) = await ThingAsync("品項", "單位一0");
        var (_, other) = await ThingAsync("別的品項", "單位二0");   // 基本單位不能同時是自己的替代單位
        // 各建 41 列；明細全掛在同一張表頭下
        List<long> rows = [];
        if (source == L.Thing)
            for (var i = 0; i < 41; i++) rows.Add((await ThingAsync($"品項{i}", $"單位{i}")).Item1);
        else
        {
            var lines = Enumerable.Range(0, 41).Select(_ => source == L.Line
                ? new Dictionary<string, object?> { ["thing"] = thing, ["measure"] = unit, ["qty"] = 1 }
                : new Dictionary<string, object?> { ["measure"] = unit, ["factor"] = 2, ["active"] = false }).ToList();
            var head = source == L.Line ? await CreateAsync(L.Doc, new() { ["no"] = "D1" }, new() { [source] = lines })
                : await CreateAsync(L.Thing, new() { ["name"] = "多單位", ["baseMeasure"] = other }, new() { [source] = lines });
            VisibilityTestKit.OwnedBy(App, Reader, head);
            rows = (await RecordAsync(head)).GetProperty("details").GetProperty(source).EnumerateArray().Select(r => r.GetProperty("id").GetInt64()).ToList();
        }
        VisibilityTestKit.OwnedBy(App, Reader, [.. rows]);
        List<(Record, Field)> all = [];
        VisibilityTestKit.Db(App, db =>
        {
            var module = db.Set<Module>().Single(m => m.Key == source).Id;
            var fields = db.Set<Field>().Where(f => f.ModuleId == module).AsEnumerable()
                .Where(f => f.Config.RefTarget is not null && f.Config.Relation != ReferenceRelation.Detail).OrderBy(f => f.Id).Take(fieldsPerRow).ToList();
            fields.Should().HaveCount(fieldsPerRow);
            var found = db.Set<Record>().Where(r => rows.Contains(r.Id)).OrderBy(r => r.Id).ToList();
            all = found.SelectMany(r => fields.Select(f => (r, f))).ToList();
        });

        async Task<(int Queries, int Visible, bool All)> AskAsync(int n)
        {
            using var acting = DynamicModules.Application.Common.Acting.ActingScope.Begin(Reader);
            using var services = App.Services.CreateScope();
            var disclosure = services.ServiceProvider.GetRequiredService<DynamicModules.Application.Dynamic.RecordService.Commands.DeleteRecord.DeleteSourceDisclosure>();
            var batch = all.Take(n * fieldsPerRow).ToList();
            _count.Take();
            var ok = await disclosure.AllVisibleAsync(batch, default);
            var queries = _count.Take();
            return (queries, (await disclosure.VisibleAsync(batch, default)).Count, ok);
        }

        await AskAsync(1);   // 排除第一次載入
        var (few, many) = (await AskAsync(2), await AskAsync(40));
        _output.WriteLine($"揭露判斷 {source} 2 筆 {few.Queries}、40 筆 {many.Queries}");
        few.Queries.Should().BePositive("計數器要攔得到這裡的查詢");
        many.Queries.Should().Be(few.Queries);
        (few.Visible, few.All, many.Visible, many.All).Should().Be((2 * fieldsPerRow, true, 40 * fieldsPerRow, true));
        (await AskAsync(0)).Should().Be((0, 0, true));

        VisibilityTestKit.OwnedBy(App, "admin", rows.Order().Last());
        var last = await AskAsync(41);
        last.All.Should().BeFalse("最後一筆看不到");
        last.Visible.Should().Be(40 * fieldsPerRow);
    }
}

using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using DynamicModules.Application.Common;
using DynamicModules.Application.Dynamic.ExportService.Queries.ExportRecords;
using DynamicModules.Application.Dynamic.FieldService.Commands.AddField;
using DynamicModules.Application.Dynamic.ModuleService.Commands.ActivateModule;
using DynamicModules.Application.Dynamic.FieldService.Commands.AddOption;
using DynamicModules.Application.Dynamic.ModuleService.Data;
using DynamicModules.Application.Dynamic.PermissionService.Commands.SaveModulePermissions;
using DynamicModules.Application.Dynamic.PermissionService.Data;
using DynamicModules.Application.Dynamic.PrintService;
using DynamicModules.Application.Dynamic.RecordService.Commands.CreateRecord;
using DynamicModules.Application.Dynamic.RecordService.Commands.UpdateRecord;
using DynamicModules.Application.Dynamic.RecordService.Data;
using DynamicModules.Application.Dynamic.RecordService.Queries.GetPagedRecords;
using DynamicModules.Application.Dynamic.RecordService.Queries.GetRecord;
using DynamicModules.Application.Dynamic.RelationService.Queries.GetRelatedPaged;
using DynamicModules.Application.Dynamic.ViewService.Board;
using DynamicModules.ApplicationTests.Dynamic;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.ValueObjects;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Module = DynamicModules.Domain.Entities.Dynamic.Module;
using Record = DynamicModules.Domain.Entities.Dynamic.Record;

namespace DynamicModules.ApplicationTests.Visibility;

/// <summary>
/// 記錄讀取面（vg1 設計 U3）：同一張三層單據走單筆（含兩種明細）、清單、看板、匯出、列印、反向關聯、新增與修改的回應，
/// 每條路徑一列：隱藏欄位的值都不出現（VG-41）、回應和搬進關卡之前一致（VG-43，快照由改動前的程式產生）、SQL 次數不超過上限（設計第 10 節）。
/// </summary>
[Trait("Category", "Postgres")]
public class RecordSurfaceTests(Xunit.Abstractions.ITestOutputHelper output) : DesignerTestBase
{
    private const string Head = "su-head", Line = "su-line", Sub = "su-sub", Reader = "sales01", Hidden = "SECRET", Sheet = "su-sheet";

    protected override bool ScopePerRequest => true;

    private readonly Dictionary<string, string> _titles = [];
    private readonly Dictionary<string, FieldResponse> _fields = [];
    private string _stage = "";
    private long _mine;

    public static readonly string[] Paths =
        ["record", "list", "board", "board-next", "csv", "xlsx", "print", "related", "create", "update"];

    public static TheoryData<string, string> PathsByReader()
    {
        var data = new TheoryData<string, string>();
        foreach (var user in new[] { "admin", Reader }) foreach (var path in Paths) data.Add(user, path);
        return data;
    }

    /// <summary>表頭 → 明細 → 子表，三層各有一個業務看不到的欄位；業務只看得到自己的表頭。50 張業務的、2 張別人的。</summary>
    private async Task SetupAsync(int count = 3)
    {
        foreach (var key in new[] { Head, Line, Sub }) await NewModule(key);
        foreach (var key in new[] { Head, Line, Sub })
        {
            _fields[key + ".note"] = await MustAdd(key, FieldType.Text, label: "備註");
            _fields[key + ".secret"] = await MustAdd(key, FieldType.Text, new FieldConfig { DefaultValue = J($"\"{Hidden}-預設\"") }, "底價");
        }
        var stage = _fields["stage"] = await MustAdd(Head, FieldType.Enum, new FieldConfig { IsFilterable = true }, "階段");
        _stage = $"opt_{((OptionResponse)(await Send(new AddOptionRequest(stage.Id, Text("洽談"), null))).Data!).Id}";
        _fields["peer"] = await MustAdd(Head, FieldType.Reference, RefTo(Head), "相關單");
        _fields["lineLink"] = await MustAdd(Line, FieldType.Reference, RefTo(Head, ReferenceRelation.Detail), "表頭");
        // 設計器不能建子表的明細欄位（只有積木包能定義），先建一般參照再改成指向明細
        var subLink = _fields["subLink"] = await MustAdd(Sub, FieldType.Reference, RefTo(Head), "明細");
        foreach (var key in new[] { Head, Line, Sub }) (await Send(new ActivateModuleRequest(key))).IsSuccess.Should().BeTrue();
        var link = Db.Context.Set<Field>().Single(f => f.Id == subLink.Id);
        link.Config = link.Config with { RefTarget = new ReferenceTarget(ReferenceTarget.ModuleKind, Line), Relation = ReferenceRelation.Detail };
        foreach (var key in new[] { Head, Line, Sub }) _titles[key] = $"f_{(await Detail(key)).TitleFieldId}";
        string All(string key) => $"{{{{{_titles[key]}}}}}/{{{{{_fields[key + ".note"].Key}}}}}/{{{{{_fields[key + ".secret"].Key}}}}}";
        Db.Context.Add(new PrintTemplate
        {
            ModuleId = Db.Context.Set<Module>().Single(m => m.Key == Head).Id, Key = Sheet, NameI18n = Text("單據"), Active = true,
            Body = $"<h1>{{{{_title}}}}</h1><p>{All(Head)}</p>{{{{#each {Line}}}}}<p>{All(Line)}</p>{{{{#each {Sub}}}}}<i>{All(Sub)}</i>{{{{/each}}}}{{{{/each}}}}"
        });
        await Db.Context.SaveChangesAsync();

        var sales = await Db.Context.Set<PermissionGroup>().AsNoTracking().SingleAsync(g => g.Key == "sales");
        foreach (var key in new[] { Head, Line, Sub })
        {
            List<GroupPermissionDto> groups = key == Head
                ? [new GroupPermissionDto(sales.Id, new PrivilegesDto(true, true, true, false, true, false, false), DataScope.Own)] : [];
            var r = await Send(new SaveModulePermissionsRequest(key, new ModulePermissionsDto(groups, [],
                [new FieldPermissionDto(_fields[key + ".secret"].Id, sales.Id, FieldAccess.Hidden)], [])));
            r.IsSuccess.Should().BeTrue(r.Message + string.Join(";", r.Errors.Select(e => e.Key + e.Value[0])));
        }

        _mine = await CreateAsync("我的 0", null);
        var ids = new List<long> { _mine };
        for (var i = 1; i < count; i++) ids.Add(await CreateAsync($"我的 {i}", _mine));
        await CreateAsync("別人的", _mine);
        await Db.Context.Set<Record>().Where(r => ids.Contains(r.Id)).ExecuteUpdateAsync(s => s.SetProperty(r => r.OwnerUserId, Reader));
        Db.Context.ChangeTracker.Clear();
    }

    private Dictionary<string, JsonElement?> Values(string key, string title) => new()
    {
        [_titles[key]] = J($"\"{title}\""), [_fields[key + ".note"].Key] = J($"\"備註-{title}\""), [_fields[key + ".secret"].Key] = J($"\"{Hidden}-{title}\"")
    };

    private Dictionary<string, List<DetailRowInput>> Rows() => new()
    {
        [Line] = Enumerable.Range(1, 2).Select(i => new DetailRowInput(null, Values(Line, $"列 {i}"), null,
            Details: new() { [Sub] = [new DetailRowInput(null, Values(Sub, $"子 {i}"), null)] })).ToList()
    };

    private CreateRecordRequest New(string title, long? peer)
    {
        var values = Values(Head, title);
        values[_fields["stage"].Key] = J($"\"{_stage}\"");
        if (peer is { } id) values[_fields["peer"].Key] = J($"{id}");
        return new CreateRecordRequest(Head, values, Details: Rows());
    }

    private async Task<long> CreateAsync(string title, long? peer) => ((DynamicRecordResponse)Ok(await Send(New(title, peer))).Data!).Id;

    private static ServiceResult Ok(ServiceResult r)
    {
        (r.IsSuccess || r.IsCreated).Should().BeTrue(r.Message + string.Join(";", r.Errors.Select(e => e.Key + e.Value[0])));
        return r;
    }

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private JsonElement Board => JsonSerializer.SerializeToElement(new { version = 1, groupBy = _fields["stage"].Id, cardFields = new[] { _fields[Head + ".note"].Id } });

    private async Task<BoardResponse> BoardAsync() => (BoardResponse)Ok(await Send(new GetBoardRequest(Head, null, Board, null, null, null))).Data!;

    /// <summary>路徑要先有的東西（修改用的版本、第二頁的游標），是測試自己取的，不算在路徑的查詢裡。</summary>
    private async Task<string> PrepareAsync(string path) => path switch
    {
        "update" => await Db.Context.Set<Record>().AsNoTracking().Where(r => r.Id == _mine).Select(r => r.RowVersion).SingleAsync(),
        "board-next" => (await BoardAsync()).Columns.Single(c => c.Key == _stage).Next ?? throw new InvalidOperationException("第一頁沒有下一頁，資料不夠多"),
        _ => ""
    };

    private async Task<string> ReadAsync(string path) => (await ReadAsync(path, await PrepareAsync(path))).Body;

    /// <summary>走一條路徑，回應整份序列化成文字（檔案與文件取內容），附原本的回應物件。</summary>
    private async Task<(string Body, object Data)> ReadAsync(string path, string given)
    {
        switch (path)
        {
            case "record": return Reply(await Send(new GetRecordRequest(_mine)));
            case "list": return Reply(await Send(new GetPagedRecordsRequest(Head, 1, 50, null, [], [], null)));
            case "board": return Reply(await Send(new GetBoardRequest(Head, null, Board, null, null, null)));
            case "board-next": return Reply(await Send(new GetBoardColumnPageRequest(Head, _stage, given, null, Board, null, null, null)));
            case "csv": return await FileAsync("csv", Encoding.UTF8.GetString);
            case "xlsx": return await FileAsync("xlsx", Unzip);
            case "print":
                var doc = (PrintedDocument)Ok(await Send(new PrintRecordRequest(_mine, Sheet, "zh-TW"))).Data!;
                return (doc.Html, doc);
            case "related": return Reply(await Send(new GetRelatedPagedRequest(_mine, _fields["peer"].Id, 1, 50)));
            case "create": return Reply(await Send(New("新的", _mine)));
            case "update": return Reply(await Send(new UpdateRecordRequest(_mine, new() { [_fields[Head + ".note"].Key] = J("\"改過\"") }, given)));
            default: throw new ArgumentOutOfRangeException(nameof(path), path, null);
        }

        async Task<(string, object)> FileAsync(string format, Func<byte[], string> text)
        {
            var file = (ExportFile)Ok(await Send(new ExportRecordsRequest(Head, format, null, [], [], null, "zh-TW"))).Data!;
            return (text(file.Content), file);
        }
        static (string, object) Reply(ServiceResult r) => (JsonSerializer.Serialize(Ok(r).Data, r.Data!.GetType(), Json), r.Data!);
        static string Unzip(byte[] file)
        {
            using var zip = new ZipArchive(new MemoryStream(file));
            return string.Join('\n', zip.Entries.Where(e => e.FullName.Contains("sheet") || e.FullName.Contains("sharedStrings"))
                .Select(e => new StreamReader(e.Open()).ReadToEnd()));
        }
    }

    [Theory]
    [MemberData(nameof(PathsByReader))]
    public async Task VG41_VG43_Every_read_path_hides_the_field_and_answers_as_before(string user, string path)
    {
        await SetupAsync(path == "board-next" ? BoardPage + 3 : 3);
        As(user);

        var (body, data) = await ReadAsync(path, await PrepareAsync(path));
        await ShouldCountAsync(path, data, user == Reader ? 3 : 4);

        // 新增與修改之後 Db.Context 帶著寫入的追蹤；每個案例自己一個資料庫，不影響別的路徑
        if (user == Reader) body.Should().NotContain(Hidden).And.NotContain("別人的");
        else body.Contains(Hidden).Should().Be(path is not ("board" or "board-next"), "對照：看得到的人看得到（看板只列選的欄位）");
        body.Should().Contain("備註", "看得到的欄位照常回");
        if (path is "record" or "print" or "create" or "update") body.Should().Contain("備註-列 2").And.Contain("備註-子 2", "兩層明細照常回");

        var file = Path.Combine(SnapshotDir(), $"{path}.{(user == Reader ? "reader" : "admin")}.txt");
        var actual = Normalize(body, _fields["peer"].Key, _fields["lineLink"].Key, _fields["subLink"].Key);
        if (Environment.GetEnvironmentVariable("UPDATE_READ_SURFACE") == "1")
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            await File.WriteAllTextAsync(file, actual);
        }
        actual.Should().Be((await File.ReadAllTextAsync(file)).ReplaceLineEndings("\n"), $"{path} 的回應和改動前一致（{Path.GetFileName(file)}）");
    }

    private const int BoardPage = 20;

    /// <summary>筆數、頁碼與每頁大小是公開契約，不正規化，另外照型別驗。<paramref name="visible"/> 是這個人看得到的張數（第二頁是第二頁的張數）。</summary>
    private async Task ShouldCountAsync(string path, object data, int visible)
    {
        switch (path)
        {
            case "list" or "related":
                var page = data.Should().BeOfType<PagedResponse<DynamicRecordResponse>>().Subject;
                var expected = path == "list" ? visible : visible - 1;   // 每張都參照第一張，它自己沒有參照
                (page.TotalCount, page.CurrentPage, page.PagesSize, page.Items.Count()).Should().Be((expected, 1, 50, expected));
                break;
            case "board":
                var column = ((BoardResponse)data).Columns.Single(c => c.Key == _stage);
                (column.Total, column.Cards.Count, column.Next).Should().Be((visible, visible, (string?)null));
                break;
            case "board-next":
                var first = (await BoardAsync()).Columns.Single(c => c.Key == _stage);
                var second = (BoardColumnPage)data;
                (first.Total, first.Cards.Count).Should().Be((BoardPage + visible, BoardPage));
                (second.Total, second.Cards.Count, second.Next, second.Reset).Should().Be((BoardPage + visible, visible, (string?)null, false));
                first.Cards.Concat(second.Cards).Select(c => c.Record.Id).Should().BeInDescendingOrder("沒指定排序時新的在前，兩頁接得起來").And.OnlyHaveUniqueItems();
                break;
        }
    }

    private static string SnapshotDir([CallerFilePath] string source = "") => Path.Combine(Path.GetDirectoryName(source)!, "read-surface");

    /// <summary>種子改變時會跟著動的 Id、版本與時間換掉（Id 換成出現順序，前後對得起來），其餘原樣：筆數、頁碼、每頁大小、次數都看得出變化。</summary>
    private static string Normalize(string body, params string[] referenceKeys)
    {
        var seen = new Dictionary<string, string>(StringComparer.Ordinal);
        string Order(string kind, string value) => seen.TryGetValue(kind + value, out var known) ? known : seen[kind + value] = $"{kind}#{seen.Keys.Count(k => k.StartsWith(kind, StringComparison.Ordinal)) + 1}";
        var text = body.ReplaceLineEndings("\n").Replace("\uFEFF", "<BOM>");   // 讀檔會吃掉開頭的 BOM，明寫才比得到
        text = Regex.Replace(text, "\"rowVersion\": \"[^\"]*\"", "\"rowVersion\": \"*\"");
        text = Regex.Replace(text, "(\"(?:created|modified)Time\"): \"[^\"]*\"", "$1: \"*\"");
        // 記錄 Id：id、參照欄位（含明細連回上一層的）的值、參照顯示的 key；groupBy 是欄位 Id，和 f_ 同一組編號
        text = Regex.Replace(text, $"(?<=\"(?:id|{string.Join('|', referenceKeys)})\": )\\d+(?=,?\n)|(?<=\"key\": \")\\d+(?=\")", m => Order("n", m.Value));
        text = Regex.Replace(text, "(?<=\"groupBy\": |\"cardFields\": \\[\\s+)\\d+", m => Order("f", m.Value));
        text = Regex.Replace(text, @"\b(f|opt)_(\d+)\b", m => Order(m.Groups[1].Value, m.Groups[2].Value));
        return text;
    }

    /// <summary>
    /// 50 筆（單筆含明細與子表）時每條路徑的 SQL 次數上限：改動前（vg1 U3 之前）的程式跑同一支測試的實測，搬進關卡後不能變多。
    /// <paramref name="efLimits"/> 與 <paramref name="efPostgresLimits"/> 是 EF 送出的查詢，兩種資料庫各比自己改動前的實測（新增、修改的次數不同）；<paramref name="allLimits"/> 是 SQLite 實際執行的查詢與寫入，
    /// 含 Dapper 直接經連線送的（清單的筆數與分頁、匯出、看板的分組、版本與各欄），只在 SQLite 量得到。交易指令與測試自己取的版本、游標不算。
    /// </summary>
    [Theory]
    [InlineData("admin", "record=114 list=27 board=41 board-next=40 csv=38 xlsx=38 print=120 related=42 create=239 update=158",
        "record=114 list=29 board=48 board-next=44 csv=42 xlsx=42 print=120 related=42 create=239 update=159",
        "record=114 list=27 board=41 board-next=40 csv=38 xlsx=38 print=120 related=42 create=229 update=156")]
    [InlineData(Reader, "record=115 list=27 board=41 board-next=40 csv=38 xlsx=38 print=120 related=42 create=238 update=160",
        "record=115 list=29 board=48 board-next=44 csv=42 xlsx=42 print=120 related=42 create=238 update=161",
        "record=115 list=27 board=41 board-next=40 csv=38 xlsx=38 print=120 related=42 create=228 update=158")]
    public async Task U3_Sql_count_per_read_path(string user, string efLimits, string allLimits, string efPostgresLimits)
    {
        await SetupAsync(count: 50);
        As(user);
        using var trace = Db.Connection is SqliteConnection sqlite ? new StatementTrace(sqlite) : null;
        var (ef, all) = (new Dictionary<string, int>(), new Dictionary<string, int>());
        foreach (var path in Paths)
        {
            if (path is not ("create" or "update")) await ReadAsync(path);   // 排除第一次載入的快取
            var given = await PrepareAsync(path);
            var (efBefore, allBefore) = (Db.Counter.Count, trace?.Count ?? 0);
            await ReadAsync(path, given);
            ef[path] = Db.Counter.Count - efBefore;
            if (trace is not null) all[path] = trace.Count - allBefore;
        }
        ShouldNotExceed("EF", ef, trace is null ? efPostgresLimits : efLimits);
        if (trace is not null) ShouldNotExceed("全部", all, allLimits);

        void ShouldNotExceed(string kind, Dictionary<string, int> counts, string limits)
        {
            var actual = $"{user} {kind} 實測 {string.Join(' ', counts.Select(c => $"{c.Key}={c.Value}"))}";
            output.WriteLine(actual);
            var limit = limits.Split(' ').Select(x => x.Split('=')).ToDictionary(x => x[0], x => int.Parse(x[1]));
            limit.Keys.Should().Equal(Paths);
            counts.Values.Should().OnlyContain(c => c > 0, actual);
            counts.Where(c => c.Value > limit[c.Key]).Should().BeEmpty(actual);
        }
    }

    /// <summary>SQLite 連線上實際開始執行的查詢與寫入，不分 EF 或 Dapper。</summary>
    private sealed class StatementTrace : IDisposable
    {
        private readonly SqliteConnection _connection;
        private int _count;

        public StatementTrace(SqliteConnection connection)
        {
            _connection = connection;
            SQLitePCL.raw.sqlite3_trace(connection.Handle, (_, sql) =>
            {
                if (Regex.IsMatch(sql, @"^\s*(SELECT|WITH|INSERT|UPDATE|DELETE)\b", RegexOptions.IgnoreCase)) Interlocked.Increment(ref _count);
            }, null);
        }

        public int Count => _count;

        public void Dispose() => SQLitePCL.raw.sqlite3_trace(_connection.Handle, (SQLitePCL.strdelegate_trace?)null, null);
    }
}

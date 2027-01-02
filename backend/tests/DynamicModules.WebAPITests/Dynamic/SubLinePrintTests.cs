using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// s2g5 C-05：列印範本列出子表列。明細迴圈裡再放一層子表迴圈（最多兩層）；子表的讀取權與欄位可見性取自最上層表頭，
/// 隱藏的子表欄位輸出空字串。沿用 <see cref="SubLineCoreTests.Package"/> 的臨時套件（單據 → 明細 → 分配），不開任何內建積木包。
/// </summary>
[Trait("Category", "Postgres")]
public sealed class SubLinePrintTests(Xunit.Abstractions.ITestOutputHelper output) : IDisposable
{
    private const string Apps = Base + "/apps";
    private const string Doc = "tsl-doc", Line = "tsl-line", Alloc = "tsl-alloc";
    private readonly TestApp _app = new();
    private readonly SqlReads _reads = new();
    private HttpClient? _client;
    private HttpClient _admin => _client ??= Start();

    private HttpClient Start()
    {
        _app.Interceptors.Add(_reads);
        return _app.AsUser();
    }


    public void Dispose() => _app.Dispose();

    private static async Task<string> Body(HttpResponseMessage res) => SalesRig.Text(await res.Content.ReadAsStringAsync());

    private async Task<long> SetupAsync()
    {
        var imported = await _admin.PostAsync($"{Apps}/packages/import", new StringContent(SubLineCoreTests.Package(), Encoding.UTF8, "application/json"));
        imported.StatusCode.Should().Be(HttpStatusCode.Created, await Body(imported));
        var opened = await _admin.PostAsJsonAsync($"{Apps}/packages/test-subline/open", new { groupMap = new Dictionary<string, object>() });
        opened.StatusCode.Should().Be(HttpStatusCode.Created, await Body(opened));
        var (d, l, a) = (await FieldsByLabel(_admin, Doc), await FieldsByLabel(_admin, Line), await FieldsByLabel(_admin, Alloc));
        object Row(string code, decimal qty) => new { values = new Dictionary<string, object> { [a["代號"]] = code, [a["數量"]] = qty } };
        var res = await _admin.PostAsJsonAsync($"{Base}/modules/{Doc}/records", new
        {
            values = new Dictionary<string, object> { [d["單號"]] = "PR-1" },
            details = new Dictionary<string, object[]>
            {
                [Line] =
                [
                    new { values = new Dictionary<string, object> { [l["品名"]] = "甲", [l["數量"]] = 10 }, details = new Dictionary<string, object[]> { [Alloc] = [Row("A", 6), Row("B", 4)] } },
                    new { values = new Dictionary<string, object> { [l["品名"]] = "乙", [l["數量"]] = 5 }, details = new Dictionary<string, object[]> { [Alloc] = [Row("C", 5)] } }
                ]
            }
        });
        res.StatusCode.Should().Be(HttpStatusCode.Created, await Body(res));
        return (await JsonOf(res)).GetProperty("id").GetInt64();
    }

    private async Task<string> TemplateAsync()
    {
        var (l, a) = (await FieldsByLabel(_admin, Line), await FieldsByLabel(_admin, Alloc));
        return $"{{{{#each {Line}}}}}<p>[{{{{_index}}}} {{{{{l["品名"]}}}}}]</p>{{{{#each {Alloc}}}}}<i>({{{{_index}}}}:{{{{{a["代號"]}}}}}={{{{{a["數量"]}}}}})</i>{{{{/each}}}}{{{{/each}}}}";
    }

    private Task<HttpResponseMessage> CreateTemplate(string body) =>
        _admin.PostAsJsonAsync($"{Base}/modules/{Doc}/print-templates", new { key = "doc-lots", name = new Dictionary<string, string> { ["zh-TW"] = "含分配" }, body, active = true });

    [Fact]
    public async Task Print_ListsSubLinesUnderEachLine()
    {
        var id = await SetupAsync();
        (await CreateTemplate(await TemplateAsync())).StatusCode.Should().Be(HttpStatusCode.Created);
        var html = await (await _admin.GetAsync($"{Base}/records/{id}/print/doc-lots")).Content.ReadAsStringAsync();
        var text = System.Text.RegularExpressions.Regex.Replace(html, @"\.000\b|\.0+\b", "");
        text.Should().Contain("[1 甲]</p><i>(1:A=6)</i><i>(2:B=4)</i><p>[2 乙]</p><i>(1:C=5)</i>");
    }

    /// <summary>明細列（連同各自的子表）增加，列印的查詢次數不變，每列的子表照舊列在自己底下（#639）。</summary>
    [Fact]
    public async Task Print_QueryCount_DoesNotGrowWithLines_639()
    {
        var first = await SetupAsync();
        (await CreateTemplate(await TemplateAsync())).StatusCode.Should().Be(HttpStatusCode.Created);
        var (d, l, a) = (await FieldsByLabel(_admin, Doc), await FieldsByLabel(_admin, Line), await FieldsByLabel(_admin, Alloc));
        var lines = Enumerable.Range(1, 6).Select(n => (object)new
        {
            values = new Dictionary<string, object> { [l["品名"]] = $"品{n}", [l["數量"]] = n },
            details = new Dictionary<string, object[]> { [Alloc] = [new { values = new Dictionary<string, object> { [a["代號"]] = $"S{n}", [a["數量"]] = n } }] }
        }).ToArray();
        var res = await _admin.PostAsJsonAsync($"{Base}/modules/{Doc}/records", new
        {
            values = new Dictionary<string, object> { [d["單號"]] = "PR-6" }, details = new Dictionary<string, object[]> { [Line] = lines }
        });
        res.StatusCode.Should().Be(HttpStatusCode.Created, await Body(res));
        var second = (await JsonOf(res)).GetProperty("id").GetInt64();

        var (small, _) = await PrintAsync(first);
        var (large, html) = await PrintAsync(second);

        small.Should().BeGreaterThan(0, "量不到查詢時，前後相等沒有意義");
        large.Should().Be(small, "查詢次數和明細列數無關");
        var text = System.Text.RegularExpressions.Regex.Replace(html, @"\.000\b|\.0+\b", "");
        text.Should().Contain(string.Concat(Enumerable.Range(1, 6).Select(n => $"<p>[{n} 品{n}]</p><i>(1:S{n}={n})</i>")));

        async Task<(int Count, string Html)> PrintAsync(long id)
        {
            _reads.Sql.Clear();
            var watch = System.Diagnostics.Stopwatch.StartNew();
            var page = await _admin.GetAsync($"{Base}/records/{id}/print/doc-lots");
            watch.Stop();
            var count = _reads.Sql.Count;
            var content = await page.Content.ReadAsStringAsync();
            page.StatusCode.Should().Be(HttpStatusCode.OK, content);
            output.WriteLine($"{id}: {count} 個查詢，{watch.ElapsedMilliseconds} ms\n{_reads.Summary()}");
            return (count, content);
        }
    }

    [Fact]
    public async Task Template_SubLoopOutsideLine_OrThreeLevels_Rejected()
    {
        await SetupAsync();
        var a = await FieldsByLabel(_admin, Alloc);
        var outside = await CreateTemplate($"{{{{#each {Alloc}}}}}{{{{{a["代號"]}}}}}{{{{/each}}}}");
        outside.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await Body(outside)).Should().Contain($"{Alloc} 不是這個模組的明細模組");
        var three = await CreateTemplate($"{{{{#each {Line}}}}}{{{{#each {Alloc}}}}}{{{{#each {Alloc}}}}}x{{{{/each}}}}{{{{/each}}}}{{{{/each}}}}");
        three.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await Body(three)).Should().Contain("迴圈最多兩層");
    }

    /// <summary>非管理員：讀取權與列印權取自單據；分配的數量對業務群組隱藏，列印輸出空字串、代號照常。</summary>
    [Fact]
    public async Task Print_NonAdmin_HiddenSubLineFieldBlank()
    {
        var id = await SetupAsync();
        (await CreateTemplate(await TemplateAsync())).StatusCode.Should().Be(HttpStatusCode.Created);
        var sales = DashboardTestKit.GroupId(_app, "sales");
        async Task PutAsync(string module, bool grant, params (string Label, string Access)[] fields)
        {
            var schema = await JsonOf(await _admin.GetAsync($"{Base}/modules/{module}"));
            var ids = schema.GetProperty("blocks").EnumerateArray().SelectMany(b => b.GetProperty("fields").EnumerateArray())
                .ToDictionary(f => f.GetProperty("label").GetProperty("zh-TW").GetString()!, f => f.GetProperty("id").GetInt64());
            var put = await _admin.PutAsJsonAsync($"{Base}/modules/{module}/permissions", new
            {
                groups = grant
                    ? new object[] { new { groupId = sales, privileges = new { read = true, add = false, edit = false, delete = false, printExport = true, pricing = true, approve = false }, scope = "all" } }
                    : Array.Empty<object>(),
                users = Array.Empty<object>(),
                fields = fields.Select(f => (object)new { fieldId = ids[f.Label], groupId = sales, access = f.Access }).ToArray(),
                options = Array.Empty<object>()
            });
            put.StatusCode.Should().Be(HttpStatusCode.OK, await Body(put));
        }
        await PutAsync(Doc, grant: true);
        await PutAsync(Alloc, grant: false, ("數量", "hidden"));

        var res = await _app.AsUser("sales01").GetAsync($"{Base}/records/{id}/print/doc-lots");
        var html = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(HttpStatusCode.OK, html);
        html.Should().Contain("<i>(1:A=)</i><i>(2:B=)</i>").And.Contain("<i>(1:C=)</i>");

        // 讀不到單據：整份 404，不靠列印拿到子表
        await PutAsync(Doc, grant: false);
        (await _app.AsUser("sales01").GetAsync($"{Base}/records/{id}/print/doc-lots")).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }
}

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using ClosedXML.Excel;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Acting;
using DynamicModules.Application.Common.Visibility;
using DynamicModules.Application.Dynamic.References;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Domain.ValueObjects;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using Record = DynamicModules.Domain.Entities.Dynamic.Record;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>vg1 U4：匯出與列印帶出的參照標題，要同時符合被參照模組的讀取與列印匯出範圍；報表匯出的條件與彙總也一樣。</summary>
public partial class ScopedReadRaceTests
{
    /// <summary>
    /// 主模組 R-1 參照別人的單、R-2 參照自己的單，表頭與明細各有一個一般參照（→ 來源單）與一個明細追溯（→ 子表列）。
    /// </summary>
    private async Task<(SubRig Rig, string Plain, string Line, string LinePlain, string LineTrace, long Own)> ExportRigAsync(string read, string export)
    {
        var r = await SubLineRigAsync("all");
        await GrantAsync(r.Main, "all", printExport: true);
        await GrantAsync(r.Head, "all", printExport: export != "none");
        await AddOwnTraceAsync(r);
        SetActionScopes(r.Head, read, export);
        var toHead = new { refTarget = new { kind = "module", key = r.Head } };
        var plain = await AddField(_admin, r.Main, "reference", toHead);
        var line = await CreateModule(_admin);
        await AddField(_admin, line, "reference", new { refTarget = new { kind = "module", key = r.Main }, relation = "detail" });
        var (linePlain, lineTrace) = (await AddField(_admin, line, "reference", toHead), await AddField(_admin, line, "reference", toHead));
        await Activate(_admin, line);
        _app.GrantBusinessGroups(line);
        Db(db =>
        {
            var field = db.Set<Field>().Single(f => f.Id == lineTrace.Id);
            field.Config = field.Config with
            {
                RefTarget = new ReferenceTarget(ReferenceTarget.ModuleKind, r.Sub), Relation = ReferenceRelation.LineTrace, LinePick = new LinePickConfig(null, null)
            };
        });
        var (ownHead, ownRow, ownSub) = (IdByTitle("自己的單"), IdByTitle("R-2"), IdByTitle("自己的細項"));
        var lineTitle = await TitleKey(_admin, line);
        foreach (var (row, head, sub) in new[] { (r.Row, r.HeadId, r.SubId), (ownRow, ownHead, ownSub) })
        {
            SetRef(row, plain.Key, head);
            var saved = await JsonOf(await _sales.GetAsync($"{Base}/records/{row}"));
            var body = JsonDocument.Parse(await Body(await _sales.PutAsJsonAsync($"{Base}/records/{row}", new
            {
                rowVersion = saved.GetProperty("rowVersion").GetString(), values = new Dictionary<string, object>(),
                details = new Dictionary<string, object[]> { [line] = [new { values = new Dictionary<string, object> { [lineTitle] = "明細" } }] }
            }), HttpStatusCode.OK)).RootElement;
            var child = body.GetProperty("details").GetProperty(line)[0].GetProperty("id").GetInt64();
            SetRef(child, linePlain.Key, head);
            SetRef(child, lineTrace.Key, sub);
        }
        return (r, plain.Key, line, linePlain.Key, lineTrace.Key, ownRow);
    }

    private long IdByTitle(string title)
    {
        long id = 0;
        Db(db => id = db.Set<Record>().Single(x => x.Title == title).Id);
        return id;
    }

    public static TheoryData<string, string, string> ExportTitleCases()
    {
        var data = new TheoryData<string, string, string>();
        foreach (var (read, export) in new[] { ("all", "own"), ("own", "all"), ("all", "all"), ("all", "none") })
            foreach (var path in new[] { "csv", "xlsx", "print", "report-group", "report-filter" }) data.Add(read, export, path);
        return data;
    }

    /// <summary>
    /// 讀取全部、列印匯出本人：畫面看得到別人的單，匯出與列印不帶它的標題，報表條件用到它的那一列不算進彙總。兩種範圍都是全部時照舊帶出。
    /// 對來源單完全沒有列印匯出權（export＝none）時，一般參照照舊只看讀取：報價單照樣印得出品項名稱；用到它的報表照舊整張不給匯出。
    /// </summary>
    [Theory]
    [MemberData(nameof(ExportTitleCases))]
    public async Task U4_Exported_reference_titles_follow_the_read_and_export_scopes(string read, string export, string path)
    {
        var (r, plain, line, linePlain, lineTrace, own) = await ExportRigAsync(read, export);
        var others = read == "all" && export != "own";
        (await Body(await _sales.GetAsync($"{Base}/records/{r.Row}"), HttpStatusCode.OK)).Contains("來源單").Should().Be(read == "all", "畫面只看讀取範圍");

        void ShouldShow(string text, bool plainShown, bool traceShown)
        {
            text.Should().Contain("自己的單").And.Contain("自己的細項", "對照：自己的單據照常帶出");
            text.Contains("來源單").Should().Be(plainShown, $"一般參照到別人的單：{text}");
            text.Contains("子表列").Should().Be(traceShown, $"明細追溯到別人單據底下的列：{text}");
        }

        switch (path)
        {
            case "csv":
                ShouldShow(await Body(await _sales.GetAsync($"{Base}/modules/{r.Main}/export?format=csv"), HttpStatusCode.OK), others, others);
                break;
            case "xlsx":
                ShouldShow(string.Join('\n', Texts(await _sales.GetAsync($"{Base}/modules/{r.Main}/export?format=xlsx"))), others, others);
                break;
            case "print":
                (await _admin.PostAsJsonAsync($"{Base}/modules/{r.Main}/print-templates", new
                {
                    key = "u4", name = new Dictionary<string, string> { ["zh-TW"] = "單據" },
                    body = $"<p>{{{{{plain}}}}}／{{{{{r.Trace.Key}}}}}</p>{{{{#each {line}}}}}<p>列：{{{{{linePlain}}}}}／{{{{{lineTrace}}}}}</p>{{{{/each}}}}", active = true
                })).StatusCode.Should().Be(HttpStatusCode.Created);
                var html = WebUtility.HtmlDecode(await Body(await _sales.GetAsync($"{Base}/records/{r.Row}/print/u4"), HttpStatusCode.OK));
                var mine = WebUtility.HtmlDecode(await Body(await _sales.GetAsync($"{Base}/records/{own}/print/u4"), HttpStatusCode.OK));
                ShouldShow(html + mine, others, others);
                foreach (var title in new[] { "來源單", "子表列" }) Count(html, title).Should().Be(others ? 2 : 0, "表頭與明細列各一個");
                break;
            default:
                await ShouldReportAsync();
                break;
        }

        async Task ShouldReportAsync()
        {
            var id = await SavePlainReportAsync(r, IdOf(plain), filter: path == "report-filter");
            var run = await Body(await _sales.PostAsJsonAsync($"{Base}/reports/{id}/run", new { range = (object?)null }), HttpStatusCode.OK);
            run.Contains("來源單").Should().Be(read == "all", "畫面只看讀取範圍：" + run);
            var res = await _sales.GetAsync($"{Base}/reports/{id}/export");
            if (export == "none")
            {
                res.StatusCode.Should().Be(HttpStatusCode.Forbidden, "報表用到完全匯不出去的模組，照舊整張擋下");
                return;
            }
            var bytes = await res.Content.ReadAsByteArrayAsync();
            res.StatusCode.Should().Be(HttpStatusCode.OK, System.Text.Encoding.UTF8.GetString(bytes));
            using var book = new XLWorkbook(new MemoryStream(bytes));
            var cells = book.Worksheets.SelectMany(w => w.CellsUsed()).ToList();
            var texts = string.Join('\n', cells.Select(c => c.GetString()));
            texts.Should().Contain("自己的單");
            texts.Contains("來源單").Should().Be(others, texts);
            // 每組筆數都是 1，總計是最大的數字；沒放條件時三列都算（含沒填參照的誘餌）
            cells.Where(c => c.DataType == XLDataType.Number).Max(c => c.GetDouble()).Should().Be(path == "report-group" ? 3 : others ? 2 : 1, texts);
        }

        static int Count(string text, string part) => text.Split(part).Length - 1;
        static IEnumerable<string> Texts(HttpResponseMessage res)
        {
            res.StatusCode.Should().Be(HttpStatusCode.OK);
            using var book = new XLWorkbook(res.Content.ReadAsStream());
            return book.Worksheets.SelectMany(w => w.CellsUsed()).Select(c => c.GetString()).ToList();
        }
    }

    /// <summary>
    /// 一般參照指向明細列、以及刪除清單與事件結果用的一批標題：判準和搬進關卡之前相同——明細模組自己有讀取授權、列自己的建立者在範圍內。
    /// 讀得到根表頭不算，直接上層已刪除就不帶標題。
    /// </summary>
    [Theory]
    [InlineData("all", "admin", true)]
    [InlineData("own", Sales, true)]
    [InlineData("own", "admin", false)]
    [InlineData("none", Sales, false)]
    [InlineData("all", "parentDeleted", false)]
    public async Task U4_Title_of_a_referenced_line_needs_the_line_modules_own_grant(string grant, string owner, bool shown)
    {
        var r = await SubLineRigAsync("all");
        var field = await AddField(_admin, r.Main, "reference", new { refTarget = new { kind = "module", key = r.Head } });
        Db(db =>
        {
            var plain = db.Set<Field>().Single(f => f.Id == field.Id);
            plain.Config = plain.Config with { RefTarget = new ReferenceTarget(ReferenceTarget.ModuleKind, r.Line) };
        });
        SetRef(r.Row, field.Key, r.LineId);
        // 明細模組的授權不能從權限頁設（沿用表頭），情境佈置時已直接寫進資料庫
        if (grant == "none") RemovePrivileges(r.Line);
        if (grant == "own")
            foreach (var group in new[] { "sales", "inv-viewer" }) VisibilityTestKit.OwnOnly(_app, r.Line, group);
        if (owner == "parentDeleted") SoftDelete(r.HeadId);
        else SetOwner(r.LineId, owner);

        var read = JsonDocument.Parse(await Body(await _sales.GetAsync($"{Base}/records/{r.Row}"), HttpStatusCode.OK)).RootElement;
        var reference = read.GetProperty("references").GetProperty(field.Key);
        reference.GetProperty("state").GetString().Should().Be(shown ? "ok" : owner == "parentDeleted" ? "missing" : "restricted");
        reference.ToString().Contains("中層明細").Should().Be(shown);

        using var acting = ActingScope.Begin(Sales);
        using var services = _app.Services.CreateScope();
        var many = await services.ServiceProvider.GetRequiredService<IRecordGate>().FindManyAsync([r.LineId], default);
        many[r.LineId]?.Title.Should().Be(shown ? "中層明細" : null);
        (many[r.LineId] is not null).Should().Be(shown);

        // 預設值鏈查不到時的說明：查表條件指向明細列，同一個判準；看不到就用不帶值的說法
        var sp = services.ServiceProvider;
        var modules = sp.GetRequiredService<IModuleRepository>();
        var (main, sub) = ((await modules.GetByKeyAsync(r.Main, true, default))!, (await modules.GetByKeyAsync(r.Sub, true, default))!);
        var filled = main.Blocks.SelectMany(b => b.Fields).Single(f => f.Key == r.MainTitle);
        LookupMatchItem Equal(long fieldId, long value) => new(fieldId, null, null, false, JsonSerializer.SerializeToElement(value));
        filled.Config = filled.Config with
        {
            DefaultChain = [new DefaultChainLink(0, false, 0, new LookupConfig(sub.Id, [Equal(r.SubLink.Id, r.LineId), Equal(r.Price.Id, -1)], null, r.Price.Id, null, null, null, false, false))]
        };
        var row = new Dictionary<string, JsonElement?>();
        await sp.GetRequiredService<DefaultChainFill>().ApplyAsync(main, row, null, new Dictionary<long, IReadOnlySet<string>>(), null, new HashSet<long>(), _ => true,
            ErrorReader.Fixed(DynamicModules.Application.Dynamic.ReportService.TaskReportSource.Permissions), default);
        var why = ChainLookupMisses.Get(row, r.MainTitle);
        why.Should().NotBeNull();
        why!.Key.Should().Be(shown ? MessageText.LookupNotFoundNoDate : MessageText.LookupNotFoundMasked);
        string.Join("|", why.Args).Contains("中層明細").Should().Be(shown);
    }

    /// <summary>依一般參照欄位分組計數；<paramref name="filter"/> 時加「有值」的條件。</summary>
    private async Task<long> SavePlainReportAsync(SubRig r, long fieldId, bool filter)
    {
        var field = new { source = "main", fieldId, viaFieldId = (long?)null };
        var definition = new Dictionary<string, object?>
        {
            ["version"] = 1, ["mainModuleKey"] = r.Main, ["child"] = null, ["columns"] = Array.Empty<object>(),
            ["groups"] = new object[] { new { field, bucket = (string?)null } },
            ["measures"] = new object[] { new { id = "m1", kind = "countMain", field = (object?)null, condition = (object?)null } },
            ["filters"] = filter ? new object[] { new { field, op = "isNotEmpty", value = (object?)null } } : [],
            ["primaryDateField"] = null, ["dateRange"] = null, ["sort"] = Array.Empty<object>(), ["viz"] = "table",
        };
        return JsonDocument.Parse(await Body(await _sales.PostAsJsonAsync($"{Base}/reports", new { name = "參照匯出", definition }), HttpStatusCode.Created))
            .RootElement.GetProperty("id").GetInt64();
    }
}

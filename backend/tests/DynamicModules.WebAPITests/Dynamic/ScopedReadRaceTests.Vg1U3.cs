using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DynamicModules.Application.Common.Acting;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Dynamic.References;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Domain.ValueObjects;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using Module = DynamicModules.Domain.Entities.Dynamic.Module;
using Record = DynamicModules.Domain.Entities.Dynamic.Record;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>vg1 U3 的 #547：子表列逐層連回未刪除的根表頭（VG-45）、報表目錄依根表頭授權（VG-46）、刪除不留孤兒子表列（VG-47）。</summary>
public partial class ScopedReadRaceTests
{
    public static TheoryData<string, string, string> RootHeaderCases()
    {
        var cases = new TheoryData<string, string, string>();
        foreach (var scope in new[] { "all", "own" })
            foreach (var broken in new[] { "live", "rootDeleted", "midDeleted", "rowOwnedByOther" })
                foreach (var path in new[] { "lookup", "baseline", "title", "hint", "chain", "report" })
                    cases.Add(scope, broken, path);
        return cases;
    }

    /// <summary>
    /// 三層各自的建立者都是業務（只看建立者的捷徑會放行）：上層任一層已刪除時，經查表、預設值鏈、報表明細都讀不到子表列；
    /// 上層完整時照舊讀得到。只看建立者時列自己的建立者也要符合（正式寫入的明細沿用表頭的建立者，這裡直接改資料庫做出兩者不同），範圍不限時不看。存檔驗證另外會先擋掉已刪除的參照，所以直接驗元件。
    /// </summary>
    [Theory]
    [MemberData(nameof(RootHeaderCases))]
    public async Task VG45_Sub_line_values_need_a_live_root_header(string scope, string broken, string path)
    {
        var r = await SubLineRigAsync(scope);
        foreach (var id in new[] { r.HeadId, r.LineId, r.SubId }) SetOwner(id, Sales);
        var link = path == "report" ? await AddField(_admin, r.Sub, "reference", new { refTarget = new { kind = "module", key = r.Main } }) : default;
        if (path == "report") SetRef(r.SubId, link.Key, r.Row);
        if (broken == "rowOwnedByOther") SetOwner(r.SubId, "admin");
        else Break(r, broken);

        var got = path == "report" ? await ReportAsync() : await ReadAsync();
        got.Should().Be(broken == "live" || broken == "rowOwnedByOther" && scope == "all", $"{scope}／{broken}／{path}");

        async Task<bool> ReportAsync()
        {
            var definition = new Dictionary<string, object?>
            {
                ["version"] = 1, ["mainModuleKey"] = r.Main, ["child"] = new { moduleKey = r.Sub, linkFieldId = link.Id },
                ["columns"] = new object[]
                {
                    new { source = "main", fieldId = IdOf(r.MainTitle), viaFieldId = (long?)null },
                    new { source = "child", fieldId = r.Price.Id, viaFieldId = (long?)null }
                },
                ["groups"] = Array.Empty<object>(), ["measures"] = Array.Empty<object>(), ["filters"] = Array.Empty<object>(),
                ["primaryDateField"] = null, ["dateRange"] = null, ["sort"] = Array.Empty<object>(), ["viz"] = "table",
            };
            var id = JsonDocument.Parse(await Body(await _sales.PostAsJsonAsync($"{Base}/reports", new { name = "子表明細", definition }),
                HttpStatusCode.Created)).RootElement.GetProperty("id").GetInt64();
            var body = await Body(await _sales.PostAsJsonAsync($"{Base}/reports/{id}/run", new { range = (object?)null }), HttpStatusCode.OK);
            body.Should().Contain("R-1", "主模組的記錄照常列出：" + body);
            return body.Contains("98765");
        }

        async Task<bool> ReadAsync()
        {
            using var acting = ActingScope.Begin(Sales);
            using var services = _app.Services.CreateScope();
            var sp = services.ServiceProvider;
            var modules = sp.GetRequiredService<IModuleRepository>();
            var (main, sub) = ((await modules.GetByKeyAsync(r.Main, true, default))!, (await modules.GetByKeyAsync(r.Sub, true, default))!);
            var title = main.Blocks.SelectMany(b => b.Fields).Single(f => f.Key == r.MainTitle);
            var lookups = sp.GetRequiredService<LookupReader>();
            var toLine = new LookupConfig(sub.Id, [new LookupMatchItem(r.SubLink.Id, null, null, false, JsonSerializer.SerializeToElement(r.LineId))],
                null, r.Price.Id, null, null, null, false, false);
            var row = new Dictionary<string, JsonElement?> { [r.Trace.Key] = JsonSerializer.SerializeToElement(r.SubId) };
            switch (path)
            {
                case "lookup":
                    return (await lookups.HitAsync(main, title, toLine, row, null, null, default))?.Value is { ValueKind: JsonValueKind.Number };
                case "baseline":
                    var baseline = toLine with { Baseline = new LookupBaseline(r.Trace.Id, r.Price.Id, null, null) };
                    return await lookups.BaselineValueAsync(baseline, row, default) is { ValueKind: JsonValueKind.Number };
                case "title":
                    return await lookups.VisibleTitleAsync(r.SubId, default) == "子表列";
                case "hint":
                    // 查表條件的來源欄位指向子表列：讀者讀不到那一列就不提示。查到的值固定是 100（基準值），只看這一道
                    title.Config = title.Config with
                    {
                        DefaultChain =
                        [
                            new DefaultChainLink(0, false, 0, new LookupConfig(sub.Id, [new LookupMatchItem(r.SubLink.Id, r.Trace.Id, null, false, null)], null, r.Price.Id, null,
                                new LookupBaseline(null, r.Trace.Id, JsonSerializer.SerializeToElement(100), r.Trace.Id), null, false, true))
                        ]
                    };
                    row[r.MainTitle] = JsonSerializer.SerializeToElement(1);
                    var reader = (await sp.GetRequiredService<IDynamicAccessGuard>().AuthorizeAsync(main, PermissionAction.Read, default)).Permissions!;
                    return await sp.GetRequiredService<LookupHints>().ForAsync(main, row, reader, default) is { Count: > 0 };
                default:
                    title.Config = title.Config with { DefaultChain = [new DefaultChainLink(r.Trace.Id, false, r.Price.Id)] };
                    await sp.GetRequiredService<DefaultChainFill>().ApplyAsync(main, row, null,
                        new Dictionary<long, IReadOnlySet<string>> { [r.Trace.Id] = new HashSet<string> { r.SubId.ToString() } }, null, new HashSet<long>(), _ => true,
            ErrorReader.Fixed(DynamicModules.Application.Dynamic.ReportService.TaskReportSource.Permissions), default);
                    return row.GetValueOrDefault(r.MainTitle) is { ValueKind: JsonValueKind.Number };
            }
        }
    }

    // ---- VG-42 ----

    /// <summary>每條路徑與「範圍判斷之後、取值之前」的時點；同一條路徑分多次查詢的，每個空檔各一列。</summary>
    public static TheoryData<string, string> MovedOutCases() => new()
    {
        { "record", nameof(IRecordRepository.GetAsync) }, { "record", nameof(IRecordRepository.ListInScopeAsync) }, { "record", nameof(IRecordRepository.ListByRefInScopeAsync) },
        { "print", nameof(IRecordRepository.GetAsync) }, { "print", nameof(IRecordRepository.ListInScopeAsync) }, { "print", nameof(IRecordRepository.ListByRefInScopeAsync) },
        { "list", "before:" + nameof(IRecordRepository.QueryAsync) },
        { "related", "before:" + nameof(IRecordRepository.QueryByRefAsync) },
        { "board", "any:" + nameof(IRecordRepository.GroupCountAsync) },
        { "export", "any:" + nameof(IRecordRepository.QueryAsync) },
        { "create", "before:" + nameof(IRecordRepository.ListInScopeAsync) },
        { "update", nameof(IRecordRepository.GetAsync) },
    };

    /// <summary>
    /// VG-42：業務讀自己的單據途中，另一筆交易把整張單（表頭與明細）移出他的範圍並改值。舊值與新值都不能出現；
    /// 單筆、列印、修改整份當讀不到。新增讀的是別的記錄：它參照的那張單移走後，標題的新舊值都不出現。
    /// </summary>
    [Theory]
    [MemberData(nameof(MovedOutCases))]
    public async Task VG42_Record_moved_out_while_reading_shows_neither_old_nor_new_values(string path, string moment)
    {
        const string old = "舊值", secret = "新值";
        await OpenAsync();
        var (head, line) = (await CreateModule(_admin), await CreateModule(_admin));
        var (group, peer) = (await AddField(_admin, head, "user"), await AddField(_admin, head, "reference", new { refTarget = new { kind = "module", key = head } }));
        await AddField(_admin, line, "reference", new { refTarget = new { kind = "module", key = head }, relation = "detail" });
        foreach (var m in new[] { head, line }) await Activate(_admin, m);
        await GrantAsync(head, "own", printExport: true);
        _app.GrantBusinessGroups(line);
        var (headTitle, lineTitle) = (await TitleKey(_admin, head), await TitleKey(_admin, line));
        (await _admin.PostAsJsonAsync($"{Base}/modules/{head}/print-templates", new
        {
            key = "vg42", name = Zh("單據"), body = $"<h1>{{{{_title}}}}</h1>{{{{#each {line}}}}}<p>{{{{{lineTitle}}}}}</p>{{{{/each}}}}", active = true
        })).EnsureSuccessStatusCode();
        var target = await CreateAsync(_sales, head, new() { [headTitle] = "被參照的單" });
        var doc = JsonDocument.Parse(await Body(await _sales.PostAsJsonAsync($"{Base}/modules/{head}/records", new
        {
            values = new Dictionary<string, object> { [headTitle] = old + "表頭", [group.Key] = Sales, [peer.Key] = target },
            details = new Dictionary<string, object[]> { [line] = [new { values = new Dictionary<string, object> { [lineTitle] = old + "明細" } }] }
        }), HttpStatusCode.Created)).RootElement;
        var (id, lineId) = (doc.GetProperty("id").GetInt64(), doc.GetProperty("details").GetProperty(line)[0].GetProperty("id").GetInt64());

        async Task<(HttpStatusCode Status, string Body)> SendAsync()
        {
            var board = new { config = new { version = 1, groupBy = group.Id } };
            var version = path == "update" ? (await JsonOf(await _admin.GetAsync($"{Base}/records/{id}"))).GetProperty("rowVersion").GetString() : null;
            Arm();
            var res = path switch
            {
                "record" => await _sales.GetAsync($"{Base}/records/{id}"),
                "print" => await _sales.GetAsync($"{Base}/records/{id}/print/vg42"),
                "list" => await _sales.GetAsync($"{Base}/modules/{head}/records/paged?pagesSize=100"),
                "related" => await _sales.GetAsync($"{Base}/records/{target}/related/{peer.Id}/paged"),
                "board" => await _sales.PostAsJsonAsync($"{Base}/modules/{head}/board", board),
                "export" => await _sales.GetAsync($"{Base}/modules/{head}/export?format=csv"),
                "create" => await _sales.PostAsJsonAsync($"{Base}/modules/{head}/records",
                    new { values = new Dictionary<string, object> { [headTitle] = "另一張單", [peer.Key] = id } }),
                "update" => await _sales.PutAsJsonAsync($"{Base}/records/{id}", new { rowVersion = version, values = new Dictionary<string, object> { [group.Key] = "admin" } }),
                _ => throw new ArgumentOutOfRangeException(nameof(path), path, null)
            };
            return (res.StatusCode, await res.Content.ReadAsStringAsync());
        }

        var armed = false;
        void Arm()
        {
            if (!armed) return;
            var at = moment.Split(':');
            _app.HookBefore = at[0] == "before" ? [at[1]] : [];
            _app.HookMethods = at[0] == "before" ? [] : [at[^1]];
            _app.AnyCall = at[0] == "any";
            _app.AfterScopeCheck = (id, () =>
            {
                Change(id, "admin", new() { [headTitle] = secret + "表頭" }, secret + "表頭");
                Change(lineId, "admin", new() { [lineTitle] = secret + "明細" }, secret + "明細");
            });
        }

        var (before, seen) = await SendAsync();
        before.Should().BeOneOf([HttpStatusCode.OK, HttpStatusCode.Created], seen);
        seen.Should().Contain(old + "表頭", "對照：沒有人移走時讀得到");
        if (path is "record" or "print" or "update") seen.Should().Contain(old + "明細");

        armed = true;
        var (status, body) = await SendAsync();
        _app.AfterScopeCheck.Should().BeNull($"{path}：掛鉤要在 {moment} 觸發");
        body.Should().NotContain(old, $"{path}／{moment}").And.NotContain(secret, $"{path}／{moment}");
        if (path is "record" or "print" or "update") status.Should().Be(HttpStatusCode.NotFound, body);
        else if (path is not "create") status.Should().Be(HttpStatusCode.OK, body);
        else status.Should().Be(HttpStatusCode.Created, "驗證參照時那張單還在範圍內，移走後只是回應不顯示它的標題：" + body);
    }

    /// <summary>VG-46：業務有子表與中層明細模組自己的授權，沒有根表頭的讀取權：目錄不列那個明細目標，和存報表時的判斷一致。</summary>
    [Fact]
    public async Task VG46_Report_catalog_authorizes_a_detail_target_by_the_root_header()
    {
        var r = await SubLineRigAsync("all");
        async Task<(bool Field, bool Via)> CatalogAsync()
        {
            var body = JsonDocument.Parse(await Body(await _sales.GetAsync($"{Base}/reports/catalog/{r.Main}"), HttpStatusCode.OK)).RootElement;
            return (body.GetProperty("fields").EnumerateArray().Any(f => f.GetProperty("id").GetInt64() == r.Trace.Id),
                body.GetProperty("via").EnumerateArray().Any(v => v.GetProperty("targetKey").GetString() == r.Sub));
        }
        (await CatalogAsync()).Should().Be((true, true), "對照：讀得到根表頭");

        Db(db =>
        {
            var code = db.Set<Module>().Single(m => m.Key == r.Head).ProgramCode;
            db.Set<GroupProgramPrivilege>().Where(p => p.ProgramCode == code).ExecuteDelete();
        });
        (await CatalogAsync()).Should().Be((false, false), "沒有根表頭的讀取權");
    }

    /// <summary>VG-47：刪中層明細、刪整張表頭之後，資料庫裡沒有未刪除的子表列。</summary>
    [Theory]
    [InlineData("line")]
    [InlineData("head")]
    public async Task VG47_Deleting_an_upper_layer_leaves_no_live_sub_line(string what)
    {
        var r = await SubLineRigAsync("all", secondLine: true);
        SetRef(r.Row, r.Trace.Key, null);   // 追溯參照會擋下刪除，這裡只看上下層
        // 設計器建的明細欄位一律連帶刪除；子表的明細欄位是測試改出來的，補上同一個設定
        Db(db =>
        {
            var field = db.Set<Field>().Single(f => f.Id == r.SubLink.Id);
            field.Config = field.Config with { OnDelete = ReferenceOnDelete.Cascade };
        });
        var doc = await JsonOf(await _admin.GetAsync($"{Base}/records/{r.HeadId}"));
        var version = doc.GetProperty("rowVersion").GetString()!;
        var line = doc.GetProperty("details").GetProperty(r.Line).EnumerateArray().Single(l => l.GetProperty("id").GetInt64() == r.LineId);
        var res = what == "head"
            ? await _admin.DeleteAsync($"{Base}/records/{r.HeadId}?rowVersion={Uri.EscapeDataString(version)}")
            : await _admin.PutAsJsonAsync($"{Base}/records/{r.HeadId}", new
            {
                rowVersion = version, values = new Dictionary<string, object>(),
                details = new Dictionary<string, object[]>
                {
                    [r.Line] = [new Dictionary<string, object> { ["id"] = r.LineId, ["rowVersion"] = line.GetProperty("rowVersion").GetString()!, ["_delete"] = true }]
                }
            });
        res.IsSuccessStatusCode.Should().BeTrue(await res.Content.ReadAsStringAsync());

        var live = new List<long>();
        Db(db =>
        {
            var sub = db.Set<Module>().Single(m => m.Key == r.Sub).Id;
            var parents = db.Set<Record>().AsNoTracking().Where(x => !x.DeleteFlag).Select(x => x.Id).ToHashSet();
            var links = db.Set<RecordIndex>().AsNoTracking().Where(i => i.FieldId == r.SubLink.Id).ToDictionary(i => i.RecordId, i => long.Parse(i.RefKey!));
            var rows = db.Set<Record>().AsNoTracking().Where(x => x.ModuleId == sub && !x.DeleteFlag).Select(x => x.Id).ToList();
            rows.Where(id => !parents.Contains(links[id])).Should().BeEmpty("未刪除的子表列都有未刪除的上層");
            live.AddRange(rows);
        });
        live.Should().NotContain(r.SubId).And.HaveCount(what == "head" ? 0 : 1, "另一筆明細的子表列還在");
    }
}

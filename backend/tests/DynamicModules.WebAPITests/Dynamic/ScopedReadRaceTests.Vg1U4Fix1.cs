using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DynamicModules.Application.Common.Acting;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Common.Visibility;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Domain.ValueObjects;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using Record = DynamicModules.Domain.Entities.Dynamic.Record;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>vg1 U4 第二輪審查必修 1、2、3、5、8：每一項涵蓋同一條規則的各種情況。</summary>
public partial class ScopedReadRaceTests
{
    // ---- 必修 1：試算的範圍判斷與保存值是同一次查詢 ----

    /// <summary>
    /// 有沒有改挑，要和範圍判斷那一次查詢讀到的保存值比。掛鉤在第一次查到這一列之後，同時把根表頭移出讀者範圍、把保存的追溯改成另一筆：
    /// 回應要和沒改動時相同。挑選條件讀者看不到，所以「有改挑」是 403、「沒改挑」照常試算，兩個方向都驗。表頭、明細、子表各一次。
    /// </summary>
    [Theory]
    [InlineData("header", true)]
    [InlineData("header", false)]
    [InlineData("detail", true)]
    [InlineData("detail", false)]
    [InlineData("sub", true)]
    [InlineData("sub", false)]
    public async Task U4R2_Preview_compares_the_pick_with_the_value_read_by_the_scope_check(string layer, bool same)
    {
        var (r, _, line, _, lineTrace, own) = await ExportRigAsync("own", "own");
        var status = await AddField(_admin, r.Line, "enum");   // 子表列的上層是明細，挑選條件的「表頭」指它
        var option = (await JsonOf(await _admin.PostAsJsonAsync($"{Base}/fields/{status.Id}/options", new { label = Zh("可選"), color = (string?)null }))).GetProperty("id").GetInt64();
        foreach (var group in new[] { "sales", "inv-viewer" }) VisibilityTestKit.HideField(_app, status.Id, group);   // 兩個群組都看得到明細
        await GrantAsync(r.Main, "own");
        var subTrace = await AddField(_admin, r.Sub, "reference", new { refTarget = new { kind = "module", key = r.Head } });
        var ownSub = IdByTitle("自己的細項");
        foreach (var id in new[] { r.Trace.Id, IdOf(lineTrace), subTrace.Id })
            Db(db =>
            {
                var field = db.Set<Field>().Single(f => f.Id == id);
                field.Config = field.Config with
                {
                    RefTarget = new ReferenceTarget(ReferenceTarget.ModuleKind, r.Sub), Relation = ReferenceRelation.LineTrace,
                    LinePick = new LinePickConfig(new RefGuardConfig(status.Id, [option]), null)
                };
            });
        var (module, root, row, key) = layer switch
        {
            "header" => (r.Main, own, own, r.Trace.Key),
            "detail" => (line, own, LineOf(own), lineTrace),
            _ => (r.Sub, IdByTitle("自己的單"), ownSub, subTrace.Key),
        };
        SetOwner(root, Sales);
        // 被別的記錄指著的列會先被凍結擋下，看不出挑選條件
        if (layer == "sub") foreach (var (id, trace) in new[] { (own, r.Trace.Key), (LineOf(own), lineTrace) }) SetRef(id, trace, r.SubId);
        SetRef(row, key, r.SubId);
        var sent = same ? r.SubId : ownSub;
        var expected = same ? HttpStatusCode.OK : HttpStatusCode.Forbidden;
        async Task<string> PreviewAsync(HttpStatusCode status) => await Body(await _sales.PostAsJsonAsync($"{Base}/modules/{module}/rows/preview", new
        {
            values = new Dictionary<string, object?> { [key] = sent }, previous = new Dictionary<string, object?>(),
            headerValues = new Dictionary<string, object?>(), recordId = row
        }), status);
        await PreviewAsync(expected);   // 對照：沒有人同時改

        _app.HookMethods = [nameof(IRecordRepository.ListVisibleIdsAsync), nameof(IRecordRepository.ListInScopeAsync)];
        _app.AfterScopeCheck = (row, () =>
        {
            SetOwner(root, "admin");
            SetRef(row, key, same ? ownSub : r.SubId);
        });
        await PreviewAsync(expected);
        _app.AfterScopeCheck.Should().BeNull("掛鉤要在判斷範圍的那次查詢觸發");
        await PreviewAsync(HttpStatusCode.NotFound);   // 對照：移出範圍後就是找不到

        long LineOf(long header)
        {
            long id = 0;
            Db(db =>
            {
                var moduleId = db.Set<Module>().Single(m => m.Key == line).Id;
                id = db.Set<Record>().Where(x => x.ModuleId == moduleId).ToList().Single(x => x.ValuesJson.Contains($":{header}") || x.ValuesJson.Contains($"\"{header}\"")).Id;
            });
            return id;
        }
    }

    // ---- 必修 2：一般參照指向明細列 ----

    public static TheoryData<string, string, string, string> ReferencedLineCases()
    {
        var data = new TheoryData<string, string, string, string>();
        foreach (var target in new[] { "line", "sub" })
        {
            data.Add(target, "all", "live", "ok");
            data.Add(target, "own", "live", "ok");
            data.Add(target, "all", "rootDeleted", "missing");
            data.Add(target, "own", "rootOutOfScope", "restricted");
            data.Add(target, "all", "rootNoGrant", "restricted");
            data.Add(target, "all", "lineNoGrant", "restricted");
        }
        data.Add("sub", "all", "midDeleted", "missing");
        data.Add("sub", "all", "midWrongModule", "missing");
        return data;
    }

    /// <summary>
    /// 一般參照指向明細或子表列：要同時有那個模組自己的讀取授權，而且到根表頭的每一層都讀得到、在範圍內、未刪除。
    /// 列自己的建立者是業務也不算數。單筆、清單、匯出，以及刪除清單與事件結果用的一批標題，判準相同。
    /// </summary>
    [Theory]
    [MemberData(nameof(ReferencedLineCases))]
    public async Task U4R2_Title_of_a_referenced_line_needs_the_whole_chain(string target, string scope, string broken, string state)
    {
        var r = await SubLineRigAsync(scope);
        await GrantAsync(r.Main, "all", printExport: true);
        var (module, id, title) = target == "line" ? (r.Line, r.LineId, "中層明細") : (r.Sub, r.SubId, "子表列");
        var field = await PlainToAsync(r.Main, r.Head, module);
        SetRef(r.Row, field.Key, id);
        SetRef(r.Row, r.Trace.Key, null);   // 明細追溯也會帶出同一列的標題，清掉才看得出是一般參照帶的
        foreach (var row in new[] { r.LineId, r.SubId }) SetOwner(row, Sales);
        switch (broken)
        {
            case "rootNoGrant": RemovePrivileges(r.Head); break;
            case "lineNoGrant": RemovePrivileges(module); break;
            default: Break(r, broken); break;
        }

        var shown = state == "ok";
        var record = JsonDocument.Parse(await Body(await _sales.GetAsync($"{Base}/records/{r.Row}"), HttpStatusCode.OK)).RootElement;
        var page = JsonDocument.Parse(await Body(await _sales.GetAsync($"{Base}/modules/{r.Main}/records/paged?pagesSize=20"), HttpStatusCode.OK)).RootElement;
        foreach (var item in new[] { record, page.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("id").GetInt64() == r.Row) })
        {
            var reference = item.GetProperty("references").GetProperty(field.Key);
            reference.GetProperty("state").GetString().Should().Be(state, $"{target}／{scope}／{broken}");
            reference.ToString().Contains(title).Should().Be(shown);
        }
        (await Body(await _sales.GetAsync($"{Base}/modules/{r.Main}/export?format=csv"), HttpStatusCode.OK)).Contains(title).Should().Be(shown, "匯出");

        using var acting = ActingScope.Begin(Sales);
        using var services = _app.Services.CreateScope();
        var many = await services.ServiceProvider.GetRequiredService<IRecordGate>().FindManyAsync([id], default);
        many[id]?.Title.Should().Be(shown ? title : null);
        (many[id] is not null).Should().Be(shown);
    }

    /// <summary>匯出與列印：一般參照指向明細或子表列時，根表頭要同時在讀取與列印匯出的範圍內；完全沒有列印匯出權時只看讀取（T-26）。</summary>
    [Theory]
    [InlineData("line", "all", "own")]
    [InlineData("line", "own", "all")]
    [InlineData("line", "all", "all")]
    [InlineData("line", "all", "none")]
    [InlineData("sub", "all", "own")]
    [InlineData("sub", "own", "all")]
    [InlineData("sub", "all", "all")]
    public async Task U4R2_Exported_title_of_a_referenced_line_follows_both_scopes(string target, string read, string export)
    {
        var (r, _, _, _, _, own) = await ExportRigAsync(read, export);
        var (module, theirs, mine) = target == "line" ? (r.Line, "中層明細", "自己的中層") : (r.Sub, "子表列", "自己的細項");
        var field = await PlainToAsync(r.Main, r.Head, module);
        SetRef(r.Row, field.Key, target == "line" ? r.LineId : r.SubId);
        SetRef(own, field.Key, IdByTitle(mine));
        // 明細追溯也會帶出子表列的標題，清掉才看得出是一般參照帶的
        foreach (var row in new[] { r.Row, own }) SetRef(row, r.Trace.Key, null);
        (await _admin.PostAsJsonAsync($"{Base}/modules/{r.Main}/print-templates", new
        {
            key = "u4r2", name = Zh("單據"), body = $"<p>{{{{{field.Key}}}}}</p>", active = true
        })).StatusCode.Should().Be(HttpStatusCode.Created);

        (await Body(await _sales.GetAsync($"{Base}/records/{r.Row}"), HttpStatusCode.OK)).Contains(theirs).Should().Be(read == "all", "畫面只看讀取範圍");
        var csv = await Body(await _sales.GetAsync($"{Base}/modules/{r.Main}/export?format=csv"), HttpStatusCode.OK);
        var html = WebUtility.HtmlDecode(await Body(await _sales.GetAsync($"{Base}/records/{r.Row}/print/u4r2"), HttpStatusCode.OK)
            + await Body(await _sales.GetAsync($"{Base}/records/{own}/print/u4r2"), HttpStatusCode.OK));
        foreach (var text in new[] { csv, html })
        {
            text.Should().Contain(mine, "對照：自己的單據照常帶出");
            text.Contains(theirs).Should().Be(read == "all" && export != "own", text);
        }
    }

    /// <summary>主模組加一個一般參照，直接改成指向明細或子表模組（設計器不能建）。</summary>
    private async Task<(long Id, string Key)> PlainToAsync(string main, string head, string target)
    {
        var field = await AddField(_admin, main, "reference", new { refTarget = new { kind = "module", key = head } });
        Db(db =>
        {
            var plain = db.Set<Field>().Single(f => f.Id == field.Id);
            plain.Config = plain.Config with { RefTarget = new ReferenceTarget(ReferenceTarget.ModuleKind, target) };
        });
        return (field.Id, field.Key);
    }

    // ---- 必修 3：簽核臨時列印 ----

    /// <summary>
    /// 臨時授權只限待簽的那一筆：列印時它參照的其他記錄照列印匯出的範圍，不因為表頭走臨時授權就放寬。
    /// 表頭與明細列各有一般參照與明細追溯；畫面不受影響。
    /// </summary>
    [Theory]
    [InlineData("all", "own")]
    [InlineData("own", "all")]
    [InlineData("all", "all")]
    [InlineData("all", "none")]
    public async Task U4R2_Granted_print_keeps_referenced_titles_within_the_export_scope(string read, string export)
    {
        var (head, line, _, id, lineId) = await GrantedDocWithLineAsync(print: true);
        var (other, otherLine) = (await CreateModule(_admin), await CreateModule(_admin));
        await AddField(_admin, otherLine, "reference", new { refTarget = new { kind = "module", key = other }, relation = "detail" });
        foreach (var m in new[] { other, otherLine }) await Activate(_admin, m);
        await GrantAsync(other, "all", printExport: export != "none");
        SetActionScopes(other, read, export);
        var created = JsonDocument.Parse(await Body(await _admin.PostAsJsonAsync($"{Base}/modules/{other}/records", new
        {
            values = new Dictionary<string, object> { [await TitleKey(_admin, other)] = "別人的合約" },
            details = new Dictionary<string, object[]> { [otherLine] = [new { values = new Dictionary<string, object> { [await TitleKey(_admin, otherLine)] = "合約細項" } }] }
        }), HttpStatusCode.Created)).RootElement;
        var (otherId, otherLineId) = (created.GetProperty("id").GetInt64(), created.GetProperty("details").GetProperty(otherLine)[0].GetProperty("id").GetInt64());

        var keys = new List<string>();
        foreach (var (module, row) in new[] { (head, id), (line, lineId) })
        {
            var toOther = new { refTarget = new { kind = "module", key = other } };
            var (plain, trace) = (await AddField(_admin, module, "reference", toOther), await AddField(_admin, module, "reference", toOther));
            Db(db =>
            {
                var field = db.Set<Field>().Single(f => f.Id == trace.Id);
                field.Config = field.Config with { RefTarget = new ReferenceTarget(ReferenceTarget.ModuleKind, otherLine), Relation = ReferenceRelation.LineTrace };
            });
            SetRef(row, plain.Key, otherId);
            SetRef(row, trace.Key, otherLineId);
            keys.AddRange([plain.Key, trace.Key]);
        }
        (await _admin.PostAsJsonAsync($"{Base}/modules/{head}/print-templates", new
        {
            key = "grant-refs", name = Zh("簽核參照"), active = true,
            body = $"<p>{{{{{keys[0]}}}}}／{{{{{keys[1]}}}}}</p>{{{{#each {line}}}}}<p>列：{{{{{keys[2]}}}}}／{{{{{keys[3]}}}}}</p>{{{{/each}}}}"
        })).StatusCode.Should().Be(HttpStatusCode.Created);

        (await Body(await _sales.GetAsync($"{Base}/records/{id}"), HttpStatusCode.OK)).Should().Contain("別人的合約", "待簽的這一筆，畫面上的參照照樣顯示標題（使用者 2026-11-29 裁決）");
        var html = WebUtility.HtmlDecode(await Body(await _sales.GetAsync($"{Base}/records/{id}/print/grant-refs"), HttpStatusCode.OK));
        var shown = read == "all" && export != "own";
        (html.Split("合約細項").Length - 1).Should().Be(shown ? 2 : 0, "明細追溯在表頭與明細列各一個：" + html);
        (html.Split("別人的合約").Length - 1).Should().Be(shown ? 4 : 0, "一般參照兩個，追溯的標題也含來源表頭：" + html);
    }

    // ---- 必修 5：報表匯出共用一份授權；目標沒有列印匯出權就拒絕 ----

    /// <summary>
    /// 一次匯出只授權一次：第一次判斷某個模組之後，列印匯出權就被收回，這次匯出照第一次的結果做完（不能改走只看讀取範圍的退回），下一次才整張擋下。
    /// 主模組、帶出欄位的目標、只當分組標題的目標各一種。
    /// </summary>
    [Theory]
    [InlineData("main")]
    [InlineData("title")]
    [InlineData("via")]
    public async Task U4R2_Report_export_uses_one_authorization_per_module(string which)
    {
        var (r, plain, _, _, _, _) = await ExportRigAsync("all", "own");
        var id = which == "via"
            ? await SaveViaReportAsync(r, IdOf(plain), IdOf(await TitleKey(_admin, r.Head)))
            : await SavePlainReportAsync(r, IdOf(plain), filter: false);
        var module = which == "main" ? r.Main : r.Head;
        long moduleId = 0;
        Db(db => moduleId = db.Set<Module>().Single(m => m.Key == module).Id);

        _app.HookMethods = [nameof(IDynamicAccessGuard.AuthorizeAsync), nameof(IDynamicAccessGuard.AuthorizeReadAndExportAsync)];
        _app.AfterScopeCheck = (moduleId, () => Db(db =>
        {
            var code = db.Set<Module>().Single(m => m.Id == moduleId).ProgramCode;
            db.Set<GroupProgramPrivilege>().Where(p => p.ProgramCode == code).ExecuteUpdate(u => u.SetProperty(p => p.CanPrint, false));
        }));
        var texts = await SheetTextsAsync(await _sales.GetAsync($"{Base}/reports/{id}/export"));
        _app.AfterScopeCheck.Should().BeNull("掛鉤要在第一次授權那個模組時觸發");
        texts.Should().Contain("自己的單").And.NotContain("來源單");
        (await _sales.GetAsync($"{Base}/reports/{id}/export")).StatusCode.Should().Be(HttpStatusCode.Forbidden, "收回之後的下一次");
    }

    /// <summary>
    /// 報表用到的每個參照目標都要有列印匯出權，沒有就整張不給匯出，不走單據匯出的退回（T-26）；有的話標題照兩個範圍的交集。
    /// 直接列出參照欄位、經參照帶出對方的欄位各一種；報表頁的「可匯出」和實際匯出一致。帶出再往下一層由定義檢查擋下。
    /// </summary>
    [Theory]
    [InlineData(false, "all")]
    [InlineData(false, "own")]
    [InlineData(false, "none")]
    [InlineData(true, "all")]
    [InlineData(true, "own")]
    [InlineData(true, "none")]
    public async Task U4R2_Report_export_needs_the_export_grant_of_every_target(bool via, string export)
    {
        var (r, plain, _, _, _, _) = await ExportRigAsync("all", export);
        var id = via ? await SaveViaReportAsync(r, IdOf(plain), IdOf(await TitleKey(_admin, r.Head))) : await SavePlainReportAsync(r, IdOf(plain), filter: false);

        JsonDocument.Parse(await Body(await _sales.GetAsync($"{Base}/reports/{id}"), HttpStatusCode.OK)).RootElement
            .GetProperty("canExport").GetBoolean().Should().Be(export != "none");
        var res = await _sales.GetAsync($"{Base}/reports/{id}/export");
        if (export == "none") res.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        else (await SheetTextsAsync(res)).Contains("來源單").Should().Be(export == "all");
    }

    private static async Task<string> SheetTextsAsync(HttpResponseMessage res)
    {
        var bytes = await res.Content.ReadAsByteArrayAsync();
        res.StatusCode.Should().Be(HttpStatusCode.OK, System.Text.Encoding.UTF8.GetString(bytes));
        using var book = new ClosedXML.Excel.XLWorkbook(new MemoryStream(bytes));
        return string.Join('\n', book.Worksheets.SelectMany(w => w.CellsUsed()).Select(c => c.GetString()));
    }

    /// <summary>明細報表：主模組標題，加上經 <paramref name="viaId"/> 帶出目標的 <paramref name="fieldId"/>。</summary>
    private async Task<long> SaveViaReportAsync(SubRig r, long viaId, long fieldId)
    {
        var definition = new Dictionary<string, object?>
        {
            ["version"] = 1, ["mainModuleKey"] = r.Main, ["child"] = null,
            ["columns"] = new object[]
            {
                new { source = "main", fieldId = IdOf(r.MainTitle), viaFieldId = (long?)null }, new { source = "main", fieldId, viaFieldId = (long?)viaId }
            },
            ["groups"] = Array.Empty<object>(), ["measures"] = Array.Empty<object>(), ["filters"] = Array.Empty<object>(),
            ["primaryDateField"] = null, ["dateRange"] = null, ["sort"] = Array.Empty<object>(), ["viz"] = "table",
        };
        return JsonDocument.Parse(await Body(await _sales.PostAsJsonAsync($"{Base}/reports", new { name = "帶出欄位", definition }), HttpStatusCode.Created))
            .RootElement.GetProperty("id").GetInt64();
    }

    // ---- 必修 8：停用的參照欄位 ----

    /// <summary>
    /// 停用只是不再填，不是看不到：讀者有權看的停用參照欄位，單筆與清單照樣回值與 references（ok／restricted／missing）；
    /// 對讀者隱藏的欄位不論啟用或停用都沒有值也沒有 references。
    /// </summary>
    [Theory]
    [InlineData("ok", false)]
    [InlineData("restricted", false)]
    [InlineData("missing", false)]
    [InlineData("ok", true)]
    public async Task U4R2_Inactive_reference_fields_keep_their_value_and_reference(string state, bool hidden)
    {
        var r = await SubLineRigAsync("own");
        var field = await AddField(_admin, r.Main, "reference", new { refTarget = new { kind = "module", key = r.Head } });
        SetRef(r.Row, field.Key, r.HeadId);
        if (state == "restricted") SetOwner(r.HeadId, "admin");
        if (state == "missing") SoftDelete(r.HeadId);
        if (hidden) VisibilityTestKit.HideField(_app, field.Id, "sales");
        foreach (var status in new[] { FieldStatus.Active, FieldStatus.Inactive })
        {
            Db(db => db.Set<Field>().Single(f => f.Id == field.Id).Status = status);
            var record = JsonDocument.Parse(await Body(await _sales.GetAsync($"{Base}/records/{r.Row}"), HttpStatusCode.OK)).RootElement;
            var page = JsonDocument.Parse(await Body(await _sales.GetAsync($"{Base}/modules/{r.Main}/records/paged?pagesSize=20"), HttpStatusCode.OK)).RootElement;
            foreach (var item in new[] { record, page.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("id").GetInt64() == r.Row) })
            {
                item.GetProperty("values").TryGetProperty(field.Key, out _).Should().Be(!hidden, $"{status} 的值");
                item.GetProperty("references").TryGetProperty(field.Key, out var reference).Should().Be(!hidden, $"{status} 的 references：{item}");
                if (hidden) continue;
                reference.GetProperty("state").GetString().Should().Be(state, status.ToString());
                reference.ToString().Contains("來源單").Should().Be(state == "ok");
            }
        }
    }
}

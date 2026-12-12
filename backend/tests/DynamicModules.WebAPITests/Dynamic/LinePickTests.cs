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
/// 可手選的明細追溯（s2e 設計 §4.3；驗收 T-A1(2)(5) 設計器部分、T-A2、T-A3、T-A4）。夾具用與業務無關的模組：
/// 來源單（表頭：標題、狀態 草稿／已確認）＋來源明細（列次、標題、數量、類別 實物／服務）；工單（標題、order 唯讀參照來源單、
/// name 文字、note、pick 可手選追溯 → 來源明細，derive：明細的表頭 → order、明細標題 → name）；回報單（一般參照工單，凍結用）。
/// 設計器不能建可手選追溯，先建唯讀一般參照、再直接改庫（等同套件宣告的結果）。
/// </summary>
[Trait("Category", "Postgres")]
public class LinePickTests : IClassFixture<TestApp>
{
    private readonly TestApp _app;
    private readonly HttpClient _admin;

    public LinePickTests(TestApp app)
    {
        _app = app;
        _admin = app.AsUser("admin");
    }

    private sealed record Rig(
        string Src, string SrcLine, string Dst, string Report,
        long SrcStatusId, long Draft, long Confirmed, string SrcStatus, string SrcTitle,
        long LineParentId, long LineSeqId, long LineTitleId, string LineTitle, long LineQtyId, string LineQty, long KindId, string Kind, long Goods, long Service,
        long OrderId, string Order, long NameId, string Name, string Note, long PickId, string Pick, string DstTitle, string ReportRef, string ReportTitle);

    private static Dictionary<string, string> Zh(string s) => new() { ["zh-TW"] = s };
    private static long IdOf(string key) => long.Parse(key[2..]);

    private async Task<long> OptionAsync(long fieldId, string label) =>
        (await JsonOf(await _admin.PostAsJsonAsync($"{Base}/fields/{fieldId}/options", new { label = Zh(label), color = (string?)null })))
        .GetProperty("id").GetInt64();

    private void Db(Action<DynamicDbContext> change)
    {
        using var scope = _app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
        change(db);
        db.SaveForTests();
    }

    private async Task<Rig> SetupAsync(bool withWhere = true, bool withGuard = true)
    {
        var src = await CreateModule(_admin);
        var srcLine = await CreateModule(_admin);
        var dst = await CreateModule(_admin);
        var report = await CreateModule(_admin);
        var status = await AddField(_admin, src, "enum");
        var draft = await OptionAsync(status.Id, "草稿");
        var confirmed = await OptionAsync(status.Id, "已確認");
        var parent = await AddField(_admin, srcLine, "reference", new { refTarget = new { kind = "module", key = src }, relation = "detail" });
        var seq = await AddField(_admin, srcLine, "autonumber", new { format = "{0}", scope = "parent" });
        var qty = await AddField(_admin, srcLine, "decimal", new { scale = 2 });
        var kind = await AddField(_admin, srcLine, "enum");
        var goods = await OptionAsync(kind.Id, "實物");
        var service = await OptionAsync(kind.Id, "服務");
        var order = await AddField(_admin, dst, "reference", new { refTarget = new { kind = "module", key = src }, readOnly = true });
        var name = await AddField(_admin, dst, "text");
        var note = await AddField(_admin, dst, "text");
        var pick = await AddField(_admin, dst, "reference", new { refTarget = new { kind = "module", key = src }, readOnly = true });
        var reportRef = await AddField(_admin, report, "reference", new { refTarget = new { kind = "module", key = dst } });
        foreach (var m in new[] { src, srcLine, dst, report }) await Activate(_admin, m);
        foreach (var m in new[] { src, srcLine, dst, report }) _app.GrantBusinessGroups(m);
        var lineTitle = await TitleKey(_admin, srcLine);
        Db(db =>
        {
            var field = db.Set<Field>().Single(f => f.Id == pick.Id);
            field.Config = field.Config with
            {
                ReadOnly = false, ShowInList = true,
                RefTarget = new ReferenceTarget(ReferenceTarget.ModuleKind, srcLine), Relation = ReferenceRelation.LineTrace,
                LinePick = new LinePickConfig(withGuard ? new RefGuardConfig(status.Id, [confirmed]) : null,
                    withWhere ? new ConversionLineWhere(null, kind.Id, [goods]) : null, [qty.Id, kind.Id]),
                Derive = [new FillMapping(parent.Id, order.Id), new FillMapping(IdOf(lineTitle), name.Id)]
            };
        });
        return new Rig(src, srcLine, dst, report, status.Id, draft, confirmed, status.Key, await TitleKey(_admin, src),
            parent.Id, seq.Id, IdOf(lineTitle), lineTitle, qty.Id, qty.Key, kind.Id, kind.Key, goods, service,
            order.Id, order.Key, name.Id, name.Key, note.Key, pick.Id, pick.Key, await TitleKey(_admin, dst), reportRef.Key, await TitleKey(_admin, report));
    }

    private sealed record Head(long Id, long[] Lines);

    /// <summary>來源單：每列 (標題, 數量, 是否實物)。</summary>
    private async Task<Head> SourceAsync(Rig r, string title, long status, HttpClient? client = null, params (string Title, decimal Qty, bool Goods)[] lines)
    {
        var res = await (client ?? _admin).PostAsJsonAsync($"{Base}/modules/{r.Src}/records", new
        {
            values = new Dictionary<string, object> { [r.SrcTitle] = title, [r.SrcStatus] = $"opt_{status}" },
            details = new Dictionary<string, object[]>
            {
                [r.SrcLine] = lines.Select(l => (object)new
                {
                    values = new Dictionary<string, object> { [r.LineTitle] = l.Title, [r.LineQty] = l.Qty, [r.Kind] = $"opt_{(l.Goods ? r.Goods : r.Service)}" }
                }).ToArray()
            }
        });
        res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
        var body = await JsonOf(res);
        return new Head(body.GetProperty("id").GetInt64(),
            body.GetProperty("details").GetProperty(r.SrcLine).EnumerateArray().Select(x => x.GetProperty("id").GetInt64()).OrderBy(x => x).ToArray());
    }

    private async Task<JsonElement> GetAsync(long id) => await JsonOf(await _admin.GetAsync($"{Base}/records/{id}"));

    private Task<HttpResponseMessage> NewDstAsync(Rig r, Dictionary<string, object?> values, HttpClient? client = null) =>
        (client ?? _admin).PostAsJsonAsync($"{Base}/modules/{r.Dst}/records",
            new { values = new Dictionary<string, object?>(values) { [r.DstTitle] = "WO" } });

    private async Task<HttpResponseMessage> PutDstAsync(long id, Dictionary<string, object?> values, HttpClient? client = null)
    {
        var rec = await GetAsync(id);
        return await (client ?? _admin).PutAsJsonAsync($"{Base}/records/{id}", new { values, rowVersion = rec.GetProperty("rowVersion").GetString() });
    }

    private static async Task<long> CreatedAsync(HttpResponseMessage res)
    {
        res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
        return (await JsonOf(res)).GetProperty("id").GetInt64();
    }

    private static async Task<string> StatusAsync(HttpResponseMessage res, HttpStatusCode code)
    {
        var body = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(code, body);
        return body;
    }

    private static string? RefKey(JsonElement rec, string key) =>
        rec.GetProperty("values").TryGetProperty(key, out var v) && v.ValueKind != JsonValueKind.Null
            ? (v.ValueKind == JsonValueKind.Object ? v.GetProperty("key").GetString() : v.ToString()) : null;

    private static string? Text(JsonElement rec, string key) =>
        rec.GetProperty("values").TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private async Task<JsonElement> OptionsAsync(Rig r, string query = "", HttpClient? client = null)
    {
        var res = await (client ?? _admin).GetAsync($"{Base}/fields/{r.PickId}/line-options{query}");
        await StatusAsync(res, HttpStatusCode.OK);
        return await JsonOf(res);
    }

    [Fact]
    public async Task Options_OnlyConfirmedGoodsLines_WithLabelTotalAndPickerFields()
    {
        // T-A2：H1 已確認（第 2 列是服務）、H3 草稿 → 只回 H1 第 1 列
        var r = await SetupAsync();
        var h1 = await SourceAsync(r, "SO-A1", r.Confirmed, null, ("齒輪箱", 5, true), ("安裝服務", 1, false));
        await SourceAsync(r, "SO-A3", r.Draft, null, ("軸承", 2, true));

        var page = await OptionsAsync(r);
        page.GetProperty("total").GetInt32().Should().Be(1);
        var item = page.GetProperty("items")[0];
        item.GetProperty("id").GetString().Should().Be(h1.Lines[0].ToString());
        item.GetProperty("headerId").GetString().Should().Be(h1.Id.ToString());
        item.GetProperty("label").GetString().Should().Be("SO-A1 #1 · 齒輪箱");
        var fields = item.GetProperty("fields");
        fields.GetProperty(r.LineQty).GetString().Should().Be("5");   // 走查 W2：小數去尾零，和明細表格一致
        fields.GetProperty(r.Kind).GetString().Should().Be("實物");

        (await OptionsAsync(r, "?keyword=齒輪")).GetProperty("total").GetInt32().Should().Be(1);
        (await OptionsAsync(r, "?keyword=SO-A1")).GetProperty("total").GetInt32().Should().Be(1);
        (await OptionsAsync(r, "?keyword=不存在")).GetProperty("total").GetInt32().Should().Be(0);
    }

    [Fact]
    public async Task Options_HeaderModuleNotReadable_NothingListed()   // T-A2 H4：操作者對表頭模組沒有 Read → 不列（審查 M5）
    {
        var r = await SetupAsync();
        await SourceAsync(r, "SO-H4", r.Confirmed, null, ("齒輪箱", 5, true));
        var sales = _app.AsUser("sales01");
        (await OptionsAsync(r, "", sales)).GetProperty("total").GetInt32().Should().Be(1);
        Db(db =>
        {
            var code = db.Set<Module>().Single(m => m.Key == r.Src).ProgramCode;
            db.Set<GroupProgramPrivilege>().RemoveRange(db.Set<GroupProgramPrivilege>().Where(p => p.ProgramCode == code
                && db.Set<PermissionGroup>().Any(g => g.Id == p.GroupId && g.Key != "mis")));
        });
        var page = await OptionsAsync(r, "", sales);
        page.GetProperty("total").GetInt32().Should().Be(0);
        page.GetProperty("items").GetArrayLength().Should().Be(0);
    }

    [Fact]
    public async Task Options_OutOfScopeHeader_HiddenPickerField_NotListed()
    {
        // T-A2：H2 不在操作者資料範圍；看不到的 pickerFields 不出現
        var r = await SetupAsync();
        var sales = _app.AsUser("sales01");
        Db(db =>
        {
            foreach (var group in db.Set<PermissionGroup>().Where(g => g.Key != "mis").ToList())
            {
                foreach (var m in db.Set<Module>().Where(m => m.Key == r.Src || m.Key == r.SrcLine).ToList())
                    db.Set<ModuleDataScope>().Add(new ModuleDataScope { ModuleId = m.Id, GroupId = group.Id, Scope = DataScope.Own });
                db.Set<FieldPermission>().Add(new FieldPermission { GroupId = group.Id, FieldId = r.LineQtyId, Access = FieldAccess.Hidden });
            }
        });
        await SourceAsync(r, "SO-B1", r.Confirmed, sales, ("齒輪箱", 5, true));
        var h2 = await SourceAsync(r, "SO-B2", r.Confirmed, null, ("齒輪箱", 3, true));

        var page = await OptionsAsync(r, "", sales);
        page.GetProperty("total").GetInt32().Should().Be(1);
        var fields = page.GetProperty("items")[0].GetProperty("fields");
        fields.TryGetProperty(r.LineQty, out _).Should().BeFalse();
        fields.GetProperty(r.Kind).GetString().Should().Be("實物");

        // T-A3：直接寫入 H2 的列 → 400
        (await StatusAsync(await NewDstAsync(r, new() { [r.Pick] = h2.Lines[0] }, sales), HttpStatusCode.BadRequest))
            .Should().Contain("這一列不能選為");
        // admin 看得到 H2
        (await OptionsAsync(r)).GetProperty("total").GetInt32().Should().Be(2);
    }

    /// <summary>
    /// hr1b 審查 r2 建議：來源單以人員欄位為資料範圍依據、本人範圍（兩張都由管理員建立），明細經表頭判斷：
    /// 只列人員是自己的那張的明細，另一張的明細不出現、直接寫入也擋下。
    /// </summary>
    [Fact]
    public async Task Options_SubjectPersonScope_ListsOnlyLinesOfHeadersInScope()
    {
        var r = await SetupAsync();
        var person = await AddField(_admin, r.Src, "user");
        (await _admin.PutAsJsonAsync($"{Base}/modules/{r.Src}/subject", new { personFieldId = person.Id })).EnsureSuccessStatusCode();
        Db(db =>
        {
            foreach (var group in db.Set<PermissionGroup>().Where(g => g.Key != "mis").ToList())
                foreach (var m in db.Set<Module>().Where(m => m.Key == r.Src || m.Key == r.SrcLine).ToList())
                    db.Set<ModuleDataScope>().Add(new ModuleDataScope { ModuleId = m.Id, GroupId = group.Id, Scope = DataScope.Own });
        });
        async Task<long> HeadAsync(string title, string owner)
        {
            var res = await _admin.PostAsJsonAsync($"{Base}/modules/{r.Src}/records", new
            {
                values = new Dictionary<string, object> { [r.SrcTitle] = title, [r.SrcStatus] = $"opt_{r.Confirmed}", [person.Key] = owner },
                details = new Dictionary<string, object[]>
                {
                    [r.SrcLine] = [new { values = new Dictionary<string, object> { [r.LineTitle] = "齒輪箱", [r.LineQty] = 2, [r.Kind] = $"opt_{r.Goods}" } }]
                }
            });
            res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
            return (await JsonOf(res)).GetProperty("details").GetProperty(r.SrcLine)[0].GetProperty("id").GetInt64();
        }
        var visibleLine = await HeadAsync("SO-S1", "sales01");
        var hiddenLine = await HeadAsync("SO-S2", "sales03");
        var sales = _app.AsUser("sales01");

        var page = await OptionsAsync(r, "", sales);
        page.GetProperty("total").GetInt32().Should().Be(1);
        page.GetProperty("items")[0].GetProperty("label").GetString().Should().StartWith("SO-S1");
        page.GetRawText().Should().NotContain("SO-S2");
        (await StatusAsync(await NewDstAsync(r, new() { [r.Pick] = hiddenLine }, sales), HttpStatusCode.BadRequest))
            .Should().Contain("這一列不能選為");
        await StatusAsync(await NewDstAsync(r, new() { [r.Pick] = visibleLine }, sales), HttpStatusCode.Created);
        (await OptionsAsync(r)).GetProperty("total").GetInt32().Should().Be(2, "管理員兩張都看得到");
    }

    [Fact]
    public async Task Options_Paging_SizeCappedAt50_DefaultIs20()
    {
        var r = await SetupAsync();
        await SourceAsync(r, "SO-P", r.Confirmed, null, Enumerable.Range(1, 60).Select(i => ($"品{i:00}", 1m, true)).ToArray());
        (await OptionsAsync(r)).GetProperty("items").GetArrayLength().Should().Be(20);
        var p2 = await OptionsAsync(r, "?size=50&page=2");
        p2.GetProperty("items").GetArrayLength().Should().Be(10);
        p2.GetProperty("total").GetInt32().Should().Be(60);
        p2.GetProperty("items")[0].GetProperty("label").GetString().Should().StartWith("SO-P #51 ·");
        (await OptionsAsync(r, "?size=80")).GetProperty("items").GetArrayLength().Should().Be(50);
    }

    /// <summary>§4.3：填寫表單的挑選器走挑選端點；schema 給可手選追溯欄位 pickUrl（fields/{id}/line-options）並標 linePick。</summary>
    [Fact]
    public async Task Schema_PickUrlPointsToLineOptions()
    {
        var r = await SetupAsync();
        var schema = await JsonOf(await _admin.GetAsync($"{Base}/modules/{r.Dst}/schema"));
        var field = schema.GetProperty("blocks").EnumerateArray().SelectMany(b => b.GetProperty("fields").EnumerateArray())
            .Single(f => f.GetProperty("key").GetString() == r.Pick);
        var reference = field.GetProperty("reference");
        reference.GetProperty("pickUrl").GetString().Should().Be($"/fields/{r.PickId}/line-options");
        reference.GetProperty("linePick").GetBoolean().Should().BeTrue();
    }

    [Fact]
    public async Task Options_NonPickField_404_NoAddOrEdit_403_LightOnDetail_404()
    {
        var r = await SetupAsync();
        (await _admin.GetAsync($"{Base}/fields/{r.NameId}/line-options")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        Db(db =>
        {
            var code = db.Set<Module>().Single(m => m.Key == r.Dst).ProgramCode;
            foreach (var p in db.Set<GroupProgramPrivilege>().Where(p => p.ProgramCode == code).ToList())
            {
                p.CanAdd = false;
                p.CanEdit = false;
            }
        });
        (await _app.AsUser("sales01").GetAsync($"{Base}/fields/{r.PickId}/line-options")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await _admin.GetAsync($"{Base}/modules/{r.SrcLine}/records/light")).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Options_TitleHidden_LineExcludedAndWrite400()
    {
        // T-A2：表頭或明細的標題欄位看不到 → 該列不出現、寫入 400（不退成只顯示列次）
        foreach (var hideHeader in new[] { true, false })
        {
            var r = await SetupAsync();
            var h1 = await SourceAsync(r, "SO-T1", r.Confirmed, null, ("齒輪箱", 5, true));
            Db(db =>
            {
                foreach (var group in db.Set<PermissionGroup>().Where(g => g.Key != "mis").ToList())
                    db.Set<FieldPermission>().Add(new FieldPermission
                    {
                        GroupId = group.Id, FieldId = hideHeader ? IdOf(r.SrcTitle) : r.LineTitleId, Access = FieldAccess.Hidden
                    });
            });
            var sales = _app.AsUser("sales01");
            (await OptionsAsync(r, "", sales)).GetProperty("total").GetInt32().Should().Be(0);
            (await StatusAsync(await NewDstAsync(r, new() { [r.Pick] = h1.Lines[0] }, sales), HttpStatusCode.BadRequest))
                .Should().Contain("這一列不能選為");
        }
    }

    [Fact]
    public async Task Write_NotSelectableLines_400_SelectableDerives_ThenUnchangedNotRevalidated()
    {
        // T-A3、T-A4(1)
        var r = await SetupAsync();
        var h1 = await SourceAsync(r, "SO-W1", r.Confirmed, null, ("齒輪箱", 5, true), ("安裝服務", 1, false));
        var h3 = await SourceAsync(r, "SO-W3", r.Draft, null, ("軸承", 2, true));
        var gone = await SourceAsync(r, "SO-W9", r.Confirmed, null, ("刪除", 1, true));
        var del = await GetAsync(gone.Id);
        (await _admin.DeleteAsync($"{Base}/records/{gone.Id}?rowVersion={del.GetProperty("rowVersion").GetString()}")).StatusCode.Should().Be(HttpStatusCode.OK);

        foreach (var bad in new[] { h1.Lines[1], h3.Lines[0], gone.Lines[0], 999999L })
            await StatusAsync(await NewDstAsync(r, new() { [r.Pick] = bad }), HttpStatusCode.BadRequest);

        var wo = await CreatedAsync(await NewDstAsync(r, new() { [r.Pick] = h1.Lines[0], [r.Name] = "別的品名" }));
        var rec = await GetAsync(wo);
        RefKey(rec, r.Order).Should().Be(h1.Id.ToString());
        Text(rec, r.Name).Should().Be("齒輪箱", "推得覆蓋送來的值（T-A4(7)）");

        // 來源轉成草稿（不再符合挑選條件），改工單其他欄位照常成功
        var src = await GetAsync(h1.Id);
        (await _admin.PutAsJsonAsync($"{Base}/records/{h1.Id}", new
        {
            values = new Dictionary<string, object> { [r.SrcStatus] = $"opt_{r.Draft}" }, rowVersion = src.GetProperty("rowVersion").GetString()
        })).StatusCode.Should().Be(HttpStatusCode.OK);
        await StatusAsync(await PutDstAsync(wo, new() { [r.Note] = "改備註", [r.Pick] = h1.Lines[0], [r.Name] = "齒輪箱" }), HttpStatusCode.OK);
    }

    [Fact]
    public async Task Derive_TraceNotWritable_SentValueIgnored_NoDerive()   // 審查 M1：規則唯讀、欄位權限唯讀各一
    {
        var r = await SetupAsync();
        var h1 = await SourceAsync(r, "SO-M1", r.Confirmed, null, ("齒輪箱", 5, true), ("馬達", 2, true));
        var wo = await CreatedAsync(await NewDstAsync(r, new() { [r.Pick] = h1.Lines[0] }));

        // 規則唯讀：備註有值時追溯唯讀；改選另一列 → 追溯照唯讀忽略，order／name 不能被推得改掉
        (await _admin.PutAsJsonAsync($"{Base}/modules/{r.Dst}/rules", new
        {
            rules = new object[] { new { kind = "readOnly", targets = new[] { $"field:{r.PickId}" }, active = true, condition = new { field = IdOf(r.Note), op = "isNotEmpty" } } }
        })).StatusCode.Should().Be(HttpStatusCode.OK);
        await StatusAsync(await PutDstAsync(wo, new() { [r.Note] = "鎖住" }), HttpStatusCode.OK);
        await StatusAsync(await PutDstAsync(wo, new() { [r.Pick] = h1.Lines[1] }), HttpStatusCode.OK);
        var rec = await GetAsync(wo);
        RefKey(rec, r.Pick).Should().Be(h1.Lines[0].ToString());
        Text(rec, r.Name).Should().Be("齒輪箱");
        await StatusAsync(await PutDstAsync(wo, new() { [r.Pick] = null }), HttpStatusCode.OK);
        RefKey(await GetAsync(wo), r.Order).Should().Be(h1.Id.ToString(), "清空也照唯讀忽略");

        // 欄位權限唯讀：受限欄位一般業務不可寫
        (await _admin.PutAsJsonAsync($"{Base}/modules/{r.Dst}/rules", new { rules = Array.Empty<object>() })).StatusCode.Should().Be(HttpStatusCode.OK);
        using (var scope = _app.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DynamicModules.Domain.Data.DynamicDbContext>();
            db.Set<DynamicModules.Domain.Entities.Dynamic.Field>().Single(f => f.Id == r.PickId).VisibilityRestricted = true;
            db.SaveForTests();
        }
        await StatusAsync(await PutDstAsync(wo, new() { [r.Pick] = h1.Lines[1] }, _app.AsUser("sales01")), HttpStatusCode.OK);
        rec = await GetAsync(wo);
        RefKey(rec, r.Pick).Should().Be(h1.Lines[0].ToString());
        Text(rec, r.Name).Should().Be("齒輪箱");
    }

    [Fact]
    public async Task Derive_TraceNotWritable_OnCreate_SentValueIgnored_NoDerive()   // 審查 M1：新增路徑（RecordCreator）也不繞過可寫性
    {
        var r = await SetupAsync();
        var h1 = await SourceAsync(r, "SO-M1C", r.Confirmed, null, ("齒輪箱", 5, true));
        Db(db => db.Set<Field>().Single(f => f.Id == r.PickId).VisibilityRestricted = true);
        var wo = await CreatedAsync(await NewDstAsync(r, new() { [r.Pick] = h1.Lines[0] }, _app.AsUser("sales01")));
        var rec = await GetAsync(wo);
        RefKey(rec, r.Pick).Should().BeNull("受限欄位對一般業務不可寫，送來的追溯值忽略");
        RefKey(rec, r.Order).Should().BeNull("沒有追溯就沒有推得");
        Text(rec, r.Name).Should().BeNullOrEmpty();
    }

    [Fact]
    public async Task Derive_TraceNotWritable_OnDetailRow_SentValueIgnored_NoDerive()   // 審查 M1：明細列路徑（DetailWriter）也不繞過可寫性
    {
        var r = await SetupAsync();
        var h1 = await SourceAsync(r, "SO-M1D", r.Confirmed, null, ("齒輪箱", 5, true));
        var dstLine = await CreateModule(_admin);
        var parent = await AddField(_admin, dstLine, "reference", new { refTarget = new { kind = "module", key = r.Dst }, relation = "detail" });
        var name = await AddField(_admin, dstLine, "text");
        var pick = await AddField(_admin, dstLine, "reference", new { refTarget = new { kind = "module", key = r.Src }, readOnly = true });
        await Activate(_admin, dstLine);
        _app.GrantBusinessGroups(dstLine);
        Db(db =>
        {
            var f = db.Set<Field>().Single(x => x.Id == pick.Id);
            f.VisibilityRestricted = true;
            f.Config = f.Config with
            {
                ReadOnly = false, RefTarget = new ReferenceTarget(ReferenceTarget.ModuleKind, r.SrcLine), Relation = ReferenceRelation.LineTrace,
                LinePick = new LinePickConfig(null, null), Derive = [new FillMapping(r.LineTitleId, name.Id)]
            };
        });
        var lineTitleKey = await TitleKey(_admin, dstLine);
        var res = await _app.AsUser("sales01").PostAsJsonAsync($"{Base}/modules/{r.Dst}/records", new
        {
            values = new Dictionary<string, object?> { [r.DstTitle] = "WO" },
            details = new Dictionary<string, object[]> { [dstLine] = [new { values = new Dictionary<string, object?> { [lineTitleKey] = "L1", [pick.Key] = h1.Lines[0] } }] }
        });
        var woId = await CreatedAsync(res);
        var row = (await GetAsync(woId)).GetProperty("details").GetProperty(dstLine)[0];
        var values = row.GetProperty("values");
        (values.TryGetProperty(pick.Key, out var p) ? p.ToString() : "").Should().NotContain(h1.Lines[0].ToString(), "受限欄位不可寫，追溯值忽略");
        (values.TryGetProperty(name.Key, out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() : null).Should().BeNullOrEmpty("沒有追溯就沒有推得");
    }

    [Fact]
    public async Task Derive_LockedWhileUnchanged_Reselect_Clear_Backorder()
    {
        var r = await SetupAsync();
        var h1 = await SourceAsync(r, "SO-D1", r.Confirmed, null, ("齒輪箱", 5, true), ("馬達", 2, true));
        var wo = await CreatedAsync(await NewDstAsync(r, new() { [r.Pick] = h1.Lines[0] }));

        // (2) 追溯沒變時送不同的 to → 400
        (await StatusAsync(await PutDstAsync(wo, new() { [r.Name] = "亂改" }), HttpStatusCode.BadRequest)).Should().Contain("帶入，不能修改");
        await StatusAsync(await PutDstAsync(wo, new() { [r.Name] = "齒輪箱", [r.Note] = "備註" }), HttpStatusCode.OK);

        // (3)(8) 改選另一列，請求還帶著舊列的 name → 重新推得
        await StatusAsync(await PutDstAsync(wo, new() { [r.Pick] = h1.Lines[1], [r.Name] = "齒輪箱" }), HttpStatusCode.OK);
        Text(await GetAsync(wo), r.Name).Should().Be("馬達");

        // (4) 清空：唯讀的 order 清空、可編輯的 name 保留，之後可改
        await StatusAsync(await PutDstAsync(wo, new() { [r.Pick] = null }), HttpStatusCode.OK);
        var rec = await GetAsync(wo);
        RefKey(rec, r.Order).Should().BeNull();
        Text(rec, r.Name).Should().Be("馬達");
        await StatusAsync(await PutDstAsync(wo, new() { [r.Name] = "自訂" }), HttpStatusCode.OK);

        // (5) 備庫送 order → 丟掉
        var backorder = await CreatedAsync(await NewDstAsync(r, new() { [r.Order] = h1.Id, [r.Name] = "備庫" }));
        RefKey(await GetAsync(backorder), r.Order).Should().BeNull();
    }

    [Fact]
    public async Task Frozen_AfterOtherModuleReferences_409()
    {
        // T-A4(6)
        var r = await SetupAsync();
        var h1 = await SourceAsync(r, "SO-F1", r.Confirmed, null, ("齒輪箱", 5, true), ("馬達", 2, true));
        var wo = await CreatedAsync(await NewDstAsync(r, new() { [r.Pick] = h1.Lines[0] }));
        var backorder = await CreatedAsync(await NewDstAsync(r, new() { [r.Name] = "備庫" }));
        foreach (var target in new[] { wo, backorder })
            await CreatedAsync(await _admin.PostAsJsonAsync($"{Base}/modules/{r.Report}/records",
                new { values = new Dictionary<string, object> { [r.ReportTitle] = "R", [r.ReportRef] = target } }));

        (await StatusAsync(await PutDstAsync(wo, new() { [r.Pick] = h1.Lines[1] }), HttpStatusCode.Conflict)).Should().Contain("不能再改");
        await StatusAsync(await PutDstAsync(wo, new() { [r.Pick] = null }), HttpStatusCode.Conflict);
        await StatusAsync(await PutDstAsync(backorder, new() { [r.Pick] = h1.Lines[0] }), HttpStatusCode.Conflict);
        await StatusAsync(await PutDstAsync(wo, new() { [r.Note] = "照常" }), HttpStatusCode.OK);
    }

    [Fact]
    public async Task DependencyBroken_FromInactive400_WhereInactiveExcluded_PickerInactiveSkipped()
    {
        // T-A4(9)
        var r = await SetupAsync();
        var h1 = await SourceAsync(r, "SO-X1", r.Confirmed, null, ("齒輪箱", 5, true));
        Db(db => db.Set<Field>().Single(f => f.Id == r.LineQtyId).Status = FieldStatus.Inactive);
        var page = await OptionsAsync(r);
        page.GetProperty("total").GetInt32().Should().Be(1);
        page.GetProperty("items")[0].GetProperty("fields").TryGetProperty(r.LineQty, out _).Should().BeFalse();

        Db(db => db.Set<Field>().Single(f => f.Id == r.LineTitleId).Status = FieldStatus.Inactive);
        (await StatusAsync(await NewDstAsync(r, new() { [r.Pick] = h1.Lines[0] }), HttpStatusCode.BadRequest)).Should().Contain("帶入設定已失效");
        Db(db => db.Set<Field>().Single(f => f.Id == r.LineTitleId).Status = FieldStatus.Active);

        Db(db => db.Set<Field>().Single(f => f.Id == r.KindId).Status = FieldStatus.Inactive);
        (await OptionsAsync(r)).GetProperty("total").GetInt32().Should().Be(0);
        (await StatusAsync(await NewDstAsync(r, new() { [r.Pick] = h1.Lines[0] }), HttpStatusCode.BadRequest)).Should().Contain("這一列不能選為");
    }

    private async Task<HttpResponseMessage> DesignerPutAsync(long fieldId, Func<JsonElement, object> config)
    {
        using var scope = _app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
        var field = db.Set<Field>().Single(f => f.Id == fieldId);
        var json = JsonSerializer.SerializeToElement(field.Config, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        return await _admin.PutAsJsonAsync($"{Base}/fields/{fieldId}", new
        {
            type = "reference", label = Zh("來源明細"), config = config(json), blockId = field.BlockId
        });
    }

    private static Dictionary<string, JsonElement> Without(JsonElement config, params string[] keys) =>
        config.EnumerateObject().Where(p => !keys.Contains(p.Name)).ToDictionary(p => p.Name, p => p.Value);

    [Fact]
    public async Task Designer_KeepsWhenOmitted_RejectsChangeAndReadOnly()
    {
        // T-A1(5)
        var r = await SetupAsync();
        await StatusAsync(await DesignerPutAsync(r.PickId, c => Without(c, "linePick", "derive")), HttpStatusCode.OK);
        Db(db => db.Set<Field>().Single(f => f.Id == r.PickId).Config.LinePick.Should().NotBeNull());
        await StatusAsync(await DesignerPutAsync(r.PickId, c => c), HttpStatusCode.OK);

        (await StatusAsync(await DesignerPutAsync(r.PickId, c => new Dictionary<string, JsonElement>(Without(c, "derive"))
            { ["derive"] = JsonSerializer.SerializeToElement(Array.Empty<object>()) }), HttpStatusCode.BadRequest))
            .Should().Contain("可手選的來源明細與帶入設定由積木包定義");
        (await StatusAsync(await DesignerPutAsync(r.PickId, c => new Dictionary<string, JsonElement>(Without(c, "readOnly"))
            { ["readOnly"] = JsonSerializer.SerializeToElement(true) }), HttpStatusCode.BadRequest))
            .Should().Contain("可手選的來源明細與帶入設定由積木包定義");
        (await StatusAsync(await DesignerPutAsync(r.PickId, c => new Dictionary<string, JsonElement>(Without(c, "linePick"))
            { ["linePick"] = JsonSerializer.SerializeToElement(new { pickerFieldIds = new[] { r.LineQtyId } }) }), HttpStatusCode.BadRequest))
            .Should().Contain("可手選的來源明細與帶入設定由積木包定義");
    }

    [Fact]
    public async Task SystemKeyWrite_IgnoresScopeButKeepsHeaderGuard()
    {
        // T-A3：系統身分寫入（直接呼叫寫入服務帶系統鍵）不看範圍，仍驗 headerGuard
        var r = await SetupAsync();
        var h2 = await SourceAsync(r, "SO-S2", r.Confirmed, null, ("齒輪箱", 5, true));
        var h3 = await SourceAsync(r, "SO-S3", r.Draft, null, ("軸承", 2, true));
        Db(db =>
        {
            foreach (var group in db.Set<PermissionGroup>().Where(g => g.Key != "mis").ToList())
                foreach (var m in db.Set<Module>().Where(m => m.Key == r.Src || m.Key == r.SrcLine).ToList())
                    db.Set<ModuleDataScope>().Add(new ModuleDataScope { ModuleId = m.Id, GroupId = group.Id, Scope = DataScope.Own });
        });

        async Task<DynamicModules.Application.Common.ServiceResult> SystemCreateAsync(long lineId)
        {
            using var scope = _app.Services.CreateScope();
            var sp = scope.ServiceProvider;
            var mediator = sp.GetRequiredService<MediatR.IMediator>();
            using var acting = DynamicModules.Application.Common.Acting.ActingScope.Begin("sales01");
            return await mediator.Send(new DynamicModules.Application.Dynamic.RecordService.Commands.CreateRecord.CreateRecordRequest(
                r.Dst, new Dictionary<string, JsonElement?>
                {
                    [r.DstTitle] = JsonSerializer.SerializeToElement("WO-S"), [r.Pick] = JsonSerializer.SerializeToElement(lineId)
                }, SystemKeys: new HashSet<string> { r.Pick }));
        }
        (await SystemCreateAsync(h2.Lines[0])).IsSuccess.Should().BeTrue();
        (await SystemCreateAsync(h3.Lines[0])).IsSuccess.Should().BeFalse();
    }
    [Fact]
    public async Task MirrorReversal_PickNotRevalidated()   // T-A3 鏡像沖銷不重驗挑選條件（審查 M5，替既有實作補測）
    {
        var r = await SetupAsync();
        var draft = await SourceAsync(r, "SO-M1", r.Draft, null, ("軸承", 2, true));   // headerGuard 不符：一般寫入會 400
        async Task<DynamicModules.Application.Common.ServiceResult> SystemCreateAsync(bool mirrors)
        {
            using var scope = _app.Services.CreateScope();
            var mediator = scope.ServiceProvider.GetRequiredService<MediatR.IMediator>();
            using var acting = DynamicModules.Application.Common.Acting.ActingScope.Begin("admin");
            return await mediator.Send(new DynamicModules.Application.Dynamic.RecordService.Commands.CreateRecord.CreateRecordRequest(
                r.Dst, new Dictionary<string, JsonElement?>
                {
                    [r.DstTitle] = JsonSerializer.SerializeToElement("WO-M"), [r.Pick] = JsonSerializer.SerializeToElement(draft.Lines[0])
                }, SystemKeys: new HashSet<string> { r.Pick }, Mirrors: mirrors));
        }
        (await SystemCreateAsync(mirrors: false)).IsSuccess.Should().BeFalse();
        var mirrored = await SystemCreateAsync(mirrors: true);
        mirrored.IsSuccess.Should().BeTrue(string.Join("；", mirrored.Errors.SelectMany(e => e.Value)));
    }
}

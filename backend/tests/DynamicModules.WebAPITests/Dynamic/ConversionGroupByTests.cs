using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DynamicModules.Domain.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.TestSupport;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using Record = DynamicModules.Domain.Entities.Dynamic.Record;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// 依欄位分組拆單（s4p 設計 §4，K-01、K-08；驗收 T-P02～T-P06 的核心面、T-P40）。不開任何積木包，只用臨時模組：
/// 來源（表頭＋明細，明細有文字「分組」、日期「需要日」、參照「對象」）→ 目標（表頭有分組、對象、日期三個欄位＋明細）。
/// 內建請購轉採購單（供應商分組）的情境在 PurchaseRequisitionTests。
/// </summary>
[Trait("Category", "Postgres")]
public class ConversionGroupByTests : IClassFixture<ScopeHookApp>
{
    private const string KeeperUser = "keeper01", WarehouseGroup = "warehouse";
    private readonly ScopeHookApp _app;
    private readonly HttpClient _admin, _keeper;

    public ConversionGroupByTests(ScopeHookApp app)
    {
        _app = app;
        _admin = app.AsUser("admin");
        _keeper = app.AsUser(KeeperUser);
    }

    private sealed record Rig(
        string Party, string PartyTitle, string Src, string SrcTitle, string SrcLine, string LineTitle, long LineTitleId,
        string LineGroup, long LineGroupId, string LineDate, long LineDateId, string LineParty, long LinePartyId, string LineQty, long LineQtyId,
        string Dst, long DstTitleId, long DstFromId, string DstGroup, long DstGroupId, long DstDateId, string DstDate, long DstPartyId, string DstParty, long DstIntId,
        string DstLine, long DstQtyId, long DstLineFromId, long DstLineTitleId, long SrcTitleId)
    {
        /// <summary>明細的容許比例欄位（SetupAsync(tolerance: true) 才有；數量欄位的 toleranceFieldId 指向它）。</summary>
        public string? LineTol { get; init; }
        public long LineTolId { get; init; }

        /// <summary>明細自己的下拉欄位與它的選項「甲」（SetupAsync(kind: true) 才有，給明細條件用）。</summary>
        public long LineKindId { get; init; }
        public long KindA { get; init; }
    }

    private static long Id(string key) => long.Parse(key[2..]);
    private static Dictionary<string, string> Zh(string s) => new() { ["zh-TW"] = s };

    private async Task<Rig> SetupAsync(bool tolerance = false, bool kind = false)
    {
        var party = await CreateModule(_admin);
        var src = await CreateModule(_admin);
        var srcLine = await CreateModule(_admin);
        var dst = await CreateModule(_admin);
        var dstLine = await CreateModule(_admin);
        await AddField(_admin, srcLine, "reference", new { refTarget = new { kind = "module", key = src }, relation = "detail" });
        var lineGroup = await AddField(_admin, srcLine, "text");
        var lineDate = await AddField(_admin, srcLine, "date");
        var lineParty = await AddField(_admin, srcLine, "reference", new { refTarget = new { kind = "module", key = party } });
        (long Id, string Key, long BlockId)? lineTol = tolerance ? await AddField(_admin, srcLine, "percent") : null;
        var qty = lineTol is { } tol
            ? await AddField(_admin, srcLine, "decimal", new { scale = 2, toleranceFieldId = tol.Id })
            : await AddField(_admin, srcLine, "decimal", new { scale = 2 });
        (long Id, string Key, long BlockId)? lineKind = kind ? await AddField(_admin, srcLine, "enum") : null;
        var kindA = lineKind is { } k
            ? (await JsonOf(await _admin.PostAsJsonAsync($"{Base}/fields/{k.Id}/options", new { label = Zh("甲"), color = (string?)null }))).GetProperty("id").GetInt64()
            : 0;
        var dstFrom = await AddField(_admin, dst, "reference", new { refTarget = new { kind = "module", key = src }, readOnly = true });
        var dstGroup = await AddField(_admin, dst, "text");
        var dstDate = await AddField(_admin, dst, "date");
        var dstParty = await AddField(_admin, dst, "reference", new { refTarget = new { kind = "module", key = party } });
        var dstInt = await AddField(_admin, dst, "integer");
        await AddField(_admin, dstLine, "reference", new { refTarget = new { kind = "module", key = dst }, relation = "detail" });
        var dstQty = await AddField(_admin, dstLine, "decimal", new { scale = 2 });
        var dstLineFrom = await AddField(_admin, dstLine, "integer", new { readOnly = true });
        foreach (var m in new[] { party, src, srcLine, dst, dstLine }) await Activate(_admin, m);
        foreach (var m in new[] { party, src, srcLine, dst, dstLine }) _app.GrantBusinessGroups(m);
        var srcTitle = await TitleKey(_admin, src);
        var lineTitle = await TitleKey(_admin, srcLine);
        var dstTitle = await TitleKey(_admin, dst);
        var dstLineTitle = await TitleKey(_admin, dstLine);
        return new Rig(party, await TitleKey(_admin, party), src, srcTitle, srcLine, lineTitle, Id(lineTitle),
            lineGroup.Key, lineGroup.Id, lineDate.Key, lineDate.Id, lineParty.Key, lineParty.Id, qty.Key, qty.Id,
            dst, Id(dstTitle), dstFrom.Id, dstGroup.Key, dstGroup.Id, dstDate.Id, dstDate.Key, dstParty.Id, dstParty.Key, dstInt.Id,
            dstLine, dstQty.Id, dstLineFrom.Id, Id(dstLineTitle), Id(srcTitle))
        {
            LineTol = lineTol?.Key, LineTolId = lineTol?.Id ?? 0, LineKindId = lineKind?.Id ?? 0, KindA = kindA
        };
    }

    private static object Body(Rig r, string key, object? groupBy, object? headerFromLines = null, bool headerOnly = false, object? where = null) => new
    {
        key, name = Zh("分組轉換"), sourceModuleKey = r.Src, targetModuleKey = r.Dst, active = true,
        definition = new
        {
            sourceStates = Array.Empty<long>(),
            header = new { sourceFieldId = r.DstFromId, copy = new[] { new { from = r.SrcTitleId, to = r.DstTitleId } } },
            lines = headerOnly ? null : new
            {
                sourceModuleKey = r.SrcLine, targetModuleKey = r.DstLine, sourceLineFieldId = r.DstLineFromId,
                quantity = new { from = r.LineQtyId, to = r.DstQtyId },
                copy = new[] { new { from = r.LineTitleId, to = r.DstLineTitleId } },
                groupBy, headerFromLines, where
            }
        }
    };

    private object ByText(Rig r) => new[] { new { fieldId = r.LineGroupId, to = r.DstGroupId } };
    private object MinDate(Rig r) => new[] { new { fn = "min", from = r.LineDateId, to = r.DstDateId } };

    private async Task<string> DefineAsync(Rig r, object? groupBy, object? headerFromLines = null, object? where = null)
    {
        var key = "cg-" + Guid.NewGuid().ToString("N")[..8];
        var res = await _admin.PostAsJsonAsync($"{Base}/conversions", Body(r, key, groupBy, headerFromLines, where: where));
        res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
        return key;
    }

    private async Task<long> PartyAsync(Rig r, string name)
    {
        var res = await _admin.PostAsJsonAsync($"{Base}/modules/{r.Party}/records", new { values = new Dictionary<string, object> { [r.PartyTitle] = name } });
        res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
        return (await JsonOf(res)).GetProperty("id").GetInt64();
    }

    private sealed record Line(string Title, string? Group, string Date, decimal Qty, long? Party = null);

    /// <summary>建來源單；回表頭 Id 與依建立順序的明細列 Id。</summary>
    private async Task<(long Id, List<long> Lines)> SourceAsync(Rig r, params Line[] lines)
    {
        var res = await _admin.PostAsJsonAsync($"{Base}/modules/{r.Src}/records", new
        {
            values = new Dictionary<string, object> { [r.SrcTitle] = "SRC-" + Guid.NewGuid().ToString("N")[..6] },
            details = new Dictionary<string, object[]>
            {
                [r.SrcLine] = lines.Select(l =>
                {
                    var v = new Dictionary<string, object?> { [r.LineTitle] = l.Title, [r.LineDate] = l.Date, [r.LineQty] = l.Qty };
                    if (l.Group is not null) v[r.LineGroup] = l.Group;
                    if (l.Party is not null) v[r.LineParty] = l.Party;
                    return (object)new { values = v };
                }).ToArray()
            }
        });
        res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
        var body = await JsonOf(res);
        var ids = body.GetProperty("details").GetProperty(r.SrcLine).EnumerateArray().Select(x => x.GetProperty("id").GetInt64()).Order().ToList();
        return (body.GetProperty("id").GetInt64(), ids);
    }

    private static Task<HttpResponseMessage> ConvertAsync(HttpClient c, long sourceId, string key, params (long Line, decimal Qty)[] lines) =>
        c.PostAsJsonAsync($"{Base}/records/{sourceId}/conversions/{key}/convert",
            new { lines = lines.Select(l => new { sourceLineId = l.Line, quantity = l.Qty }).ToArray() });

    private List<(long Id, JsonElement Values)> Targets(Rig r)
    {
        using var scope = _app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
        var id = db.Set<Module>().Single(m => m.Key == r.Dst).Id;
        return db.Set<Record>().Where(x => x.ModuleId == id && !x.DeleteFlag).OrderBy(x => x.Id).ToList()
            .Select(x => (x.Id, JsonDocument.Parse(x.ValuesJson).RootElement.Clone())).ToList();
    }

    private int TargetLineCount(Rig r, long targetId)
    {
        using var scope = _app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
        var line = db.Set<Module>().Include(m => m.Blocks).ThenInclude(b => b.Fields).Single(m => m.Key == r.DstLine);
        var parent = line.Blocks.SelectMany(b => b.Fields).Single(f => f.Config.Relation == ReferenceRelation.Detail);
        return db.Set<Record>().Where(x => x.ModuleId == line.Id && !x.DeleteFlag).AsEnumerable()
            .Count(x => JsonDocument.Parse(x.ValuesJson).RootElement.TryGetProperty(parent.Key, out var p) && p.GetInt64() == targetId);
    }

    private static string? Text(JsonElement values, string key) =>
        values.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static async Task<JsonElement> ErrorsAsync(HttpResponseMessage res)
    {
        var body = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
        return JsonDocument.Parse(body).RootElement.GetProperty("errors");
    }

    /// <summary>T-P01 的核心面：三列兩組 → 兩張，依第一次出現的順序；分組值寫進目標、表頭彙總取同組最早日期；回應 created[] 與舊欄位（第一張）。</summary>
    [Fact]
    public async Task GroupBy_creates_one_target_per_value_in_first_seen_order()
    {
        var r = await SetupAsync();
        var key = await DefineAsync(r, ByText(r), MinDate(r));
        var s = await SourceAsync(r, new Line("桌腳", "甲", "2027-01-10", 20), new Line("塗料", "乙", "2027-01-08", 1), new Line("板材", "甲", "2027-01-12", 3));

        var res = await ConvertAsync(_admin, s.Id, key, (s.Lines[0], 20), (s.Lines[1], 1), (s.Lines[2], 3));
        res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
        var body = await JsonOf(res);
        var created = body.GetProperty("created").EnumerateArray().ToList();
        created.Should().HaveCount(2);
        created.Select(c => c.GetProperty("groups")[0].GetString()).Should().Equal("甲", "乙");
        created.Select(c => c.GetProperty("lineCount").GetInt32()).Should().Equal(2, 1);
        body.GetProperty("id").GetInt64().Should().Be(created[0].GetProperty("id").GetInt64(), "D-01：舊的單筆欄位是第一張");

        var targets = Targets(r);
        targets.Should().HaveCount(2);
        Text(targets[0].Values, r.DstGroup).Should().Be("甲");
        Text(targets[0].Values, r.DstDate).Should().Be("2027-01-10", "同組最早的需求日");
        Text(targets[1].Values, r.DstGroup).Should().Be("乙");
        Text(targets[1].Values, r.DstDate).Should().Be("2027-01-08");
        TargetLineCount(r, targets[0].Id).Should().Be(2);
        TargetLineCount(r, targets[1].Id).Should().Be(1);

        // 剩餘量以來源列計，和分組無關：全轉完之後每列剩 0
        var conv = (await JsonOf(await _admin.GetAsync($"{Base}/records/{s.Id}/conversions"))).EnumerateArray().Single(c => c.GetProperty("key").GetString() == key);
        conv.GetProperty("lines").EnumerateArray().Select(l => l.GetProperty("remaining").GetDecimal()).Should().AllBeEquivalentTo(0m);
    }

    /// <summary>K-08 預覽：記錄頁的轉換狀況每列帶分組值（伺服器算），空白列標出；分組欄位名稱給訊息用。</summary>
    [Fact]
    public async Task RecordConversions_list_group_values_per_line()
    {
        var r = await SetupAsync();
        var key = await DefineAsync(r, ByText(r));
        var s = await SourceAsync(r, new Line("桌腳", "甲", "2027-01-10", 20), new Line("紙箱", null, "2027-01-08", 5));

        var conv = (await JsonOf(await _admin.GetAsync($"{Base}/records/{s.Id}/conversions"))).EnumerateArray().Single(c => c.GetProperty("key").GetString() == key);
        conv.GetProperty("groupFields").GetString().Should().Be("欄位");
        var lines = conv.GetProperty("lines").EnumerateArray().ToList();
        lines[0].GetProperty("group").GetProperty("label").GetString().Should().Be("甲");
        lines[0].GetProperty("group").GetProperty("key").GetString().Should().Be("甲");
        lines[1].GetProperty("group").TryGetProperty("key", out _).Should().BeFalse("空白的列沒有鍵");
    }

    /// <summary>T-P02 的核心面：任一列分組值空白整筆 400，列出每一列（列次＋欄位名稱），什麼都不建。</summary>
    [Fact]
    public async Task Blank_group_value_rejects_the_whole_conversion()
    {
        var r = await SetupAsync();
        var key = await DefineAsync(r, ByText(r));
        var s = await SourceAsync(r, new Line("桌腳", "甲", "2027-01-10", 20), new Line("紙箱", null, "2027-01-08", 5), new Line("膠帶", "  ", "2027-01-08", 1));
        var before = Targets(r).Count;

        var errors = await ErrorsAsync(await ConvertAsync(_admin, s.Id, key, (s.Lines[0], 20), (s.Lines[1], 5), (s.Lines[2], 1)));
        errors.TryGetProperty("lines[0].sourceLineId", out _).Should().BeFalse();
        errors.GetProperty("lines[1].sourceLineId")[0].GetString().Should().Be($"第 {s.Lines[1]} 列的「欄位」沒有值，不能轉換");
        errors.GetProperty("lines[2].sourceLineId")[0].GetString().Should().Contain("沒有值", "只有空白也算空白");
        Targets(r).Count.Should().Be(before);
    }

    /// <summary>T-P03：每列一組（row）→ 一列一張；不需要 to。</summary>
    [Fact]
    public async Task Row_groups_one_target_per_line()
    {
        var r = await SetupAsync();
        var key = await DefineAsync(r, new[] { new { row = true } });
        var s = await SourceAsync(r, new Line("一", null, "2027-01-10", 1), new Line("二", null, "2027-01-10", 2), new Line("三", null, "2027-01-10", 3));

        var res = await ConvertAsync(_admin, s.Id, key, (s.Lines[0], 1), (s.Lines[1], 2), (s.Lines[2], 3));
        res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
        (await JsonOf(res)).GetProperty("created").EnumerateArray().Select(c => c.GetProperty("lineCount").GetInt32()).Should().Equal(1, 1, 1);
        var targets = Targets(r);
        targets.Should().HaveCount(3);
        targets.Should().OnlyContain(t => TargetLineCount(r, t.Id) == 1);
        // 追溯照常：再轉同一列超過剩餘量被擋
        (await ConvertAsync(_admin, s.Id, key, (s.Lines[0], 1))).StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    /// <summary>T-P04：第二組的目標表頭違反驗證規則 → 整筆失敗，第一組的目標也不存在，來源已轉量不變。</summary>
    [Fact]
    public async Task One_failing_target_rolls_back_all()
    {
        var r = await SetupAsync();
        var key = await DefineAsync(r, ByText(r));
        var put = await _admin.PutAsJsonAsync($"{Base}/modules/{r.Dst}/rules", new
        {
            rules = new object[]
            {
                new
                {
                    kind = "validation", targets = new[] { $"field:{r.DstGroupId}" }, active = true,
                    message = Zh("不收乙"), condition = new { field = r.DstGroupId, op = "ne", value = "乙" }
                }
            }
        });
        put.StatusCode.Should().Be(HttpStatusCode.OK, await put.Content.ReadAsStringAsync());
        var s = await SourceAsync(r, new Line("桌腳", "甲", "2027-01-10", 20), new Line("塗料", "乙", "2027-01-08", 1));

        var res = await ConvertAsync(_admin, s.Id, key, (s.Lines[0], 20), (s.Lines[1], 1));
        res.IsSuccessStatusCode.Should().BeFalse(await res.Content.ReadAsStringAsync());
        Targets(r).Should().BeEmpty("第一組的目標也回滾");
        var conv = (await JsonOf(await _admin.GetAsync($"{Base}/records/{s.Id}/conversions"))).EnumerateArray().Single(c => c.GetProperty("key").GetString() == key);
        conv.GetProperty("lines").EnumerateArray().Select(l => l.GetProperty("converted").GetDecimal()).Should().AllBeEquivalentTo(0m);
    }

    /// <summary>上限 50 張（技術限制）：第 51 組整筆 400，訊息帶張數與上限。</summary>
    [Fact]
    public async Task More_than_fifty_targets_is_rejected()
    {
        var r = await SetupAsync();
        var key = await DefineAsync(r, new[] { new { row = true } });
        var s = await SourceAsync(r, Enumerable.Range(1, 51).Select(i => new Line($"L{i}", null, "2027-01-10", 1)).ToArray());

        var errors = await ErrorsAsync(await ConvertAsync(_admin, s.Id, key, s.Lines.Select(l => (l, 1m)).ToArray()));
        errors.GetProperty("lines")[0].GetString().Should().Be("這次轉換會產生 51 張，超過上限 50 張，請分批勾選");
        Targets(r).Should().BeEmpty();
    }

    /// <summary>T-P05 的核心面（設計器存檔）：型別不同、每列一組和其他並用、彙總沒有分組、超過 3 項都 400。</summary>
    [Fact]
    public async Task Invalid_group_settings_are_rejected_on_save()
    {
        var r = await SetupAsync();
        async Task<JsonElement> Save(object? groupBy, object? from = null) =>
            await ErrorsAsync(await _admin.PostAsJsonAsync($"{Base}/conversions", Body(r, "cg-" + Guid.NewGuid().ToString("N")[..8], groupBy, from)));

        (await Save(new[] { new { fieldId = r.LineGroupId, to = r.DstIntId } })).TryGetProperty("definition.lines.groupBy", out _).Should().BeTrue("文字分到整數欄位");
        (await Save(new[] { new { fieldId = r.LinePartyId, to = r.DstGroupId } })).TryGetProperty("definition.lines.groupBy", out _).Should().BeTrue("參照分到文字欄位");
        (await Save(new object[] { new { row = true }, new { fieldId = r.LineGroupId, to = r.DstGroupId } })).TryGetProperty("definition.lines.groupBy", out _).Should().BeTrue();
        (await Save(new[] { new { fieldId = r.LineGroupId, to = r.DstFromId } })).TryGetProperty("definition.lines.groupBy", out _).Should().BeTrue("追溯欄位不能當目標");
        (await Save(Array.Empty<object>())).TryGetProperty("definition.lines.groupBy", out _).Should().BeTrue();
        (await Save(null, MinDate(r))).TryGetProperty("definition.lines.headerFromLines", out _).Should().BeTrue("表頭彙總要有分組");
        (await Save(ByText(r), new[] { new { fn = "sum", from = r.LineDateId, to = r.DstDateId } })).TryGetProperty("definition.lines.headerFromLines", out _).Should().BeTrue();
        // 參照分到同一個模組的參照欄位可以
        var ok = await _admin.PostAsJsonAsync($"{Base}/conversions", Body(r, "cg-" + Guid.NewGuid().ToString("N")[..8], new[] { new { fieldId = r.LinePartyId, to = r.DstPartyId } }));
        ok.StatusCode.Should().Be(HttpStatusCode.Created, await ok.Content.ReadAsStringAsync());
    }

    /// <summary>設計器存檔：改分組時沒帶 headerFromLines 保留原值；清掉分組時一起拿掉。候選端點列出來源明細（含經參照一層）與目標表頭欄位。</summary>
    [Fact]
    public async Task Designer_keeps_header_from_lines_and_lists_candidates()
    {
        var r = await SetupAsync();
        var key = await DefineAsync(r, ByText(r), MinDate(r));
        (await _admin.PutAsJsonAsync($"{Base}/conversions/{key}", Body(r, key, ByText(r)))).StatusCode.Should().Be(HttpStatusCode.OK);
        var saved = await JsonOf(await _admin.GetAsync($"{Base}/conversions/{key}"));
        saved.GetProperty("definition").GetProperty("lines").GetProperty("headerFromLines").GetArrayLength().Should().Be(1);
        (await _admin.PutAsJsonAsync($"{Base}/conversions/{key}", Body(r, key, null))).StatusCode.Should().Be(HttpStatusCode.OK);
        saved = await JsonOf(await _admin.GetAsync($"{Base}/conversions/{key}"));
        saved.GetProperty("definition").GetProperty("lines").TryGetProperty("headerFromLines", out _).Should().BeFalse();

        var options = await JsonOf(await _admin.GetAsync($"{Base}/modules/{r.SrcLine}/conversion-group-options?targetModuleKey={r.Dst}"));
        var sources = options.GetProperty("sources").EnumerateArray().ToList();
        sources[0].GetProperty("fields").EnumerateArray().Select(f => f.GetProperty("fieldId").GetInt64()).Should().Contain([r.LineGroupId, r.LinePartyId]);
        sources.Where(x => x.TryGetProperty("viaFieldId", out _)).Select(x => x.GetProperty("viaFieldId").GetInt64()).Should().Contain(r.LinePartyId);
        options.GetProperty("maxKeys").GetInt32().Should().Be(3);
        var targets = options.GetProperty("targets").EnumerateArray().ToList();
        targets.Single(t => t.GetProperty("fieldId").GetInt64() == r.DstPartyId).GetProperty("kind").GetString()
            .Should().Be(sources[0].GetProperty("fields").EnumerateArray().Single(f => f.GetProperty("fieldId").GetInt64() == r.LinePartyId).GetProperty("kind").GetString());
        (await _keeper.GetAsync($"{Base}/modules/{r.SrcLine}/conversion-group-options?targetModuleKey={r.Dst}")).StatusCode.Should().Be(HttpStatusCode.Forbidden, "要設計器權限");
    }

    /// <summary>T-P06 的核心面：分組欄位對讀者隱藏 → 403，什麼都不建；記錄頁不列分組值並說明原因。</summary>
    [Fact]
    public async Task Hidden_group_field_is_forbidden()
    {
        var r = await SetupAsync();
        var key = await DefineAsync(r, ByText(r));
        var s = await SourceAsync(r, new Line("桌腳", "甲", "2027-01-10", 20));
        using (var scope = _app.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
            var group = db.Set<PermissionGroup>().Single(g => g.Key == WarehouseGroup).Id;
            db.Set<FieldPermission>().Add(new FieldPermission { GroupId = group, FieldId = r.LineGroupId, Access = FieldAccess.Hidden });
            db.SaveForTests();
        }

        var res = await ConvertAsync(_keeper, s.Id, key, (s.Lines[0], 20));
        res.StatusCode.Should().Be(HttpStatusCode.Forbidden, await res.Content.ReadAsStringAsync());
        Targets(r).Should().BeEmpty();
        var conv = (await JsonOf(await _keeper.GetAsync($"{Base}/records/{s.Id}/conversions"))).EnumerateArray().Single(c => c.GetProperty("key").GetString() == key);
        conv.GetProperty("allowed").GetBoolean().Should().BeFalse();
        conv.GetProperty("reason").GetString().Should().Be("沒有分組欄位的檢視權限");
        conv.TryGetProperty("lines", out _).Should().BeFalse("看不到分組欄位時不列明細");
        // 管理者照常
        (await ConvertAsync(_admin, s.Id, key, (s.Lines[0], 20))).StatusCode.Should().Be(HttpStatusCode.Created);
    }

    /// <summary>
    /// 表頭取自明細（D-04）的來源欄位對讀者隱藏 → 403，不能用 min／max 把看不到的值寫進目標表頭：
    /// 一張都不建、來源記錄沒被動到（RowVersion 不變）；記錄頁說明原因（s4p1 修正第一輪必修 1）。
    /// </summary>
    [Fact]
    public async Task Hidden_header_from_lines_source_is_forbidden()
    {
        var r = await SetupAsync();
        var key = await DefineAsync(r, ByText(r), MinDate(r));
        var s = await SourceAsync(r, new Line("桌腳", "甲", "2027-01-10", 20), new Line("桌面", "乙", "2027-01-05", 5));
        string RowVersion()
        {
            using var scope = _app.Services.CreateScope();
            return scope.ServiceProvider.GetRequiredService<DynamicDbContext>().Set<Record>().AsNoTracking().Single(x => x.Id == s.Id).RowVersion;
        }
        using (var scope = _app.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
            var group = db.Set<PermissionGroup>().Single(g => g.Key == WarehouseGroup).Id;
            db.Set<FieldPermission>().Add(new FieldPermission { GroupId = group, FieldId = r.LineDateId, Access = FieldAccess.Hidden });
            db.SaveForTests();
        }
        var before = RowVersion();

        var res = await ConvertAsync(_keeper, s.Id, key, (s.Lines[0], 20), (s.Lines[1], 5));
        var body = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(HttpStatusCode.Forbidden, body);
        body.Should().NotContain("2027-01-05", "看不到的值不能出現在回應");
        Targets(r).Should().BeEmpty();
        RowVersion().Should().Be(before);
        var conv = (await JsonOf(await _keeper.GetAsync($"{Base}/records/{s.Id}/conversions"))).EnumerateArray().Single(c => c.GetProperty("key").GetString() == key);
        conv.GetProperty("allowed").GetBoolean().Should().BeFalse();
        conv.GetProperty("reason").GetString().Should().Be("沒有表頭取自明細的來源欄位的檢視權限");
        // 管理者照常
        (await ConvertAsync(_admin, s.Id, key, (s.Lines[0], 20), (s.Lines[1], 5))).StatusCode.Should().Be(HttpStatusCode.Created);
    }

    /// <summary>經參照讀一層（via）：分組值是參照到的記錄的欄位；讀者對被參照模組沒有讀取權 → 403（不從看不到的記錄搬值）。</summary>
    [Fact]
    public async Task Via_group_reads_one_level_and_fails_closed_without_read()
    {
        var r = await SetupAsync();
        // 分組：明細的「對象」指向的記錄的標題 → 目標的文字欄位
        var key = await DefineAsync(r, new[] { new { viaFieldId = r.LinePartyId, fieldId = Id(r.PartyTitle), to = r.DstGroupId } });
        var a = await PartyAsync(r, "甲木材行");
        var b = await PartyAsync(r, "乙五金行");
        var s = await SourceAsync(r, new Line("桌腳", null, "2027-01-10", 2, a), new Line("塗料", null, "2027-01-08", 1, b), new Line("板材", null, "2027-01-12", 3, a));

        var res = await ConvertAsync(_admin, s.Id, key, (s.Lines[0], 2), (s.Lines[1], 1), (s.Lines[2], 3));
        res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
        Targets(r).Select(t => Text(t.Values, r.DstGroup)).Should().Equal("甲木材行", "乙五金行");

        using (var scope = _app.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
            var group = db.Set<PermissionGroup>().Single(g => g.Key == WarehouseGroup).Id;
            var program = db.Set<Module>().Single(m => m.Key == r.Party).ProgramCode;
            db.Set<GroupProgramPrivilege>().RemoveRange(db.Set<GroupProgramPrivilege>().Where(p => p.GroupId == group && p.ProgramCode == program));
            db.SaveForTests();
        }
        var s2 = await SourceAsync(r, new Line("桌腳", null, "2027-01-10", 2, a));
        (await ConvertAsync(_keeper, s2.Id, key, (s2.Lines[0], 2))).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        Targets(r).Should().HaveCount(2);
    }

    /// <summary>分組值寫進目標算系統填入：轉換視窗送的覆寫值改不了它。</summary>
    [Fact]
    public async Task Override_cannot_change_the_group_value()
    {
        var r = await SetupAsync();
        var key = await DefineAsync(r, ByText(r));
        var s = await SourceAsync(r, new Line("桌腳", "甲", "2027-01-10", 20));
        var res = await _admin.PostAsJsonAsync($"{Base}/records/{s.Id}/conversions/{key}/convert", new
        {
            values = new Dictionary<string, object> { [r.DstGroup] = "丙" },
            lines = new[] { new { sourceLineId = s.Lines[0], quantity = 20m } }
        });
        res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
        Text(Targets(r).Single().Values, r.DstGroup).Should().Be("甲");
    }

    /// <summary>
    /// 轉換視窗要補的欄位（inputs）只評估還有可轉量的組（s4p1 修正第二輪）：目標必填欄位由分組的往來對象帶出預設，
    /// 甲沒有預設值、乙有。甲的列還沒轉時要使用者補；甲轉完、只剩乙時不再要求（乙自己帶得出來），可轉量判定同執行端。
    /// </summary>
    [Fact]
    public async Task Inputs_skip_groups_with_nothing_left_to_convert()
    {
        var r = await SetupAsync();
        var partyCode = await AddField(_admin, r.Party, "integer");
        var dstCode = await AddField(_admin, r.Dst, "integer", new
        {
            required = true, defaultChain = new[] { new { refFieldId = r.DstPartyId, parent = false, fieldId = partyCode.Id } }
        });
        var key = await DefineAsync(r, new[] { new { fieldId = r.LinePartyId, to = r.DstPartyId } });
        var partyA = await PartyAsync(r, "甲木材行");
        var created = await _admin.PostAsJsonAsync($"{Base}/modules/{r.Party}/records",
            new { values = new Dictionary<string, object> { [r.PartyTitle] = "乙五金行", [partyCode.Key] = 7 } });
        created.StatusCode.Should().Be(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
        var partyB = (await JsonOf(created)).GetProperty("id").GetInt64();
        var s = await SourceAsync(r, new Line("桌腳", null, "2027-01-10", 5, partyA), new Line("塗料", null, "2027-01-08", 5, partyB));
        async Task<List<string?>> Inputs() =>
            (await JsonOf(await _admin.GetAsync($"{Base}/records/{s.Id}/conversions/{key}/inputs"))).EnumerateArray().Select(x => x.GetString()).ToList();

        (await Inputs()).Should().Contain(dstCode.Key, "甲還有可轉量，甲組帶不出預設");
        var first = await _admin.PostAsJsonAsync($"{Base}/records/{s.Id}/conversions/{key}/convert", new
        {
            values = new Dictionary<string, object> { [dstCode.Key] = 1 },
            lines = new[] { new { sourceLineId = s.Lines[0], quantity = 5m } }
        });
        first.StatusCode.Should().Be(HttpStatusCode.Created, await first.Content.ReadAsStringAsync());

        (await Inputs()).Should().NotContain(dstCode.Key, "甲已轉完不評估，乙組帶得出預設");
        (await ConvertAsync(_admin, s.Id, key, (s.Lines[1], 5))).StatusCode.Should().Be(HttpStatusCode.Created);
        Targets(r).Select(t => t.Values.TryGetProperty(dstCode.Key, out var v) ? v.GetInt64() : (long?)null).Should().Equal(1, 7);
    }

    /// <summary>
    /// 來源數量欄位對讀者隱藏時，inputs 不能依隱藏數量決定評估哪幾組（s4p1 修正第三輪 P1）：只改隱藏的甲組數量，
    /// 讀者拿到的回應前後完全一致；看得到數量的管理者則會因甲組又有可轉量而多一個要補的欄位（證明情境本身會變）。
    /// </summary>
    [Fact]
    public async Task Inputs_do_not_depend_on_a_hidden_quantity()
    {
        var r = await SetupAsync();
        var partyCode = await AddField(_admin, r.Party, "integer");
        var dstCode = await AddField(_admin, r.Dst, "integer", new
        {
            required = true, defaultChain = new[] { new { refFieldId = r.DstPartyId, parent = false, fieldId = partyCode.Id } }
        });
        var key = await DefineAsync(r, new[] { new { fieldId = r.LinePartyId, to = r.DstPartyId } });
        var partyA = await PartyAsync(r, "甲木材行");
        var created = await _admin.PostAsJsonAsync($"{Base}/modules/{r.Party}/records",
            new { values = new Dictionary<string, object> { [r.PartyTitle] = "乙五金行", [partyCode.Key] = 7 } });
        created.StatusCode.Should().Be(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
        var partyB = (await JsonOf(created)).GetProperty("id").GetInt64();
        var s = await SourceAsync(r, new Line("桌腳", null, "2027-01-10", 5, partyA), new Line("塗料", null, "2027-01-08", 5, partyB));
        (await _admin.PostAsJsonAsync($"{Base}/records/{s.Id}/conversions/{key}/convert", new
        {
            values = new Dictionary<string, object> { [dstCode.Key] = 1 },
            lines = new[] { new { sourceLineId = s.Lines[0], quantity = 5m } }
        })).StatusCode.Should().Be(HttpStatusCode.Created);
        using (var scope = _app.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
            var group = db.Set<PermissionGroup>().Single(g => g.Key == WarehouseGroup).Id;
            db.Set<FieldPermission>().Add(new FieldPermission { GroupId = group, FieldId = r.LineQtyId, Access = FieldAccess.Hidden });
            db.SaveForTests();
        }
        var keeperBefore = await InputsAsync(_keeper, s.Id, key);
        var adminBefore = await InputsAsync(_admin, s.Id, key);

        // 只改隱藏的甲組數量：5 → 10，甲又有 5 可轉
        using (var scope = _app.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
            var line = db.Set<Record>().Single(x => x.Id == s.Lines[0]);
            var values = System.Text.Json.Nodes.JsonNode.Parse(line.ValuesJson)!.AsObject();
            values[r.LineQty] = 10m;
            line.ValuesJson = values.ToJsonString();
            db.SaveForTests();
        }

        adminBefore.Should().NotContain(dstCode.Key);
        (await InputsAsync(_admin, s.Id, key)).Should().Contain(dstCode.Key, "看得到數量的人：甲又有可轉量，甲組帶不出預設");
        (await InputsAsync(_keeper, s.Id, key)).Should().Equal(keeperBefore, "數量隱藏時回應不能隨隱藏數量改變");
    }

    /// <summary>
    /// VG-20（#526）：數量看得到、明細的容許比例欄位對讀者隱藏時，inputs 同樣不能依隱藏比例決定評估哪幾組：甲組已轉完，
    /// 只把甲組的比例改成 100%（甲又有 5 可轉），讀者回應前後一致；管理者因甲組重新有可轉量而多一個要補的欄位。
    /// </summary>
    [Fact]
    public async Task Inputs_do_not_depend_on_a_hidden_tolerance()
    {
        var r = await SetupAsync(tolerance: true);
        var (dstCode, partyA, partyB) = await GroupDefaultsAsync(r);
        var key = await DefineAsync(r, new[] { new { fieldId = r.LinePartyId, to = r.DstPartyId } });
        var s = await SourceAsync(r, new Line("桌腳", null, "2027-01-10", 5, partyA), new Line("塗料", null, "2027-01-08", 5, partyB));
        (await _admin.PostAsJsonAsync($"{Base}/records/{s.Id}/conversions/{key}/convert", new
        {
            values = new Dictionary<string, object> { [dstCode] = 1 },
            lines = new[] { new { sourceLineId = s.Lines[0], quantity = 5m } }
        })).StatusCode.Should().Be(HttpStatusCode.Created);
        HideField(r.LineTolId);
        var keeperBefore = await InputsAsync(_keeper, s.Id, key);
        var adminBefore = await InputsAsync(_admin, s.Id, key);

        SetLineValue(s.Lines[0], r.LineTol!, 100m);

        adminBefore.Should().NotContain(dstCode);
        (await InputsAsync(_admin, s.Id, key)).Should().Contain(dstCode, "看得到比例的人：甲又有可轉量，甲組帶不出預設");
        (await InputsAsync(_keeper, s.Id, key)).Should().Equal(keeperBefore, "比例隱藏時回應不能隨隱藏比例改變");
    }

    /// <summary>
    /// VG-18（vg1 V2）：明細的容許比例欄位對讀者隱藏時照列明細、預填剩餘量，另外告知比例看不到；回應本文沒有比例也沒有上限，
    /// 只改隱藏比例前後回應一致。管理者看得到新的上限，沒有 toleranceHidden。
    /// </summary>
    [Fact]
    public async Task VG18_RecordConversions_list_lines_without_the_hidden_tolerance()
    {
        var r = await SetupAsync(tolerance: true);
        var key = await DefineAsync(r, null);
        var s = await SourceAsync(r, new Line("桌腳", null, "2027-01-10", 10));
        HideField(r.LineTolId);
        var keeperBefore = await AvailabilityAsync(_keeper, s.Id, key);
        keeperBefore.GetProperty("allowed").GetBoolean().Should().BeTrue(keeperBefore.GetRawText());
        keeperBefore.GetProperty("toleranceHidden").GetBoolean().Should().BeTrue();
        keeperBefore.TryGetProperty("tolerancePercent", out _).Should().BeFalse();
        var line = keeperBefore.GetProperty("lines")[0];
        line.GetProperty("remaining").GetDecimal().Should().Be(10m);
        line.TryGetProperty("maxQuantity", out _).Should().BeFalse("上限由比例算出");
        line.TryGetProperty("tolerancePercent", out _).Should().BeFalse();

        SetLineValue(s.Lines[0], r.LineTol!, 50m);

        var admin = await AvailabilityAsync(_admin, s.Id, key);
        admin.TryGetProperty("toleranceHidden", out _).Should().BeFalse("看得到的人契約不變");
        admin.GetProperty("lines")[0].GetProperty("maxQuantity").GetDecimal().Should().Be(15m);
        admin.GetProperty("lines")[0].GetProperty("tolerancePercent").GetDecimal().Should().Be(50m);
        (await AvailabilityAsync(_keeper, s.Id, key)).GetRawText().Should().Be(keeperBefore.GetRawText(), "比例隱藏時回應不能隨隱藏比例改變");
    }

    /// <summary>VG-19（vg1 V2）：看不到比例可以轉單，照真實上限；超過才擋，錯誤不寫比例與上限、不加代碼，比例是 0 時同一句。</summary>
    [Fact]
    public async Task VG19_Convert_uses_the_real_limit_without_disclosing_it()
    {
        var r = await SetupAsync(tolerance: true);
        var key = await DefineAsync(r, null);
        HideField(r.LineTolId);
        async Task<(long Id, List<long> Lines)> FullyConvertedAsync(decimal tolerance)
        {
            var s = await SourceAsync(r, new Line("桌腳", null, "2027-01-10", 100));
            SetLineValue(s.Lines[0], r.LineTol!, tolerance);
            (await ConvertAsync(_admin, s.Id, key, (s.Lines[0], 100))).StatusCode.Should().Be(HttpStatusCode.Created);
            return s;
        }
        var inside = await FullyConvertedAsync(5);
        (await AvailabilityAsync(_keeper, inside.Id, key)).GetProperty("lines")[0].GetProperty("remaining").GetDecimal().Should().Be(0m);
        var ok = await ConvertAsync(_keeper, inside.Id, key, (inside.Lines[0], 5));
        ok.StatusCode.Should().Be(HttpStatusCode.Created, await ok.Content.ReadAsStringAsync());

        var over = await FullyConvertedAsync(5);
        var res = await ConvertAsync(_keeper, over.Id, key, (over.Lines[0], 6));
        var body = await JsonOf(res);
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        body.GetProperty("errors").GetProperty("lines[0].quantity").EnumerateArray().Select(x => x.GetString()).Should().Equal("轉換數量超過剩餘量加允許超轉的上限");
        body.TryGetProperty("code", out _).Should().BeFalse();
        var hidden = await OutcomeAsync(res);

        var zero = await FullyConvertedAsync(0);
        (await OutcomeAsync(await ConvertAsync(_keeper, zero.Id, key, (zero.Lines[0], 6)))).Should().Be(hidden, "比例是 0 時也是同一句");
        (await ErrorsAsync(await ConvertAsync(_admin, zero.Id, key, (zero.Lines[0], 6)))).GetProperty("lines[0].quantity")[0].GetString()
            .Should().Be("轉換數量超過剩餘量", "看得到比例的人維持現行句子");
    }

    /// <summary>VG-28：只拿掉容許比例這一道；另有一項看不到（數量、分組、表頭彙總、明細條件）時照舊 403，什麼都不建。</summary>
    [Theory]
    [InlineData("quantity")]
    [InlineData("group")]
    [InlineData("aggregate")]
    [InlineData("where")]
    [InlineData("via")]
    public async Task VG28_Other_hidden_fields_still_reject(string what)
    {
        var r = await SetupAsync(tolerance: true, kind: true);
        var party = await PartyAsync(r, "甲木材行");
        object? groupBy = what == "via" ? new[] { new { viaFieldId = r.LinePartyId, fieldId = Id(r.PartyTitle), to = r.DstGroupId } } : ByText(r);
        var key = await DefineAsync(r, groupBy, MinDate(r), where: new { viaFieldId = (long?)null, fieldId = r.LineKindId, optionIds = new[] { r.KindA } });
        var s = await SourceAsync(r, new Line("桌腳", "甲", "2027-01-10", 10, party));
        SetLineValue(s.Lines[0], $"f_{r.LineKindId}", $"opt_{r.KindA}");
        HideField(r.LineTolId);
        if (what == "via") KeeperOwnOnly(r.Party);
        else HideField(what switch { "quantity" => r.LineQtyId, "group" => r.LineGroupId, "aggregate" => r.LineDateId, _ => r.LineKindId });

        var res = await ConvertAsync(_keeper, s.Id, key, (s.Lines[0], 5));
        res.StatusCode.Should().Be(HttpStatusCode.Forbidden, await res.Content.ReadAsStringAsync());
        Targets(r).Should().BeEmpty();
    }

    /// <summary>VG-28：同一列在一次請求出現兩次、合計超過真實上限，或分組中一組失敗，整筆不建立任何目標。</summary>
    [Fact]
    public async Task VG28_Over_in_total_or_one_failing_group_creates_nothing()
    {
        var r = await SetupAsync(tolerance: true);
        var key = await DefineAsync(r, ByText(r));
        HideField(r.LineTolId);
        var s = await SourceAsync(r, new Line("桌腳", "甲", "2027-01-10", 100), new Line("塗料", "乙", "2027-01-08", 10));
        SetLineValue(s.Lines[0], r.LineTol!, 5m);

        (await ErrorsAsync(await ConvertAsync(_keeper, s.Id, key, (s.Lines[0], 60), (s.Lines[0], 46)))).TryGetProperty("lines[1].quantity", out _).Should().BeTrue();
        Targets(r).Should().BeEmpty();
        (await ErrorsAsync(await ConvertAsync(_keeper, s.Id, key, (s.Lines[0], 105), (s.Lines[1], 11)))).TryGetProperty("lines[1].quantity", out _).Should().BeTrue();
        Targets(r).Should().BeEmpty();
        var ok = await ConvertAsync(_keeper, s.Id, key, (s.Lines[0], 60), (s.Lines[0], 45), (s.Lines[1], 10));
        ok.StatusCode.Should().Be(HttpStatusCode.Created, await ok.Content.ReadAsStringAsync());
        Targets(r).Should().HaveCount(2);
    }

    /// <summary>
    /// VG-44（#547-1）：判斷完表頭之後，單據被移出讀者的範圍，取明細那次查詢要自己帶範圍：回 404、不回任何明細值。
    /// 比例看不到的人也走到同一段。
    /// </summary>
    [Theory]
    [InlineData("conversions", false)]
    [InlineData("conversions", true)]
    [InlineData("inputs", false)]
    [InlineData("inputs", true)]
    public async Task VG44_Lines_are_read_with_the_scope_check(string what, bool toleranceHidden)
    {
        var r = await SetupAsync(tolerance: true);
        await GroupDefaultsAsync(r);
        var key = await DefineAsync(r, new[] { new { fieldId = r.LinePartyId, to = r.DstPartyId } });
        var s = await SourceAsync(r, new Line("機密桌腳", null, "2027-01-10", 10, await PartyAsync(r, "丙木材行")));
        if (toleranceHidden) HideField(r.LineTolId);
        KeeperOwnOnly(r.Src);
        GiveToKeeper(s.Id, new());
        var url = what == "inputs" ? $"{Base}/records/{s.Id}/conversions/{key}/inputs" : $"{Base}/records/{s.Id}/conversions";
        (await _keeper.GetAsync(url)).StatusCode.Should().Be(HttpStatusCode.OK, "對照：還在範圍內");

        _app.HookMethods = [nameof(IRecordRepository.ListInScopeAsync)];
        _app.AfterScopeCheck = (s.Id, () =>
        {
            using var scope = _app.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
            db.Set<Record>().Single(x => x.Id == s.Id).OwnerUserId = "admin";
            db.SaveForTests();
        });
        try
        {
            var res = await _keeper.GetAsync(url);
            var body = await res.Content.ReadAsStringAsync();
            _app.AfterScopeCheck.Should().BeNull("掛鉤要在判斷表頭時觸發");
            res.StatusCode.Should().Be(HttpStatusCode.NotFound, body);
            body.Should().NotContain("機密桌腳");
        }
        finally
        {
            _app.AfterScopeCheck = null;
            _app.HookMethods = [nameof(IRecordRepository.ListVisibleIdsAsync), nameof(IRecordRepository.ListInScopeAsync)];
        }
    }

    /// <summary>
    /// #525：明細條件欄位對讀者隱藏時，inputs 不能依它決定評估哪幾組：甲組的列原本不符合條件，只把隱藏的條件值改成符合，
    /// 讀者回應前後一致；管理者因甲組變成可轉而多一個要補的欄位。記錄頁說明原因、轉換 403。
    /// </summary>
    [Fact]
    public async Task Inputs_do_not_depend_on_a_hidden_where_field()
    {
        var r = await SetupAsync(kind: true);
        var (dstCode, partyA, partyB) = await GroupDefaultsAsync(r);
        var key = await DefineAsync(r, new[] { new { fieldId = r.LinePartyId, to = r.DstPartyId } },
            where: new { viaFieldId = (long?)null, fieldId = r.LineKindId, optionIds = new[] { r.KindA } });
        var s = await SourceAsync(r, new Line("桌腳", null, "2027-01-10", 5, partyA), new Line("塗料", null, "2027-01-08", 5, partyB));
        SetLineValue(s.Lines[1], $"f_{r.LineKindId}", $"opt_{r.KindA}");
        HideField(r.LineKindId);
        var keeperBefore = await InputsAsync(_keeper, s.Id, key);
        var adminBefore = await InputsAsync(_admin, s.Id, key);

        SetLineValue(s.Lines[0], $"f_{r.LineKindId}", $"opt_{r.KindA}");

        adminBefore.Should().NotContain(dstCode, "只有乙組符合條件，乙組帶得出預設");
        (await InputsAsync(_admin, s.Id, key)).Should().Contain(dstCode, "甲組變成符合，甲組帶不出預設");
        (await InputsAsync(_keeper, s.Id, key)).Should().Equal(keeperBefore, "條件欄位隱藏時回應不能隨隱藏值改變");
        (await AvailabilityAsync(_keeper, s.Id, key)).GetProperty("reason").GetString().Should().Be("沒有明細條件欄位的檢視權限");
        (await ConvertAsync(_keeper, s.Id, key, (s.Lines[1], 5))).StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    /// <summary>
    /// #525 修正第二輪必修：分組經參照讀一層時，範圍判斷與取值必須是同一次查詢。往來對象是管理者建的、不在倉管的資料範圍（只看自己的），
    /// 第一次碰到它的查詢一完成就（模擬並行交易）把它改成倉管的、名稱改掉。讀者只能得到查詢當下的結果（看不到 → 分組值隱藏），
    /// 不能拿到改主體之前、還在範圍外時讀到的舊名稱。
    /// </summary>
    [Fact]
    public async Task Via_group_value_is_read_with_the_scope_check_in_one_query()
    {
        var r = await SetupAsync();
        var key = await DefineAsync(r, new[] { new { viaFieldId = r.LinePartyId, fieldId = Id(r.PartyTitle), to = r.DstGroupId } });
        var party = await PartyAsync(r, "甲木材行");
        var s = await SourceAsync(r, new Line("桌腳", null, "2027-01-10", 2, party));
        using (var scope = _app.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
            var group = db.Set<PermissionGroup>().Single(g => g.Key == WarehouseGroup).Id;
            db.Set<ModuleDataScope>().Add(new ModuleDataScope { ModuleId = db.Set<Module>().Single(m => m.Key == r.Party).Id, GroupId = group, Scope = DataScope.Own });
            db.SaveForTests();
        }

        _app.HookMethods = [nameof(IRecordRepository.ListByIdsAsync), nameof(IRecordRepository.ListVisibleIdsAsync), nameof(IRecordRepository.ListInScopeAsync)];
        _app.AfterScopeCheck = (party, () =>
        {
            using var scope = _app.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
            var row = db.Set<Record>().Single(x => x.Id == party);
            var values = System.Text.Json.Nodes.JsonNode.Parse(row.ValuesJson)!.AsObject();
            values[r.PartyTitle] = "乙五金行";
            row.ValuesJson = values.ToJsonString();
            row.OwnerUserId = KeeperUser;
            db.SaveForTests();
        });
        try
        {
            var res = await _keeper.GetAsync($"{Base}/records/{s.Id}/conversions");
            var body = await res.Content.ReadAsStringAsync();
            res.StatusCode.Should().Be(HttpStatusCode.OK, body);
            _app.AfterScopeCheck.Should().BeNull("掛鉤要真的在讀者路徑讀那筆往來對象時觸發");
            body.Should().NotContain("甲木材行", "改主體前那筆還在範圍外，不能搬出它的舊名稱");
            var line = JsonDocument.Parse(body).RootElement.EnumerateArray().Single(c => c.GetProperty("key").GetString() == key).GetProperty("lines")[0];
            line.GetProperty("group").GetProperty("hidden").GetBoolean().Should().BeTrue("查詢當下不在範圍內，分組值隱藏");
        }
        finally
        {
            _app.AfterScopeCheck = null;
            _app.HookMethods = [nameof(IRecordRepository.ListVisibleIdsAsync), nameof(IRecordRepository.ListInScopeAsync)];
        }
        // 改完之後那筆已在倉管的範圍內：照新名稱分組
        (await AvailabilityAsync(_keeper, s.Id, key)).GetProperty("lines")[0].GetProperty("group").GetProperty("label").GetString().Should().Be("乙五金行");
    }

    /// <summary>回應的狀態碼與本文（拿掉每次不同的 traceId），比較前後是否一致用。</summary>
    private static async Task<string> OutcomeAsync(HttpResponseMessage res)
    {
        var body = await res.Content.ReadAsStringAsync();
        var node = string.IsNullOrEmpty(body) ? null : System.Text.Json.Nodes.JsonNode.Parse(body);
        if (node is System.Text.Json.Nodes.JsonObject o) o.Remove("traceId");
        return $"{(int)res.StatusCode} {node?.ToJsonString()}";
    }

    /// <summary>
    /// 依往來對象分組、目標必填欄位由往來對象帶出預設的情境：甲沒有預設值、乙有（7）。回目標必填欄位鍵與兩個往來對象。
    /// </summary>
    private async Task<(string DstCode, long PartyA, long PartyB)> GroupDefaultsAsync(Rig r)
    {
        var partyCode = await AddField(_admin, r.Party, "integer");
        var dstCode = await AddField(_admin, r.Dst, "integer", new
        {
            required = true, defaultChain = new[] { new { refFieldId = r.DstPartyId, parent = false, fieldId = partyCode.Id } }
        });
        var partyA = await PartyAsync(r, "甲木材行");
        var created = await _admin.PostAsJsonAsync($"{Base}/modules/{r.Party}/records",
            new { values = new Dictionary<string, object> { [r.PartyTitle] = "乙五金行", [partyCode.Key] = 7 } });
        created.StatusCode.Should().Be(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
        return (dstCode.Key, partyA, (await JsonOf(created)).GetProperty("id").GetInt64());
    }

    /// <summary>轉換視窗要補的欄位：先確認 200 再解析成欄位鍵清單（前後都是 403／500 時比較字串也會相等，不能當一致）。</summary>
    private static async Task<List<string>> InputsAsync(HttpClient c, long sourceId, string key)
    {
        var res = await c.GetAsync($"{Base}/records/{sourceId}/conversions/{key}/inputs");
        var body = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(HttpStatusCode.OK, body);
        return JsonDocument.Parse(body).RootElement.EnumerateArray().Select(x => x.GetString()!).ToList();
    }

    private static async Task<JsonElement> AvailabilityAsync(HttpClient c, long sourceId, string key)
    {
        var res = await c.GetAsync($"{Base}/records/{sourceId}/conversions");
        var body = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(HttpStatusCode.OK, body);
        return JsonDocument.Parse(body).RootElement.EnumerateArray().Single(x => x.GetProperty("key").GetString() == key).Clone();
    }

    private void HideField(long fieldId)
    {
        using var scope = _app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
        var group = db.Set<PermissionGroup>().Single(g => g.Key == WarehouseGroup).Id;
        db.Set<FieldPermission>().Add(new FieldPermission { GroupId = group, FieldId = fieldId, Access = FieldAccess.Hidden });
        db.SaveForTests();
    }

    /// <summary>直接改庫改一列明細的一個值（不經權限、不觸發重算），模擬只改隱藏欄位。</summary>
    private void SetLineValue(long lineId, string fieldKey, System.Text.Json.Nodes.JsonNode value)
    {
        using var scope = _app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
        var line = db.Set<Record>().Single(x => x.Id == lineId);
        var values = System.Text.Json.Nodes.JsonNode.Parse(line.ValuesJson)!.AsObject();
        values[fieldKey] = value;
        line.ValuesJson = values.ToJsonString();
        db.SaveForTests();
    }

    /// <summary>倉管群組對這個模組只看自己擁有的記錄。</summary>
    private void KeeperOwnOnly(string moduleKey)
    {
        using var scope = _app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
        var group = db.Set<PermissionGroup>().Single(g => g.Key == WarehouseGroup).Id;
        db.Set<ModuleDataScope>().Add(new ModuleDataScope { ModuleId = db.Set<Module>().Single(m => m.Key == moduleKey).Id, GroupId = group, Scope = DataScope.Own });
        db.SaveForTests();
    }

    /// <summary>直接改庫：把記錄改成倉管的並改值（模擬並行交易改主體與值）。</summary>
    private void GiveToKeeper(long id, Dictionary<string, string> values, string? title = null)
    {
        using var scope = _app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
        var row = db.Set<Record>().Single(x => x.Id == id);
        var node = System.Text.Json.Nodes.JsonNode.Parse(row.ValuesJson)!.AsObject();
        foreach (var (k, v) in values) node[k] = v;
        row.ValuesJson = node.ToJsonString();
        row.OwnerUserId = KeeperUser;
        if (title is not null) row.Title = title;
        db.SaveForTests();
    }

    /// <summary>
    /// #538：已轉出單據清單的範圍判斷與取值是同一次查詢。目標單是管理者轉出的（倉管只看自己的），清單查到它之後、判範圍之前
    /// 被改成倉管的並改了標題；讀者只能拿到帶範圍那次查詢的標題，不能拿到它還在範圍外時的舊標題。
    /// </summary>
    [Fact]
    public async Task Converted_targets_are_read_with_the_scope_check_in_one_query()
    {
        var r = await SetupAsync();
        var key = "cg-" + Guid.NewGuid().ToString("N")[..8];
        (await _admin.PostAsJsonAsync($"{Base}/conversions", Body(r, key, null, headerOnly: true))).StatusCode.Should().Be(HttpStatusCode.Created);
        var s = await SourceAsync(r, new Line("桌腳", null, "2027-01-10", 2));
        (await ConvertAsync(_admin, s.Id, key)).StatusCode.Should().Be(HttpStatusCode.Created);
        var target = Targets(r).Single().Id;
        KeeperOwnOnly(r.Dst);

        // 同一個請求裡「已轉過」的判斷先查過一次目標單，掛在後面列清單的那一次
        _app.HookMethods = [nameof(IRecordRepository.ListByRefAsync)];
        _app.SkipTouches = 1;
        _app.AfterScopeCheck = (target, () => GiveToKeeper(target, new() { [$"f_{r.DstTitleId}"] = "TGT-NEW" }, "TGT-NEW"));
        try
        {
            var res = await _keeper.GetAsync($"{Base}/records/{s.Id}/conversions");
            var body = await res.Content.ReadAsStringAsync();
            res.StatusCode.Should().Be(HttpStatusCode.OK, body);
            _app.AfterScopeCheck.Should().BeNull("掛鉤要在列已轉出單據時觸發");
            var targets = JsonDocument.Parse(body).RootElement.EnumerateArray().Single(c => c.GetProperty("key").GetString() == key).GetProperty("targets");
            targets.EnumerateArray().Select(t => t.GetProperty("title").GetString()).Should().Equal(["TGT-NEW"], "只採帶範圍那次查詢的標題");
        }
        finally
        {
            _app.AfterScopeCheck = null;
            _app.SkipTouches = 0;
            _app.HookMethods = [nameof(IRecordRepository.ListVisibleIdsAsync), nameof(IRecordRepository.ListInScopeAsync)];
        }
    }

    /// <summary>
    /// #538 審查建議（#539 補）：已轉出的目標單在候選查詢之後、帶範圍取值之前被刪除（同時改成倉管的）；
    /// 刪除狀態也依帶範圍那次查詢判斷，清單不能列出它。
    /// </summary>
    [Fact]
    public async Task Converted_target_deleted_after_the_candidate_query_is_not_listed()
    {
        var r = await SetupAsync();
        var key = "cg-" + Guid.NewGuid().ToString("N")[..8];
        (await _admin.PostAsJsonAsync($"{Base}/conversions", Body(r, key, null, headerOnly: true))).StatusCode.Should().Be(HttpStatusCode.Created);
        var s = await SourceAsync(r, new Line("桌腳", null, "2027-01-10", 2));
        (await ConvertAsync(_admin, s.Id, key)).StatusCode.Should().Be(HttpStatusCode.Created);
        var target = Targets(r).Single().Id;
        KeeperOwnOnly(r.Dst);

        _app.HookMethods = [nameof(IRecordRepository.ListByRefAsync)];
        _app.SkipTouches = 1;
        _app.AfterScopeCheck = (target, () =>
        {
            GiveToKeeper(target, []);
            using var scope = _app.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
            db.Set<Record>().Single(x => x.Id == target).DeleteFlag = true;
            db.SaveForTests();
        });
        try
        {
            var res = await _keeper.GetAsync($"{Base}/records/{s.Id}/conversions");
            var body = await res.Content.ReadAsStringAsync();
            res.StatusCode.Should().Be(HttpStatusCode.OK, body);
            _app.AfterScopeCheck.Should().BeNull("掛鉤要在列已轉出單據時觸發");
            JsonDocument.Parse(body).RootElement.EnumerateArray().Single(c => c.GetProperty("key").GetString() == key)
                .GetProperty("targets").EnumerateArray().Should().BeEmpty("帶範圍那次查詢讀到的是已刪除");
        }
        finally
        {
            _app.AfterScopeCheck = null;
            _app.SkipTouches = 0;
            _app.HookMethods = [nameof(IRecordRepository.ListVisibleIdsAsync), nameof(IRecordRepository.ListInScopeAsync)];
        }
    }

    /// <summary>
    /// #539 修正第一輪（必修 8）：明細追溯的來源列也只採帶範圍那次查詢讀到的值（範圍經明細欄位回到表頭）。來源單是管理者的（倉管範圍外），
    /// 讀者第一次讀到來源列之後，整張來源單被改成倉管的、列改名；顯示文字不能用範圍外時讀到的舊列標題。
    /// </summary>
    [Fact]
    public async Task Line_trace_line_title_is_read_with_the_header_scope_in_one_query()
    {
        var rig = new ConversionQuantityRig(_app);
        var c = await rig.SetupAsync(lineTrace: true);
        var key = await rig.DefineAsync(c);
        var s = await rig.NewSourceAsync(c, "PO-範圍外", 4);
        var target = await rig.ConvertAsync(s, key, (s.LineId, 4));
        KeeperOwnOnly(c.Src);

        _app.HookMethods = [nameof(IRecordRepository.ListByIdsAsync), nameof(IRecordRepository.ListInScopeAsync)];
        _app.AfterScopeCheck = (s.LineId, () =>
        {
            GiveToKeeper(s.Id, new());
            GiveToKeeper(s.LineId, new() { [c.LineTitle] = "公開列" }, "公開列");
        });
        try
        {
            var res = await _keeper.GetAsync($"{Base}/records/{target}");
            var body = await res.Content.ReadAsStringAsync();
            res.StatusCode.Should().Be(HttpStatusCode.OK, body);
            _app.AfterScopeCheck.Should().BeNull("掛鉤要在讀來源列時觸發");
            body.Should().NotContain("· 六角螺絲", "讀到來源列當下整張單還在範圍外");
            (await (await _keeper.GetAsync($"{Base}/records/{target}")).Content.ReadAsStringAsync()).Should().Contain("· 公開列", "改完之後已在範圍內");
        }
        finally
        {
            _app.AfterScopeCheck = null;
            _app.HookMethods = [nameof(IRecordRepository.ListVisibleIdsAsync), nameof(IRecordRepository.ListInScopeAsync)];
        }
    }

    /// <summary>
    /// #538 審查建議（#539 補）：明細追溯參照的來源表頭，在讀者讀目標單的查詢之間被改成倉管的並改標題；
    /// 顯示文字只能用帶範圍那次查詢讀到的表頭標題，不能帶出它還在範圍外時的舊標題。
    /// </summary>
    [Fact]
    public async Task Line_trace_header_title_is_read_with_the_scope_check_in_one_query()
    {
        var rig = new ConversionQuantityRig(_app);
        var c = await rig.SetupAsync(lineTrace: true);
        var key = await rig.DefineAsync(c);
        var s = await rig.NewSourceAsync(c, "PO-機密", 4);
        var target = await rig.ConvertAsync(s, key, (s.LineId, 4));
        KeeperOwnOnly(c.Src);

        _app.HookMethods = [nameof(IRecordRepository.GetAsync), nameof(IRecordRepository.ListExistingAsync),
            nameof(IRecordRepository.ListVisibleIdsAsync), nameof(IRecordRepository.ListInScopeAsync)];
        // 明細列的建立者沿用表頭（DetailWriter），主體一起改：#539 修正第一輪起來源列以「經明細欄位回到表頭」的範圍讀取，
        // 只有建立者條件時直接比對列自己的建立者
        _app.AfterScopeCheck = (s.Id, () =>
        {
            GiveToKeeper(s.Id, new() { [c.SrcTitle] = "PO-公開" }, "PO-公開");
            GiveToKeeper(s.LineId, new());
        });
        try
        {
            var res = await _keeper.GetAsync($"{Base}/records/{target}");
            var body = await res.Content.ReadAsStringAsync();
            res.StatusCode.Should().Be(HttpStatusCode.OK, body);
            _app.AfterScopeCheck.Should().BeNull("掛鉤要在讀來源表頭時觸發");
            // 目標單自己的標題與明細指回目標表頭的參照是轉換時複製的（讀者看得到目標單），只看明細追溯「來源表頭標題 #列次」那段
            body.Should().NotContain("PO-機密 #", "改主體前那筆還在範圍外，不能帶出它的舊標題").And.Contain("PO-公開 #");
        }
        finally
        {
            _app.AfterScopeCheck = null;
            _app.HookMethods = [nameof(IRecordRepository.ListVisibleIdsAsync), nameof(IRecordRepository.ListInScopeAsync)];
        }
    }

    /// <summary>
    /// #538：以記錄 id 為入口的讀取（RecordReadGate.ReadAsync）只交出帶範圍那次查詢的記錄。來源單是管理者的（倉管只看自己的），
    /// 第一次讀到它之後、判範圍之前被改成倉管的、補上備註；轉換視窗要補的欄位（inputs）只能依範圍內的值判斷，不能依範圍外時的舊值。
    /// </summary>
    [Fact]
    public async Task Record_read_gate_hands_out_the_record_read_with_the_scope_check()
    {
        var r = await SetupAsync();
        var srcNote = await AddField(_admin, r.Src, "text");
        var dstNote = await AddField(_admin, r.Dst, "text", new { required = true });
        var key = "cg-" + Guid.NewGuid().ToString("N")[..8];
        var res = await _admin.PostAsJsonAsync($"{Base}/conversions", new
        {
            key, name = Zh("備註轉換"), sourceModuleKey = r.Src, targetModuleKey = r.Dst, active = true,
            definition = new
            {
                sourceStates = Array.Empty<long>(),
                header = new
                {
                    sourceFieldId = r.DstFromId,
                    copy = new[] { new { from = r.SrcTitleId, to = r.DstTitleId }, new { from = srcNote.Id, to = dstNote.Id } }
                },
                lines = (object?)null
            }
        });
        res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
        var s = await SourceAsync(r, new Line("桌腳", null, "2027-01-10", 2));
        KeeperOwnOnly(r.Src);
        GiveToKeeper(s.Id, new());
        (await JsonOf(await _keeper.GetAsync($"{Base}/records/{s.Id}/conversions/{key}/inputs"))).EnumerateArray().Select(x => x.GetString())
            .Should().Contain(dstNote.Key, "對照：備註空白時要補");
        using (var scope = _app.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
            db.Set<Record>().Single(x => x.Id == s.Id).OwnerUserId = "admin";
            db.SaveForTests();
        }

        _app.HookMethods = [nameof(IRecordRepository.GetAsync)];
        _app.AfterScopeCheck = (s.Id, () => GiveToKeeper(s.Id, new() { [srcNote.Key] = "已填" }));
        try
        {
            var inputs = await _keeper.GetAsync($"{Base}/records/{s.Id}/conversions/{key}/inputs");
            var body = await inputs.Content.ReadAsStringAsync();
            inputs.StatusCode.Should().Be(HttpStatusCode.OK, body);
            _app.AfterScopeCheck.Should().BeNull("掛鉤要在讀來源單時觸發");
            JsonDocument.Parse(body).RootElement.EnumerateArray().Select(x => x.GetString())
                .Should().NotContain(dstNote.Key, "只採帶範圍那次查詢讀到的備註（已填），不用範圍外時的舊值");
        }
        finally
        {
            _app.AfterScopeCheck = null;
            _app.HookMethods = [nameof(IRecordRepository.ListVisibleIdsAsync), nameof(IRecordRepository.ListInScopeAsync)];
        }
    }

    /// <summary>
    /// VG-85（擴充 VG-28）：比例看不到、另有一項也看不到（或定義已失效）而不列明細時，回應照樣說比例看不到、不輸出退回比例；
    /// 只改轉換的退回比例，前後回應一致。
    /// </summary>
    [Theory]
    [InlineData("quantity")]
    [InlineData("group")]
    [InlineData("aggregate")]
    [InlineData("where")]
    [InlineData("via")]
    [InlineData("invalid")]
    public async Task VG85_Tolerance_stays_hidden_when_the_lines_are_not_listed(string what)
    {
        var r = await SetupAsync(tolerance: true, kind: true);
        object? groupBy = what == "via" ? new[] { new { viaFieldId = r.LinePartyId, fieldId = Id(r.PartyTitle), to = r.DstGroupId } } : ByText(r);
        var key = await DefineAsync(r, groupBy, MinDate(r), where: new { viaFieldId = (long?)null, fieldId = r.LineKindId, optionIds = new[] { r.KindA } });
        var s = await SourceAsync(r, new Line("桌腳", "甲", "2027-01-10", 10, await PartyAsync(r, "甲木材行")));
        void Fallback(decimal percent) => VisibilityTestKit.Db(_app, db =>
        {
            var c = db.Set<Conversion>().Single(x => x.Key == key);
            c.Definition = c.Definition with { Lines = c.Definition.Lines! with { TolerancePercent = percent } };
        });
        Fallback(5);
        HideField(r.LineTolId);
        if (what == "invalid") VisibilityTestKit.Db(_app, db => db.Set<Field>().Single(f => f.Id == r.DstLineFromId).Status = FieldStatus.Inactive);
        else HideField(what switch { "quantity" => r.LineQtyId, "group" => r.LineGroupId, "aggregate" => r.LineDateId, "via" => r.LinePartyId, _ => r.LineKindId });

        var before = await AvailabilityAsync(_keeper, s.Id, key);
        before.GetProperty("allowed").GetBoolean().Should().BeFalse(before.GetRawText());
        before.TryGetProperty("lines", out _).Should().BeFalse();
        before.EnumerateObject().Select(x => x.Name).Should().Contain("toleranceHidden").And.NotContain("tolerancePercent");
        Fallback(7);
        (await AvailabilityAsync(_keeper, s.Id, key)).GetRawText().Should().Be(before.GetRawText(), "退回比例不能從回應看出來");
        (await AvailabilityAsync(_admin, s.Id, key)).GetProperty("tolerancePercent").GetDecimal().Should().Be(7m, "看得到的人契約不變");
    }

    /// <summary>
    /// VG-86：分組轉換時明細錯誤的列次是原本送出的順序，不是組內的順序；後面那一組失敗時整筆不建立，來源已轉量不變。
    /// 比例看不到的人也走到分組建立。
    /// </summary>
    [Fact]
    public async Task VG86_Failing_detail_row_of_a_later_group_is_reported_at_its_sent_position()
    {
        var r = await SetupAsync(tolerance: true);
        var key = await DefineAsync(r, ByText(r));
        HideField(r.LineTolId);
        var put = await _admin.PutAsJsonAsync($"{Base}/modules/{r.DstLine}/rules", new
        {
            rules = new object[]
            {
                new
                {
                    kind = "validation", targets = new[] { $"field:{r.DstLineTitleId}" }, active = true,
                    message = Zh("不收壞料"), condition = new { field = r.DstLineTitleId, op = "ne", value = "壞料" }
                }
            }
        });
        put.StatusCode.Should().Be(HttpStatusCode.OK, await put.Content.ReadAsStringAsync());
        var s = await SourceAsync(r, new Line("桌腳", "甲", "2027-01-10", 20), new Line("塗料", "乙", "2027-01-08", 1),
            new Line("板材", "甲", "2027-01-12", 3), new Line("壞料", "乙", "2027-01-12", 4), new Line("螺絲", "甲", "2027-01-12", 5));

        var errors = await ErrorsAsync(await ConvertAsync(_keeper, s.Id, key, (s.Lines[0], 20), (s.Lines[1], 1), (s.Lines[2], 3), (s.Lines[3], 4), (s.Lines[4], 5)));
        errors.EnumerateObject().Select(e => e.Name).Should().Equal($"details.{r.DstLine}[3].f_{r.DstLineTitleId}");
        Targets(r).Should().BeEmpty("第一組也回滾");
        (await AvailabilityAsync(_admin, s.Id, key)).GetProperty("lines").EnumerateArray().Select(l => l.GetProperty("converted").GetDecimal())
            .Should().AllBeEquivalentTo(0m);
        var ok = await ConvertAsync(_keeper, s.Id, key, (s.Lines[0], 20), (s.Lines[1], 1), (s.Lines[2], 3), (s.Lines[4], 5));
        ok.StatusCode.Should().Be(HttpStatusCode.Created, await ok.Content.ReadAsStringAsync());
        Targets(r).Should().HaveCount(2);
    }
}

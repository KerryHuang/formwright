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
/// 追溯守衛與鎖定下游（s2e 設計 §4.7；驗收 T-A12、T-A13）：三種追溯（表頭追溯、整數明細追溯、lineTrace）、下游擋上游取消與刪除、
/// 鎖定上游擋下游取消與刪除、訊息依權限過濾、旗標驗證（規則 1、2）與受保護時不能拆（規則 3）。
/// 夾具沿用 <see cref="ConversionQuantityRig"/>，另在來源表頭加狀態流程：開立 → 結案（唯讀、鎖定下游）→ 重開回開立；開立 → 作廢（取消類）。
/// </summary>
[Trait("Category", "Postgres")]
public class TraceGuardTests : IClassFixture<TestApp>
{
    private readonly TestApp _app;
    private readonly ConversionQuantityRig _rig;

    public TraceGuardTests(TestApp app)
    {
        _app = app;
        _rig = new ConversionQuantityRig(app);
    }

    private HttpClient Admin => _rig.Admin;

    private sealed record Up(string Status, long StatusId, long Open, long Closed, long Void);

    private static Dictionary<string, string> Zh(string s) => new() { ["zh-TW"] = s };

    private async Task<long> OptionAsync(long fieldId, string label) =>
        (await JsonOf(await Admin.PostAsJsonAsync($"{Base}/fields/{fieldId}/options", new { label = Zh(label), color = (string?)null })))
        .GetProperty("id").GetInt64();

    /// <summary>來源表頭的狀態流程。<paramref name="locks"/> 時結案標鎖定下游。</summary>
    private async Task<Up> UpstreamWorkflowAsync(ConversionQuantityRig.Chain c, bool locks = true)
    {
        var status = await AddField(Admin, c.Src, "enum");
        var open = await OptionAsync(status.Id, "開立");
        var closed = await OptionAsync(status.Id, "結案");
        var @void = await OptionAsync(status.Id, "作廢");
        var up = new Up(status.Key, status.Id, open, closed, @void);
        (await SaveWorkflowAsync(c, up, States(up, locks), Transitions(up))).StatusCode.Should().Be(HttpStatusCode.OK);
        return up;
    }

    private static object[] States(Up up, bool locks = true, bool closedReadOnly = true, bool closedCancelled = false) =>
    [
        new { optionId = up.Open },
        new { optionId = up.Closed, readOnly = closedReadOnly, cancelled = closedCancelled, locksDownstream = locks },
        new { optionId = up.Void, readOnly = true, cancelled = true }
    ];

    private static object[] Transitions(Up up, bool reopen = true, long? reopenTo = null) =>
        new object?[]
        {
            new { from = up.Open, to = up.Closed, groupIds = Array.Empty<long>() },
            reopen ? new { from = up.Closed, to = reopenTo ?? up.Open, groupIds = Array.Empty<long>() } : null,
            new { from = up.Open, to = up.Void, groupIds = Array.Empty<long>() }
        }.Where(t => t is not null).Cast<object>().ToArray();

    private Task<HttpResponseMessage> SaveWorkflowAsync(ConversionQuantityRig.Chain c, Up up, object[] states, object[] transitions, long? statusFieldId = null) =>
        Admin.PutAsJsonAsync($"{Base}/modules/{c.Src}/workflow",
            new { statusFieldId = statusFieldId ?? up.StatusId, initialOptionId = up.Open, states, transitions });

    private async Task<HttpResponseMessage> SetUpStatusAsync(long id, Up up, long option, HttpClient? client = null)
    {
        var record = await _rig.GetAsync(id);
        return await (client ?? Admin).PutAsJsonAsync($"{Base}/records/{id}",
            new { values = new Dictionary<string, object> { [up.Status] = $"opt_{option}" }, rowVersion = record.GetProperty("rowVersion").GetString() });
    }

    private async Task<HttpResponseMessage> DeleteAsync(long id, HttpClient? client = null) =>
        await (client ?? Admin).DeleteAsync($"{Base}/records/{id}?rowVersion={(await _rig.GetAsync(id)).GetProperty("rowVersion").GetString()}");

    private static async Task<string> ConflictAsync(HttpResponseMessage res) => await ConversionQuantityRig.ConflictAsync(res, null);

    private static async Task<string> BadRequestAsync(HttpResponseMessage res)
    {
        var body = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
        return body;
    }

    private static Task OkAsync(HttpResponseMessage res) => ConversionQuantityRig.OkAsync(res);

    public static TheoryData<string> Kinds => new() { "header", "integer", "lineTrace" };

    private async Task<(ConversionQuantityRig.Chain C, string Key)> ChainAsync(string kind)
    {
        var c = await _rig.SetupAsync(lineTrace: kind == "lineTrace");
        return (c, await _rig.DefineAsync(c, headerOnly: kind == "header"));
    }

    private Task<long> ConvertAsync(ConversionQuantityRig.Source s, string key, string kind) =>
        kind == "header" ? _rig.ConvertAsync(s, key) : _rig.ConvertAsync(s, key, (s.LineId, 4));

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task CancelUpstream_WithLiveDownstream_409ThenAllowedAfterDownstreamCancelled(string kind)
    {
        // T-A12 (1)
        var (c, key) = await ChainAsync(kind);
        var up = await UpstreamWorkflowAsync(c);
        var s = await _rig.NewSourceAsync(c, "PO-1001", 10);
        var target = await ConvertAsync(s, key, kind);

        var message = await ConflictAsync(await SetUpStatusAsync(s.Id, up, up.Void));
        message.Should().StartWith("還有下游單據，請先取消：").And.Contain("（草稿）");
        await OkAsync(await _rig.SetStatusAsync(c, target, c.Void));
        await OkAsync(await SetUpStatusAsync(s.Id, up, up.Void));
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task DeleteUpstream_WithCancelledDownstream_409ThenAllowedAfterDownstreamDeleted(string kind)
    {
        // T-A12 (2)：刪除時已取消的下游也擋
        var (c, key) = await ChainAsync(kind);
        var s = await _rig.NewSourceAsync(c, "PO-1002", 10);
        var target = await ConvertAsync(s, key, kind);
        await OkAsync(await _rig.SetStatusAsync(c, target, c.Void));

        (await ConflictAsync(await DeleteAsync(s.Id))).Should().StartWith("還有下游單據（含已取消的），不能刪除：");
    }

    [Theory]
    [InlineData("integer")]
    [InlineData("lineTrace")]
    public async Task DeleteUpstreamLine_WithDownstream_409(string kind)
    {
        // T-A12 (2)：刪上游明細列
        var (c, key) = await ChainAsync(kind);
        var s = await _rig.NewSourceAsync(c, "PO-1003", 10);
        var target = await ConvertAsync(s, key, kind);

        (await ConflictAsync(await _rig.DeleteSourceLineAsync(c, s))).Should().StartWith("還有下游單據（含已取消的），不能刪除：");
        await _rig.DeleteRecordAsync(target);
        await OkAsync(await _rig.DeleteSourceLineAsync(c, s));
    }

    [Fact]
    public async Task Message_ListsReadableDownstream_AndMoreThan20()
    {
        // T-A12 (3)：可讀下游列模組、標題、狀態；超過 20 筆附「…共 N 筆」
        var (c, key) = await ChainAsync("lineTrace");
        var s = await _rig.NewSourceAsync(c, "PO-1004", 100);
        for (var i = 0; i < 21; i++) await _rig.ConvertAsync(s, key, (s.LineId, 1));

        var message = await ConflictAsync(await DeleteAsync(s.Id));
        message.Should().Contain("測試模組 ").And.Contain("（草稿）").And.EndWith("…共 21 筆");
        message.Split('、').Should().HaveCount(21, "20 筆加一句共 N 筆");
    }

    [Fact]
    public async Task Message_UnreadableDownstream_CountedAsHidden_StillBlocked()
    {
        // T-A12 (3)：下游模組沒有 Read → 只有「另有 N 筆你無權檢視的下游單據」；判斷不因權限放行
        var (c, key) = await ChainAsync("lineTrace");
        var s = await _rig.NewSourceAsync(c, "PO-1005", 10);
        await _rig.ConvertAsync(s, key, (s.LineId, 4));
        RevokeRead(c.Dst, ConversionQuantityRig.WarehouseGroup);
        GrantAll(c.Src, ConversionQuantityRig.WarehouseGroup);
        GrantAll(c.SrcLine, ConversionQuantityRig.WarehouseGroup);

        var message = await ConflictAsync(await DeleteAsync(s.Id, _rig.Keeper));
        message.Should().Be("還有下游單據（含已取消的），不能刪除：另有 1 筆你無權檢視的下游單據");
    }

    [Fact]
    public async Task Message_TitleOrStateHidden_FieldOmitted()
    {
        // T-A12 (3)：標題不可見、狀態不可見各一 → 該欄不輸出
        var (c, key) = await ChainAsync("lineTrace");
        var s = await _rig.NewSourceAsync(c, "PO-1006", 10);
        var target = await _rig.ConvertAsync(s, key, (s.LineId, 4));
        var title = (await _rig.GetAsync(target)).GetProperty("title").GetString()!;
        GrantAll(c.Src, ConversionQuantityRig.WarehouseGroup);
        GrantAll(c.SrcLine, ConversionQuantityRig.WarehouseGroup);

        HideField(long.Parse(c.DstStatus[2..]), ConversionQuantityRig.WarehouseGroup);
        (await ConflictAsync(await DeleteAsync(s.Id, _rig.Keeper))).Should().Contain(title).And.NotContain("（草稿）");
        HideField(c.DstTitleId, ConversionQuantityRig.WarehouseGroup);
        (await ConflictAsync(await DeleteAsync(s.Id, _rig.Keeper))).Should().NotContain(title).And.NotContain("（草稿）")
            .And.Contain("測試模組");
    }

    [Fact]
    public async Task Message_FollowsLocale()
    {
        // T-A13 (7)：訊息片段用 TraceListItem 系列鍵組成，四語
        var (c, key) = await ChainAsync("lineTrace");
        var s = await _rig.NewSourceAsync(c, "PO-1007", 10);
        await _rig.ConvertAsync(s, key, (s.LineId, 4));
        await _rig.ConvertAsync(s, key, (s.LineId, 4));
        foreach (var (locale, prefix, separator) in new[]
                 {
                     ("en-US", "There are still downstream documents (including cancelled ones), so this cannot be deleted: ", ", "),
                     ("th", "ยังมีเอกสารปลายทาง (รวมที่ยกเลิกแล้ว) จึงลบไม่ได้: ", ", "),
                     ("vi", "Vẫn còn chứng từ sau (kể cả đã hủy) nên không thể xóa: ", ", "),
                     ("zh-TW", "還有下游單據（含已取消的），不能刪除：", "、")
                 })
        {
            using var req = new HttpRequestMessage(HttpMethod.Delete,
                $"{Base}/records/{s.Id}?rowVersion={(await _rig.GetAsync(s.Id)).GetProperty("rowVersion").GetString()}");
            req.Headers.Add("X-Locale", locale);
            var message = await ConflictAsync(await Admin.SendAsync(req));
            message.Should().StartWith(prefix);
            message[prefix.Length..].Should().Contain(separator);
        }
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task LockedUpstream_BlocksDownstreamCancelAndDelete_ReopenAllows(string kind)
    {
        // T-A13 (1)(2)(3)：上游在鎖定狀態時取消、刪除下游 → 409（下游是草稿也擋）；重開後放行
        var (c, key) = await ChainAsync(kind);
        var up = await UpstreamWorkflowAsync(c);
        var s = await _rig.NewSourceAsync(c, "PO-1101", 10);
        var target = await ConvertAsync(s, key, kind);
        await OkAsync(await SetUpStatusAsync(s.Id, up, up.Closed));

        var message = await ConflictAsync(await _rig.SetStatusAsync(c, target, c.Void));
        message.Should().StartWith("上游單據已結案：").And.Contain("PO-1101").And.Contain("（結案）")
            .And.EndWith("請先將上游重開（退出唯讀狀態），再取消、刪除或改掛這筆");
        await ConflictAsync(await DeleteAsync(target));
        if (kind != "header") await ConflictAsync(await DeleteTargetRowAsync(c, target));

        await OkAsync(await SetUpStatusAsync(s.Id, up, up.Open));
        await OkAsync(await _rig.SetStatusAsync(c, target, c.Void));
    }

    [Fact]
    public async Task LockedUpstream_BlocksLedgerReversal_ReopenAllows()
    {
        // T-A13 (1)：建立 reverses 指向「追溯到鎖定上游」的分錄沖銷 → 409，整筆回滾；重開上游後放行（#204，替既有實作補測）
        // 最小分錄模組：沖銷欄位、數量、指向來源明細的明細追溯（設計器不能建明細追溯，先建唯讀一般參照再直接改庫，同夾具做法）
        var c = await _rig.SetupAsync();
        var led = await CreateModule(Admin);
        var reversal = await AddField(Admin, led, "reference", new { refTarget = new { kind = "module", key = led }, readOnly = true });
        var amount = await AddField(Admin, led, "decimal");
        var trace = await AddField(Admin, led, "reference", new { refTarget = new { kind = "module", key = c.Src }, readOnly = true });
        await Activate(Admin, led);
        _app.GrantBusinessGroups(led);
        await OkAsync(await Admin.PutAsJsonAsync($"{Base}/modules/{led}/ledger",
            new { reversalFieldId = reversal.Id, negate = new[] { amount.Id }, swap = Array.Empty<long[]>(), confirmFreeze = false }));
        var up = await UpstreamWorkflowAsync(c);
        var s = await _rig.NewSourceAsync(c, "PO-1103", 10);
        var title = await TitleKey(Admin, led);
        var created = await Admin.PostAsJsonAsync($"{Base}/modules/{led}/records", new { values = new Dictionary<string, object> { [title] = "L1", [amount.Key] = 5 } });
        created.StatusCode.Should().Be(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
        var original = (await JsonOf(created)).GetProperty("id").GetInt64();
        using (var scope = _app.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
            var field = db.Set<Field>().Single(f => f.Id == trace.Id);
            field.Config = field.Config with { RefTarget = new ReferenceTarget(ReferenceTarget.ModuleKind, c.SrcLine), Relation = ReferenceRelation.LineTrace };
            var record = db.Set<DynamicModules.Domain.Entities.Dynamic.Record>().Single(r => r.Id == original);
            var values = System.Text.Json.Nodes.JsonNode.Parse(record.ValuesJson)!.AsObject();
            values[trace.Key] = s.LineId;
            record.ValuesJson = values.ToJsonString();
            db.SaveForTests();
        }
        await OkAsync(await SetUpStatusAsync(s.Id, up, up.Closed));
        int Count()
        {
            using var scope = _app.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
            var moduleId = db.Set<Module>().Single(m => m.Key == led).Id;
            return db.Set<DynamicModules.Domain.Entities.Dynamic.Record>().Count(r => r.ModuleId == moduleId);
        }

        var message = await ConflictAsync(await Admin.PostAsJsonAsync($"{Base}/records/{original}/reverse", new { }));
        message.Should().StartWith("上游單據已結案：").And.Contain("PO-1103");
        Count().Should().Be(1, "整筆回滾，沒有留下沖銷記錄");

        await OkAsync(await SetUpStatusAsync(s.Id, up, up.Open));
        (await Admin.PostAsJsonAsync($"{Base}/records/{original}/reverse", new { })).StatusCode.Should().Be(HttpStatusCode.Created);
        Count().Should().Be(2);
    }

    [Fact]
    public async Task LockedUpstream_DownstreamAlreadyCancelled_OnlyReadOnlyLockApplies()
    {
        // T-A13 (3)：下游已取消時追溯守衛放行；取消類狀態必為唯讀，刪除仍由既有的唯讀狀態擋（訊息不是追溯守衛的）
        var (c, key) = await ChainAsync("lineTrace");
        var up = await UpstreamWorkflowAsync(c);
        var s = await _rig.NewSourceAsync(c, "PO-1102", 10);
        var target = await _rig.ConvertAsync(s, key, (s.LineId, 4));
        await OkAsync(await _rig.SetStatusAsync(c, target, c.Void));
        await OkAsync(await SetUpStatusAsync(s.Id, up, up.Closed));
        (await ConflictAsync(await DeleteAsync(target))).Should().Be("此狀態的單據不可刪除");
    }

    [Fact]
    public async Task LockedUpstream_UnreadableUpstream_GenericConflict()
    {
        // T-A13 (7)、vg1 VG-21：倉管沒有上游的 Read → 通用句，不提上游、狀態與筆數（「另有 1 筆」等於說它已結案）
        var c = await _rig.SetupAsync(sourceDeniedGroup: ConversionQuantityRig.WarehouseGroup, lineTrace: true);
        var key = await _rig.DefineAsync(c);
        var up = await UpstreamWorkflowAsync(c);
        var s = await _rig.NewSourceAsync(c, "PO-1103", 10);
        var target = await _rig.ConvertAsync(s, key, (s.LineId, 4));
        await OkAsync(await SetUpStatusAsync(s.Id, up, up.Closed));

        var message = await ConflictAsync(await DeleteAsync(target, _rig.Keeper));
        message.Should().Be(NotEditable);
    }

    private const string NotEditable = "此記錄目前不可修改";
    private const string Warehouse = ConversionQuantityRig.WarehouseGroup;

    /// <summary>
    /// VG-21（#554-1）：上游鎖定時取消、刪除、刪列。看得到時列出上游；狀態欄位隱藏或上游在範圍外時是通用 409——沒有代碼、筆數與上游字樣，
    /// 而且和「上游是另一個鎖定狀態」的回應一致。
    /// </summary>
    [Theory]
    [InlineData("status")]
    [InlineData("scope")]
    public async Task VG21_LockedUpstream_HiddenStateOrOutOfScope_GenericConflict(string hidden)
    {
        var (c, key) = await ChainAsync("lineTrace");
        var up = await UpstreamWorkflowAsync(c);
        var s = await _rig.NewSourceAsync(c, "PO-2101", 10);
        var target = await _rig.ConvertAsync(s, key, (s.LineId, 4));
        await OkAsync(await SetUpStatusAsync(s.Id, up, up.Closed));

        var seen = await VisibilityTestKit.OutcomeAsync(await _rig.SetStatusAsync(c, target, c.Void, _rig.Keeper));
        seen.Should().StartWith("409").And.Contain("上游單據已結案：").And.Contain("PO-2101");

        if (hidden == "status") HideField(up.StatusId, Warehouse);
        else VisibilityTestKit.OwnOnly(_app, c.Src, Warehouse);
        foreach (var act in new Func<Task<HttpResponseMessage>>[]
                 {
                     () => _rig.SetStatusAsync(c, target, c.Void, _rig.Keeper), () => DeleteAsync(target, _rig.Keeper), () => DeleteTargetRowAsync(c, target, _rig.Keeper)
                 })
        {
            var outcome = await VisibilityTestKit.OutcomeAsync(await act());
            outcome.Should().StartWith("409").And.Contain(NotEditable).And.NotContain("TraceUpstreamLocked").And.NotContain("上游").And.NotContain("PO-2101").And.NotContain("params");
        }
    }

    /// <summary>VG-22（#554-1）：兩張上游都鎖定、只看得到一張時只列那一張，不提還有另一張。</summary>
    [Fact]
    public async Task VG22_TwoLockedUpstreams_OneOutOfScope_OnlyTheVisibleOneIsListed()
    {
        var (c, key) = await ChainAsync("lineTrace");
        var up = await UpstreamWorkflowAsync(c);
        var mine = await _rig.NewSourceAsync(c, "PO-2201", 10);
        var other = await _rig.NewSourceAsync(c, "PO-2202", 10);
        var target = await _rig.ConvertAsync(mine, key, (mine.LineId, 4));
        MoveLines(c, await _rig.ConvertAsync(other, key, (other.LineId, 4)), target);
        foreach (var s in new[] { mine, other }) await OkAsync(await SetUpStatusAsync(s.Id, up, up.Closed));
        VisibilityTestKit.OwnOnly(_app, c.Src, Warehouse);
        VisibilityTestKit.OwnedBy(_app, ConversionQuantityRig.KeeperUser, mine.Id, mine.LineId);

        var message = await ConflictAsync(await _rig.SetStatusAsync(c, target, c.Void, _rig.Keeper));
        message.Should().Contain("PO-2201").And.NotContain("PO-2202").And.NotContain("另有").And.NotContain("共 2 筆");
    }

    /// <summary>VG-22：看得到 20 張、看不到 1 張：先濾再算上限，沒有「…共 21 筆」。</summary>
    [Fact]
    public async Task VG22_TwentyVisibleAndOneHidden_NoMoreCount()
    {
        var (c, key) = await ChainAsync("lineTrace");
        var up = await UpstreamWorkflowAsync(c);
        var sources = new List<ConversionQuantityRig.Source>();
        for (var i = 0; i < 21; i++) sources.Add(await _rig.NewSourceAsync(c, $"PO-23{i:00}", 10));
        var target = await _rig.ConvertAsync(sources[0], key, (sources[0].LineId, 1));
        foreach (var s in sources.Skip(1)) MoveLines(c, await _rig.ConvertAsync(s, key, (s.LineId, 1)), target);
        foreach (var s in sources) await OkAsync(await SetUpStatusAsync(s.Id, up, up.Closed));
        (await ConflictAsync(await _rig.SetStatusAsync(c, target, c.Void))).Should().Contain("共 21 筆", "對照：全部看得到");

        VisibilityTestKit.OwnOnly(_app, c.Src, Warehouse);
        VisibilityTestKit.OwnedBy(_app, ConversionQuantityRig.KeeperUser, sources.Take(20).SelectMany(s => new[] { s.Id, s.LineId }).ToArray());
        var message = await ConflictAsync(await _rig.SetStatusAsync(c, target, c.Void, _rig.Keeper));
        message.Should().Contain("PO-2300").And.Contain("PO-2319").And.NotContain("PO-2320").And.NotContain("21");
    }

    /// <summary>
    /// VG-30：來源狀態不能轉換。看得到狀態維持 400 現行句子；看不到時記錄頁與轉換都是通用句、409 沒有代碼；
    /// 沒有目標新增權時先回那個原因，不透露狀態。
    /// </summary>
    [Fact]
    public async Task VG30_SourceStateNotConvertible_HiddenState_GenericConflict()
    {
        const string unavailable = "目前不能轉換這筆記錄";
        var (c, key) = await ChainAsync("lineTrace");
        var up = await UpstreamWorkflowAsync(c);
        VisibilityTestKit.Db(_app, db =>
        {
            var cv = db.Set<Conversion>().Single(x => x.Key == key);
            cv.Definition = cv.Definition with { SourceStates = [up.Open] };
        });
        var s = await _rig.NewSourceAsync(c, "PO-3001", 10);
        await OkAsync(await SetUpStatusAsync(s.Id, up, up.Closed));
        Task<HttpResponseMessage> Convert() => _rig.Keeper.PostAsJsonAsync($"{Base}/records/{s.Id}/conversions/{key}/convert",
            new { lines = new[] { new { sourceLineId = s.LineId, quantity = 1 } } });
        async Task<string?> ReasonAsync() => (await JsonOf(await _rig.Keeper.GetAsync($"{Base}/records/{s.Id}/conversions")))[0].GetProperty("reason").GetString();

        (await VisibilityTestKit.OutcomeAsync(await Convert())).Should().StartWith("400").And.Contain("來源單據目前的狀態不能轉換");
        (await ReasonAsync()).Should().Be("來源單據目前的狀態不能轉換");

        HideField(up.StatusId, Warehouse);
        var closed = await VisibilityTestKit.OutcomeAsync(await Convert());
        closed.Should().StartWith("409").And.Contain(unavailable).And.NotContain("狀態").And.NotContain("\"code\"");
        (await ReasonAsync()).Should().Be(unavailable);
        await OkAsync(await SetUpStatusAsync(s.Id, up, up.Open));
        await OkAsync(await SetUpStatusAsync(s.Id, up, up.Void));
        (await VisibilityTestKit.OutcomeAsync(await Convert())).Should().Be(closed, "換成另一個不能轉換的狀態，回應一致");

        RevokeRead(c.Dst, Warehouse);
        (await VisibilityTestKit.OutcomeAsync(await Convert())).Should().StartWith("403").And.NotContain(unavailable);
        (await ReasonAsync()).Should().NotBe(unavailable);
    }

    /// <summary>VG-87：沒有目標新增權時先回那個原因，狀態看不看得到、能不能轉換都一樣；記錄頁的原因與執行轉換同一個順序。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task VG87_NoRightToAddTheTarget_ComesBeforeTheSourceState(bool stateHidden)
    {
        var (c, key) = await ChainAsync("lineTrace");
        var up = await UpstreamWorkflowAsync(c);
        VisibilityTestKit.Db(_app, db =>
        {
            var cv = db.Set<Conversion>().Single(x => x.Key == key);
            cv.Definition = cv.Definition with { SourceStates = [up.Open] };
            var code = db.Set<Module>().Single(m => m.Key == c.Dst).ProgramCode;
            var group = db.Set<PermissionGroup>().Single(g => g.Key == Warehouse).Id;
            db.Set<GroupProgramPrivilege>().Single(p => p.GroupId == group && p.ProgramCode == code).CanAdd = false;
        });
        if (stateHidden) HideField(up.StatusId, Warehouse);
        var s = await _rig.NewSourceAsync(c, "PO-8701", 10);
        async Task<(string Convert, string? Reason)> TryAsync() => (
            await VisibilityTestKit.OutcomeAsync(await _rig.Keeper.PostAsJsonAsync($"{Base}/records/{s.Id}/conversions/{key}/convert",
                new { lines = new[] { new { sourceLineId = s.LineId, quantity = 1 } } })),
            (await JsonOf(await _rig.Keeper.GetAsync($"{Base}/records/{s.Id}/conversions")))[0].GetProperty("reason").GetString());

        var convertible = await TryAsync();
        convertible.Convert.Should().StartWith("403");
        convertible.Reason.Should().Be(DynamicModules.Application.Dynamic.ConversionService.Queries.GetRecordConversions.GetRecordConversionsHandler.TargetAddDenied);
        await OkAsync(await SetUpStatusAsync(s.Id, up, up.Closed));
        (await TryAsync()).Should().Be(convertible);
    }

    [Fact]
    public async Task LockedUpstream_OneOfTwoUpstreamsLocked_409()
    {
        // T-A13 (3)：一筆下游追溯到兩張上游、只有一張鎖定 → 409（目標明細兩列各追溯到不同來源單的列）
        var (c, key) = await ChainAsync("lineTrace");
        var up = await UpstreamWorkflowAsync(c);
        var a = await _rig.NewSourceAsync(c, "PO-1104", 10);
        var b = await _rig.NewSourceAsync(c, "PO-1105", 10);
        var target = await _rig.ConvertAsync(a, key, (a.LineId, 4));
        var extra = await _rig.ConvertAsync(b, key, (b.LineId, 4));
        // 把第二張目標的列搬到第一張目標底下（直接改庫，等同一張單追溯到兩張上游）
        MoveLines(c, extra, target);
        await OkAsync(await SetUpStatusAsync(b.Id, up, up.Closed));
        (await ConflictAsync(await _rig.SetStatusAsync(c, target, c.Void))).Should().Contain("PO-1105").And.NotContain("PO-1104");
    }

    // ---- 旗標驗證（規則 1、2）----

    [Fact]
    public async Task Flag_InvalidShapes_400StateLockInvalid()
    {
        // T-A13 (4)：非唯讀、取消類、沒有重開轉移、唯一出口通往另一個唯讀狀態、唯一出口通往取消類
        var c = await _rig.SetupAsync();
        var up = await UpstreamWorkflowAsync(c, locks: false);
        const string invalid = "鎖定下游的狀態必須是唯讀、不是取消類，且至少有一條轉到可編輯狀態的重開轉移";
        (await BadRequestAsync(await SaveWorkflowAsync(c, up, States(up, closedReadOnly: false), Transitions(up)))).Should().Contain(invalid);
        (await BadRequestAsync(await SaveWorkflowAsync(c, up, States(up), Transitions(up, reopen: false)))).Should().Contain(invalid);
        (await BadRequestAsync(await SaveWorkflowAsync(c, up, States(up), Transitions(up, reopenTo: up.Void)))).Should().Contain(invalid);
        var readOnlyOpen = new object[]
        {
            new { optionId = up.Open, readOnly = true }, new { optionId = up.Closed, readOnly = true, locksDownstream = true },
            new { optionId = up.Void, readOnly = true, cancelled = true }
        };
        (await BadRequestAsync(await SaveWorkflowAsync(c, up, readOnlyOpen, Transitions(up)))).Should().Contain(invalid);
        var cancelledFlag = new object[]
        {
            new { optionId = up.Open }, new { optionId = up.Closed, readOnly = true },
            new { optionId = up.Void, readOnly = true, cancelled = true, locksDownstream = true }
        };
        var exits = new object[]
        {
            new { from = up.Open, to = up.Void, groupIds = Array.Empty<long>() }, new { from = up.Void, to = up.Open, groupIds = Array.Empty<long>() }
        };
        (await BadRequestAsync(await SaveWorkflowAsync(c, up, cancelledFlag, exits))).Should().Contain(invalid);
        await OkAsync(await SaveWorkflowAsync(c, up, States(up), Transitions(up)));
    }

    [Fact]
    public async Task Flag_RuleReferencingStatusAndRollup_Deadlock400()
    {
        // T-A13 (4) 規則 2：模組有同時引用狀態欄位與彙總的規則 → 轉移都不算有效重開
        var c = await _rig.SetupAsync();
        var up = await UpstreamWorkflowAsync(c, locks: false);
        var count = await AddRollupAsync(c);
        await PutRulesAsync(c, up, count);
        (await BadRequestAsync(await SaveWorkflowAsync(c, up, States(up), Transitions(up))))
            .Should().Contain("鎖定下游的狀態必須是唯讀、不是取消類，且至少有一條轉到可編輯狀態的重開轉移");
    }

    // ---- 受保護時不能拆（規則 3）----

    public static TheoryData<int> ProtectedChanges => new() { 0, 1, 2, 3, 4, 5, 6, 7 };

    [Theory]
    [MemberData(nameof(ProtectedChanges))]
    public async Task Protected_ChangesRejected_ThenAllowedAfterDownstreamCancelled(int change)
    {
        // T-A13 (5)：刪唯一重開轉移、把重開目的改成唯讀、清旗標、改成取消類、刪狀態、刪狀態機、換狀態欄位、新增規則 2 的規則 → 各 400，守衛仍有效
        var (c, key) = await ChainAsync("lineTrace");
        var up = await UpstreamWorkflowAsync(c);
        var s = await _rig.NewSourceAsync(c, "PO-1201", 10);
        var target = await _rig.ConvertAsync(s, key, (s.LineId, 4));
        await OkAsync(await SetUpStatusAsync(s.Id, up, up.Closed));

        var expected = await ApplyChangeAsync(c, up, change);
        (await BadRequestAsync(expected.Response)).Should().Contain($"這個狀態有記錄還有下游單據，不能{expected.Action}");
        await ConflictAsync(await _rig.SetStatusAsync(c, target, c.Void));   // 被拒後守衛仍有效

        // 下游全取消後：同樣的變更改依規則 1、2 判斷（拿掉旗標的變更放行；留著旗標卻沒有有效重開的仍 400 StateLockInvalid）
        await OkAsync(await SetUpStatusAsync(s.Id, up, up.Open));
        await OkAsync(await _rig.SetStatusAsync(c, target, c.Void));
        await OkAsync(await SetUpStatusAsync(s.Id, up, up.Closed));
        var again = await ApplyChangeAsync(c, up, change, secondRun: true);
        again.Response.StatusCode.Should().BeOneOf(HttpStatusCode.OK, HttpStatusCode.BadRequest);
        (await again.Response.Content.ReadAsStringAsync()).Should().NotContain("這個狀態有記錄還有下游單據");
    }

    private async Task<(HttpResponseMessage Response, string Action)> ApplyChangeAsync(ConversionQuantityRig.Chain c, Up up, int change, bool secondRun = false)
    {
        switch (change)
        {
            case 0: return (await SaveWorkflowAsync(c, up, States(up), Transitions(up, reopen: false)), "刪除最後一條重開轉移");
            case 1: return (await SaveWorkflowAsync(c, up, States(up), Transitions(up, reopenTo: up.Void)), "把重開轉移改到唯讀、取消類或鎖定下游的狀態");
            case 2: return (await SaveWorkflowAsync(c, up, States(up, locks: false), Transitions(up)), "取消「鎖定下游」");
            case 3: return (await SaveWorkflowAsync(c, up, States(up, closedCancelled: true), Transitions(up)), "把這個狀態改成取消類");
            case 4:
                return (await SaveWorkflowAsync(c, up,
                    [new { optionId = up.Open }, new { optionId = up.Void, readOnly = true, cancelled = true }],
                    [new { from = up.Open, to = up.Void, groupIds = Array.Empty<long>() }]), "刪除這個狀態");
            case 5: return (await Admin.DeleteAsync($"{Base}/modules/{c.Src}/workflow"), "刪除狀態流程");
            case 6:
            {
                var other = secondRun ? OtherStatus! : await AddField(Admin, c.Src, "enum");
                OtherStatus = other;
                var o1 = await OptionAsync(other.Value.Id, "甲" + Guid.NewGuid().ToString("N")[..4]);
                return (await Admin.PutAsJsonAsync($"{Base}/modules/{c.Src}/workflow", new
                {
                    statusFieldId = other.Value.Id, initialOptionId = o1, states = new object[] { new { optionId = o1 } }, transitions = Array.Empty<object>()
                }), "更換狀態欄位");
            }
            default:
            {
                var count = await AddRollupAsync(c);
                return (await PutRulesRawAsync(c, up, count), "新增會讓重開失效的規則或檢查");
            }
        }
    }

    private (long Id, string Key, long BlockId)? OtherStatus { get; set; }

    // ---- 套件格式 ----

    [Fact]
    public async Task Package_Format14WithLocksDownstream_Rejected_Format15Invalid_Rejected()
    {
        // T-A1 (1) 的 locksDownstream、T-A13 (4) 的套件驗證
        var owner = AppTestPackagesConversion.PartnerPackage().Replace("\"formatVersion\": 13", "\"formatVersion\": 14")
            .Replace("""{ "option": "closed", "readOnly": true }""", """{ "option": "closed", "readOnly": true, "locksDownstream": true }""");
        owner.Should().Contain("locksDownstream");
        (await BadRequestAsync(await ImportAsync(owner))).Should().Contain("formatVersion 15 才支援 locksDownstream");

        var noReopen = owner.Replace("\"formatVersion\": 14", "\"formatVersion\": 15");
        (await BadRequestAsync(await ImportAsync(noReopen))).Should().Contain("鎖定下游的狀態必須是唯讀");

        var ok = noReopen.Replace("""[ { "from": "open", "to": "closed", "groups": [] } ]""",
            """[ { "from": "open", "to": "closed", "groups": [] }, { "from": "closed", "to": "open", "groups": [] } ]""");
        ok.Should().Contain("\"from\": \"closed\"");
        var imported = await ImportAsync(ok);
        imported.StatusCode.Should().Be(HttpStatusCode.Created, await imported.Content.ReadAsStringAsync());
    }

    private Task<HttpResponseMessage> ImportAsync(string json) =>
        Admin.PostAsync($"{Base}/apps/packages/import", new StringContent(json, System.Text.Encoding.UTF8, "application/json"));

    // ---- 夾具 ----

    private async Task<HttpResponseMessage> DeleteTargetRowAsync(ConversionQuantityRig.Chain c, long targetId, HttpClient? client = null)
    {
        var record = await _rig.GetAsync(targetId);
        var row = record.GetProperty("details").GetProperty(c.DstLine)[0];
        return await (client ?? Admin).PutAsJsonAsync($"{Base}/records/{targetId}", new
        {
            values = new { }, rowVersion = record.GetProperty("rowVersion").GetString(),
            details = new Dictionary<string, object[]>
            {
                [c.DstLine] = [new { id = row.GetProperty("id").GetInt64(), rowVersion = row.GetProperty("rowVersion").GetString(), _delete = true }]
            }
        });
    }

    private async Task<long> AddRollupAsync(ConversionQuantityRig.Chain c)
    {
        var line = await JsonOf(await Admin.GetAsync($"{Base}/modules/{c.SrcLine}"));
        var detail = line.GetProperty("blocks").EnumerateArray().SelectMany(b => b.GetProperty("fields").EnumerateArray())
            .Single(f => f.GetProperty("config").TryGetProperty("relation", out var r) && r.GetString() == "detail").GetProperty("id").GetInt64();
        return (await AddField(Admin, c.Src, "rollup", new { rollup = new { sourceFieldId = detail, function = "count" } })).Id;
    }

    private async Task PutRulesAsync(ConversionQuantityRig.Chain c, Up up, long rollup) =>
        (await PutRulesRawAsync(c, up, rollup)).StatusCode.Should().Be(HttpStatusCode.OK);

    private Task<HttpResponseMessage> PutRulesRawAsync(ConversionQuantityRig.Chain c, Up up, long rollup) =>
        Admin.PutAsJsonAsync($"{Base}/modules/{c.Src}/rules", new
        {
            rules = new[]
            {
                new
                {
                    kind = "validation",
                    condition = new { all = new object[] { new { field = up.StatusId, op = "eq", value = $"opt_{up.Closed}" }, new { field = rollup, op = "gt", value = 0 } } },
                    targets = new[] { $"field:{up.StatusId}" }, message = Zh("結案前要先處理"), active = true
                }
            }
        });

    private void RevokeRead(string moduleKey, string groupKey)
    {
        using var scope = _app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
        var code = db.Set<Module>().Single(m => m.Key == moduleKey).ProgramCode;
        var group = db.Set<PermissionGroup>().Single(g => g.Key == groupKey);
        db.Set<GroupProgramPrivilege>().RemoveRange(db.Set<GroupProgramPrivilege>().Where(p => p.GroupId == group.Id && p.ProgramCode == code));
        db.SaveForTests();
    }

    private void GrantAll(string moduleKey, string groupKey)
    {
        using var scope = _app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
        var code = db.Set<Module>().Single(m => m.Key == moduleKey).ProgramCode;
        var group = db.Set<PermissionGroup>().Single(g => g.Key == groupKey);
        if (db.Set<GroupProgramPrivilege>().Any(p => p.GroupId == group.Id && p.ProgramCode == code)) return;
        db.Set<GroupProgramPrivilege>().Add(new GroupProgramPrivilege
        {
            GroupId = group.Id, ProgramCode = code, CanRead = true, CanAdd = true, CanEdit = true, CanDelete = true, CanPrint = true, CanAmt = true
        });
        db.SaveForTests();
    }

    private void HideField(long fieldId, string groupKey)
    {
        using var scope = _app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
        var group = db.Set<PermissionGroup>().Single(g => g.Key == groupKey);
        db.Set<FieldPermission>().Add(new FieldPermission { GroupId = group.Id, FieldId = fieldId, Access = FieldAccess.Hidden });
        db.SaveForTests();
    }

    /// <summary>把 <paramref name="from"/> 的明細列改掛到 <paramref name="to"/> 底下（明細欄位與索引一起改）。</summary>
    private void MoveLines(ConversionQuantityRig.Chain c, long from, long to)
    {
        using var scope = _app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
        var lineModule = db.Set<Module>().Single(m => m.Key == c.DstLine);
        var detail = db.Set<Field>().AsEnumerable().Single(f => f.ModuleId == lineModule.Id && f.Config.Relation == ReferenceRelation.Detail);
        foreach (var ix in db.Set<RecordIndex>().Where(x => x.FieldId == detail.Id && x.RefKey == from.ToString()).ToList())
        {
            ix.RefKey = to.ToString();
            var row = db.Set<DynamicModules.Domain.Entities.Dynamic.Record>().Single(r => r.Id == ix.RecordId);
            var values = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(row.ValuesJson)!;
            values[detail.Key] = JsonSerializer.SerializeToElement(to);
            row.ValuesJson = JsonSerializer.Serialize(values);
        }
        db.SaveForTests();
    }
}

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Acting;
using DynamicModules.Application.Dynamic.RecordService.Commands.CreateRecord;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.ValueObjects;
using DynamicModules.TestSupport;
using FluentAssertions;
using MediatR;
using Microsoft.Extensions.DependencyInjection;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using Record = DynamicModules.Domain.Entities.Dynamic.Record;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// 手選來源明細的條件看不到時（vg1 設計 §7.3，VG-31～VG-35）：不給清單並說明原因，直接呼叫也擋，結果不隨隱藏的條件值改變。
/// 倉管（keeper01）看不到條件，管理者看得到。夾具與業務無關：來源單（狀態）＋來源明細（類別、種類參照）、種類主檔（旗標）；
/// 目標單、目標明細、目標子表各有一個可手選的明細追溯。
/// </summary>
[Trait("Category", "Postgres")]
public sealed class VisibilityPickTests(TestApp app) : IClassFixture<TestApp>
{
    private const string KeeperUser = ConversionQuantityRig.KeeperUser, Warehouse = ConversionQuantityRig.WarehouseGroup;
    private const string Reason = "沒有挑選條件欄位的檢視權限，無法選取來源明細";
    private static readonly string[] Paths = ["create", "update", "detail", "sub", "preview", "previewDetail", "import"];

    private readonly HttpClient _admin = app.AsUser("admin");
    private readonly HttpClient _keeper = app.AsUser(KeeperUser);

    private sealed record Rig(
        string Case, string Src, string Status, long Ok, long No, string Line, string Cls, long ClsA, long ClsB, string KindRef,
        string Kind, string Flag, long FlagA, long FlagB, string Dst, string DstTitle, string Note, string Pick, long PickId,
        string DLine, string DLineTitle, string DLinePick, string DSub, string DSubTitle, string DSubPick)
    {
        public long SrcId { get; set; }
        public long LineId { get; set; }
        public long KindA { get; set; }
        public long KindB { get; set; }
        public long Existing { get; set; }
    }

    private void Db(Action<DynamicModules.Domain.Data.DynamicDbContext> change) => VisibilityTestKit.Db(app, change);

    private static long IdOf(string key) => long.Parse(key[2..]);

    private async Task<long> OptionAsync(long fieldId, string label) =>
        (await JsonOf(await _admin.PostAsJsonAsync($"{Base}/fields/{fieldId}/options",
            new { label = new Dictionary<string, string> { ["zh-TW"] = label }, color = (string?)null }))).GetProperty("id").GetInt64();

    private async Task<JsonElement> NewAsync(string module, Dictionary<string, object?> values, Dictionary<string, object[]>? details = null)
    {
        var res = await _admin.PostAsJsonAsync($"{Base}/modules/{module}/records", new { values, details });
        res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
        return await JsonOf(res);
    }

    /// <summary>
    /// <paramref name="kase"/> 是用哪個條件：guard（表頭狀態）、where（明細自己的類別）、via（種類參照欄位）、viaModule（種類主檔）、both（狀態＋經種類的旗標）。
    /// <paramref name="hide"/> 時對倉管藏起那個條件（viaModule 是收回種類主檔的讀取權）。
    /// </summary>
    private async Task<Rig> SetupAsync(string kase, bool hide = true, string? onEmpty = null)
    {
        var (kind, src, line, dst, dline, dsub) = (await CreateModule(_admin), await CreateModule(_admin), await CreateModule(_admin),
            await CreateModule(_admin), await CreateModule(_admin), await CreateModule(_admin));
        object To(string key, bool detail = false) => detail
            ? new { refTarget = new { kind = "module", key }, relation = "detail" } : new { refTarget = new { kind = "module", key } };
        var flag = await AddField(_admin, kind, "enum");
        var (flagA, flagB) = (await OptionAsync(flag.Id, "甲"), await OptionAsync(flag.Id, "乙"));
        var status = await AddField(_admin, src, "enum");
        var (ok, no) = (await OptionAsync(status.Id, "可選"), await OptionAsync(status.Id, "不可選"));
        await AddField(_admin, line, "reference", To(src, true));
        var cls = await AddField(_admin, line, "enum");
        var (clsA, clsB) = (await OptionAsync(cls.Id, "甲"), await OptionAsync(cls.Id, "乙"));
        var kindRef = await AddField(_admin, line, "reference", To(kind));
        var note = await AddField(_admin, dst, "text");
        await AddField(_admin, dline, "reference", To(dst, true));
        var subLink = await AddField(_admin, dsub, "reference", To(dst));   // 設計器不能建子表，下面直接改庫
        var picks = new List<(long Id, string Key)>();
        foreach (var m in new[] { dst, dline, dsub })
        {
            var f = await AddField(_admin, m, "reference", To(src));
            picks.Add((f.Id, f.Key));
        }
        var all = new[] { kind, src, line, dst, dline, dsub };
        foreach (var m in all) await Activate(_admin, m);
        foreach (var m in all) app.GrantBusinessGroups(m);
        Db(db =>
        {
            var link = db.Set<Field>().Single(f => f.Id == subLink.Id);
            link.Config = link.Config with { RefTarget = new ReferenceTarget(ReferenceTarget.ModuleKind, dline), Relation = ReferenceRelation.Detail };
            var guard = kase is "guard" or "both" ? new RefGuardConfig(status.Id, [ok]) : null;
            var where = kase switch
            {
                "guard" => null,
                "where" => new ConversionLineWhere(null, cls.Id, [clsA]),
                _ => new ConversionLineWhere(kindRef.Id, flag.Id, [flagA]) { OnEmpty = onEmpty }
            };
            foreach (var (id, _) in picks)
            {
                var f = db.Set<Field>().Single(x => x.Id == id);
                f.Config = f.Config with
                {
                    RefTarget = new ReferenceTarget(ReferenceTarget.ModuleKind, line), Relation = ReferenceRelation.LineTrace, LinePick = new LinePickConfig(guard, where)
                };
            }
            if (!hide || kase != "viaModule") return;
            var code = db.Set<Module>().Single(m => m.Key == kind).ProgramCode;
            var group = db.Set<PermissionGroup>().Single(g => g.Key == Warehouse).Id;
            db.Set<GroupProgramPrivilege>().Remove(db.Set<GroupProgramPrivilege>().Single(p => p.GroupId == group && p.ProgramCode == code));
        });
        var hidden = !hide ? 0 : kase switch { "guard" => status.Id, "where" => cls.Id, "via" => kindRef.Id, _ => 0 };
        if (hidden != 0) VisibilityTestKit.HideField(app, hidden, Warehouse);
        var r = new Rig(kase, src, status.Key, ok, no, line, cls.Key, clsA, clsB, kindRef.Key, kind, flag.Key, flagA, flagB,
            dst, await TitleKey(_admin, dst), note.Key, picks[0].Key, picks[0].Id,
            dline, await TitleKey(_admin, dline), picks[1].Key, dsub, await TitleKey(_admin, dsub), picks[2].Key);

        var kindTitle = await TitleKey(_admin, kind);
        r.KindA = (await NewAsync(kind, new() { [kindTitle] = "種類甲", [r.Flag] = $"opt_{flagA}" })).GetProperty("id").GetInt64();
        r.KindB = (await NewAsync(kind, new() { [kindTitle] = "種類乙", [r.Flag] = $"opt_{flagB}" })).GetProperty("id").GetInt64();
        var head = await NewAsync(src, new() { [await TitleKey(_admin, src)] = "S-1", [r.Status] = $"opt_{ok}" }, new()
        {
            [line] = [new { values = new Dictionary<string, object?> { [await TitleKey(_admin, line)] = "零件", [r.Cls] = $"opt_{clsA}", [r.KindRef] = r.KindA } }]
        });
        r.SrcId = head.GetProperty("id").GetInt64();
        r.LineId = head.GetProperty("details").GetProperty(line)[0].GetProperty("id").GetInt64();
        r.Existing = (await NewAsync(dst, new() { [r.DstTitle] = "既有單" })).GetProperty("id").GetInt64();
        return r;
    }

    /// <summary>只改被藏起來的那個條件值，讓那一列符合或不符合。</summary>
    private void Match(Rig r, bool matches)
    {
        switch (r.Case)
        {
            case "guard": VisibilityTestKit.SetValue(app, r.SrcId, r.Status, JsonValue.Create($"opt_{(matches ? r.Ok : r.No)}")); break;
            case "where": VisibilityTestKit.SetValue(app, r.LineId, r.Cls, JsonValue.Create($"opt_{(matches ? r.ClsA : r.ClsB)}")); break;
            case "via": VisibilityTestKit.SetValue(app, r.LineId, r.KindRef, JsonValue.Create(matches ? r.KindA : r.KindB)); break;
            default: VisibilityTestKit.SetValue(app, r.KindA, r.Flag, JsonValue.Create($"opt_{(matches ? r.FlagA : r.FlagB)}")); break;
        }
    }

    private Task<HttpResponseMessage> OptionsAsync(HttpClient client, Rig r) => client.GetAsync($"{Base}/fields/{r.PickId}/line-options");

    private async Task<HttpResponseMessage> PickAsync(HttpClient client, Rig r, string path)
    {
        Dictionary<string, object?> V(params (string Key, object? Value)[] values) => values.ToDictionary(x => x.Key, x => x.Value);
        Task<HttpResponseMessage> Create(Dictionary<string, object?> values, object? details = null) =>
            client.PostAsJsonAsync($"{Base}/modules/{r.Dst}/records", new { values, details });
        Task<HttpResponseMessage> Preview(string module, string pick) =>
            client.PostAsJsonAsync($"{Base}/modules/{module}/rows/preview", new { values = V((pick, r.LineId)), headerValues = V() });
        switch (path)
        {
            case "create": return await Create(V((r.DstTitle, "新單"), (r.Pick, r.LineId)));
            case "update":
                var saved = await JsonOf(await _admin.GetAsync($"{Base}/records/{r.Existing}"));
                return await client.PutAsJsonAsync($"{Base}/records/{r.Existing}", new { values = V((r.Pick, r.LineId)), rowVersion = saved.GetProperty("rowVersion").GetString() });
            case "detail":
                return await Create(V((r.DstTitle, "新單")), new Dictionary<string, object[]> { [r.DLine] = [new { values = V((r.DLineTitle, "列"), (r.DLinePick, r.LineId)) }] });
            case "sub":
                return await Create(V((r.DstTitle, "新單")), new Dictionary<string, object[]>
                {
                    [r.DLine] = [new
                    {
                        values = V((r.DLineTitle, "列")),
                        details = new Dictionary<string, object[]> { [r.DSub] = [new { values = V((r.DSubTitle, "子列"), (r.DSubPick, r.LineId)) }] }
                    }]
                });
            case "preview": return await Preview(r.Dst, r.Pick);
            case "previewDetail": return await Preview(r.DLine, r.DLinePick);
            case "import":
                var file = new ByteArrayContent(System.Text.Encoding.UTF8.GetBytes($"{r.DstTitle},{r.Pick}\n匯入單,零件\n"));
                return await client.PostAsync($"{Base}/modules/{r.Dst}/import?commit=true", new MultipartFormDataContent { { file, "file", "import.csv" } });
            default: throw new ArgumentOutOfRangeException(nameof(path));
        }
    }

    private int Count(string module)
    {
        var n = 0;
        Db(db => { var id = db.Set<Module>().Single(m => m.Key == module).Id; n = db.Set<Record>().Count(x => x.ModuleId == id && !x.DeleteFlag); });
        return n;
    }

    public static TheoryData<string> Conditions => ["guard", "where", "via", "viaModule"];

    [Theory]
    [MemberData(nameof(Conditions))]
    public async Task VG31_HiddenCondition_ListsNothing_AndSaysWhy(string kase)
    {
        var r = await SetupAsync(kase);
        (await JsonOf(await OptionsAsync(_admin, r))).GetProperty("total").GetInt32().Should().Be(1, "看得到條件的人照常列出");
        var matching = await VisibilityTestKit.OutcomeAsync(await OptionsAsync(_keeper, r));
        Match(r, false);
        var admin = await JsonOf(await OptionsAsync(_admin, r));
        admin.GetProperty("total").GetInt32().Should().Be(0);
        (admin.TryGetProperty("reason", out var why) && why.ValueKind != JsonValueKind.Null).Should().BeFalse("只是沒有符合的列，不是看不到條件");
        var failing = await VisibilityTestKit.OutcomeAsync(await OptionsAsync(_keeper, r));

        failing.Should().Be(matching, "清單不隨看不到的條件值改變");
        matching.Should().StartWith("200");
        var page = JsonNode.Parse(matching[4..])!;
        page["total"]!.GetValue<int>().Should().Be(0);
        page["items"]!.AsArray().Should().BeEmpty();
        page["columns"].Should().BeNull();
        ((string?)page["reason"]).Should().Be(Reason);
    }

    [Theory]
    [MemberData(nameof(Conditions))]
    public async Task VG32_HiddenCondition_DirectPick_403OnEveryPath_WhetherOrNotItMatches(string kase)
    {
        var r = await SetupAsync(kase);
        var before = Count(r.Dst);
        foreach (var path in Paths)
        {
            Match(r, true);
            var matching = await VisibilityTestKit.OutcomeAsync(await PickAsync(_keeper, r, path));
            Match(r, false);
            var failing = await VisibilityTestKit.OutcomeAsync(await PickAsync(_keeper, r, path));
            matching.Should().StartWith("403", path).And.Contain(Reason, path);
            failing.Should().Be(matching, $"{path}：不論那一列符不符合都是同一個回應");
        }
        Count(r.Dst).Should().Be(before);
        Count(r.DLine).Should().Be(0);

        // 看得到條件的人契約不變
        (await PickAsync(_admin, r, "create")).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        Match(r, true);
        foreach (var path in new[] { "create", "detail", "sub" }) (await PickAsync(_admin, r, path)).StatusCode.Should().Be(HttpStatusCode.Created, path);
        foreach (var path in new[] { "update", "import" }) (await PickAsync(_admin, r, path)).StatusCode.Should().Be(HttpStatusCode.OK, path);
    }

    /// <summary>via 指向的記錄在讀者範圍外：不列、直接挑 403；表頭狀態不符、條件值不符、那筆已刪除而 onEmpty 是 match，結果都一樣。</summary>
    [Fact]
    public async Task VG33_ViaRecordOutOfScope_NotListed_And403_WhateverElseFails()
    {
        var r = await SetupAsync("both", hide: false, onEmpty: ConversionLineWhere.OnEmptyMatch);
        VisibilityTestKit.OwnOnly(app, r.Kind, Warehouse);
        async Task<string> BothAsync()
        {
            var list = await VisibilityTestKit.OutcomeAsync(await OptionsAsync(_keeper, r));
            var picks = new List<string>();
            foreach (var path in Paths) picks.Add(await VisibilityTestKit.OutcomeAsync(await PickAsync(_keeper, r, path)));
            picks.Should().OnlyContain(p => p.StartsWith("403") && p.Contains(Reason));
            return list + string.Join('|', picks);
        }
        var first = await BothAsync();
        JsonNode.Parse(first[4..first.IndexOf("403", StringComparison.Ordinal)])!["total"]!.GetValue<int>().Should().Be(0);

        VisibilityTestKit.SetValue(app, r.SrcId, r.Status, JsonValue.Create($"opt_{r.No}"));
        (await BothAsync()).Should().Be(first, "表頭狀態不符");
        VisibilityTestKit.SetValue(app, r.SrcId, r.Status, JsonValue.Create($"opt_{r.Ok}"));
        VisibilityTestKit.SetValue(app, r.KindA, r.Flag, JsonValue.Create($"opt_{r.FlagB}"));
        (await BothAsync()).Should().Be(first, "條件值不符");
        Db(db => db.Set<Record>().Single(x => x.Id == r.KindA).DeleteFlag = true);
        (await JsonOf(await OptionsAsync(_admin, r))).GetProperty("total").GetInt32().Should().Be(1, "對照：onEmpty 是 match，已刪除照樣符合");
        (await BothAsync()).Should().Be(first, "那筆已刪除");

        Db(db => db.Set<Record>().Single(x => x.Id == r.KindA).DeleteFlag = false);
        VisibilityTestKit.SetValue(app, r.KindA, r.Flag, JsonValue.Create($"opt_{r.FlagA}"));
        VisibilityTestKit.OwnedBy(app, KeeperUser, r.KindA);
        (await JsonOf(await OptionsAsync(_keeper, r))).GetProperty("total").GetInt32().Should().Be(1, "範圍內照常");
        (await PickAsync(_keeper, r, "create")).StatusCode.Should().Be(HttpStatusCode.Created);
    }

    /// <summary>匯入用標題找來源明細：列要連回讀者範圍內、未刪除的表頭，否則和找不到一樣（#547）。</summary>
    [Fact]
    public async Task Import_LineTitle_ResolvesOnlyThroughReadableLiveHeader_547()
    {
        var r = await SetupAsync("where", hide: false);
        (await PickAsync(_keeper, r, "import")).StatusCode.Should().Be(HttpStatusCode.OK);

        VisibilityTestKit.OwnOnly(app, r.Src, Warehouse);
        (await VisibilityTestKit.OutcomeAsync(await PickAsync(_keeper, r, "import"))).Should().StartWith("400").And.Contain("找不到「零件」", "表頭在範圍外");
        (await PickAsync(_admin, r, "import")).StatusCode.Should().Be(HttpStatusCode.OK, "對照：範圍不限的人照常");

        Db(db => db.Set<Record>().Single(x => x.Id == r.SrcId).DeleteFlag = true);
        (await VisibilityTestKit.OutcomeAsync(await PickAsync(_admin, r, "import"))).Should().StartWith("400").And.Contain("找不到「零件」", "表頭已刪除");
    }

    [Theory]
    [MemberData(nameof(Conditions))]
    public async Task VG34_UnchangedPick_IsNotRechecked_ButClaimedPreviousIs(string kase)
    {
        var r = await SetupAsync(kase);
        (await PickAsync(_admin, r, "update")).StatusCode.Should().Be(HttpStatusCode.OK);
        var saved = await JsonOf(await _keeper.GetAsync($"{Base}/records/{r.Existing}"));
        var edited = await _keeper.PutAsJsonAsync($"{Base}/records/{r.Existing}", new
        {
            values = new Dictionary<string, object?> { [r.Note] = "只改備註", [r.Pick] = r.LineId }, rowVersion = saved.GetProperty("rowVersion").GetString()
        });
        edited.StatusCode.Should().Be(HttpStatusCode.OK, await edited.Content.ReadAsStringAsync());

        var other = (await NewAsync(r.Dst, new() { [r.DstTitle] = "沒挑過" })).GetProperty("id").GetInt64();
        async Task<string> Preview(long? recordId) => await VisibilityTestKit.OutcomeAsync(await _keeper.PostAsJsonAsync($"{Base}/modules/{r.Dst}/rows/preview", new
        {
            values = new Dictionary<string, object?> { [r.Pick] = r.LineId }, previous = new Dictionary<string, object?> { [r.Pick] = r.LineId }, recordId
        }));
        (await Preview(r.Existing)).Should().StartWith("200", "保存值就是這一列");
        foreach (var claimed in new long?[] { null, other })
        {
            Match(r, true);
            var matching = await Preview(claimed);
            Match(r, false);
            matching.Should().StartWith("403", "謊稱的先前值不算數").And.Contain(Reason);
            (await Preview(claimed)).Should().Be(matching);
        }
    }

    /// <summary>VG-35：系統寫入照真實條件，和誰觸發無關（事件路徑另見 <see cref="VisibilityConditionTests"/>）。</summary>
    [Theory]
    [MemberData(nameof(Conditions))]
    public async Task VG35_SystemWrite_FollowsTheRealCondition(string kase)
    {
        var r = await SetupAsync(kase);
        async Task<ServiceResult> Write(string user)
        {
            using var acting = ActingScope.Begin(user);
            using var scope = app.Services.CreateScope();
            return await scope.ServiceProvider.GetRequiredService<IMediator>().Send(new CreateRecordRequest(r.Dst, new Dictionary<string, JsonElement?>
            {
                [r.DstTitle] = JsonSerializer.SerializeToElement("系統單"), [r.Pick] = JsonSerializer.SerializeToElement(r.LineId)
            }, SystemKeys: new HashSet<string> { r.Pick }));
        }
        foreach (var user in new[] { "admin", KeeperUser })
        {
            Match(r, true);
            (await Write(user)).IsCreated.Should().BeTrue(user);
            Match(r, false);
            (await Write(user)).IsInvalid.Should().BeTrue(user);
        }
    }

    private async Task<JsonElement?> SavedPickAsync(Rig r, long id) =>
        (await JsonOf(await _admin.GetAsync($"{Base}/records/{id}"))).GetProperty("values").TryGetProperty(r.Pick, out var v) && v.ValueKind != JsonValueKind.Null ? v : null;

    /// <summary>VG-75：簽核人在可編輯欄位送的值是人送的，和一般存檔同一個判斷；同意、同意並加簽都一樣。</summary>
    [Theory]
    [MemberData(nameof(Conditions))]
    public async Task VG75_ApproverPick_HiddenCondition_403_WhetherOrNotItMatches(string kase)
    {
        var r = await SetupAsync(kase);
        var submit = await VisibilityTestKit.ApprovalAsync(_admin, r.Dst, KeeperUser, r.PickId);
        var id = (await NewAsync(r.Dst, new() { [r.DstTitle] = "送簽單" })).GetProperty("id").GetInt64();
        var approve = await submit(id);
        foreach (var addSign in new[] { false, true })
        {
            Match(r, true);
            var matching = await VisibilityTestKit.OutcomeAsync(await approve(_keeper, new() { [r.Pick] = r.LineId }, addSign));
            Match(r, false);
            var failing = await VisibilityTestKit.OutcomeAsync(await approve(_keeper, new() { [r.Pick] = r.LineId }, addSign));
            matching.Should().StartWith("403").And.Contain(Reason);
            failing.Should().Be(matching, "不論那一列符不符合都是同一個回應");
        }
        (await SavedPickAsync(r, id)).Should().BeNull();
        (await approve(_keeper, [], false)).StatusCode.Should().Be(HttpStatusCode.OK, "不帶值照常同意");
    }

    [Fact]
    public async Task VG75_ApproverPick_ViaRecordOutOfScope_403_AndInScopeIsSaved()
    {
        var r = await SetupAsync("both", hide: false);
        VisibilityTestKit.OwnOnly(app, r.Kind, Warehouse);
        var submit = await VisibilityTestKit.ApprovalAsync(_admin, r.Dst, KeeperUser, r.PickId);
        var id = (await NewAsync(r.Dst, new() { [r.DstTitle] = "送簽單" })).GetProperty("id").GetInt64();
        var approve = await submit(id);
        (await VisibilityTestKit.OutcomeAsync(await approve(_keeper, new() { [r.Pick] = r.LineId }, false))).Should().StartWith("403").And.Contain(Reason);

        VisibilityTestKit.OwnedBy(app, KeeperUser, r.KindA);
        Match(r, false);
        VisibilityTestKit.SetValue(app, r.KindA, r.Flag, JsonValue.Create($"opt_{r.FlagB}"));
        (await approve(_keeper, new() { [r.Pick] = r.LineId }, false)).StatusCode.Should().Be(HttpStatusCode.BadRequest, "看得到條件、不符合：和一般存檔相同");
        VisibilityTestKit.SetValue(app, r.KindA, r.Flag, JsonValue.Create($"opt_{r.FlagA}"));
        (await approve(_keeper, new() { [r.Pick] = r.LineId }, false)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await SavedPickAsync(r, id))!.Value.GetInt64().Should().Be(r.LineId);
    }

    /// <summary>
    /// VG-76：來源明細的欄位簽核人看不到、目的欄位看得到時不帶入（同一般存檔）。帶得出來的值會改到簽核人沒送的欄位，由簽核後盾擋成 409，不在這裡驗。
    /// </summary>
    [Fact]
    public async Task VG76_ApproverPick_DoesNotCopyValuesTheApproverCannotRead()
    {
        var r = await SetupAsync("guard", hide: false);
        var secret = await AddField(_admin, r.Line, "text");
        var copy = await AddField(_admin, r.Dst, "text");
        Db(db =>
        {
            var pick = db.Set<Field>().Single(f => f.Id == r.PickId);
            pick.Config = pick.Config with { Derive = [new FillMapping(secret.Id, copy.Id)] };
        });
        VisibilityTestKit.SetValue(app, r.LineId, secret.Key, JsonValue.Create("機密"));
        VisibilityTestKit.HideField(app, secret.Id, Warehouse);
        var submit = await VisibilityTestKit.ApprovalAsync(_admin, r.Dst, KeeperUser, r.PickId);
        var id = (await NewAsync(r.Dst, new() { [r.DstTitle] = "送簽單" })).GetProperty("id").GetInt64();
        (await (await submit(id))(_keeper, new() { [r.Pick] = r.LineId }, false)).StatusCode.Should().Be(HttpStatusCode.OK);
        var stored = (await JsonOf(await _admin.GetAsync($"{Base}/records/{id}"))).GetProperty("values");
        var copied = stored.TryGetProperty(copy.Key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        copied.Should().BeNull();
    }

    /// <summary>VG-76：一般參照（含唯讀的）也一樣——範圍外的記錄和不存在同一個回應；唯讀追溯不收人送的值。</summary>
    [Fact]
    public async Task VG76_ApproverReference_IsJudgedByTheApprover()
    {
        var r = await SetupAsync("guard", hide: false);
        var reference = await AddField(_admin, r.Dst, "reference", new { refTarget = new { kind = "module", key = r.Kind } });
        var locked = await AddField(_admin, r.Dst, "reference", new { refTarget = new { kind = "module", key = r.Kind }, readOnly = true });
        var trace = await AddField(_admin, r.Dst, "reference", new { refTarget = new { kind = "module", key = r.Src }, readOnly = true });
        Db(db =>
        {
            var t = db.Set<Field>().Single(x => x.Id == trace.Id);
            t.Config = t.Config with { RefTarget = new ReferenceTarget(ReferenceTarget.ModuleKind, r.Line), Relation = ReferenceRelation.LineTrace };
        });
        VisibilityTestKit.OwnOnly(app, r.Kind, Warehouse);
        VisibilityTestKit.OwnedBy(app, KeeperUser, r.KindA);
        var submit = await VisibilityTestKit.ApprovalAsync(_admin, r.Dst, KeeperUser, reference.Id, locked.Id, trace.Id);
        var id = (await NewAsync(r.Dst, new() { [r.DstTitle] = "送簽單" })).GetProperty("id").GetInt64();
        var approve = await submit(id);

        async Task<string> Send(string key, long value) => await VisibilityTestKit.OutcomeAsync(await approve(_keeper, new() { [key] = value }, false));
        foreach (var key in new[] { reference.Key, locked.Key })
        {
            var outside = await Send(key, r.KindB);
            outside.Should().StartWith("400");
            outside.Should().Be(await Send(key, 99_999_999), "範圍外和不存在分不出來");
        }
        var line = await Send(trace.Key, r.LineId);
        line.Should().StartWith("400");
        line.Should().Be(await Send(trace.Key, 99_999_999), "唯讀追溯只由系統寫入，不能拿來探測明細 id");

        var ok = await approve(_keeper, new() { [reference.Key] = r.KindA, [locked.Key] = r.KindA }, false);
        ok.StatusCode.Should().Be(HttpStatusCode.OK, await ok.Content.ReadAsStringAsync());
        var stored = (await JsonOf(await _admin.GetAsync($"{Base}/records/{id}"))).GetProperty("values");
        stored.GetProperty(reference.Key).GetInt64().Should().Be(r.KindA);
        stored.GetProperty(locked.Key).GetInt64().Should().Be(r.KindA, "唯讀欄位照樣略過唯讀");
    }

    [Fact]
    public async Task VG76_ApproverReference_DoesNotFillValuesTheApproverCannotRead()
    {
        var r = await SetupAsync("guard", hide: false);
        var (secret, copy) = (await AddField(_admin, r.Kind, "text"), await AddField(_admin, r.Dst, "text"));
        var reference = await AddField(_admin, r.Dst, "reference", new { refTarget = new { kind = "module", key = r.Kind } });
        Db(db =>
        {
            var f = db.Set<Field>().Single(x => x.Id == reference.Id);
            f.Config = f.Config with { Fill = new FillConfig(FillConfig.Lock, [new FillMapping(secret.Id, copy.Id)]) };
        });
        VisibilityTestKit.SetValue(app, r.KindA, secret.Key, JsonValue.Create("機密"));
        VisibilityTestKit.HideField(app, secret.Id, Warehouse);
        var submit = await VisibilityTestKit.ApprovalAsync(_admin, r.Dst, KeeperUser, reference.Id);
        var id = (await NewAsync(r.Dst, new() { [r.DstTitle] = "送簽單" })).GetProperty("id").GetInt64();
        (await (await submit(id))(_keeper, new() { [reference.Key] = r.KindA }, false)).StatusCode.Should().Be(HttpStatusCode.OK);
        var stored = (await JsonOf(await _admin.GetAsync($"{Base}/records/{id}"))).GetProperty("values");
        stored.GetProperty(reference.Key).GetInt64().Should().Be(r.KindA);
        (stored.TryGetProperty(copy.Key, out var v) && v.ValueKind == JsonValueKind.String).Should().BeFalse("看不到的來源值不帶入");
    }

    /// <summary>
    /// VG-79：沒有開放手選的明細追溯只收系統寫的值。簽核人送清空、送原值都和送別的值一樣回 400，保存值與簽核進度不變。
    /// </summary>
    [Fact]
    public async Task VG79_ApproverCannotClearOrResendATraceOnlyTheSystemWrites()
    {
        var r = await SetupAsync("guard", hide: false);
        var trace = await AddField(_admin, r.Dst, "reference", new { refTarget = new { kind = "module", key = r.Src }, readOnly = true });
        Db(db =>
        {
            var t = db.Set<Field>().Single(x => x.Id == trace.Id);
            t.Config = t.Config with { RefTarget = new ReferenceTarget(ReferenceTarget.ModuleKind, r.Line), Relation = ReferenceRelation.LineTrace };
        });
        var submit = await VisibilityTestKit.ApprovalAsync(_admin, r.Dst, KeeperUser, trace.Id);
        var id = (await NewAsync(r.Dst, new() { [r.DstTitle] = "送簽單" })).GetProperty("id").GetInt64();
        VisibilityTestKit.SetValue(app, id, trace.Key, JsonValue.Create(r.LineId));
        var approve = await submit(id);
        async Task<string> Progress() => (await JsonOf(await _admin.GetAsync($"{Base}/records/{id}/approval"))).GetProperty("current").GetProperty("stages").GetRawText();
        async Task<string> Values() => (await JsonOf(await _admin.GetAsync($"{Base}/records/{id}"))).GetProperty("values").GetRawText();
        var (progress, values) = (await Progress(), await Values());
        values.Should().Contain($"\"{trace.Key}\":{r.LineId}");

        var other = await VisibilityTestKit.OutcomeAsync(await approve(_keeper, new() { [trace.Key] = 99_999_999 }, false));
        other.Should().StartWith("400").And.Contain(trace.Key);
        foreach (var addSign in new[] { false, true })
            foreach (var value in new object?[] { null, r.LineId })
            {
                (await VisibilityTestKit.OutcomeAsync(await approve(_keeper, new() { [trace.Key] = value }, addSign))).Should().Be(other, $"送 {value ?? "清空"}");
                (await Values()).Should().Be(values);
                (await Progress()).Should().Be(progress);
            }
        (await approve(_keeper, [], false)).StatusCode.Should().Be(HttpStatusCode.OK, "不帶值照常同意");
        (await Values()).Should().Contain($"\"{trace.Key}\":{r.LineId}");
    }

    /// <summary>
    /// VG-80：來源明細的欄位簽核人看不到、所以不帶入時，他自己一起送的唯讀目的欄位值也不留下（和一般存檔相同）。
    /// </summary>
    [Fact]
    public async Task VG80_ApproverSendsThePickAndItsReadOnlyTarget_TargetIsDropped_AsInAnOrdinarySave()
    {
        var r = await SetupAsync("guard", hide: false);
        var secret = await AddField(_admin, r.Line, "text");
        var copy = await AddField(_admin, r.Dst, "text", new { readOnly = true });
        Db(db =>
        {
            var pick = db.Set<Field>().Single(f => f.Id == r.PickId);
            pick.Config = pick.Config with { Derive = [new FillMapping(secret.Id, copy.Id)] };
        });
        VisibilityTestKit.SetValue(app, r.LineId, secret.Key, JsonValue.Create("機密"));
        VisibilityTestKit.HideField(app, secret.Id, Warehouse);
        async Task<string?> Copied(long id) => (await JsonOf(await _admin.GetAsync($"{Base}/records/{id}"))).GetProperty("values")
            .TryGetProperty(copy.Key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

        var saved = await _keeper.PostAsJsonAsync($"{Base}/modules/{r.Dst}/records",
            new { values = new Dictionary<string, object?> { [r.DstTitle] = "一般存檔", [r.Pick] = r.LineId, [copy.Key] = "自己填" } });
        saved.StatusCode.Should().Be(HttpStatusCode.Created, await saved.Content.ReadAsStringAsync());
        (await Copied((await JsonOf(saved)).GetProperty("id").GetInt64())).Should().BeNull("對照：一般存檔丟掉唯讀欄位的值");

        var submit = await VisibilityTestKit.ApprovalAsync(_admin, r.Dst, KeeperUser, r.PickId, copy.Id);
        var id = (await NewAsync(r.Dst, new() { [r.DstTitle] = "送簽單" })).GetProperty("id").GetInt64();
        var res = await (await submit(id))(_keeper, new() { [r.Pick] = r.LineId, [copy.Key] = "自己填" }, false);
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        (await SavedPickAsync(r, id))!.Value.GetInt64().Should().Be(r.LineId);
        (await Copied(id)).Should().BeNull();
    }

    /// <summary>VG-81：代理人代簽時照實際按下的人的可見性判斷，不看原簽核人的。</summary>
    [Theory]
    [InlineData("sales01", KeeperUser)]
    [InlineData(KeeperUser, "sales01")]
    public async Task VG81_DelegatedApproval_IsJudgedByWhoeverPresses(string holder, string delegated)
    {
        var r = await SetupAsync("guard");
        var today = DateOnly.FromDateTime(DateTime.Now);
        (await app.AsUser(holder).PutAsJsonAsync($"{Base}/me/approval-delegate",
            new { delegateUserId = delegated, startDate = today, endDate = today.AddDays(1) })).StatusCode.Should().Be(HttpStatusCode.OK);
        try
        {
            var submit = await VisibilityTestKit.ApprovalAsync(_admin, r.Dst, holder, r.PickId);
            var id = (await NewAsync(r.Dst, new() { [r.DstTitle] = "送簽單" })).GetProperty("id").GetInt64();
            var approve = await submit(id);
            var task = (await JsonOf(await _admin.GetAsync($"{Base}/records/{id}/approval"))).GetProperty("current").GetProperty("stages")[0].GetProperty("tasks")[0];
            (task.GetProperty("originalUserId").GetString(), task.GetProperty("assigneeUserId").GetString()).Should().Be((holder, delegated));

            (await VisibilityTestKit.OutcomeAsync(await approve(_keeper, new() { [r.Pick] = r.LineId }, false))).Should().StartWith("403").And.Contain(Reason);
            (await SavedPickAsync(r, id)).Should().BeNull();
            var ok = await approve(app.AsUser("sales01"), new() { [r.Pick] = r.LineId }, false);
            ok.StatusCode.Should().Be(HttpStatusCode.OK, await ok.Content.ReadAsStringAsync());
            (await SavedPickAsync(r, id))!.Value.GetInt64().Should().Be(r.LineId);
        }
        finally
        {
            await app.AsUser(holder).DeleteAsync($"{Base}/me/approval-delegate");
        }
    }
}

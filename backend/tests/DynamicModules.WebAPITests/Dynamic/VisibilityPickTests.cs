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
}

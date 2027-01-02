using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Acting;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Dynamic.ConversionService;
using DynamicModules.Domain.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Domain.ValueObjects;
using DynamicModules.TestSupport;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using Record = DynamicModules.Domain.Entities.Dynamic.Record;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// 數量守衛的訊息不透露看不到的容許比例（vg1 設計 §7.1，VG-11～VG-17）。成敗一律照真實比例，訊息只寫讀者看得到的。
/// 倉管（keeper01）看不到比例，業務（sales01）與管理者看得到。
/// </summary>
[Trait("Category", "Postgres")]
public sealed class VisibilityQuantityTests : IClassFixture<TestApp>
{
    private const string Keeper = ConversionQuantityRig.KeeperUser, Warehouse = ConversionQuantityRig.WarehouseGroup;
    private const string BelowMasked = "已轉出 100，數量改成 90 會超過允許超轉 …% 的上限";

    private readonly TestApp _app;
    private readonly ConversionQuantityRig _rig;

    public VisibilityQuantityTests(TestApp app)
    {
        _app = app;
        _rig = new ConversionQuantityRig(app);
    }

    private void Db(Action<DynamicDbContext> change) => VisibilityTestKit.Db(_app, change);

    /// <summary>來源明細加一個容許比例欄位（數量欄位指向它），倉管看不到。</summary>
    private async Task<(ConversionQuantityRig.Chain Chain, string Key, (long Id, string Key) Tolerance)> SetupAsync()
    {
        var c = await _rig.SetupAsync();
        var tol = await AddField(_rig.Admin, c.SrcLine, "percent");
        Db(db =>
        {
            var qty = db.Set<Field>().Single(f => f.Id == c.LineQtyId);
            qty.Config = qty.Config with { ToleranceFieldId = tol.Id };
        });
        VisibilityTestKit.HideField(_app, tol.Id, Warehouse);
        return (c, await _rig.DefineAsync(c), (tol.Id, tol.Key));
    }

    /// <summary>來源數量 <paramref name="qty"/>，已轉 <paramref name="converted"/>，比例直接改庫。</summary>
    private async Task<(ConversionQuantityRig.Source Source, long Target)> ConvertedAsync(
        ConversionQuantityRig.Chain c, string key, string tolKey, decimal qty, decimal converted, decimal? tolerance)
    {
        var s = await _rig.NewSourceAsync(c, "PO-9001", qty);
        SetTolerance(s.LineId, tolKey, tolerance);
        return (s, await _rig.ConvertAsync(s, key, (s.LineId, converted)));
    }

    private void SetTolerance(long lineId, string key, decimal? value) =>
        VisibilityTestKit.SetValue(_app, lineId, key, value is null ? null : JsonValue.Create(value.Value));

    private async Task<HttpResponseMessage> SetSourceQtyAsync(HttpClient client, ConversionQuantityRig.Chain c, ConversionQuantityRig.Source s, decimal qty)
    {
        var record = await _rig.GetAsync(s.Id);
        var line = record.GetProperty("details").GetProperty(c.SrcLine)[0];
        return await client.PutAsJsonAsync($"{Base}/records/{s.Id}", new
        {
            values = new { }, rowVersion = record.GetProperty("rowVersion").GetString(),
            details = new Dictionary<string, object[]>
            {
                [c.SrcLine] = [new { id = s.LineId, values = new Dictionary<string, object?> { [c.LineQty] = qty }, rowVersion = line.GetProperty("rowVersion").GetString() }]
            }
        });
    }

    [Fact]
    public async Task VG11_12_14_ReducingSourceQuantity_HidesTheTolerance_WhateverItIs()
    {
        var (c, key, tol) = await SetupAsync();
        var (s, _) = await ConvertedAsync(c, key, tol.Key, 100, 100, 5);

        // VG-14：看得到比例的人契約不變
        (await ConversionQuantityRig.ConflictAsync(await SetSourceQtyAsync(_rig.Sales, c, s, 90), null)).Should().Contain("允許超轉 5% 的上限");

        var outcomes = new List<string>();
        foreach (var tolerance in new decimal?[] { 5, 7, 0, null })
        {
            SetTolerance(s.LineId, tol.Key, tolerance);
            outcomes.Add(await VisibilityTestKit.OutcomeAsync(await SetSourceQtyAsync(_rig.Keeper, c, s, 90)));
        }
        outcomes[0].Should().StartWith("409").And.Contain(BelowMasked).And.NotContain("94.5").And.NotContain("5%");
        outcomes.Should().AllBe(outcomes[0], "比例是 5、7、0 或空白，回應都一樣");
    }

    [Fact]
    public async Task VG13_ReducingWithinTheRealTolerance_IsSaved()
    {
        var (c, key, tol) = await SetupAsync();
        var (s, _) = await ConvertedAsync(c, key, tol.Key, 100, 100, 5);
        await ConversionQuantityRig.OkAsync(await SetSourceQtyAsync(_rig.Keeper, c, s, 96));
        (await _rig.SourceQtyAsync(c, s)).Should().Be(96);
    }

    [Fact]
    public async Task VG15_TargetOverTheLimit_HidesToleranceAndLimit_WhateverItIs()
    {
        var (c, key, tol) = await SetupAsync();
        var (s, target) = await ConvertedAsync(c, key, tol.Key, 100, 50, 5);
        (await ConversionQuantityRig.ConflictAsync(await _rig.SetTargetQtyAsync(_rig.Sales, c, target, 0, 200), null))
            .Should().Contain("允許超轉 5%").And.Contain("上限 105");

        var outcomes = new List<string>();
        foreach (var tolerance in new decimal?[] { 5, 7, 0, null })
        {
            SetTolerance(s.LineId, tol.Key, tolerance);
            outcomes.Add(await VisibilityTestKit.OutcomeAsync(await _rig.SetTargetQtyAsync(_rig.Keeper, c, target, 0, 200)));
        }
        outcomes[0].Should().StartWith("409").And.Contain("共 100（允許超轉 …%，上限 …），轉出合計會是 200").And.NotContain("105");
        outcomes.Should().AllBe(outcomes[0]);

        // 看不到單據、標題或數量時沿用既有的無權句，不分改小來源或目標超量
        VisibilityTestKit.HideField(_app, c.LineQtyId, Warehouse);
        (await ConversionQuantityRig.ConflictAsync(await _rig.SetTargetQtyAsync(_rig.Keeper, c, target, 0, 200), null))
            .Should().Be("超過來源明細的數量（你無權檢視該單據）");
    }

    /// <summary>VG-28：履約已佔的量照樣扣（同一列另有轉換以外的來源）；看不到比例的人超過時整筆不建立。</summary>
    [Fact]
    public async Task VG28_FulfilledElsewhere_StillCounts()
    {
        var (c, key, tol) = await SetupAsync();
        var s = await _rig.NewSourceAsync(c, "PO-2801", 100);
        SetTolerance(s.LineId, tol.Key, 5);
        await _rig.ConvertAsync(s, await _rig.DefineAsync(c), (s.LineId, 100));   // 同一組目標的另一條轉換，一起算已轉
        async Task<HttpResponseMessage> Convert(decimal qty) => await _rig.Keeper.PostAsJsonAsync($"{Base}/records/{s.Id}/conversions/{key}/convert",
            new { lines = new[] { new { sourceLineId = s.LineId, quantity = qty } } });
        int Targets() { var n = 0; Db(db => { var dst = db.Set<Module>().Single(m => m.Key == c.Dst).Id; n = db.Set<Record>().Count(x => x.ModuleId == dst && !x.DeleteFlag); }); return n; }

        (await VisibilityTestKit.OutcomeAsync(await Convert(6))).Should().StartWith("400").And.Contain("lines[0].quantity");
        Targets().Should().Be(1);
        (await Convert(5)).StatusCode.Should().Be(HttpStatusCode.Created);
    }

    /// <summary>
    /// VG-29：明細比例空白時，畫面用轉換設定的比例。看不到比例欄位的人，只改轉換設定的比例後 Schema 本文與 ETag 不變、條件式 GET 回 304；
    /// 看得到的人 ETag 會變。
    /// </summary>
    [Fact]
    public async Task VG29_Schema_DoesNotFollowTheHiddenToleranceFallback()
    {
        var (c, key, _) = await SetupAsync();
        async Task<(string Tag, string Body)> Schema(HttpClient client)
        {
            var res = await client.GetAsync($"{Base}/modules/{c.Src}/schema");
            res.StatusCode.Should().Be(HttpStatusCode.OK);
            return (res.Headers.ETag!.ToString(), await res.Content.ReadAsStringAsync());
        }
        await ConversionQuantityRig.OkAsync(await _rig.SetToleranceAsync(c, key, 5));
        var (keeper, sales) = (await Schema(_rig.Keeper), await Schema(_rig.Sales));

        await ConversionQuantityRig.OkAsync(await _rig.SetToleranceAsync(c, key, 7));

        (await Schema(_rig.Keeper)).Should().Be(keeper);
        var conditional = new HttpRequestMessage(HttpMethod.Get, $"{Base}/modules/{c.Src}/schema");
        conditional.Headers.TryAddWithoutValidation("If-None-Match", keeper.Tag);
        (await _rig.Keeper.SendAsync(conditional)).StatusCode.Should().Be(HttpStatusCode.NotModified);
        (await Schema(_rig.Sales)).Tag.Should().NotBe(sales.Tag);
    }

    /// <summary>履約上限由數量與容許比例算出：明細、表頭各一。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task VG16_FulfillmentOverTheLimit_HidesTheLimit_WhateverTheToleranceIs(bool header)
    {
        var f = await FulfillmentAsync(header);
        var ship = await f.Rig.ShipOkAsync(f.R, f.R.Draft, (f.Trace, 11));
        Task<HttpResponseMessage> Post(HttpClient client) =>
            f.Rig.SetAsync(ship, new Dictionary<string, object?> { [f.R.ShipStatus] = $"opt_{f.R.Posted}" }, client);

        var admin = await VisibilityTestKit.OutcomeAsync(await Post(_rig.Admin));
        admin.Should().StartWith("409").And.Contain("會是 11，上限 10.5");

        var outcomes = new List<string>();
        foreach (var tolerance in new decimal?[] { 5, 7, 0, null })
        {
            SetTolerance(f.Trace, f.ToleranceKey, tolerance);
            outcomes.Add(await VisibilityTestKit.OutcomeAsync(await Post(_rig.Keeper)));
        }
        outcomes[0].Should().StartWith("409").And.Contain("會是 11，上限 …").And.NotContain("10.5");
        outcomes.Should().AllBe(outcomes[0]);
    }

    private sealed record Fulfillment(TraceTotalRig Rig, TraceTotalRig.Rig R, long Trace, string ToleranceKey);

    /// <summary>
    /// 被追溯單 10、比例 5%。<paramref name="header"/> 時把履約欄位搬到表頭（數量、比例也在表頭），來源單的追溯改指向表頭；直接改庫，等同套件宣告。
    /// </summary>
    private async Task<Fulfillment> FulfillmentAsync(bool header)
    {
        var rig = new TraceTotalRig(_app);
        var r = await rig.SetupAsync();
        var owner = header ? r.Tgt : r.TgtLine;
        var tol = await AddField(rig.Admin, owner, "percent");
        long qtyId = r.QtyId, gotId = r.GotId;
        var qtyKey = r.Qty;
        if (header)
        {
            var qty = await AddField(rig.Admin, owner, "decimal", new { scale = 3 });
            var got = await AddField(rig.Admin, owner, "decimal", new { scale = 3, readOnly = true });
            (qtyId, gotId, qtyKey) = (qty.Id, got.Id, qty.Key);
        }
        rig.Db(db =>
        {
            var qty = db.Set<Field>().Single(f => f.Id == qtyId);
            qty.Config = qty.Config with { ToleranceFieldId = tol.Id };
            if (!header) return;
            var tgtId = db.Set<Module>().Single(m => m.Key == r.Tgt).Id;
            var got = db.Set<Field>().Single(f => f.Id == gotId);
            got.Config = got.Config with { TraceTotal = new TraceTotalConfig(TraceTotalConfig.Baseline, qtyId, null, [new("test-src", "x")]) };
            var source = db.Set<TraceTotalSource>().Single(x => x.Id == r.S1);
            (source.TargetFieldId, source.TargetModuleId) = (gotId, tgtId);
            var trace = db.Set<Field>().Single(f => f.Id == source.TraceFieldId);
            trace.Config = trace.Config with { RefTarget = new ReferenceTarget(ReferenceTarget.ModuleKind, r.Tgt), Relation = null, LinePick = null };
        });
        var head = await rig.TargetAsync(r, 10);
        var trace = header ? head.Id : head.Lines[0];
        if (header) VisibilityTestKit.SetValue(_app, trace, qtyKey, JsonValue.Create(10m));
        SetTolerance(trace, tol.Key, 5);
        VisibilityTestKit.HideField(_app, tol.Id, Warehouse);
        return new Fulfillment(rig, r, trace, tol.Key);
    }

    /// <summary>
    /// VG-17：事件以系統身分寫入時，遮蔽和本人直接寫入相同。目標超量由「作廢還原成草稿」觸發、履約由「過帳」觸發，都經真正的事件；
    /// 事件不能直接改明細列，所以改小來源直接在系統身分下跑數量階段。佔用守衛見 <see cref="AllocationSourceTests"/>。
    /// </summary>
    [Fact]
    public async Task VG17_EventAsSystemIdentity_TargetOverTheLimit_IsMaskedTheSame()
    {
        var (c, key, tol) = await SetupAsync();
        var (s, first) = await ConvertedAsync(c, key, tol.Key, 100, 100, 5);
        await ConversionQuantityRig.OkAsync(await _rig.SetStatusAsync(c, first, c.Void));
        await _rig.ConvertAsync(s, key, (s.LineId, 100));
        var fire = await VisibilityTestKit.UpdateEventAsync(_app, _rig.Admin, c.Dst, long.Parse(c.DstStatus[2..]), $"opt_{c.Draft}");

        var admin = await ConversionQuantityRig.ConflictAsync(await fire(_rig.Admin, first), null);
        admin.Should().Contain("允許超轉 5%").And.Contain("轉出合計會是 200");
        var message = await ConversionQuantityRig.ConflictAsync(await fire(_rig.Keeper, first), null);
        message.Should().Contain("（允許超轉 …%，上限 …），轉出合計會是 200").And.NotContain("105");
    }

    [Fact]
    public async Task VG17_EventAsSystemIdentity_FulfillmentOverTheLimit_IsMaskedTheSame()
    {
        var f = await FulfillmentAsync(header: false);
        var ship = await f.Rig.ShipOkAsync(f.R, f.R.Draft, (f.Trace, 11));
        var fire = await VisibilityTestKit.UpdateEventAsync(_app, _rig.Admin, f.R.Ship, long.Parse(f.R.ShipStatus[2..]), $"opt_{f.R.Posted}");
        (await ConversionQuantityRig.ConflictAsync(await fire(_rig.Admin, ship), null)).Should().Contain("會是 11，上限 10.5");
        (await ConversionQuantityRig.ConflictAsync(await fire(_rig.Keeper, ship), null)).Should().Contain("會是 11，上限 …").And.NotContain("10.5");
    }

    [Theory]
    [InlineData(Keeper, BelowMasked)]
    [InlineData("sales01", "已轉出 100，數量改成 90 會超過允許超轉 5% 的上限")]
    [InlineData("feed:nobody", "超過來源明細的數量（你無權檢視該單據）")]
    public async Task VG17_SystemIdentity_ReducingSourceQuantity_IsJudgedByTheOperator(string user, string expected)
    {
        var (c, key, tol) = await SetupAsync();
        var (s, _) = await ConvertedAsync(c, key, tol.Key, 100, 100, 5);

        using var acting = ActingScope.Begin(user);
        using var scope = _app.Services.CreateScope();
        var sp = scope.ServiceProvider;
        using var system = sp.GetRequiredService<ISystemIdentity>().Enter(null);
        var line = (await sp.GetRequiredService<IRecordRepository>().GetAsync(s.LineId, default))!;
        var values = JsonNode.Parse(line.ValuesJson)!.AsObject();
        values[c.LineQty] = 90m;
        line.ValuesJson = values.ToJsonString();
        await sp.GetRequiredService<IUnitOfWork>().CommitAsync(default);
        var result = await sp.GetRequiredService<ConversionQuantityStage>().RunAsync(default);

        result.Should().NotBeNull();
        result!.IsConflict.Should().BeTrue();
        result.Message.Should().Be(expected);
    }
}

/// <summary>可見性測試共用的小工具：直接改庫隱藏欄位、改值，以及去掉 traceId 後比對整個回應。</summary>
internal static class VisibilityTestKit
{
    public static void Db(TestApp app, Action<DynamicDbContext> change)
    {
        using var scope = app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
        change(db);
        db.SaveForTests();
    }

    public static void HideField(TestApp app, long fieldId, string groupKey) => Db(app, db => db.Set<FieldPermission>().Add(new FieldPermission
    {
        GroupId = db.Set<PermissionGroup>().Single(g => g.Key == groupKey).Id, FieldId = fieldId, Access = FieldAccess.Hidden
    }));

    /// <summary>這個群組對模組只看自己擁有的記錄。</summary>
    public static void OwnOnly(TestApp app, string moduleKey, string groupKey) => Db(app, db => db.Set<ModuleDataScope>().Add(new ModuleDataScope
    {
        ModuleId = db.Set<Module>().Single(m => m.Key == moduleKey).Id, GroupId = db.Set<PermissionGroup>().Single(g => g.Key == groupKey).Id, Scope = DataScope.Own
    }));

    /// <summary>這個人對模組讀取只到本人、其他動作照全部（可以改到自己讀不到的記錄）。</summary>
    public static void ReadOwnOnly(TestApp app, string moduleKey, string userId) => Db(app, db =>
    {
        var moduleId = db.Set<Module>().Single(m => m.Key == moduleKey).Id;
        foreach (var groupId in db.Set<UserGroupMapping>().Where(g => g.UserId == userId).Select(g => g.GroupId).ToList())
            foreach (var action in Enum.GetValues<PermissionAction>())
                db.Set<ModuleActionScope>().Add(new ModuleActionScope
                {
                    ModuleId = moduleId, GroupId = groupId, Action = action, Scope = action == PermissionAction.Read ? DataScope.Own : DataScope.All
                });
    });

    /// <summary>直接改庫把記錄的主體改成某個人。</summary>
    public static void OwnedBy(TestApp app, string userId, params long[] ids) => Db(app, db =>
    {
        foreach (var row in db.Set<Record>().Where(x => ids.Contains(x.Id)).ToList()) row.OwnerUserId = userId;
    });

    /// <summary>直接改庫改一個值（不經權限、不觸發重算），模擬只改隱藏欄位；null 是清掉。</summary>
    public static void SetValue(TestApp app, long id, string key, JsonNode? value) => Db(app, db =>
    {
        var row = db.Set<Record>().Single(x => x.Id == id);
        var values = JsonNode.Parse(row.ValuesJson)!.AsObject();
        if (value is null) values.Remove(key);
        else values[key] = value;
        row.ValuesJson = values.ToJsonString();
    });

    /// <summary>看不到原因時的通用結果（vg1 設計 §5.4）：狀態碼與整個本文，沒有代碼、參數、欄位鍵與附加資料。</summary>
    public const string GenericConflict = """409 {"message":"此記錄目前不可修改"}""";

    public static async Task ShouldBeGenericAsync(HttpResponseMessage res, string because = "") =>
        (await OutcomeAsync(res)).Should().Be(GenericConflict, because);

    /// <summary>同 <see cref="GenericConflict"/>，給直接跑寫入階段的測試。</summary>
    public static void ShouldBeGeneric(ServiceResult? result)
    {
        result.Should().NotBeNull();
        (result!.IsSuccess, result.IsConflict, result.MessageKey, result.Code, result.Params, result.Data, result.Errors.Count)
            .Should().Be((false, true, MessageText.RecordReadOnly, null, null, null, 0), result.Message);
    }

    /// <summary>狀態碼加整個本文（去掉 traceId），比對「改隱藏值前後回應一致」。</summary>
    public static async Task<string> OutcomeAsync(HttpResponseMessage res)
    {
        var body = await res.Content.ReadAsStringAsync();
        var node = string.IsNullOrEmpty(body) ? null : JsonNode.Parse(body);
        if (node is JsonObject o) o.Remove("traceId");
        return $"{(int)res.StatusCode} {node?.ToJsonString(Plain)}";
    }

    private static readonly JsonSerializerOptions Plain = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>
    /// 另一個模組：修改記錄時，事件以系統身分經參照把目標的一個欄位改成固定值。回傳「以誰、改哪一筆」的觸發函式：
    /// 帶參照的記錄由管理者先建好，讀者只改它的標題，所以目標可以在讀者的範圍外。
    /// </summary>
    public static async Task<Func<HttpClient, long, Task<HttpResponseMessage>>> UpdateEventAsync(
        TestApp app, HttpClient admin, string targetModule, long fieldId, object value)
    {
        var module = await CreateModule(admin);
        var reference = await AddField(admin, module, "reference", new { refTarget = new { kind = "module", key = targetModule } });
        await Activate(admin, module);
        app.GrantBusinessGroups(module);
        var title = await TitleKey(admin, module);
        var ev = await admin.PostAsJsonAsync($"{Base}/events", new
        {
            key = "ev-" + Guid.NewGuid().ToString("N")[..8], name = new Dictionary<string, string> { ["zh-TW"] = "經參照改值" },
            sourceModuleKey = module, active = true,
            definition = new
            {
                trigger = new { on = "update" },
                effects = new[] { new { code = "push", kind = "update", targetModuleKey = targetModule, via = reference.Id, set = new object[] { new { to = fieldId, @const = value } } } }
            }
        });
        ev.StatusCode.Should().Be(HttpStatusCode.Created, await ev.Content.ReadAsStringAsync());
        return (client, id) => TouchAsync(admin, client, module, title, reference.Key, id);
    }

    /// <summary>管理者建一筆指向 <paramref name="id"/> 的記錄，再由 <paramref name="client"/> 改它的標題（觸發修改事件）。</summary>
    public static async Task<HttpResponseMessage> TouchAsync(HttpClient admin, HttpClient client, string module, string title, string reference, long id)
    {
        var created = await admin.PostAsJsonAsync($"{Base}/modules/{module}/records",
            new { values = new Dictionary<string, object?> { [title] = "連鎖", [reference] = id } });
        created.StatusCode.Should().Be(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
        var row = await JsonOf(created);
        return await client.PutAsJsonAsync($"{Base}/records/{row.GetProperty("id").GetInt64()}",
            new { values = new Dictionary<string, object?> { [title] = "連鎖（改）" }, rowVersion = row.GetProperty("rowVersion").GetString() });
    }

    /// <summary>
    /// 幫模組加狀態欄位（草稿→已核准要簽核），一關由 <paramref name="approver"/> 簽、可改 <paramref name="editable"/> 欄位。
    /// 回傳「管理者送簽某一筆」：得到以那一關任務帶值同意（或同意並加簽給 sales01）的函式。
    /// </summary>
    public static async Task<Func<long, Task<Func<HttpClient, Dictionary<string, object?>, bool, Task<HttpResponseMessage>>>>> ApprovalAsync(
        HttpClient admin, string module, string approver, params long[] editable)
    {
        static Dictionary<string, string> Zh(string text) => new() { ["zh-TW"] = text };
        async Task Ok(Task<HttpResponseMessage> sent)
        {
            var res = await sent;
            res.IsSuccessStatusCode.Should().BeTrue(await res.Content.ReadAsStringAsync());
        }
        var status = await AddField(admin, module, "enum");
        async Task<long> Option(string label) => (await JsonOf(await admin.PostAsJsonAsync($"{Base}/fields/{status.Id}/options",
            new { label = Zh(label), color = (string?)null }))).GetProperty("id").GetInt64();
        var (draft, done) = (await Option("草稿"), await Option("已核准"));
        object Workflow(bool approval) => new
        {
            statusFieldId = status.Id, initialOptionId = draft,
            states = new object[] { new { optionId = draft }, new { optionId = done } },
            transitions = new[] { new { from = draft, to = done, groupIds = Array.Empty<long>(), approval = approval ? new { required = true, noMatch = "block" } : null } }
        };
        await Ok(admin.PutAsJsonAsync($"{Base}/modules/{module}/workflow", Workflow(false)));
        await Ok(admin.PostAsJsonAsync($"{Base}/approval-flows?module={module}", new
        {
            key = "f-" + Guid.NewGuid().ToString("N")[..8], name = Zh("流程"), toOptionId = done, priority = 1, active = true,
            definition = new
            {
                shape = "sequence",
                stages = new[] { new { code = "lead", name = Zh("主管"), approvers = new { source = "users", userIds = new[] { approver } }, mode = "any", editableFields = editable, onEmpty = "fallback" } }
            }
        }));
        await Ok(admin.PutAsJsonAsync($"{Base}/modules/{module}/workflow", Workflow(true)));
        return async id =>
        {
            var saved = await JsonOf(await admin.GetAsync($"{Base}/records/{id}"));
            await Ok(admin.PostAsJsonAsync($"{Base}/records/{id}/approval/submit", new { to = done, recordRowVersion = saved.GetProperty("rowVersion").GetString() }));
            return async (client, values, addSign) =>
            {
                var current = (await JsonOf(await admin.GetAsync($"{Base}/records/{id}/approval"))).GetProperty("current");
                var task = current.GetProperty("stages")[0].GetProperty("tasks")[0].GetProperty("id").GetInt64();
                var rowVersion = current.GetProperty("rowVersion").GetString();
                return addSign
                    ? await client.PostAsJsonAsync($"{Base}/approval-tasks/{task}/add-sign", new { rowVersion, values, userIds = new[] { "sales01" }, mode = "any" })
                    : await client.PostAsJsonAsync($"{Base}/approval-tasks/{task}/approve", new { rowVersion, values });
            };
        };
    }
}

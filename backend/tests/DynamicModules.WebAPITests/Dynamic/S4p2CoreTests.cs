using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DynamicModules.Domain.Entities.Dynamic;
using FluentAssertions;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using S = DynamicModules.WebAPITests.Dynamic.AppTestPackagesS4p2;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// s4p2 核心能力用不相干的臨時模組驗（T-P40：空系統、不開任何內建積木包）：K-03 被引用後鎖轉移、C-01 查表擴充、
/// K-04 複製記錄、K-05 逐參照記錄的明細同步、K-02 結構的層數與展開、格式閘。
/// </summary>
public class S4p2CoreTests : PartnerEventTestKit
{
    private async Task OpenPackageAsync(string? json = null)
    {
        await ImportOkAsync(json ?? S.Package());
        await OpenAsync(S.Id);
    }

    private Task<long> PartAsync(string name) => CreateAsync(S.Part, new() { ["name"] = name });

    /// <summary>草稿配方：steps 是（seq、name、hours），parts 是（part、qty、scrap）。</summary>
    private Task<long> PlanAsync(long part, string label, string? from, decimal baseQty = 1,
        (int Seq, string Name, decimal Hours)[]? steps = null, (long Part, decimal Qty, decimal? Scrap)[]? parts = null)
    {
        var details = new Dictionary<string, List<Dictionary<string, object?>>>();
        if (steps is { Length: > 0 })
            details[S.PlanStep] = steps.Select(s => new Dictionary<string, object?> { ["seq"] = s.Seq, ["name"] = s.Name, ["hours"] = s.Hours }).ToList();
        if (parts is { Length: > 0 })
            details[S.PlanPart] = parts.Select(p => new Dictionary<string, object?> { ["part"] = p.Part, ["qty"] = p.Qty, ["scrap"] = p.Scrap }).ToList();
        return CreateAsync(S.Plan, new() { ["part"] = part, ["label"] = label, ["from"] = from, ["baseQty"] = baseQty }, details.Count > 0 ? details : null);
    }

    private async Task ActivateAsync(long plan)
    {
        var res = await SetStatusAsync(S.Plan, plan, "生效");
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
    }

    private async Task<string> Body(HttpResponseMessage res, HttpStatusCode expected)
    {
        var body = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(expected, body);
        return body;
    }

    private async Task<List<JsonElement>> StepsAsync(long job) =>
        (await RecordAsync(job)).GetProperty("details").GetProperty(S.JobStep).EnumerateArray().ToList();

    private async Task<string> KeyOf(string module, string code) => await KeyAsync(module, code);

    // ---- 格式閘 ----

    [Fact]
    public async Task Format36_WithNewKeys_RejectedWhole()
    {
        var body = await RejectedAsync(S.Package(formatVersion: 36));
        body.Should().Contain("formatVersion 37");
        body.Should().Contain("structures").And.Contain("copy").And.Contain("lockWhenReferenced").And.Contain("trace").And.Contain("orToday");
    }

    [Fact]
    public async Task EachObjectForm_WithoutSync_Rejected()
    {
        var json = S.Package().Replace("\"sync\": true", "\"sync\": false");
        (await RejectedAsync(json)).Should().Contain("sync");
    }

    // ---- K-03 ----

    [Fact]
    public async Task LockTransition_ReferencedPlan_CannotGoBackToDraft_OtherTransitionsFine()
    {
        await OpenPackageAsync();
        var part = await PartAsync("甲");
        var used = await PlanAsync(part, "V1", "2026-01-01");
        var unused = await PlanAsync(await PartAsync("乙"), "V9", "2026-01-01");
        await ActivateAsync(used);
        await ActivateAsync(unused);
        await CreateAsync(S.Job, new() { ["part"] = part, ["start"] = "2026-03-01", ["qty"] = 1 });

        var body = await Body(await SetStatusAsync(S.Plan, used, "草稿"), HttpStatusCode.Conflict);
        JsonDocument.Parse(body).RootElement.GetProperty("code").GetString().Should().Be("TransitionLockedByReference");
        body.Should().Contain("「V1」已經被").And.Contain("不能改成「草稿」");
        await Body(await SetStatusAsync(S.Plan, unused, "草稿"), HttpStatusCode.OK);
        await Body(await SetStatusAsync(S.Plan, used, "停用"), HttpStatusCode.OK);
        await Body(await SetStatusAsync(S.Plan, used, "生效"), HttpStatusCode.OK);
    }

    [Fact]
    public async Task LockTransition_RecordLockHintOnlyForWholeFieldLocks()
    {
        await OpenPackageAsync();
        var part = await PartAsync("甲");
        var plan = await PlanAsync(part, "V1", "2026-01-01");
        await ActivateAsync(plan);
        await CreateAsync(S.Job, new() { ["part"] = part, ["start"] = "2026-03-01", ["qty"] = 1 });
        var record = await RecordAsync(plan);
        var statusKey = await KeyOf(S.Plan, "status");
        if (record.TryGetProperty("lockedFields", out var locked))
            locked.EnumerateArray().Select(x => x.GetString()).Should().NotContain(statusKey);
    }

    // ---- C-01 ----

    [Fact]
    public async Task Lookup_DefaultPlan_IsActiveVersionOnStartDate_OrTodayWhenBlank()
    {
        await OpenPackageAsync();
        var part = await PartAsync("甲");
        var v1 = await PlanAsync(part, "V1", "2026-01-01");
        var v2 = await PlanAsync(part, "V2", "2026-12-01");
        var draft = await PlanAsync(part, "V3", "2026-12-03");
        await ActivateAsync(v1);
        await ActivateAsync(v2);
        var planKey = await KeyOf(S.Job, "plan");
        long? PlanOf(JsonElement record) => record.GetProperty("values").TryGetProperty(planKey, out var n) && n.ValueKind == JsonValueKind.Number ? n.GetInt64() : null;

        PlanOf(await RecordAsync(await CreateAsync(S.Job, new() { ["part"] = part, ["start"] = "2026-12-05", ["qty"] = 1 }))).Should().Be(v2, "草稿 V3 不算");
        PlanOf(await RecordAsync(await CreateAsync(S.Job, new() { ["part"] = part, ["start"] = "2026-11-20", ["qty"] = 1 }))).Should().Be(v1);
        App.Clock.Fixed = new DateTime(2026, 6, 1);
        PlanOf(await RecordAsync(await CreateAsync(S.Job, new() { ["part"] = part, ["qty"] = 1 }))).Should().Be(v1, "開工日空白時以今天選");
        App.Clock.Fixed = new DateTime(2026, 12, 10);
        PlanOf(await RecordAsync(await CreateAsync(S.Job, new() { ["part"] = part, ["qty"] = 1 }))).Should().Be(v2);
        PlanOf(await RecordAsync(await CreateAsync(S.Job, new() { ["part"] = part, ["start"] = "2025-12-31", ["qty"] = 1 }))).Should().BeNull("沒有生效版本");
        draft.Should().BePositive();
    }

    // ---- K-05 ----

    [Fact]
    public async Task Sync_CreateBringsSteps_ChangePlanResyncs_ManualRowKept_QtyRecalculates()
    {
        await OpenPackageAsync();
        var part = await PartAsync("甲");
        var v1 = await PlanAsync(part, "V1", "2026-01-01", steps: [(1, "切", 1m), (2, "磨", 2m)]);
        var v2 = await PlanAsync(part, "V2", "2026-12-01", baseQty: 2, steps: [(1, "切", 1m), (2, "鑽", 2m), (3, "漆", 0.4m)]);
        await ActivateAsync(v1);
        await ActivateAsync(v2);
        var job = await CreateAsync(S.Job, new() { ["part"] = part, ["start"] = "2026-12-05", ["qty"] = 10 });
        var name = await KeyOf(S.JobStep, "name");
        var hours = await KeyOf(S.JobStep, "hours");
        var src = await KeyOf(S.JobStep, "src");

        var steps = await StepsAsync(job);
        steps.Select(s => s.GetProperty("values").GetProperty(name).GetString()).Should().Equal("切", "鑽", "漆");
        steps.Select(s => s.GetProperty("values").GetProperty(hours).GetDecimal()).Should().Equal(5m, 10m, 2m);

        // 手加一列（追溯空白）
        var rv = (await RecordAsync(job)).GetProperty("rowVersion").GetString();
        await Body(await Admin.PutAsJsonAsync($"{Base}/records/{job}", new
        {
            values = new Dictionary<string, object>(), rowVersion = rv,
            details = new Dictionary<string, object[]> { [S.JobStep] = [new { values = new Dictionary<string, object> { [name] = "檢驗", [hours] = 1 } }] }
        }), HttpStatusCode.OK);

        // 改用 V1：V2 帶出的列換成 V1 的，手加的留著
        await Body(await UpdateAsync(job, new() { ["plan"] = v1 }, S.Job), HttpStatusCode.OK);
        steps = await StepsAsync(job);
        steps.Select(s => s.GetProperty("values").GetProperty(name).GetString()).Should().BeEquivalentTo(["切", "磨", "檢驗"]);
        var manual = steps.Single(s => s.GetProperty("values").GetProperty(name).GetString() == "檢驗").GetProperty("values");
        (manual.TryGetProperty(src, out var manualSrc) ? manualSrc.ValueKind : JsonValueKind.Null).Should().Be(JsonValueKind.Null, "手加列沒有追溯");

        // 數量改了：帶出的列重算工時
        await Body(await UpdateAsync(job, new() { ["qty"] = 4 }, S.Job), HttpStatusCode.OK);
        steps = await StepsAsync(job);
        steps.Where(s => s.GetProperty("values").GetProperty(name).GetString() != "檢驗")
            .Select(s => s.GetProperty("values").GetProperty(hours).GetDecimal()).Should().BeEquivalentTo([4m, 8m]);
        steps.Single(s => s.GetProperty("values").GetProperty(name).GetString() == "檢驗").GetProperty("values").GetProperty(hours).GetDecimal().Should().Be(1m);
    }

    [Fact]
    public async Task Sync_PlanCleared_RemovesTracedRows()
    {
        await OpenPackageAsync();
        var part = await PartAsync("甲");
        var v1 = await PlanAsync(part, "V1", "2026-01-01", steps: [(1, "切", 1m)]);
        await ActivateAsync(v1);
        var job = await CreateAsync(S.Job, new() { ["part"] = part, ["start"] = "2026-03-01", ["qty"] = 1 });
        (await StepsAsync(job)).Should().HaveCount(1);
        await Body(await UpdateAsync(job, new() { ["plan"] = null }, S.Job), HttpStatusCode.OK);
        (await StepsAsync(job)).Should().BeEmpty();
    }

    // ---- K-04 ----

    [Fact]
    public async Task Copy_NewDraftWithDetails_ResetsNumberStatusAndResetFields()
    {
        await OpenPackageAsync();
        var part = await PartAsync("甲");
        var bolt = await PartAsync("螺");
        var v2 = await PlanAsync(part, "V2", "2026-12-01", steps: [(1, "切", 1m), (2, "鑽", 2m)], parts: [(bolt, 4, 2)]);
        await ActivateAsync(v2);
        var source = await RecordAsync(v2);

        var res = await Admin.PostAsync($"{Base}/records/{v2}/copy", null);
        var created = JsonDocument.Parse(await Body(res, HttpStatusCode.Created)).RootElement;
        var copy = await RecordAsync(created.GetProperty("id").GetInt64());
        var values = copy.GetProperty("values");
        var (no, from, status, label) = (await KeyOf(S.Plan, "no"), await KeyOf(S.Plan, "from"), await KeyOf(S.Plan, "status"), await KeyOf(S.Plan, "label"));
        values.GetProperty(no).GetString().Should().NotBe(source.GetProperty("values").GetProperty(no).GetString(), "自動編號重編");
        (values.TryGetProperty(from, out var fromValue) ? fromValue.ValueKind : JsonValueKind.Null).Should().Be(JsonValueKind.Null, "reset 的欄位清空");
        values.GetProperty(status).GetString().Should().Be(await OptionAsync(S.Plan, "status", "草稿"));
        values.GetProperty(label).GetString().Should().Be("V2");
        copy.GetProperty("details").GetProperty(S.PlanStep).GetArrayLength().Should().Be(2);
        copy.GetProperty("details").GetProperty(S.PlanPart).GetArrayLength().Should().Be(1);
        // 來源不動
        (await RecordAsync(v2)).GetProperty("details").GetProperty(S.PlanStep).GetArrayLength().Should().Be(2);
    }

    [Fact]
    public async Task Copy_ModuleWithoutCopy_404_NoRead_SameAsRead_ReadWithoutAdd_403()
    {
        await OpenPackageAsync();
        var part = await PartAsync("甲");
        var plan = await PlanAsync(part, "V1", "2026-01-01");
        var job = await CreateAsync(S.Job, new() { ["part"] = part, ["start"] = "2026-03-01", ["qty"] = 1 });
        var notAllowed = await Body(await Admin.PostAsync($"{Base}/records/{job}/copy", null), HttpStatusCode.NotFound);
        notAllowed.Should().Contain("RecordCopyNotAllowed");

        var sales = App.AsUser("sales01");
        // 沒有讀取權：和讀記錄一樣不透露記錄存在（404），不是 403
        var unread = (await sales.GetAsync($"{Base}/records/{plan}")).StatusCode;
        unread.Should().BeOneOf(HttpStatusCode.NotFound, HttpStatusCode.Forbidden);
        await Body(await sales.PostAsync($"{Base}/records/{plan}/copy", null), unread);
        GrantReadOnly(S.Plan);
        (await sales.GetAsync($"{Base}/records/{plan}")).StatusCode.Should().Be(HttpStatusCode.OK, "有讀取權");
        await Body(await sales.PostAsync($"{Base}/records/{plan}/copy", null), HttpStatusCode.Forbidden);
        Rows(S.Plan).Should().HaveCount(1, "沒有建出新記錄");
    }

    private void GrantReadOnly(string moduleKey) => Db(db =>
    {
        var code = db.Set<Module>().Single(m => m.Key == moduleKey).ProgramCode;
        foreach (var group in db.Set<PermissionGroup>().Where(g => g.Key != "mis").ToList())
            db.Set<GroupProgramPrivilege>().Add(new GroupProgramPrivilege { GroupId = group.Id, ProgramCode = code, CanRead = true });
        return 0;
    });

    // ---- K-02 ----

    [Fact]
    public async Task Structure_TwentyOneLevels_LastActivation409_TwentyFine()
    {
        await OpenPackageAsync();
        var parts = new List<long>();
        for (var i = 0; i <= 21; i++) parts.Add(await PartAsync($"P{i}"));
        // P0 ← P1 ← … ← P20：20 張生效配方、20 層
        for (var i = 0; i < 20; i++) await ActivateAsync(await PlanAsync(parts[i], $"L{i}", "2026-01-01", parts: [(parts[i + 1], 1, null)]));
        // 第 21 張（P20 用 P21）生效就超過 20 層
        var last = await PlanAsync(parts[20], "L20", "2026-01-01", parts: [(parts[21], 1, null)]);
        var body = await Body(await SetStatusAsync(S.Plan, last, "生效"), HttpStatusCode.Conflict);
        JsonDocument.Parse(body).RootElement.GetProperty("code").GetString().Should().Be("StructureTooDeep");
        body.Should().Contain("20");
    }

    [Fact]
    public async Task Structure_Cycle409_PathInMessage_StaysDraft()
    {
        await OpenPackageAsync();
        var a = await PartAsync("甲");
        var b = await PartAsync("乙");
        await ActivateAsync(await PlanAsync(a, "A1", "2026-01-01", parts: [(b, 1, null)]));
        var back = await PlanAsync(b, "B1", "2026-01-01", parts: [(a, 1, null)]);
        var body = await Body(await SetStatusAsync(S.Plan, back, "生效"), HttpStatusCode.Conflict);
        JsonDocument.Parse(body).RootElement.GetProperty("code").GetString().Should().Be("StructureCycle");
        body.Should().Contain("結構形成循環：乙 → 甲 → 乙");
        (await RecordAsync(back)).GetProperty("values").GetProperty(await KeyOf(S.Plan, "status")).GetString()
            .Should().Be(await OptionAsync(S.Plan, "status", "草稿"));
    }

    [Fact]
    public async Task Explode_MultiLevelQuantities_VersionByDate_Markers()
    {
        await OpenPackageAsync();
        var (top, mid, wood, paint, screw) = (await PartAsync("桌"), await PartAsync("板"), await PartAsync("木"), await PartAsync("漆"), await PartAsync("釘"));
        var midPlan = await PlanAsync(mid, "M1", "2026-01-01", parts: [(wood, 0.5m, 10), (paint, 0.2m, null)]);
        await ActivateAsync(midPlan);
        await PlanAsync(screw, "S-draft", "2026-01-01");   // 只有草稿：noActive
        var topPlan = await PlanAsync(top, "T1", "2026-01-01", baseQty: 2, parts: [(mid, 2, null), (screw, 8, null)]);
        await ActivateAsync(topPlan);

        var mine = await GetOkAsync(App, Admin, $"{Base}/structures/plan/explode?record={midPlan}&qty=7&date=2026-12-05");
        var rows = mine.GetProperty("rows").EnumerateArray().ToList();
        rows.Select(r => r.GetProperty("qty").GetDecimal()).Should().Equal(3.85m, 1.4m);
        rows.Should().OnlyContain(r => r.GetProperty("level").GetInt32() == 1 && r.GetProperty("status").GetString() == "none");

        var whole = await GetOkAsync(App, Admin, $"{Base}/structures/plan/explode?record={topPlan}&qty=10");
        var all = whole.GetProperty("rows").EnumerateArray().Select(r => (Level: r.GetProperty("level").GetInt32(), Title: r.GetProperty("componentTitle").GetString(),
            Qty: r.GetProperty("qty").GetDecimal(), Status: r.GetProperty("status").GetString())).ToList();
        all.Should().Equal((1, "板", 10m, "ok"), (2, "木", 5.5m, "none"), (2, "漆", 2m, "none"), (1, "釘", 40m, "noActive"));
        whole.GetProperty("qty").GetDecimal().Should().Be(10m);
    }

    /// <summary>根記錄讀不到（模組沒有讀取權、不在範圍、不存在）一律 404 且內容相同；讀得到根記錄後，結構欄位被隱藏才 403（修正第二輪）。</summary>
    [Fact]
    public async Task Explode_NoRead_404SameAsMissing_HiddenStructureField403_UnknownStructure_404()
    {
        await OpenPackageAsync();
        var plan = await PlanAsync(await PartAsync("甲"), "V1", "2026-01-01");
        var sales = App.AsUser("sales01");
        var noRead = await Body(await sales.GetAsync($"{Base}/structures/plan/explode?record={plan}"), HttpStatusCode.NotFound);
        var missing = await Body(await sales.GetAsync($"{Base}/structures/plan/explode?record=999999"), HttpStatusCode.NotFound);
        Strip(noRead).Should().Be(Strip(missing), "讀不到與不存在的回應要一樣");
        (await Admin.GetAsync($"{Base}/structures/nope/explode?record={plan}")).StatusCode.Should().Be(HttpStatusCode.NotFound);

        GrantReadOnly(S.Plan);
        GrantReadOnly(S.PlanPart);
        GrantReadOnly(S.Part);
        await GetOkAsync(App, sales, $"{Base}/structures/plan/explode?record={plan}");
        await HideFromNonMisAsync(S.Plan, "baseQty");
        await Body(await sales.GetAsync($"{Base}/structures/plan/explode?record={plan}"), HttpStatusCode.Forbidden);
    }

    /// <summary>
    /// 兩個應用程式宣告同一個代號：讀者只讀得到 A。對 B 的既有記錄與不存在的 Id 展開，回應要相同（404），
    /// 不能用 403／404 分辨「讀不到的記錄」與「不存在的記錄」（修正第二輪 P1）。
    /// </summary>
    [Fact]
    public async Task Explode_SameCodeTwoApps_UnreadableRecordLooksMissing()
    {
        await OpenPackageAsync();
        await ImportOkAsync(S.Package().Replace(S.Id, S.Id + "-b").Replace("\"s4-", "\"s4b-").Replace("\"job-steps-", "\"b-job-steps-"));
        await OpenAsync(S.Id + "-b");
        var other = await CreateAsync("s4b-part", new() { ["name"] = "另一個" });
        var hidden = await CreateAsync("s4b-plan", new() { ["part"] = other, ["label"] = "B", ["from"] = "2026-01-01", ["baseQty"] = 1 });
        GrantReadOnly(S.Plan);
        GrantReadOnly(S.PlanPart);
        GrantReadOnly(S.Part);
        var sales = App.AsUser("sales01");

        var missing = await Body(await sales.GetAsync($"{Base}/structures/plan/explode?record=999999"), HttpStatusCode.NotFound);
        var unreadable = await Body(await sales.GetAsync($"{Base}/structures/plan/explode?record={hidden}"), HttpStatusCode.NotFound);
        Strip(unreadable).Should().Be(Strip(missing));
    }

    /// <summary>拿掉每次不同的追蹤碼，比回應內容。</summary>
    private static string Strip(string body) => System.Text.RegularExpressions.Regex.Replace(body, "\"traceId\":\"[^\"]*\",?", "");

    [Fact]
    public async Task Schema_ExposesCopyAndStructures()
    {
        await OpenPackageAsync();
        var schema = await GetOkAsync(App, Admin, $"{Base}/modules/{S.Plan}/schema");
        schema.GetProperty("canCopy").GetBoolean().Should().BeTrue();
        schema.GetProperty("structures").EnumerateArray().Select(x => x.GetString()).Should().Equal("plan");
        var job = await GetOkAsync(App, Admin, $"{Base}/modules/{S.Job}/schema");
        job.TryGetProperty("canCopy", out _).Should().BeFalse();
    }

    [Fact]
    public async Task Export_RoundTripsNewKeys()
    {
        await OpenPackageAsync();
        var exported = await JsonOf(await Admin.GetAsync($"{Apps}/{S.Id}/export"));
        var text = exported.GetRawText();
        exported.GetProperty("formatVersion").GetInt32().Should().Be(DynamicModules.Application.Dynamic.AppService.Data.AppPackageData.CurrentFormatVersion);   // 匯出一律寫目前格式（gr1 起 38）
        exported.GetProperty("structures")[0].GetProperty("code").GetString().Should().Be("plan");
        var plan = exported.GetProperty("modules").EnumerateArray().Single(m => m.GetProperty("code").GetString() == "plan");
        plan.GetProperty("copy").GetProperty("reset").EnumerateArray().Select(x => x.GetString()).Should().Equal("from");
        text.Should().Contain("\"transitions\"").And.Contain("\"orToday\": true").And.Contain("\"$id\"").And.Contain("\"via\": \"job.plan\"")
            .And.Contain("{$parent.qty}").And.Contain("\"sync\": true");
        text.Should().Contain("\"const\": \"active\"", "下拉常數換回選項代號");
    }

    // ---- 修正第一輪（跨家族審查 r1） ----

    private string Status(JsonElement record, string key) => record.GetProperty("values").GetProperty(key).GetString()!;

    /// <summary>AutoWorkflow：草稿 → 停用（待生效），go = 1 時系統自動轉成生效。</summary>
    private async Task AutoActivateAsync(long plan)
    {
        await Body(await SetStatusAsync(S.Plan, plan, "停用"), HttpStatusCode.OK);
        await Body(await UpdateAsync(plan, new() { ["go"] = 1 }, S.Plan), HttpStatusCode.OK);
    }

    private async Task HideFromNonMisAsync(string moduleKey, string fieldCode)
    {
        var fieldId = long.Parse((await KeyOf(moduleKey, fieldCode))["f_".Length..]);
        Db(db =>
        {
            foreach (var group in db.Set<PermissionGroup>().Where(g => g.Key != "mis").ToList())
                db.Set<FieldPermission>().Add(new FieldPermission { GroupId = group.Id, FieldId = fieldId, Access = FieldAccess.Hidden });
            return 0;
        });
    }

    [Theory]
    [InlineData("\"titleField\": \"secret\"")]
    [InlineData("\"titleField\": \"label\", \"titleTemplate\": \"{label} {secret}\"")]
    public async Task Explode_TitleHiddenFromReader_NotLeaked(string title)
    {
        await OpenPackageAsync(S.Package(title: title));
        var part = await PartAsync("甲");
        var plan = await CreateAsync(S.Plan, new() { ["part"] = part, ["label"] = "V1", ["secret"] = "機密", ["from"] = "2026-01-01", ["baseQty"] = 1 });
        GrantReadOnly(S.Plan);
        GrantReadOnly(S.PlanPart);
        GrantReadOnly(S.Part);
        await HideFromNonMisAsync(S.Plan, "secret");

        var admin = await GetOkAsync(App, Admin, $"{Base}/structures/plan/explode?record={plan}");
        admin.GetProperty("title").GetString().Should().Contain("機密");
        var sales = await GetOkAsync(App, App.AsUser("sales01"), $"{Base}/structures/plan/explode?record={plan}");
        sales.GetProperty("title").GetString().Should().BeEmpty("標題欄位或標題樣板用到的欄位對讀者隱藏時不帶標題，同記錄回應");
        sales.GetRawText().Should().NotContain("機密");
    }

    [Fact]
    public async Task AutoTransition_IntoActive_StructureCycleBlocked()
    {
        await OpenPackageAsync(S.Package(workflow: S.AutoWorkflow));
        var a = await PartAsync("甲");
        var b = await PartAsync("乙");
        await AutoActivateAsync(await PlanAsync(a, "A1", "2026-01-01", parts: [(b, 1, null)]));
        var back = await PlanAsync(b, "B1", "2026-01-01", parts: [(a, 1, null)]);
        await Body(await SetStatusAsync(S.Plan, back, "停用"), HttpStatusCode.OK);

        var body = await Body(await UpdateAsync(back, new() { ["go"] = 1 }, S.Plan), HttpStatusCode.Conflict);
        JsonDocument.Parse(body).RootElement.GetProperty("code").GetString().Should().Be("StructureCycle");
        Status(await RecordAsync(back), await KeyOf(S.Plan, "status")).Should().Be(await OptionAsync(S.Plan, "status", "停用"));
    }

    /// <summary>vg1 U4 修正輪：循環照真實結構擋，看不到的節點只說「其他記錄」，不帶標題也不帶 id。</summary>
    [Theory]
    [InlineData("all", "乙 → 甲 → 乙")]
    [InlineData("own", "乙 → 其他記錄 → 乙")]
    [InlineData("none", "其他記錄 → 其他記錄 → 其他記錄")]
    public async Task U4R2_Cycle_names_only_visible_nodes(string access, string expected)
    {
        await OpenPackageAsync(S.Package(workflow: S.AutoWorkflow));
        var a = await PartAsync("甲");
        var b = await PartAsync("乙");
        await AutoActivateAsync(await PlanAsync(a, "A1", "2026-01-01", parts: [(b, 1, null)]));
        var back = await PlanAsync(b, "B1", "2026-01-01", parts: [(a, 1, null)]);
        await Body(await SetStatusAsync(S.Plan, back, "停用"), HttpStatusCode.OK);
        VisibilityTestKit.Db(App, db =>
        {
            var sales = db.Set<PermissionGroup>().Single(g => g.Key == "sales").Id;
            foreach (var key in access == "none" ? new[] { S.Plan, S.PlanPart } : [S.Plan, S.PlanPart, S.Part])
                db.Set<GroupProgramPrivilege>().Add(new GroupProgramPrivilege
                {
                    GroupId = sales, ProgramCode = db.Set<Module>().Single(m => m.Key == key).ProgramCode, CanRead = true, CanEdit = true, CanAmt = true
                });
        });
        if (access == "own")
        {
            VisibilityTestKit.OwnOnly(App, S.Part, "sales");
            VisibilityTestKit.OwnedBy(App, "sales01", b);
        }

        var current = await RecordAsync(back);
        var body = await Body(await App.AsUser("sales01").PutAsJsonAsync($"{Base}/records/{back}", new
        {
            values = new Dictionary<string, object?> { [await KeyOf(S.Plan, "go")] = 1 }, rowVersion = current.GetProperty("rowVersion").GetString()
        }), HttpStatusCode.Conflict);

        var error = JsonDocument.Parse(body).RootElement;
        error.GetProperty("code").GetString().Should().Be("StructureCycle");
        error.ToString().Should().NotContain($"#{a}").And.NotContain($"#{b}");
        SalesRig.Text(body).Should().Contain("結構形成循環：" + expected);
    }

    [Fact]
    public async Task AutoTransition_Reverse_RespectsLockedTransition()
    {
        await OpenPackageAsync(S.Package(workflow: S.AutoWorkflow,
            lockConfig: """{ "by": true, "transitions": [ { "from": "active", "to": "off" } ] }"""));
        var part = await PartAsync("甲");
        var plan = await PlanAsync(part, "V1", "2026-01-01");
        await AutoActivateAsync(plan);
        await CreateAsync(S.Job, new() { ["part"] = part, ["start"] = "2026-03-01", ["qty"] = 1 });

        var body = await Body(await UpdateAsync(plan, new() { ["go"] = 0 }, S.Plan), HttpStatusCode.Conflict);
        JsonDocument.Parse(body).RootElement.GetProperty("code").GetString().Should().Be("TransitionLockedByReference");
        Status(await RecordAsync(plan), await KeyOf(S.Plan, "status")).Should().Be(await OptionAsync(S.Plan, "status", "生效"));
    }

    [Fact]
    public async Task ActiveHeader_OutputChangedIntoCycle_Blocked()
    {
        await OpenPackageAsync(S.Package(workflow: S.AutoWorkflow));
        var a = await PartAsync("甲");
        var b = await PartAsync("乙");
        var plan = await PlanAsync(a, "A1", "2026-01-01", parts: [(b, 1, null)]);
        await AutoActivateAsync(plan);

        var body = await Body(await UpdateAsync(plan, new() { ["part"] = b }, S.Plan), HttpStatusCode.Conflict);
        JsonDocument.Parse(body).RootElement.GetProperty("code").GetString().Should().Be("StructureCycle");
        await Body(await UpdateAsync(plan, new() { ["label"] = "A1-改" }, S.Plan), HttpStatusCode.OK);
    }

    [Fact]
    public async Task Explode_OverRowLimit_FailsWithoutPartialResult()
    {
        await OpenPackageAsync();
        var (top, mid, leaf) = (await PartAsync("頂"), await PartAsync("中"), await PartAsync("底"));
        var midPlan = await PlanAsync(mid, "M", "2026-01-01", parts: Enumerable.Range(0, 45).Select(_ => (leaf, 1m, (decimal?)null)).ToArray());
        await ActivateAsync(midPlan);
        var topPlan = await PlanAsync(top, "T", "2026-01-01", parts: Enumerable.Range(0, 45).Select(_ => (mid, 1m, (decimal?)null)).ToArray());
        await ActivateAsync(topPlan);

        var res = await Admin.GetAsync($"{Base}/structures/plan/explode?record={topPlan}");
        var body = await Body(res, HttpStatusCode.Conflict);
        JsonDocument.Parse(body).RootElement.GetProperty("code").GetString().Should().Be("StructureExplodeTooLarge");
        body.Should().Contain("2000").And.NotContain("\"rows\"");
        // 2000 列以內照常
        (await GetOkAsync(App, Admin, $"{Base}/structures/plan/explode?record={midPlan}")).GetProperty("rows").GetArrayLength().Should().Be(45);
    }

    [Fact]
    public async Task Explode_SameCodeInTwoApps_ResolvedByRecordModule()
    {
        await OpenPackageAsync();
        await ImportOkAsync(S.Package().Replace(S.Id, S.Id + "-b").Replace("\"s4-", "\"s4b-").Replace("\"job-steps-", "\"b-job-steps-"));
        await OpenAsync(S.Id + "-b");
        var mine = await CreateAsync("s4b-part", new() { ["name"] = "另一個" });
        var plan = await CreateAsync("s4b-plan", new() { ["part"] = mine, ["label"] = "B", ["from"] = "2026-01-01", ["baseQty"] = 1 });
        var other = await PlanAsync(await PartAsync("甲"), "A", "2026-01-01");

        (await GetOkAsync(App, Admin, $"{Base}/structures/plan/explode?record={plan}")).GetProperty("outputTitle").GetString().Should().Be("另一個");
        (await GetOkAsync(App, Admin, $"{Base}/structures/plan/explode?record={other}")).GetProperty("outputTitle").GetString().Should().Be("甲");
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-1")]
    public async Task Explode_ExplicitQtyNotPositive_400(string qty)
    {
        await OpenPackageAsync();
        var plan = await PlanAsync(await PartAsync("甲"), "V1", "2026-01-01", baseQty: 3);
        var body = await Body(await Admin.GetAsync($"{Base}/structures/plan/explode?record={plan}&qty={qty}"), HttpStatusCode.BadRequest);
        body.Should().Contain("大於 0");
        (await GetOkAsync(App, Admin, $"{Base}/structures/plan/explode?record={plan}")).GetProperty("qty").GetDecimal().Should().Be(3m, "省略時用底數");
    }

    [Fact]
    public async Task Export_TextLookupConstLikeOptionId_KeptAsIs_RoundTrips()
    {
        var json = S.Package().Replace("""{ "field": "plan.status", "const": "active" } ]""",
            """{ "field": "plan.status", "const": "active" }, { "field": "plan.label", "const": "opt_123" } ]""");
        await OpenPackageAsync(json);
        var exported = await JsonOf(await Admin.GetAsync($"{Apps}/{S.Id}/export"));
        var text = exported.GetRawText();
        text.Should().Contain("\"const\": \"opt_123\"", "文字欄位的常數不是選項 Id，原樣匯出").And.Contain("\"const\": \"active\"");
        await ImportOkAsync(text.Replace(S.Id, S.Id + "-c").Replace("\"s4-", "\"s4c-"));
    }

    [Fact]
    public async Task LookupHints_SelfIdLookup_NoDateOrDeviationHints()
    {
        await OpenPackageAsync();
        var part = await PartAsync("甲");
        var v1 = await PlanAsync(part, "V1", "2026-01-01");
        var v2 = await PlanAsync(part, "V2", "2026-02-01");
        await ActivateAsync(v1);
        await ActivateAsync(v2);
        var job = await CreateAsync(S.Job, new() { ["part"] = part, ["start"] = "2026-03-01", ["qty"] = 1 });
        await Body(await UpdateAsync(job, new() { ["plan"] = v1 }, S.Job), HttpStatusCode.OK);

        var planKey = await KeyOf(S.Job, "plan");
        var record = await RecordAsync(job);
        var hints = record.TryGetProperty("hints", out var h) && h.ValueKind == JsonValueKind.Array ? h.EnumerateArray().ToList() : [];
        hints.Should().NotContain(x => x.GetProperty("field").GetString() == planKey, "取記錄本身的查表（$id）比的是記錄 Id，不提示日期與偏離");
    }
}

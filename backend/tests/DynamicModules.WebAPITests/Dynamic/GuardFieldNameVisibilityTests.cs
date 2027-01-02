using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Acting;
using DynamicModules.Application.Common.Behaviors;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Dynamic.ConversionService;
using DynamicModules.Application.Dynamic.PeriodLockService;
using DynamicModules.Application.Dynamic.RecordService;
using DynamicModules.Application.Dynamic.TraceService;
using DynamicModules.Domain.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Domain.ValueObjects;
using DynamicModules.WebAPITests.Dynamic.PeriodLocks;
using FluentAssertions;
using Record = DynamicModules.Domain.Entities.Dynamic.Record;
using Microsoft.Extensions.DependencyInjection;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// #637：守衛擋下的原因操作者看不到時，整份回應換成通用結果（vg1 設計 §5.4），不帶代碼、參數、欄位鍵與附加資料；看得到的人契約不變。
/// 每個守衛測看得到與看不到兩種人；事件回寫（系統身分）照按下動作的人判斷。表頭一致欄位見 <see cref="IntegrationConversionTests"/>，
/// 被引用鎖定見 <see cref="ReferenceLockTitleTests"/>。資料虛構。
/// </summary>
[Trait("Category", "Postgres")]
public sealed class GuardFieldNameVisibilityTests : IClassFixture<TestApp>
{
    private const string Secret = "祕密欄名";

    private readonly TestApp _app;
    private readonly HttpClient _admin, _sales;

    public GuardFieldNameVisibilityTests(TestApp app) => (_app, _admin, _sales) = (app, app.AsUser(), app.AsUser("sales01"));

    private void Db(Action<DynamicDbContext> change) => VisibilityTestKit.Db(_app, change);

    /// <summary>把欄位改成認得出來的名稱；<paramref name="visible"/> 為 false 時對業務隱藏。</summary>
    private void Name(long fieldId, bool visible)
    {
        Db(db => db.Set<Field>().Single(f => f.Id == fieldId).LabelI18n = new I18nText([new("zh-TW", Secret)]));
        if (!visible) VisibilityTestKit.HideField(_app, fieldId, "sales");
    }

    private static async Task<JsonElement> BodyAsync(HttpResponseMessage res, HttpStatusCode expected)
    {
        var body = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(expected, body);
        return JsonDocument.Parse(body).RootElement;
    }

    /// <summary>整份回應：看得到的人是 <paramref name="shown"/>（狀態碼加本文），看不到的人是通用結果。</summary>
    private static async Task ShouldBeAsync(HttpResponseMessage res, bool visible, string shown) =>
        (await VisibilityTestKit.OutcomeAsync(res)).Should().Be(visible ? shown : VisibilityTestKit.GenericConflict);

    private static string Invalid(string key, string message, string? code = null) =>
        "400 {" + (code is null ? "" : $"\"code\":\"{code}\",") + $"\"errors\":{{\"{key}\":[\"{message}\"]}}" + "}";

    private static string Conflict(string message, string code) => $$"""409 {"message":"{{message}}","code":"{{code}}"}""";

    /// <summary>不經 API 改一筆的一個值再跑一個寫入階段，操作者是 <paramref name="user"/>；<paramref name="bySystem"/> 時整段在系統身分內。</summary>
    private async Task<ServiceResult?> StageAsync<T>(string user, bool bySystem, long recordId, string key, JsonNode? value, Action<IServiceProvider, Record>? before = null)
        where T : IWriteStage
    {
        using var acting = ActingScope.Begin(user);
        using var scope = _app.Services.CreateScope();
        var sp = scope.ServiceProvider;
        using var system = bySystem ? sp.GetRequiredService<ISystemIdentity>().Enter(null) : null;
        var record = (await sp.GetRequiredService<IRecordRepository>().GetAsync(recordId, default))!;
        before?.Invoke(sp, record);
        var values = JsonNode.Parse(record.ValuesJson)!.AsObject();
        values[key] = value;
        record.ValuesJson = values.ToJsonString();
        await sp.GetRequiredService<IUnitOfWork>().CommitAsync(default);
        sp.GetRequiredService<IWriteJournal>().MarkInputEnd();
        return await sp.GetServices<IWriteStage>().OfType<T>().Single().RunAsync(default);
    }

    // ---- 容許比例範圍 ----

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task V637_TolerancePercent_EventWrite(bool visible)
    {
        var module = await CreateModule(_admin);
        var percent = await AddField(_admin, module, "percent");
        var qty = await AddField(_admin, module, "decimal", new { scale = 0 });
        await Activate(_admin, module);
        _app.GrantBusinessGroups(module);
        Db(db =>
        {
            var f = db.Set<Field>().Single(x => x.Id == qty.Id);
            f.Config = f.Config with { ToleranceFieldId = percent.Id };
        });
        Name(percent.Id, visible);
        var fire = await VisibilityTestKit.UpdateEventAsync(_app, _admin, module, percent.Id, 150);
        var id = await CreateAsync(module, new() { [await TitleKey(_admin, module)] = "主檔" });

        await ShouldBeAsync(await fire(_sales, id), visible, Invalid(percent.Key, $"{Secret}必須介於 0 到 100，小數最多兩位"));
    }

    private async Task<long> CreateAsync(string module, Dictionary<string, object?> values)
    {
        var res = await _admin.PostAsJsonAsync($"{Base}/modules/{module}/records", new { values });
        return (await BodyAsync(res, HttpStatusCode.Created)).GetProperty("id").GetInt64();
    }

    // ---- 期間鎖定 ----

    /// <summary>
    /// 一筆已鎖定的單（2020-03-05，含一列明細）。<paramref name="access"/> 是業務對它的可見性：visible 看得到、field 看不到依據日期欄位、
    /// scope 看得到欄位但這筆不在讀取範圍（修改範圍是全部，所以改得到）。
    /// </summary>
    private async Task<(PeriodLockRig Rig, PeriodLockRig.Doc Doc, long Id)> LockedAsync(string access)
    {
        var rig = new PeriodLockRig(_app);
        var d = await rig.SetupAsync();
        var id = await rig.DocAsync(d, "2020-03-05", d.Posted, 1);
        await rig.LockAsync(d, "2020-03-31");
        Name(d.DateId, access != "field");
        if (access == "scope") VisibilityTestKit.ReadOwnOnly(_app, d.Key, "sales01");
        return (rig, d, id);
    }

    private const string Locked = "這筆記錄的祕密欄名是 2020-03-05，所屬期間已鎖定（測試月結，鎖定至 2020-03-31），不能修改、刪除或改狀態";

    private static async Task<HttpResponseMessage> UploadAsync(HttpClient client, long id, long fieldId)
    {
        var file = new ByteArrayContent("x"u8.ToArray());
        file.Headers.ContentType = new("text/plain");
        return await client.PostAsync($"{Base}/records/{id}/attachments/{fieldId}", new MultipartFormDataContent { { file, "file", "a.txt" } });
    }

    [Theory]
    [InlineData("visible")]
    [InlineData("field")]
    [InlineData("scope")]
    public async Task V637_PeriodLock_UpdateDeleteAndAttach(string access)
    {
        var (rig, d, id) = await LockedAsync(access);
        var rv = PeriodLockRig.Rv(await rig.GetAsync(id));

        await ShouldBeAsync(await rig.SetAsync(id, new() { [d.Note] = "改" }, _sales), access == "visible", Conflict(Locked, "periodLocked"));
        await ShouldBeAsync(await _sales.DeleteAsync($"{Base}/records/{id}?rowVersion={rv}"), access == "visible", Conflict(Locked, "periodLocked"));
        await ShouldBeAsync(await UploadAsync(_sales, id, d.AttachId), access == "visible", Conflict(Locked, "periodLocked"));
    }

    /// <summary>依據日期欄位自己也在請求裡：移出鎖定期間、移進鎖定期間。看不到欄位的人送不了，所以只有範圍外的情況。</summary>
    [Theory]
    [InlineData("visible")]
    [InlineData("scope")]
    public async Task V637_PeriodLock_MovingTheDate(string access)
    {
        var (rig, d, id) = await LockedAsync(access);
        var open = await rig.DocAsync(d, "2020-04-05", d.Posted);

        await ShouldBeAsync(await rig.SetAsync(id, new() { [d.Date] = "2020-04-01" }, _sales), access == "visible", Invalid(d.Date, Locked, "periodLocked"));
        await ShouldBeAsync(await rig.SetAsync(open, new() { [d.Date] = "2020-03-06" }, _sales), access == "visible",
            Invalid(d.Date, "祕密欄名 2020-03-06 在已鎖定的期間（測試月結，鎖定至 2020-03-31），不能新增或改到這個日期", "periodLocked"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task V637_PeriodLock_CreateOnLockedDate(bool visible)
    {
        var (_, d, _) = await LockedAsync(visible ? "visible" : "field");
        // 日期由欄位預設值帶入：看不到日期的人自己送不了，新增仍會落在鎖定期間
        Db(db =>
        {
            var f = db.Set<Field>().Single(x => x.Id == d.DateId);
            f.Config = f.Config with { DefaultValue = JsonSerializer.SerializeToElement("2020-03-06") };
        });
        var res = await _sales.PostAsJsonAsync($"{Base}/modules/{d.Key}/records",
            new { values = new Dictionary<string, object?> { [d.Title] = "新", [d.Status] = $"opt_{d.Draft}" } });

        await ShouldBeAsync(res, visible, Invalid(d.Date, "祕密欄名 2020-03-06 在已鎖定的期間（測試月結，鎖定至 2020-03-31），不能新增或改到這個日期", "periodLocked"));
    }

    /// <summary>明細的鎖定由最上層表頭的日期決定：入口與寫入後盾都看表頭那一筆，不看明細自己。</summary>
    [Theory]
    [InlineData("visible")]
    [InlineData("field")]
    [InlineData("scope")]
    public async Task V637_PeriodLock_DetailRow(string access)
    {
        var (rig, d, id) = await LockedAsync(access);
        var line = (await rig.GetAsync(id)).GetProperty("details").GetProperty(d.Line)[0].GetProperty("id").GetInt64();
        var header = (await JsonOf(await _admin.GetAsync($"{Base}/modules/{d.Key}"))).GetProperty("name").GetProperty("zh-TW").GetString();
        var shown = $"「{header}」的期間已鎖定（測試月結，鎖定至 2020-03-31），不能新增、修改或刪除明細";

        foreach (var bySystem in new[] { false, true })
            Check(await StageAsync<PeriodLockBackstopStage>("sales01", bySystem, line, d.LineTitle, $"改{bySystem}"));

        // 入口的那一道：明細列自己走到這裡的路徑（還原、補參照）也看表頭那一筆
        using var acting = ActingScope.Begin("sales01");
        using var scope = _app.Services.CreateScope();
        var row = (await scope.ServiceProvider.GetRequiredService<IRecordRepository>().GetAsync(line, default))!;
        var module = (await scope.ServiceProvider.GetRequiredService<IModuleRepository>().GetByIdAsync(row.ModuleId, includeChildren: true, default))!;
        Check(await scope.ServiceProvider.GetRequiredService<PeriodLockGuard>().RejectLockedAsync(module, line, RecordValueProcessor.Parse(row.ValuesJson), null, default));

        void Check(ServiceResult? result)
        {
            if (access == "visible") (result!.IsConflict, result.Message, result.Code).Should().Be((true, shown, "periodLocked"));
            else VisibilityTestKit.ShouldBeGeneric(result);
        }
    }

    /// <summary>事件連動寫到已鎖定的單：說明連動的那句也帶著鎖定組、鎖定日與模組名稱。</summary>
    [Theory]
    [InlineData("visible")]
    [InlineData("field")]
    [InlineData("scope")]
    public async Task V637_PeriodLock_EventEffect(string access)
    {
        var (_, d, id) = await LockedAsync(access);
        var fire = await VisibilityTestKit.UpdateEventAsync(_app, _admin, d.Key, d.NoteId, "連動");

        var res = await fire(_sales, id);

        if (access != "visible") await VisibilityTestKit.ShouldBeGenericAsync(res);
        else (await VisibilityTestKit.OutcomeAsync(res)).Should().Contain("測試月結").And.Contain("2020-03-31").And.Contain("\"code\":\"periodLocked\"");
    }

    [Theory]
    [InlineData("sales01", "visible", false)]
    [InlineData("sales01", "field", false)]
    [InlineData("sales01", "scope", false)]
    [InlineData("sales01", "visible", true)]
    [InlineData("sales01", "field", true)]
    [InlineData("sales01", "scope", true)]
    [InlineData("feed:nobody", "visible", true)]
    public async Task V637_PeriodLock_Backstop(string user, string access, bool bySystem)
    {
        var (_, d, id) = await LockedAsync(access);
        var result = await StageAsync<PeriodLockBackstopStage>(user, bySystem, id, d.Note, "改");
        if (access == "visible" && user == "sales01") (result!.IsConflict, result.Message, result.Code).Should().Be((true, Locked, "periodLocked"));
        else VisibilityTestKit.ShouldBeGeneric(result);
    }

    // ---- 存檔檢查加總的欄位太大 ----

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task V637_CheckValueTooLarge(bool visible)
    {
        var module = await CreateModule(_admin);
        var group = await AddField(_admin, module, "text");
        var qty = await AddField(_admin, module, "decimal", new { scale = 6 });
        await Activate(_admin, module);
        _app.GrantBusinessGroups(module);
        await BodyAsync(await _admin.PostAsJsonAsync($"{Base}/checks", new
        {
            key = $"chk-{qty.Id}", name = new Dictionary<string, string> { ["zh-TW"] = "上限" }, moduleKey = module, active = true,
            definition = new
            {
                groupBy = new[] { group.Id }, function = "sum", fieldId = qty.Id,
                assert = new { op = "lte", limit = new { @const = 5 } },
                message = new Dictionary<string, string> { ["zh-TW"] = "超過" }
            }
        }), HttpStatusCode.Created);
        var id = (await BodyAsync(await _sales.PostAsJsonAsync($"{Base}/modules/{module}/records",
            new { values = new Dictionary<string, object?> { [await TitleKey(_admin, module)] = "一筆", [group.Key] = "甲", [qty.Key] = 1 } }), HttpStatusCode.Created))
            .GetProperty("id").GetInt64();
        Name(qty.Id, visible);

        var result = await StageAsync<DynamicModules.Application.Dynamic.CheckService.CheckStage>("sales01", bySystem: true, id, qty.Key, 100000000000000m);

        if (!visible) VisibilityTestKit.ShouldBeGeneric(result);
        else result!.Errors.Should().ContainSingle(result.Message).Which.Value.Should().Equal($"{Secret}：數值太大，無法精確加總（此欄位被存檔檢查引用）");
    }

    // ---- 資料範圍 ----

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task V637_WriteScope_CreateOutsideOwnScope(bool visible)
    {
        var module = await CreateModule(_admin);
        var owner = await AddField(_admin, module, "user");
        await Activate(_admin, module);
        _app.GrantBusinessGroups(module);
        await BodyAsync(await _admin.PutAsJsonAsync($"{Base}/modules/{module}/subject", new { personFieldId = owner.Id, departmentFieldId = (long?)null }), HttpStatusCode.OK);
        Db(db =>
        {
            var moduleId = db.Set<Module>().Single(m => m.Key == module).Id;
            foreach (var groupId in db.Set<UserGroupMapping>().Where(x => x.UserId == "sales01").Select(x => x.GroupId).ToList())
                db.Set<ModuleDataScope>().Add(new ModuleDataScope { ModuleId = moduleId, GroupId = groupId, Scope = DataScope.Own });
        });
        Name(owner.Id, visible);

        var res = await _sales.PostAsJsonAsync($"{Base}/modules/{module}/records",
            new { values = new Dictionary<string, object?> { [await TitleKey(_admin, module)] = "沒有負責人" } });

        await ShouldBeAsync(res, visible, Invalid(owner.Key, $"這筆資料不在你的資料範圍內：{Secret} 只能是你負責的對象", "dynamic.scope.outOfScope"));
    }

    // ---- 履約計算 ----

    /// <summary>來源的加總欄位失效：碰到它的寫入 409；看不到那個欄位（或它的模組）的人只收到通用結果。</summary>
    [Theory]
    [InlineData("visible")]
    [InlineData("field")]
    [InlineData("module")]
    public async Task V637_TraceTotal_DependencyBroken(string access)
    {
        var rig = new TraceTotalRig(_app);
        var r = await rig.SetupAsync();
        var t = await rig.TargetAsync(r, 10);
        Name(r.ShipQtyId, access != "field");
        Db(db => db.Set<Field>().Single(f => f.Id == r.ShipQtyId).Status = FieldStatus.Inactive);
        if (access == "module")
            Db(db =>
            {
                var code = db.Set<Module>().Single(m => m.Key == r.Ship).ProgramCode;   // 明細的讀取權取自表頭
                db.Set<GroupProgramPrivilege>().RemoveRange(db.Set<GroupProgramPrivilege>().Where(p => p.ProgramCode == code
                    && db.Set<PermissionGroup>().Any(g => g.Id == p.GroupId && g.Key != "mis")));
            });

        var body = await BodyAsync(await rig.SetAsync(t.Id, new() { [r.TgtTitle] = "改" }, _sales), HttpStatusCode.OK);   // 沒碰到明細，照常
        body.ValueKind.Should().Be(JsonValueKind.Object);
        var res = await rig.SetLinesAsAsync(_sales, t.Id, r.TgtLine, (t.Lines[0], new() { [r.Qty] = 11 }));

        await ShouldBeAsync(res, access == "visible", $$"""409 {"message":"履約計算的設定已失效（欄位「{{Secret}}」），請聯絡管理者"}""");
    }

    /// <summary>人工輸入被擋（不能手記、目前自動計算）：輸入可能由系統填入，看不到那個欄位的操作者只收到通用結果。</summary>
    [Theory]
    [InlineData(false, true)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public async Task V637_TraceTotal_InputRejected(bool automatic, bool visible)
    {
        var rig = new TraceTotalRig(_app);
        var r = await rig.SetupAsync();
        var t = await rig.TargetAsync(r, 10);
        var fieldId = automatic ? r.GotId : r.DoneId;
        Name(fieldId, visible);
        if (automatic)
            Db(db =>
            {
                var owner = new App { Key = "v637-" + Guid.NewGuid().ToString("N")[..8], Status = AppStatus.Open, RowVersion = Guid.NewGuid().ToString(), CreatedUserId = "test" };
                db.Set<App>().Add(owner);
                db.SaveChanges();
                var source = db.Set<TraceTotalSource>().Single(s => s.Id == r.S1);
                (source.AppId, source.IntegrationCode) = (owner.Id, DynamicModules.Application.Dynamic.AppService.Integrations.IntegrationReconciler.PackageSourceCode);
            });

        var result = await StageAsync<TraceTotalStage>("sales01", bySystem: true, t.Lines[0], r.TgtLineTitle, "改",
            (sp, record) => sp.GetRequiredService<TraceTotalInputs>().Add(record, fieldId, 3, _ => true, systemFilled: true));

        if (!visible) VisibilityTestKit.ShouldBeGeneric(result);
        else result!.Errors.Should().ContainSingle(result.Message).Which.Value
            .Should().Equal(automatic ? $"{Secret}目前由其他積木包的單據自動計算，不能手動修改" : $"{Secret}由系統依下游單據計算，不能手動修改");
    }

    // ---- 追溯守衛 ----

    /// <summary>被下游追溯的明細列改了下游推得的參照欄位：409；看不到那個欄位的人也不收到項次與下游單據。</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task V637_TracedLineField(bool visible)
    {
        var rig = new TraceTotalRig(_app);
        var r = await rig.SetupAsync();
        var item = await AddField(_admin, r.TgtLine, "reference", new { refTarget = new { kind = "module", key = r.Job } });
        var derived = await AddField(_admin, r.ShipLine, "reference", new { refTarget = new { kind = "module", key = r.Job } });
        Db(db =>
        {
            var trace = db.Set<Field>().Single(f => f.Key == r.ShipTrace);
            trace.Config = trace.Config with { Derive = [new FillMapping(item.Id, derived.Id)] };
        });
        var t = await rig.TargetAsync(r, 10);
        await rig.ShipOkAsync(r, r.Posted, (t.Lines[0], 1));
        Name(item.Id, visible);

        var result = await StageAsync<TraceGuardStage>("sales01", bySystem: false, t.Lines[0], item.Key, 999);

        if (!visible) { VisibilityTestKit.ShouldBeGeneric(result); return; }
        (result!.IsConflict, result.Code).Should().Be((true, "TracedLineFieldLocked"));
        result.Message.Should().Contain(Secret);
    }
}

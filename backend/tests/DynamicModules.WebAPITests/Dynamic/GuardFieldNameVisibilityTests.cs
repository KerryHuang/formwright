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
/// #637：守衛擋下時，操作者看不到的欄位連名稱與鍵都不說；狀態碼與擋下的結果不變，看得到的人訊息照舊。
/// 每個守衛測看得到與看不到兩種人；事件回寫（系統身分）照按下動作的人判斷。表頭一致欄位見 <see cref="IntegrationConversionTests"/>，
/// 被引用鎖定見 <see cref="ReferenceLockTitleTests"/>。資料虛構。
/// </summary>
[Trait("Category", "Postgres")]
public sealed class GuardFieldNameVisibilityTests : IClassFixture<TestApp>
{
    private const string Secret = "祕密欄名", HiddenField = "沒有權限查看的欄位";
    private const string Generic = "有欄位和本單目前的資料不符，無法存檔，請聯絡系統管理員";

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

    /// <summary>唯一一則欄位錯誤；看不到時整個回應都不能有欄位的名稱與鍵。</summary>
    private static (string Key, string Message) Single(JsonElement body, bool visible, string fieldKey)
    {
        if (!visible) NotNamed(body, fieldKey);
        var error = body.GetProperty("errors").EnumerateObject().Should().ContainSingle(body.GetRawText()).Subject;
        return (error.Name, error.Value[0].GetString()!);
    }

    private static void NotNamed(JsonElement body, string fieldKey) =>
        JsonSerializer.Serialize(body, ApiText).Should().NotContain(Secret).And.NotContain($"\"{fieldKey}\"");

    private static readonly JsonSerializerOptions ApiText = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private static string Message(JsonElement body) => body.GetProperty("message").GetString()!;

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

        var (key, message) = Single(await BodyAsync(await fire(_sales, id), HttpStatusCode.BadRequest), visible, percent.Key);

        if (visible) (key, message).Should().Be((percent.Key, $"{Secret}必須介於 0 到 100，小數最多兩位"));
        else (key, message).Should().Be(("_record", Generic));
    }

    private async Task<long> CreateAsync(string module, Dictionary<string, object?> values)
    {
        var res = await _admin.PostAsJsonAsync($"{Base}/modules/{module}/records", new { values });
        return (await BodyAsync(res, HttpStatusCode.Created)).GetProperty("id").GetInt64();
    }

    // ---- 期間鎖定 ----

    private async Task<(PeriodLockRig Rig, PeriodLockRig.Doc Doc, long Id)> LockedAsync(bool visible)
    {
        var rig = new PeriodLockRig(_app);
        var d = await rig.SetupAsync();
        var id = await rig.DocAsync(d, "2020-03-05", d.Posted);
        await rig.LockAsync(d, "2020-03-31");
        Name(d.DateId, visible);
        return (rig, d, id);
    }

    private const string LockedShown = "這筆記錄的祕密欄名是 2020-03-05，所屬期間已鎖定（測試月結，鎖定至 2020-03-31），不能修改、刪除或改狀態";
    private const string LockedHidden = "這筆記錄所屬期間已鎖定（測試月結，鎖定至 2020-03-31），不能修改、刪除或改狀態";

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task V637_PeriodLock_UpdateAndDelete(bool visible)
    {
        var (rig, d, id) = await LockedAsync(visible);
        var rv = PeriodLockRig.Rv(await rig.GetAsync(id));

        foreach (var res in new[] { await rig.SetAsync(id, new() { [d.Note] = "改" }, _sales), await _sales.DeleteAsync($"{Base}/records/{id}?rowVersion={rv}") })
        {
            var body = await BodyAsync(res, HttpStatusCode.Conflict);
            body.GetProperty("code").GetString().Should().Be("periodLocked");
            Message(body).Should().Be(visible ? LockedShown : LockedHidden);
            if (!visible) NotNamed(body, d.Date);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task V637_PeriodLock_CreateOnLockedDate(bool visible)
    {
        var (_, d, _) = await LockedAsync(visible);
        // 日期由欄位預設值帶入：看不到日期的人自己送不了，新增仍會落在鎖定期間
        Db(db =>
        {
            var f = db.Set<Field>().Single(x => x.Id == d.DateId);
            f.Config = f.Config with { DefaultValue = JsonSerializer.SerializeToElement("2020-03-06") };
        });
        var res = await _sales.PostAsJsonAsync($"{Base}/modules/{d.Key}/records",
            new { values = new Dictionary<string, object?> { [d.Title] = "新", [d.Status] = $"opt_{d.Draft}" } });

        var (key, message) = Single(await BodyAsync(res, HttpStatusCode.BadRequest), visible, d.Date);

        if (visible) (key, message).Should().Be((d.Date, "祕密欄名 2020-03-06 在已鎖定的期間（測試月結，鎖定至 2020-03-31），不能新增或改到這個日期"));
        else (key, message).Should().Be(("_record", "日期在已鎖定的期間（測試月結，鎖定至 2020-03-31），不能新增或改到這個日期"));
    }

    [Theory]
    [InlineData("sales01", true, false)]
    [InlineData("sales01", false, false)]
    [InlineData("sales01", true, true)]
    [InlineData("sales01", false, true)]
    [InlineData("feed:nobody", true, true)]
    public async Task V637_PeriodLock_Backstop(string user, bool visible, bool bySystem)
    {
        var (_, d, id) = await LockedAsync(visible);
        var result = await StageAsync<PeriodLockBackstopStage>(user, bySystem, id, d.Note, "改");
        result!.IsConflict.Should().BeTrue();
        result.Message.Should().Be(visible && user == "sales01" ? LockedShown : LockedHidden);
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

        result!.IsInvalid.Should().BeTrue(result.Message);
        result.Errors.Should().ContainSingle().Which.Value.Should().Equal($"{(visible ? Secret : HiddenField)}：數值太大，無法精確加總（此欄位被存檔檢查引用）");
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

        var body = await BodyAsync(res, HttpStatusCode.BadRequest);
        body.GetProperty("code").GetString().Should().Be("dynamic.scope.outOfScope");
        var (key, message) = Single(body, visible, owner.Key);
        if (visible) (key, message).Should().Be((owner.Key, $"這筆資料不在你的資料範圍內：{Secret} 只能是你負責的對象"));
        else (key, message).Should().Be(("_record", $"這筆資料不在你的資料範圍內：{HiddenField} 只能是你負責的對象"));
    }

    // ---- 履約計算 ----

    /// <summary>來源的加總欄位失效：碰到它的寫入 409；看不到那個欄位（或它的模組）的人只知道有欄位失效。</summary>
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
        body = await BodyAsync(await rig.SetLinesAsAsync(_sales, t.Id, r.TgtLine, (t.Lines[0], new() { [r.Qty] = 11 })), HttpStatusCode.Conflict);

        Message(body).Should().Be($"履約計算的設定已失效（{(access == "visible" ? $"欄位「{Secret}」" : HiddenField)}），請聯絡管理者");
        if (access != "visible") NotNamed(body, r.ShipQty);
    }

    /// <summary>人工輸入被擋（不能手記、目前自動計算）：輸入可能由系統填入，看不到那個欄位的操作者不收到它的名稱。</summary>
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

        var message = result!.Errors!.Should().ContainSingle().Subject.Value.Should().ContainSingle().Subject;
        var name = visible ? Secret : HiddenField;
        message.Should().Be(automatic ? $"{name}目前由其他積木包的單據自動計算，不能手動修改" : $"{name}由系統依下游單據計算，不能手動修改");
    }

    // ---- 追溯守衛 ----

    /// <summary>被下游追溯的明細列改了下游推得的參照欄位：409；看不到那個欄位的人不收到它的名稱。</summary>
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

        result!.IsConflict.Should().BeTrue();
        result.Code.Should().Be("TracedLineFieldLocked");
        if (visible) result.Message.Should().Contain(Secret);
        else result.Message.Should().NotContain(Secret).And.Contain(HiddenField);
    }
}

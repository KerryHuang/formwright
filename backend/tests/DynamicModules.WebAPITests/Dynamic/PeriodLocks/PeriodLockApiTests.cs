using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Data;
using DynamicModules.TestSupport;
using FluentAssertions;
using Record = DynamicModules.Domain.Entities.Dynamic.Record;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Dynamic.PeriodLocks;

/// <summary>期間鎖定（s3b 設計 §4、驗收 T-PL1～T-PL4、T-PL10～T-PL13、T-PL15、T-PL16、T-PL18）。</summary>
[Trait("Category", "Postgres")]
public sealed class PeriodLockApiTests(TestApp app) : IClassFixture<TestApp>
{
    private readonly PeriodLockRig _rig = new(app);
    private HttpClient Admin => _rig.Admin;

    private int RecordCount(string moduleKey) => Query(db => db.Set<Record>().Count(r => r.ModuleId == db.Set<Module>().Single(m => m.Key == moduleKey).Id && !r.DeleteFlag));

    private T Query<T>(Func<DynamicDbContext, T> read)
    {
        using var scope = app.Services.CreateScope();
        return read(scope.ServiceProvider.GetRequiredService<DynamicDbContext>());
    }

    [Fact]
    public async Task TPL1_CreateInLockedPeriod_400OnDateField_NextDayOk()
    {
        var d = await _rig.SetupAsync(allowOpen: true);
        await _rig.LockAsync(d, "2020-10-31");

        var message = await PeriodLockRig.ErrorAsync(await _rig.CreateAsync(d, "2020-10-31"), d.Date);
        message.Should().Contain("測試月結").And.Contain("2020-10-31");
        (await _rig.CreateAsync(d, "2020-11-01")).StatusCode.Should().Be(HttpStatusCode.Created);
        (await _rig.CreateAsync(d, null)).StatusCode.Should().Be(HttpStatusCode.Created, "空日期沒有期間");
    }

    [Fact]
    public async Task TPL2_UpdateTransitionDeleteAttach_AllConflict()
    {
        var d = await _rig.SetupAsync(allowOpen: true);
        var posted = await _rig.DocAsync(d, "2020-10-15", d.Posted);
        var draft = await _rig.DocAsync(d, "2020-10-20");
        await _rig.LockAsync(d, "2020-10-31");
        var before = (await _rig.GetAsync(posted)).GetProperty("values").GetRawText();

        (await PeriodLockRig.ConflictMessageAsync(await _rig.SetAsync(posted, new() { [d.Note] = "改備註" }))).Should().Contain("所屬期間已鎖定");
        await PeriodLockRig.ConflictMessageAsync(await _rig.SetAsync(posted, new() { [d.Status] = $"opt_{d.Cancel}" }));
        var del = await Admin.DeleteAsync($"{Base}/records/{draft}?rowVersion={PeriodLockRig.Rv(await _rig.GetAsync(draft))}");
        await PeriodLockRig.ConflictMessageAsync(del);
        var file = new ByteArrayContent(Encoding.UTF8.GetBytes("x"));
        file.Headers.ContentType = new MediaTypeHeaderValue("text/plain");
        var upload = await Admin.PostAsync($"{Base}/records/{posted}/attachments/{d.AttachId}", new MultipartFormDataContent { { file, "file", "a.txt" } });
        upload.StatusCode.Should().Be(HttpStatusCode.Conflict, await upload.Content.ReadAsStringAsync());

        (await _rig.GetAsync(posted)).GetProperty("values").GetRawText().Should().Be(before);
        Query(db => db.Set<Record>().Single(r => r.Id == draft).DeleteFlag).Should().BeFalse();
    }

    [Fact]
    public async Task TPL3_DateMovedInOrOut_Blocked_UnlockRelockOk()
    {
        var d = await _rig.SetupAsync(allowOpen: true);
        var nov5 = await _rig.DocAsync(d, "2020-11-05");
        var oct30 = await _rig.DocAsync(d, "2020-10-30");
        var oct15 = await _rig.DocAsync(d, "2020-10-15");
        await _rig.LockAsync(d, "2020-10-31");

        (await PeriodLockRig.ErrorAsync(await _rig.SetAsync(nov5, new() { [d.Date] = "2020-10-30" }), d.Date)).Should().Contain("不能新增或改到這個日期");
        await _rig.UnlockAsync(d, "2020-09-30");
        (await _rig.SetAsync(oct30, new() { [d.Date] = "2020-11-02" })).StatusCode.Should().Be(HttpStatusCode.OK);
        await _rig.LockAsync(d, "2020-10-31");
        (await _rig.SetAsync(oct30, new() { [d.Date] = "2020-10-29" })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        // 已鎖定的記錄清空日期：修改前的值在期間內，照擋（400，鍵為依據欄位）
        (await PeriodLockRig.ErrorAsync(await _rig.SetAsync(oct15, new() { [d.Date] = null }), d.Date)).Should().Contain("所屬期間已鎖定");
    }

    [Fact]
    public async Task TPL4_DetailFollowsHeader_AllConflict()
    {
        var d = await _rig.SetupAsync(allowOpen: true);
        var locked = await _rig.DocAsync(d, "2020-10-15", null, 1, 2);
        var open = await _rig.DocAsync(d, "2020-11-03", null, 5);
        await _rig.LockAsync(d, "2020-10-31");
        var lines = (await _rig.GetAsync(locked)).GetProperty("details").GetProperty(d.Line).EnumerateArray().Select(x => x.GetProperty("id").GetInt64()).Order().ToArray();
        var openBefore = (await _rig.GetAsync(open)).GetProperty("details").GetRawText();

        (await PeriodLockRig.ConflictMessageAsync(await _rig.SetLinesAsync(locked, d.Line, (0, new() { [d.LineTitle] = "L", [d.Qty] = 3 }))))
            .Should().Contain("所屬期間已鎖定");
        await PeriodLockRig.ConflictMessageAsync(await _rig.SetLinesAsync(locked, d.Line, (lines[0], new() { [d.Qty] = 9 })));
        await PeriodLockRig.ConflictMessageAsync(await _rig.SetLinesAsync(locked, d.Line, (lines[1], null)));
        // 明細列不能單獨讀寫、也沒有改掛表頭的 API（只能經表頭存檔），換表頭的兩邊判斷由後盾涵蓋；開放期間的單據不受影響
        (await _rig.GetAsync(open)).GetProperty("details").GetRawText().Should().Be(openBefore);
        (await _rig.SetLinesAsync(open, d.Line, (0, new() { [d.LineTitle] = "L", [d.Qty] = 1 }))).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task TPL10_Import_RowErrorOnDateField_NothingCreated()
    {
        var d = await _rig.SetupAsync(allowOpen: true);
        await _rig.LockAsync(d, "2020-10-31");
        var csv = Encoding.UTF8.GetBytes($"{d.Title},{d.Date}\r\na,2020-11-20\r\nb,2020-10-20\r\nc,2020-11-21\r\n");
        var file = new ByteArrayContent(csv);
        file.Headers.ContentType = new MediaTypeHeaderValue("text/csv");
        var res = await Admin.PostAsync($"{Base}/modules/{d.Key}/import?commit=true", new MultipartFormDataContent { { file, "file", "i.csv" } });

        (await PeriodLockRig.ErrorAsync(res, $"rows[3].{d.Date}")).Should().Contain("測試月結");
        RecordCount(d.Key).Should().Be(0);
    }

    [Fact]
    public async Task TPL11_LockPreview_OpenRecordsBlock_AllowOpenLocks()
    {
        var d = await _rig.SetupAsync();
        await _rig.LockAsync(d, "2020-10-31");
        await _rig.DocAsync(d, "2020-11-20");
        await _rig.DocAsync(d, "2020-11-25", d.Posted);

        var preview = await GetOkAsync(app, Admin, $"{Base}/period-locks/{d.Code}/preview?through=2020-11-30");
        preview.GetProperty("openTotal").GetInt32().Should().Be(1);
        preview.GetProperty("members")[0].GetProperty("records").GetInt32().Should().Be(2);
        preview.GetProperty("blocked").GetBoolean().Should().BeTrue();
        (await PeriodLockRig.ConflictMessageAsync(await _rig.ThroughAsync(d, "2020-11-30"))).Should().Contain("1 筆未完成");

        var group = await _rig.GroupAsync(d);
        var update = await Admin.PutAsJsonAsync($"{Base}/period-locks/{d.Code}", new
        {
            name = new Dictionary<string, string> { ["zh-TW"] = "測試月結" },
            members = new[] { new { module = d.Key, dateField = d.Date, openStates = new[] { d.Draft } } },
            lockGroups = Array.Empty<long>(), unlockGroups = Array.Empty<long>(), allowOpenRecords = true, rowVersion = group.GetProperty("rowVersion").GetString(),
        });
        update.StatusCode.Should().Be(HttpStatusCode.OK, await update.Content.ReadAsStringAsync());
        await _rig.LockAsync(d, "2020-11-30");
        var history = await GetOkAsync(app, Admin, $"{Base}/period-locks/{d.Code}/history");
        var last = history.GetProperty("items")[0];
        last.GetProperty("action").GetString().Should().Be("lock");
        last.GetProperty("from").GetString().Should().Be("2020-10-31");
        last.GetProperty("to").GetString().Should().Be("2020-11-30");
    }

    [Fact]
    public async Task TPL11_FutureDate_400_AndReasonRules()
    {
        var d = await _rig.SetupAsync();
        var tomorrow = DateTime.Today.AddDays(2).ToString("yyyy-MM-dd");
        (await PeriodLockRig.ErrorAsync(await _rig.ThroughAsync(d, tomorrow), "through")).Should().Be("鎖定日不能晚於今天");
        await _rig.LockAsync(d, "2020-10-31");
        (await PeriodLockRig.ErrorAsync(await _rig.ThroughAsync(d, null), "reason")).Should().Be("解鎖要填寫原因");
        var stale = await Admin.PutAsJsonAsync($"{Base}/period-locks/{d.Code}/through", new { through = "2020-09-30", reason = "x", rowVersion = "old" });
        (await PeriodLockRig.ConflictMessageAsync(stale)).Should().Contain("已被其他人變更");
    }

    private async Task<long> GroupWithAsync(string name, string user)
    {
        var res = await Admin.PostAsJsonAsync($"{Base}/admin/groups", new { name = $"{name}-{Guid.NewGuid():N}"[..20], locale = "zh-TW" });
        res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
        var id = (await JsonOf(res)).GetProperty("id").GetInt64();
        (await Admin.PutAsJsonAsync($"{Base}/admin/groups/{id}/members", new { userIds = new[] { user } })).EnsureSuccessStatusCode();
        return id;
    }

    [Fact]
    public async Task TPL12_Permissions()
    {
        var lockGroup = await GroupWithAsync("鎖定", "planner01");
        var unlockGroup = await GroupWithAsync("解鎖", "keeper01");
        var d = await _rig.SetupAsync([lockGroup], [unlockGroup], allowOpen: true);
        var a = app.AsUser("planner01");
        var b = app.AsUser("keeper01");
        var c = app.AsUser("floor01");

        (await _rig.ThroughAsync(d, "2020-10-31", client: c)).StatusCode.Should().Be(HttpStatusCode.NotFound, "沒有任何授權不透露存在");
        (await _rig.ThroughAsync(d, "2020-10-31", client: a)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await _rig.ThroughAsync(d, "2020-09-30", "原因", client: a)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await _rig.ThroughAsync(d, "2020-09-30", client: b)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await _rig.ThroughAsync(d, "2020-09-30", "補登", client: b)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await _rig.GroupAsync(d, a)).GetProperty("canUnlock").GetBoolean().Should().BeFalse();

        (await Admin.PutAsJsonAsync($"{Base}/system/policies/periodLock.adminOverride", new { value = false })).EnsureSuccessStatusCode();
        try
        {
            (await _rig.ThroughAsync(d, "2020-10-31")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        }
        finally
        {
            (await Admin.PutAsJsonAsync($"{Base}/system/policies/periodLock.adminOverride", new { value = true })).EnsureSuccessStatusCode();
        }

        (await Admin.DeleteAsync($"{Base}/admin/groups/{lockGroup}")).EnsureSuccessStatusCode();
        (await _rig.ThroughAsync(d, "2020-10-31", client: a)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        Query(db => db.Set<PeriodLockGrant>().Count(g => g.UserGroupId == lockGroup)).Should().Be(0);
    }

    /// <summary>
    /// 審查必修 1：鎖前檢查的筆數只透露呼叫者看得到的。擋不擋仍以全部記錄判斷；資料範圍受限時只數範圍內的，
    /// 沒有讀取權或依據欄位隱藏時不回筆數，409 訊息也改用不含數字的。
    /// </summary>
    [Fact]
    public async Task TPL11_Preview_CountsOnlyWhatCallerCanRead()
    {
        var lockGroup = await GroupWithAsync("鎖定", "planner01");
        var d = await _rig.SetupAsync([lockGroup]);
        var planner = app.AsUser("planner01");
        (await PeriodLockRig.CreateAsAsync(planner, d, "2020-11-03")).StatusCode.Should().Be(HttpStatusCode.Created);
        await _rig.DocAsync(d, "2020-11-05");
        await _rig.DocAsync(d, "2020-11-06", d.Posted);
        var url = $"{Base}/period-locks/{d.Code}/preview?through=2020-11-30";

        var full = await GetOkAsync(app, Admin, url);
        full.GetProperty("openTotal").GetInt32().Should().Be(2);
        full.GetProperty("members")[0].GetProperty("records").GetInt32().Should().Be(3);
        full.GetProperty("members")[0].GetProperty("scoped").GetBoolean().Should().BeFalse();

        var moduleId = Query(db => db.Set<Module>().Single(m => m.Key == d.Key).Id);
        var groups = Query(db => db.Set<PermissionGroup>().Where(g => g.Key != "mis").Select(g => g.Id).ToList());

        // 資料範圍只看自己的：筆數只數自己那筆，總數不給，仍擋下
        Query(db => { foreach (var g in groups) db.Set<ModuleDataScope>().Add(new ModuleDataScope { ModuleId = moduleId, GroupId = g, Scope = DataScope.Own }); return db.SaveForTests(); });
        var scoped = await GetOkAsync(app, planner, url);
        var row = scoped.GetProperty("members")[0];
        row.GetProperty("records").GetInt32().Should().Be(1);
        row.GetProperty("open").GetInt32().Should().Be(1);
        row.GetProperty("scoped").GetBoolean().Should().BeTrue();
        Absent(scoped, "openTotal").Should().BeTrue();
        scoped.GetProperty("blocked").GetBoolean().Should().BeTrue();
        var message = await PeriodLockRig.ConflictMessageAsync(await _rig.ThroughAsync(d, "2020-11-30", client: planner));
        message.Should().Contain("這段期間還有未完成的記錄").And.NotContainAny("1", "2", "3");
        Query(db => { db.Set<ModuleDataScope>().RemoveRange(db.Set<ModuleDataScope>().Where(s => s.ModuleId == moduleId)); return db.SaveForTests(); });

        // 依據欄位隱藏：不回筆數，只回有記錄、有未完成
        Query(db => { foreach (var g in groups) db.Set<FieldPermission>().Add(new FieldPermission { GroupId = g, FieldId = d.DateId, Access = FieldAccess.Hidden }); return db.SaveForTests(); });
        await AssertUncountedAsync(await GetOkAsync(app, planner, url));
        Query(db => { db.Set<FieldPermission>().RemoveRange(db.Set<FieldPermission>().Where(f => f.FieldId == d.DateId)); return db.SaveForTests(); });

        // 沒有讀取權：同樣不回筆數，仍擋下
        var program = Query(db => db.Set<Module>().Single(m => m.Id == moduleId).ProgramCode);
        Query(db => { db.Set<GroupProgramPrivilege>().RemoveRange(db.Set<GroupProgramPrivilege>().Where(p => p.ProgramCode == program)); return db.SaveForTests(); });
        await AssertUncountedAsync(await GetOkAsync(app, planner, url));
        (await PeriodLockRig.ConflictMessageAsync(await _rig.ThroughAsync(d, "2020-11-30", client: planner))).Should().NotContainAny("1", "2", "3");
    }

    /// <summary>
    /// 複審必修 1：未完成筆數不經隱藏的狀態欄位或看不到的簽核外洩。範圍外記錄的進行中簽核不算進呼叫者的未完成數；
    /// 狀態欄位對他隱藏時只回筆數與有沒有未完成，不回未完成數、總數，409 用不含數字的訊息；擋不擋仍以全部記錄判斷。
    /// </summary>
    [Fact]
    public async Task TPL11_Preview_OpenHiddenWithStatusFieldOrInvisibleApproval()
    {
        var lockGroup = await GroupWithAsync("鎖定", "planner01");
        var d = await _rig.SetupAsync([lockGroup]);
        var planner = app.AsUser("planner01");
        (await PeriodLockRig.CreateAsAsync(planner, d, "2020-11-03")).StatusCode.Should().Be(HttpStatusCode.Created);
        var approving = await _rig.DocAsync(d, "2020-11-06", d.Posted);
        var moduleId = Query(db => db.Set<Module>().Single(m => m.Key == d.Key).Id);
        // 管理員那筆已過帳、但有進行中簽核：算未完成
        Query(db =>
        {
            db.Set<ApprovalInstance>().Add(new ApprovalInstance
            {
                RecordId = approving, ModuleId = moduleId, FromOptionId = d.Draft, ToOptionId = d.Posted, InitiatorUserId = "admin",
                SubmittedTime = DateTime.Now, RowVersion = Guid.NewGuid().ToString("N"), OperationId = Guid.NewGuid().ToString("N"),
            });
            return db.SaveForTests();
        });
        var url = $"{Base}/period-locks/{d.Code}/preview?through=2020-11-30";
        (await GetOkAsync(app, Admin, url)).GetProperty("openTotal").GetInt32().Should().Be(2);

        // 簽核看不到（記錄在資料範圍外）：未完成只數自己那筆，仍擋下
        var groups = Query(db => db.Set<PermissionGroup>().Where(g => g.Key != "mis").Select(g => g.Id).ToList());
        Query(db => { foreach (var g in groups) db.Set<ModuleDataScope>().Add(new ModuleDataScope { ModuleId = moduleId, GroupId = g, Scope = DataScope.Own }); return db.SaveForTests(); });
        var scoped = await GetOkAsync(app, planner, url);
        scoped.GetProperty("members")[0].GetProperty("open").GetInt32().Should().Be(1);
        Absent(scoped, "openTotal").Should().BeTrue();
        scoped.GetProperty("blocked").GetBoolean().Should().BeTrue();
        Query(db => { db.Set<ModuleDataScope>().RemoveRange(db.Set<ModuleDataScope>().Where(s => s.ModuleId == moduleId)); return db.SaveForTests(); });
        (await GetOkAsync(app, planner, url)).GetProperty("openTotal").GetInt32().Should().Be(2, "有讀取權、範圍不限時簽核看得到，總數照給");

        // 狀態欄位隱藏：筆數照給，未完成數與總數不給，仍擋下
        var statusId = Query(db => db.Set<Field>().Single(f => f.Key == d.Status).Id);
        Query(db => { foreach (var g in groups) db.Set<FieldPermission>().Add(new FieldPermission { GroupId = g, FieldId = statusId, Access = FieldAccess.Hidden }); return db.SaveForTests(); });
        var hidden = await GetOkAsync(app, planner, url);
        var row = hidden.GetProperty("members")[0];
        row.GetProperty("records").GetInt32().Should().Be(2);
        Absent(row, "open").Should().BeTrue();
        row.GetProperty("hasOpen").GetBoolean().Should().BeTrue();
        Absent(hidden, "openTotal").Should().BeTrue();
        hidden.GetProperty("hasOpen").GetBoolean().Should().BeTrue();
        hidden.GetProperty("blocked").GetBoolean().Should().BeTrue();
        (await PeriodLockRig.ConflictMessageAsync(await _rig.ThroughAsync(d, "2020-11-30", client: planner)))
            .Should().Contain("這段期間還有未完成的記錄").And.NotContainAny("1", "2", "3");
    }

    /// <summary>API 不寫出 null 屬性：沒有這個屬性或值是 null 都算沒給。</summary>
    private static bool Absent(JsonElement e, string name) => !e.TryGetProperty(name, out var v) || v.ValueKind == JsonValueKind.Null;

    private static Task AssertUncountedAsync(JsonElement preview)
    {
        var row = preview.GetProperty("members")[0];
        Absent(row, "records").Should().BeTrue();
        Absent(row, "open").Should().BeTrue();
        row.GetProperty("hasRecords").GetBoolean().Should().BeTrue();
        row.GetProperty("hasOpen").GetBoolean().Should().BeTrue();
        Absent(preview, "openTotal").Should().BeTrue();
        preview.GetProperty("hasOpen").GetBoolean().Should().BeTrue();
        preview.GetProperty("blocked").GetBoolean().Should().BeTrue();
        return Task.CompletedTask;
    }

    [Fact]
    public async Task TPL13_HistoryAndAudit()
    {
        var d = await _rig.SetupAsync(allowOpen: true);
        await _rig.LockAsync(d, "2020-10-31");
        await _rig.UnlockAsync(d, "2020-09-30");
        var history = await GetOkAsync(app, Admin, $"{Base}/period-locks/{d.Code}/history");
        history.GetProperty("items").EnumerateArray().Select(h => h.GetProperty("action").GetString())
            .Should().Equal("unlock", "lock", "define");
        history.GetProperty("items")[0].GetProperty("reason").GetString().Should().Be("測試解鎖");
        var audit = Query(db => db.Set<AuditLogEntry>().AsNoTracking().Where(e => e.TargetId == d.Code).Select(e => e.Action).ToList());
        audit.Should().Contain(["periodLock.create", "periodLock.lock", "periodLock.unlock"]);
        (await Admin.DeleteAsync($"{Base}/period-locks/{d.Code}/history")).StatusCode.Should().NotBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task TPL15_FormulaRecalc_KeepsLockedValue()
    {
        var d = await _rig.SetupAsync(allowOpen: true);
        var x = await AddField(Admin, d.Key, "decimal", new { scale = 0 });
        var f = await AddField(Admin, d.Key, "formula", new { formula = $"{{{x.Id}}}*2", resultType = "number", scale = 0 });
        var locked = await _rig.DocAsync(d, "2020-10-15");
        var open = await _rig.DocAsync(d, "2020-11-03");
        foreach (var id in new[] { locked, open }) (await _rig.SetAsync(id, new() { [x.Key] = 5 })).StatusCode.Should().Be(HttpStatusCode.OK);
        await _rig.LockAsync(d, "2020-10-31");

        var schema = await JsonOf(await Admin.GetAsync($"{Base}/modules/{d.Key}"));
        var field = schema.GetProperty("blocks").EnumerateArray().SelectMany(b => b.GetProperty("fields").EnumerateArray()).Single(z => z.GetProperty("id").GetInt64() == f.Id);
        var res = await Admin.PutAsJsonAsync($"{Base}/fields/{f.Id}", new
        {
            blockId = f.BlockId, type = "formula", label = new Dictionary<string, string> { ["zh-TW"] = "欄位" },
            config = new { formula = $"{{{x.Id}}}*3", resultType = "number", scale = 0 }, rowVersion = field.TryGetProperty("rowVersion", out var rv) ? rv.GetString() : null,
        });
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        (await JsonOf(res)).GetProperty("preservedRecordCount").GetInt32().Should().BeGreaterThanOrEqualTo(1);
        (await _rig.GetAsync(locked)).GetProperty("values").GetProperty(f.Key).GetDecimal().Should().Be(10);
        (await _rig.GetAsync(open)).GetProperty("values").GetProperty(f.Key).GetDecimal().Should().Be(15);
    }

    [Fact]
    public async Task TPL16_DateFieldGuards()
    {
        var d = await _rig.SetupAsync();
        var status = await Admin.PutAsJsonAsync($"{Base}/fields/{d.DateId}/status", new { status = "inactive" });
        (await status.Content.ReadAsStringAsync()).Should().Contain("測試月結");
        status.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        // 刪除要先停用（既有規則 409），停用已被擋，所以依據欄位刪不掉；刪除的守衛是第二道
        (await Admin.DeleteAsync($"{Base}/fields/{d.DateId}?purged=0")).StatusCode.Should().Be(HttpStatusCode.Conflict);

        var retype = await Admin.PutAsJsonAsync($"{Base}/fields/{d.DateId}", new
        {
            blockId = (await AddField(Admin, d.Key, "text")).BlockId, type = "datetime", label = new Dictionary<string, string> { ["zh-TW"] = "欄位" }, config = new { },
        });
        retype.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await retype.Content.ReadAsStringAsync()).Should().Contain("測試月結");

        var detail = await AddFieldResponse(d.Key, "reference", new { refTarget = new { kind = "module", key = d.Line }, relation = "detail" });
        detail.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        var group = await _rig.GroupAsync(d);
        var formula = await AddField(Admin, d.Key, "formula", new { formula = "1", resultType = "number" });
        var bad = await Admin.PutAsJsonAsync($"{Base}/period-locks/{d.Code}", new
        {
            name = new Dictionary<string, string> { ["zh-TW"] = "測試月結" },
            members = new object[] { new { module = d.Key, dateField = formula.Key, openStates = Array.Empty<long>() }, new { module = d.Line, dateField = d.Date, openStates = Array.Empty<long>() } },
            lockGroups = Array.Empty<long>(), unlockGroups = Array.Empty<long>(), allowOpenRecords = false, rowVersion = group.GetProperty("rowVersion").GetString(),
        });
        var body = await bad.Content.ReadAsStringAsync();
        bad.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
        body.Should().Contain("members[0].dateField").And.Contain("members[1].module");
    }

    private async Task<HttpResponseMessage> AddFieldResponse(string module, string type, object config)
    {
        var schema = await JsonOf(await Admin.GetAsync($"{Base}/modules/{module}"));
        return await Admin.PostAsJsonAsync($"{Base}/modules/{module}/fields", new
        {
            blockId = schema.GetProperty("blocks")[0].GetProperty("id").GetInt64(), type,
            label = new Dictionary<string, string> { ["zh-TW"] = "欄位" }, config,
        });
    }

    [Fact]
    public async Task TPL18_EmptySystemSelfBuilt_AndReadResponses()
    {
        var d = await _rig.SetupAsync(allowOpen: true);
        var locked = await _rig.DocAsync(d, "2020-10-15", null, 1);
        await _rig.LockAsync(d, "2020-10-31");

        var schema = await GetOkAsync(app, Admin, $"{Base}/modules/{d.Key}/schema");
        var hint = schema.GetProperty("periodLocks")[0];
        hint.GetProperty("dateField").GetString().Should().Be(d.Date);
        hint.GetProperty("lockedThrough").GetString().Should().Be("2020-10-31");
        var record = await _rig.GetAsync(locked);
        record.GetProperty("periodLock").GetProperty("code").GetString().Should().Be(d.Code);
        (await PeriodLockRig.ErrorAsync(await _rig.CreateAsync(d, "2020-10-01"), d.Date)).Should().NotBeEmpty();
    }

    [Fact]
    public async Task Definition_CodeAndAdminOnly()
    {
        var d = await _rig.SetupAsync();
        var dup = await Admin.PostAsJsonAsync($"{Base}/period-locks", new
        {
            code = d.Code, name = new Dictionary<string, string> { ["zh-TW"] = "重複" }, members = Array.Empty<object>(),
            lockGroups = Array.Empty<long>(), unlockGroups = Array.Empty<long>(), allowOpenRecords = false,
        });
        (await PeriodLockRig.ErrorAsync(dup, "code")).Should().Be("代號已存在");
        var bad = await Admin.PostAsJsonAsync($"{Base}/period-locks", new
        {
            code = "9x", name = new Dictionary<string, string> { ["zh-TW"] = "壞" }, members = Array.Empty<object>(),
            lockGroups = Array.Empty<long>(), unlockGroups = Array.Empty<long>(), allowOpenRecords = false,
        });
        (await bad.Content.ReadAsStringAsync()).Should().Contain("代號格式錯誤");
        var asUser = await app.AsUser("sales01").DeleteAsync($"{Base}/period-locks/{d.Code}");
        asUser.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await Admin.DeleteAsync($"{Base}/period-locks/{d.Code}")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await Admin.GetAsync($"{Base}/period-locks/{d.Code}/history")).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }
}

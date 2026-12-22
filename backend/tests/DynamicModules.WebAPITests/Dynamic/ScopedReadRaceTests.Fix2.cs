using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using DynamicModules.Domain.Authorization;
using DynamicModules.Domain.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Domain.ValueObjects;
using DynamicModules.TestSupport;
using DynamicModules.WebAPITests.Dynamic.PeriodLocks;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using Module = DynamicModules.Domain.Entities.Dynamic.Module;
using Record = DynamicModules.Domain.Entities.Dynamic.Record;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// #539 修正第二輪：明細經上層判斷（不靠建立者捷徑）、組好回應之後再確認、報表經明細追溯、期間鎖定的進行中簽核。
/// </summary>
public partial class ScopedReadRaceTests
{
    /// <summary>直接把參照（含明細欄位）的值與索引鍵改成 <paramref name="target"/>；null 是拿掉參照（模擬明細缺上層參照）。</summary>
    private void SetRef(long id, string fieldKey, long? target) => Db(db =>
    {
        var fieldId = IdOf(fieldKey);
        var row = db.Set<Record>().Single(r => r.Id == id);
        var node = JsonNode.Parse(row.ValuesJson)!.AsObject();
        if (target is { } t) node[fieldKey] = t; else node.Remove(fieldKey);
        row.ValuesJson = node.ToJsonString();
        db.Set<RecordIndex>().Where(i => i.RecordId == id && i.FieldId == fieldId).ExecuteDelete();
        if (target is { } k) db.Set<RecordIndex>().Add(new RecordIndex { RecordId = id, FieldId = fieldId, Seq = 0, RefKey = k.ToString() });
    });

    private void SetOwner(long id, string owner) => Db(db => db.Set<Record>().Where(r => r.Id == id).ExecuteUpdate(u => u.SetProperty(r => r.OwnerUserId, owner)));

    private void SoftDelete(long id) => Db(db => db.Set<Record>().Where(r => r.Id == id).ExecuteUpdate(u => u.SetProperty(r => r.DeleteFlag, true)));

    // ---- 必修 3：明細經上層判斷，不靠建立者捷徑 ----

    /// <summary>
    /// 只改了表頭主體、明細建立者沒有跟著改（存量資料或並行變動）：明細的可見性照表頭判斷。表頭是業務的、明細列的建立者是管理員，
    /// 業務讀自己的單要看得到這一列（建立者捷徑只比對明細列自己的建立者，會錯擋）。
    /// </summary>
    [Fact]
    public async Task Record_details_follow_the_header_even_when_line_owner_differs()
    {
        var (_, line, _, id, lineId) = await SalesDocWithLineAsync();
        SetOwner(lineId, "admin");
        var body = await Body(await _sales.GetAsync($"{Base}/records/{id}"), HttpStatusCode.OK);
        JsonDocument.Parse(body).RootElement.GetProperty("details").GetProperty(line).EnumerateArray().Select(r => r.GetProperty("id").GetInt64())
            .Should().Equal([lineId], "明細跟著表頭的範圍");
    }

    /// <summary>
    /// 欄位主體（FieldIn）的範圍：表頭的負責人是業務；讀到表頭之後另一筆交易把負責人改成別人、改明細。表頭已移出範圍，
    /// 明細少了一段，整份當讀不到（404，主控裁決），不回成功但內容不完整的單據。
    /// </summary>
    [Fact]
    public async Task Record_moved_out_by_field_subject_while_reading_is_not_found()
    {
        await OpenAsync();
        var head = await CreateModule(_admin);
        var line = await CreateModule(_admin);
        var subject = await AddField(_admin, head, "user");
        await AddField(_admin, line, "reference", new { refTarget = new { kind = "module", key = head }, relation = "detail" });
        foreach (var m in new[] { head, line }) await Activate(_admin, m);
        (await _admin.PutAsJsonAsync($"{Base}/modules/{head}/subject", new { personFieldId = subject.Id, departmentFieldId = (long?)null }))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        await GrantAsync(head, "own");
        _app.GrantBusinessGroups(line);
        var (headTitle, lineTitle) = (await TitleKey(_admin, head), await TitleKey(_admin, line));
        var created = JsonDocument.Parse(await Body(await _admin.PostAsJsonAsync($"{Base}/modules/{head}/records", new
        {
            values = new Dictionary<string, object> { [headTitle] = "單據", [subject.Key!] = Sales },
            details = new Dictionary<string, object[]> { [line] = [new { values = new Dictionary<string, object> { [lineTitle] = "公開明細" } }] }
        }), HttpStatusCode.Created)).RootElement;
        var id = created.GetProperty("id").GetInt64();
        var lineId = created.GetProperty("details").GetProperty(line)[0].GetProperty("id").GetInt64();

        _app.HookMethods = [nameof(IRecordRepository.ListInScopeAsync)];
        _app.AfterScopeCheck = (id, () =>
        {
            Change(id, "admin", new() { [subject.Key!] = "admin" });
            Db(db => db.Set<RecordIndex>().Where(i => i.RecordId == id && i.FieldId == subject.Id).ExecuteUpdate(u => u.SetProperty(i => i.RefKey, "admin")));
            Change(lineId, "admin", new() { [lineTitle] = "機密明細" }, "機密明細");
        });
        var res = await _sales.GetAsync($"{Base}/records/{id}");
        var body = await res.Content.ReadAsStringAsync();
        _app.AfterScopeCheck.Should().BeNull("掛鉤要在讀表頭時觸發");
        body.Should().NotContain("機密明細");
        res.StatusCode.Should().Be(HttpStatusCode.NotFound, "讀明細時表頭已移出範圍：" + body);
    }

    /// <summary>試跑的來源是明細時，三種上層不成立的列都不能進入分組與 {f:}：表頭已刪除、明細缺上層參照、只改了表頭主體。</summary>
    [Theory]
    [InlineData("headerDeleted")]
    [InlineData("missingLink")]
    [InlineData("headerOwnerOnly")]
    public async Task Check_scan_detail_rows_need_a_live_readable_header(string broken)
    {
        await OpenAsync();
        var head = await CreateModule(_admin);
        var line = await CreateModule(_admin);
        var link = await AddField(_admin, line, "reference", new { refTarget = new { kind = "module", key = head }, relation = "detail" });
        var item = await AddField(_admin, line, "text");
        var qty = await AddField(_admin, line, "decimal");
        var note = await AddField(_admin, line, "text");
        foreach (var m in new[] { head, line }) await Activate(_admin, m);
        var (headTitle, lineTitle) = (await TitleKey(_admin, head), await TitleKey(_admin, line));
        var created = JsonDocument.Parse(await Body(await _admin.PostAsJsonAsync($"{Base}/modules/{head}/records", new
        {
            values = new Dictionary<string, object> { [headTitle] = "單據" },
            details = new Dictionary<string, object[]>
            {
                [line] = [new { values = new Dictionary<string, object> { [lineTitle] = "L", [item.Key!] = "A", [qty.Key!] = -2, [note.Key!] = "孤兒備註" } }]
            }
        }), HttpStatusCode.Created)).RootElement;
        var id = created.GetProperty("id").GetInt64();
        var lineId = created.GetProperty("details").GetProperty(line)[0].GetProperty("id").GetInt64();
        var key = "scr2-" + Guid.NewGuid().ToString("N")[..8];
        (await _admin.PostAsJsonAsync($"{Base}/checks", new
        {
            key, name = Zh(key), moduleKey = line, active = true,
            definition = new
            {
                groupBy = new[] { item.Id }, function = "sum", fieldId = qty.Id,
                assert = new { op = "gte", limit = new { @const = 0 } }, message = Zh($"{{f:{note.Id}}} 不足")
            }
        })).StatusCode.Should().Be(HttpStatusCode.Created);
        var user = "scan" + Guid.NewGuid().ToString("N")[..8];
        Db(db =>
        {
            var group = new PermissionGroup { Key = PermissionGroup.GeneratedKeyPrefix + user[4..], NameI18n = new() };
            db.Set<PermissionGroup>().Add(group);
            db.Set<AppUser>().Add(new AppUser { UserId = user, DisplayName = "試跑設計者" });
            db.SaveForTests();
            var headModule = db.Set<Module>().Single(x => x.Key == head);
            db.Set<UserGroupMapping>().Add(new UserGroupMapping { GroupId = group.Id, UserId = user });
            db.Set<GroupProgramPrivilege>().Add(new GroupProgramPrivilege { GroupId = group.Id, ProgramCode = SystemProgramCodes.Designer, CanRead = true });
            db.Set<GroupProgramPrivilege>().Add(new GroupProgramPrivilege { GroupId = group.Id, ProgramCode = headModule.ProgramCode, CanRead = true });
            db.Set<ModuleDataScope>().Add(new ModuleDataScope { ModuleId = headModule.Id, GroupId = group.Id, Scope = DataScope.Own });
        });
        // 明細列是試跑者的；表頭依情境：已刪除、明細沒有指回它、或是別人的
        SetOwner(lineId, user);
        SetOwner(id, broken == "headerOwnerOnly" ? "admin" : user);
        if (broken == "headerDeleted") SoftDelete(id);
        if (broken == "missingLink") SetRef(lineId, link.Key!, null);

        var body = await Body(await _app.AsUser(user).PostAsync($"{Base}/checks/{key}/scan", null), HttpStatusCode.OK);
        body.Should().NotContain("孤兒備註", $"上層不成立（{broken}）的明細列不能揭露");
    }

    // ---- 必修 5：臨時讀取權在完整讀取之後再確認 ----

    /// <summary>需簽核的單據（業務是簽核人、沒有一般讀取權）與它的一列明細；回傳表頭、明細模組與鍵。</summary>
    private async Task<(string Head, string Line, string LineTitle, long Id, long LineId)> GrantedDocWithLineAsync(bool print = false)
    {
        await OpenAsync();
        var head = await CreateModule(_admin);
        var line = await CreateModule(_admin);
        var status = await AddField(_admin, head, "enum");
        await AddField(_admin, line, "reference", new { refTarget = new { kind = "module", key = head }, relation = "detail" });
        foreach (var m in new[] { head, line }) await Activate(_admin, m);
        await GrantAsync(head, "all", printExport: print);
        _app.GrantBusinessGroups(line);
        var (_, _, posted, _) = await ApprovalWorkflowAsync(head, status.Id, status.Key!);
        var (headTitle, lineTitle) = (await TitleKey(_admin, head), await TitleKey(_admin, line));
        if (print)
            (await _admin.PostAsJsonAsync($"{Base}/modules/{head}/print-templates", new
            {
                key = "grant-lines", name = Zh("簽核明細"), body = $"<p>{{{{#each {line}}}}}<span>{{{{{lineTitle}}}}}</span>{{{{/each}}}}</p>", active = true
            })).EnsureSuccessStatusCode();
        var created = JsonDocument.Parse(await Body(await _admin.PostAsJsonAsync($"{Base}/modules/{head}/records", new
        {
            values = new Dictionary<string, object> { [headTitle] = "簽核單" },
            details = new Dictionary<string, object[]> { [line] = [new { values = new Dictionary<string, object> { [lineTitle] = "簽核中明細" } }] }
        }), HttpStatusCode.Created)).RootElement;
        var id = created.GetProperty("id").GetInt64();
        (await _admin.PostAsJsonAsync($"{Base}/records/{id}/approval/submit",
            new { to = posted, recordRowVersion = created.GetProperty("rowVersion").GetString() })).StatusCode.Should().Be(HttpStatusCode.Created);
        // 業務只剩臨時讀取權（簽核人）；列印時保留列印權限以外的一般讀取都拿掉
        Db(db =>
        {
            var code = db.Set<Module>().Single(x => x.Key == head).ProgramCode;
            db.Set<GroupProgramPrivilege>().RemoveRange(db.Set<GroupProgramPrivilege>().Where(g => g.ProgramCode == code));
        });
        return (head, line, lineTitle, id, created.GetProperty("details").GetProperty(line)[0].GetProperty("id").GetInt64());
    }

    /// <summary>授權與版本確認之後，簽核被撤回（業務不再是可動作者）、明細被改。</summary>
    private void WithdrawAfterGrant(long id, long lineId, string lineTitle)
    {
        _app.HookMethods = [nameof(IRecordRepository.ListInScopeAsync)];
        _app.AfterScopeCheck = (id, () =>
        {
            Db(db => db.Set<ApprovalTask>().Where(t => t.RecordId == id && t.Status == ApprovalTaskStatus.Open)
                .ExecuteUpdate(u => u.SetProperty(t => t.Status, ApprovalTaskStatus.Closed)));
            Change(lineId, "admin", new() { [lineTitle] = "撤回後明細" }, "撤回後明細");
        });
    }

    [Fact]
    public async Task Approval_grant_withdrawn_while_reading_details_is_not_found()
    {
        var (_, _, lineTitle, id, lineId) = await GrantedDocWithLineAsync();
        (await Body(await _sales.GetAsync($"{Base}/records/{id}"), HttpStatusCode.OK)).Should().Contain("簽核中明細", "對照：授權成立時讀得到");

        WithdrawAfterGrant(id, lineId, lineTitle);
        var res = await _sales.GetAsync($"{Base}/records/{id}");
        var body = await res.Content.ReadAsStringAsync();
        _app.AfterScopeCheck.Should().BeNull("掛鉤要在確認版本時觸發");
        body.Should().NotContain("撤回後明細");
        res.StatusCode.Should().Be(HttpStatusCode.NotFound, "撤回之後臨時讀取權不成立：" + body);
    }

    [Fact]
    public async Task Approval_grant_withdrawn_while_printing_loops_is_not_found()
    {
        var (_, _, lineTitle, id, lineId) = await GrantedDocWithLineAsync(print: true);
        (await Body(await _sales.GetAsync($"{Base}/records/{id}/print/grant-lines"), HttpStatusCode.OK)).Should().Contain("簽核中明細");

        WithdrawAfterGrant(id, lineId, lineTitle);
        var res = await _sales.GetAsync($"{Base}/records/{id}/print/grant-lines");
        var body = await res.Content.ReadAsStringAsync();
        _app.AfterScopeCheck.Should().BeNull("掛鉤要在確認版本時觸發");
        body.Should().NotContain("撤回後明細");
        res.StatusCode.Should().Be(HttpStatusCode.NotFound, body);
    }

    // ---- 必修 1：報表經明細追溯帶出明細欄位 ----

    /// <summary>
    /// 報表主模組（業務可讀）有一個明細追溯參照指向另一張單的明細列，報表帶出那一列的單價。依情境破壞表頭的授權或存在：
    /// 表頭沒有讀取權、表頭在範圍外（只有明細建立者是業務）、單價欄位對業務隱藏、表頭已刪除、明細列已刪除——都不能帶出單價。
    /// </summary>
    [Theory]
    [InlineData("headerNoRead")]
    [InlineData("headerOutOfScope")]
    [InlineData("lineFieldHidden")]
    [InlineData("headerDeleted")]
    [InlineData("lineDeleted")]
    public async Task Report_via_line_trace_is_authorized_by_the_source_header(string broken)
    {
        await OpenAsync();
        var head = await CreateModule(_admin);
        var line = await CreateModule(_admin);
        var main = await CreateModule(_admin);
        await AddField(_admin, line, "reference", new { refTarget = new { kind = "module", key = head }, relation = "detail" });
        var price = await AddField(_admin, line, "decimal");
        var src = await AddField(_admin, main, "reference", new { refTarget = new { kind = "module", key = head } });
        foreach (var m in new[] { head, line, main }) await Activate(_admin, m);
        await GrantAsync(head, "all");
        await GrantAsync(main, "all");
        _app.GrantBusinessGroups(line);
        // 參照改成明細追溯（設計器不能建，同 ConversionQuantityRig）
        Db(db =>
        {
            var field = db.Set<Field>().Single(f => f.Id == src.Id);
            field.Config = field.Config with { RefTarget = new ReferenceTarget(ReferenceTarget.ModuleKind, line), Relation = ReferenceRelation.LineTrace };
        });
        var (headTitle, lineTitle, mainTitle) = (await TitleKey(_admin, head), await TitleKey(_admin, line), await TitleKey(_admin, main));
        var created = JsonDocument.Parse(await Body(await _admin.PostAsJsonAsync($"{Base}/modules/{head}/records", new
        {
            values = new Dictionary<string, object> { [headTitle] = "來源單" },
            details = new Dictionary<string, object[]> { [line] = [new { values = new Dictionary<string, object> { [lineTitle] = "L", [price.Key!] = 98765 } }] }
        }), HttpStatusCode.Created)).RootElement;
        var headId = created.GetProperty("id").GetInt64();
        var lineId = created.GetProperty("details").GetProperty(line)[0].GetProperty("id").GetInt64();
        var row = await CreateAsync(_sales, main, new() { [mainTitle] = "R-1" });
        SetRef(row, src.Key!, lineId);
        var definition = new Dictionary<string, object?>
        {
            ["version"] = 1, ["mainModuleKey"] = main, ["child"] = null,
            ["columns"] = new object[]
            {
                new { source = "main", fieldId = IdOf(mainTitle), viaFieldId = (long?)null },
                new { source = "main", fieldId = price.Id, viaFieldId = (long?)src.Id }
            },
            ["groups"] = Array.Empty<object>(), ["measures"] = Array.Empty<object>(), ["filters"] = Array.Empty<object>(),
            ["primaryDateField"] = null, ["dateRange"] = null, ["sort"] = Array.Empty<object>(), ["viz"] = "table",
        };
        var report = JsonDocument.Parse(await Body(await _sales.PostAsJsonAsync($"{Base}/reports", new { name = "經明細追溯", definition }),
            HttpStatusCode.Created)).RootElement.GetProperty("id").GetInt64();
        (await Body(await _sales.PostAsJsonAsync($"{Base}/reports/{report}/run", new { range = (object?)null }), HttpStatusCode.OK))
            .Should().Contain("98765", "對照：表頭可讀時帶得出來");

        switch (broken)
        {
            case "headerNoRead":
                Db(db =>
                {
                    var code = db.Set<Module>().Single(x => x.Key == head).ProgramCode;
                    db.Set<GroupProgramPrivilege>().RemoveRange(db.Set<GroupProgramPrivilege>().Where(g => g.ProgramCode == code));
                });
                break;
            case "headerOutOfScope":
                await GrantAsync(head, "own");
                SetOwner(lineId, Sales);   // 只有明細建立者是業務，表頭仍是管理員的
                break;
            case "lineFieldHidden":
                Db(db =>
                {
                    var sales = db.Set<PermissionGroup>().Single(g => g.Key == "sales").Id;
                    db.Set<FieldPermission>().Add(new FieldPermission { GroupId = sales, FieldId = price.Id, Access = FieldAccess.Hidden });
                });
                break;
            case "headerDeleted":
                SoftDelete(headId);
                break;
            case "lineDeleted":
                SoftDelete(lineId);
                break;
        }
        var res = await _sales.PostAsJsonAsync($"{Base}/reports/{report}/run", new { range = (object?)null });
        var body = await res.Content.ReadAsStringAsync();
        body.Should().NotContain("98765", $"表頭授權或存在不成立（{broken}）");
        if (broken is "headerDeleted" or "lineDeleted")
            body.Should().Contain("（已刪除）", "列或它的表頭已刪除是 missing");
    }

    // ---- 必修 4：期間鎖定預覽的進行中簽核 ----

    /// <summary>
    /// 單據是管理員的、已過帳、日期在期間內、有進行中的簽核（計畫員範圍外）。全量讀取之後簽核完成或撤回，同時改成計畫員的；
    /// 公開的未完成筆數要和日期、範圍取自同一次查詢，不能用全量讀取前的進行中簽核清單多算一筆。
    /// </summary>
    [Theory]
    [InlineData(ApprovalInstanceStatus.Approved)]
    [InlineData(ApprovalInstanceStatus.Withdrawn)]
    public async Task Period_lock_preview_open_count_uses_the_same_read_for_pending_approvals(string ended)
    {
        var groupRes = await _admin.PostAsJsonAsync($"{Base}/admin/groups", new { name = $"鎖定-{Guid.NewGuid():N}"[..20], locale = "zh-TW" });
        var lockGroup = JsonDocument.Parse(await Body(groupRes, HttpStatusCode.Created)).RootElement.GetProperty("id").GetInt64();
        (await _admin.PutAsJsonAsync($"{Base}/admin/groups/{lockGroup}/members", new { userIds = new[] { "planner01" } })).EnsureSuccessStatusCode();
        var rig = new PeriodLockRig(_app);
        var d = await rig.SetupAsync([lockGroup]);
        var doc = await rig.DocAsync(d, "2020-11-05", d.Posted);
        Db(db =>
        {
            var module = db.Set<Module>().Single(x => x.Key == d.Key);
            foreach (var g in db.Set<PermissionGroup>().Where(g => g.Key != "mis").Select(g => g.Id).ToList())
                db.Set<ModuleDataScope>().Add(new ModuleDataScope { ModuleId = module.Id, GroupId = g, Scope = DataScope.Own });
            db.Set<ApprovalInstance>().Add(new ApprovalInstance
            {
                RecordId = doc, ModuleId = module.Id, FromOptionId = d.Posted, ToOptionId = d.Cancel, InitiatorUserId = "admin",
                Status = ApprovalInstanceStatus.Pending, TitleSnapshot = "D", SubmittedTime = new DateTime(2020, 11, 5, 9, 0, 0),
                RowVersion = Guid.NewGuid().ToString(), OperationId = Guid.NewGuid().ToString()
            });
        });

        _app.HookMethods = [nameof(IRecordRepository.ListLiveValuesAsync)];
        _app.AfterScopeCheck = (doc, () =>
        {
            Db(db => db.Set<ApprovalInstance>().Where(i => i.RecordId == doc).ExecuteUpdate(u => u.SetProperty(i => i.Status, ended)));
            Change(doc, "planner01", new());
        });
        var body = await Body(await _app.AsUser("planner01").GetAsync($"{Base}/period-locks/{d.Code}/preview?through=2020-11-30"), HttpStatusCode.OK);
        _app.AfterScopeCheck.Should().BeNull("掛鉤要在全量讀取時觸發");
        var row = JsonDocument.Parse(body).RootElement.GetProperty("members")[0];
        row.GetProperty("records").GetInt32().Should().Be(1, "帶範圍讀到這筆，日期在期間內");
        row.GetProperty("open").GetInt32().Should().Be(0, "同一次查詢讀到簽核已結束、狀態已過帳");
    }
}

using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using DynamicModules.Domain.Authorization;
using DynamicModules.Domain.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;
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
/// #539 修正第一輪：審查必修 1～9 的讀者路徑。做法同 <see cref="ScopedReadRaceTests"/>：在讀者路徑某一次查詢完成後，
/// 模擬另一筆交易改主體、改值（或改版本），讀者只能拿到帶範圍那次查詢（或授權成立時那個版本）的值。
/// </summary>
public partial class ScopedReadRaceTests
{
    private static Dictionary<string, string> Zh(string s) => new() { ["zh-TW"] = s };

    private static long IdOf(string key) => long.Parse(key[2..], System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>直接改版本（RowVersion）與標題、標題欄位值：模擬另一筆交易改了這筆（臨時讀取權的版本比對用）。</summary>
    private void Rewrite(long id, string titleKey, string title)
    {
        using var scope = _app.RequestServices is null ? _app.Services.CreateScope() : null;
        var db = (_app.RequestServices ?? scope!.ServiceProvider).GetRequiredService<DynamicDbContext>();
        var node = System.Text.Json.Nodes.JsonNode.Parse(db.Set<Record>().AsNoTracking().Where(x => x.Id == id).Select(x => x.ValuesJson).Single())!.AsObject();
        node[titleKey] = title;
        var json = node.ToJsonString();
        var version = Guid.NewGuid().ToString();
        db.Set<Record>().Where(x => x.Id == id).ExecuteUpdate(u => u
            .SetProperty(x => x.ValuesJson, json).SetProperty(x => x.Title, title).SetProperty(x => x.RowVersion, version));
    }

    // ---- 必修 1：送出前預覽 ----

    /// <summary>需簽核的狀態流程：草稿 →（需簽核）已過帳 → 已結案；簽核關卡由業務群組或簽。回傳狀態欄位鍵與三個選項。</summary>
    private async Task<(string Status, long Draft, long Posted, long Closed)> ApprovalWorkflowAsync(string module, long statusFieldId, string statusKey)
    {
        async Task<long> Option(string label) => (await JsonOf(await _admin.PostAsJsonAsync($"{Base}/fields/{statusFieldId}/options",
            new { label = Zh(label), color = (string?)null }))).GetProperty("id").GetInt64();
        long draft = await Option("草稿"), posted = await Option("已過帳"), closed = await Option("已結案");
        object Workflow(bool approval) => new
        {
            statusFieldId, initialOptionId = draft,
            states = new object[] { new { optionId = draft }, new { optionId = posted }, new { optionId = closed } },
            transitions = new object[]
            {
                approval
                    ? new { from = draft, to = posted, groupIds = Array.Empty<long>(), approval = (object?)new { required = true, noMatch = "block" } }
                    : new { from = draft, to = posted, groupIds = Array.Empty<long>(), approval = (object?)null },
                new { from = posted, to = closed, groupIds = Array.Empty<long>(), approval = (object?)null }
            }
        };
        (await _admin.PutAsJsonAsync($"{Base}/modules/{module}/workflow", Workflow(false))).EnsureSuccessStatusCode();
        var sales = DashboardTestKit.GroupId(_app, "sales");
        var flow = await _admin.PostAsJsonAsync($"{Base}/approval-flows?module={module}", new
        {
            key = "f-" + module, name = Zh("過帳簽核"), toOptionId = posted, priority = 1, active = true,
            definition = new
            {
                shape = "sequence", when = (object?)null,
                stages = new[] { new { code = "lead", name = Zh("主管"),
                    approvers = new { source = "group", groupIds = new[] { sales } }, mode = "any", editableFields = Array.Empty<long>(), dueHours = (int?)24, onEmpty = "fallback" } }
            }
        });
        flow.StatusCode.Should().Be(HttpStatusCode.Created, await flow.Content.ReadAsStringAsync());
        var wf = await _admin.PutAsJsonAsync($"{Base}/modules/{module}/workflow", Workflow(true));
        wf.StatusCode.Should().Be(HttpStatusCode.OK, await wf.Content.ReadAsStringAsync());
        return (statusKey, draft, posted, closed);
    }

    /// <summary>
    /// 必修 1：送出前預覽只用 Edit 範圍判斷那一次查詢讀到的值。單據是管理員的草稿（業務範圍外），第一次讀到它之後被改成業務的、
    /// 同時改成已結案；預覽不能照範圍外時的草稿判斷流程（已結案沒有到已過帳的轉移 → 400）。
    /// </summary>
    [Fact]
    public async Task Approval_preview_uses_the_state_read_with_the_edit_scope_check()
    {
        (long Id, string Key, long BlockId) status = default;
        var (module, title) = await OwnModuleAsync(fields: async m => status = await AddField(_admin, m, "enum"));
        var (statusKey, _, posted, closed) = await ApprovalWorkflowAsync(module, status.Id, status.Key!);
        var id = await CreateAsync(_admin, module, new() { [title] = Secret });

        _app.HookMethods = [nameof(IRecordRepository.GetAsync)];
        _app.AfterScopeCheck = (id, () => Change(id, Sales, new() { [statusKey] = $"opt_{closed}" }));
        var res = await _sales.PostAsJsonAsync($"{Base}/records/{id}/approval/preview", new { to = posted });
        var body = await res.Content.ReadAsStringAsync();
        _app.AfterScopeCheck.Should().BeNull("掛鉤要在讀單據時觸發");
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest, "預覽要依帶範圍讀到的已結案判斷：沒有到已過帳的轉移。" + body);
    }

    // ---- 必修 2：報表經參照取值 ----

    /// <summary>
    /// 必修 2：報表經參照取值（訂單 → 對象的電話）只採帶範圍那次查詢的值。對象是管理員的（業務範圍外），
    /// 報表第一次查到它之後被改成業務的、改電話；這次執行不能顯示範圍外時的舊電話，下一次照新電話顯示。
    /// </summary>
    [Fact]
    public async Task Report_via_reference_cell_is_read_with_the_scope_check_in_one_query()
    {
        var (partner, p) = await SecretPartnerAsync();
        var o = await KeysAsync("sr-order");
        await CreateAsync(_admin, "sr-order", new() { [o["no"]] = "O-9", [o["partner"]] = partner });
        var definition = new Dictionary<string, object?>
        {
            ["version"] = 1, ["mainModuleKey"] = "sr-order", ["child"] = null,
            ["columns"] = new object[]
            {
                new { source = "main", fieldId = IdOf(o["no"]), viaFieldId = (long?)null },
                new { source = "main", fieldId = IdOf(p["phone"]), viaFieldId = (long?)IdOf(o["partner"]) }
            },
            ["groups"] = Array.Empty<object>(), ["measures"] = Array.Empty<object>(), ["filters"] = Array.Empty<object>(),
            ["primaryDateField"] = null, ["dateRange"] = null, ["sort"] = Array.Empty<object>(), ["viz"] = "table",
        };
        var created = await _sales.PostAsJsonAsync($"{Base}/reports", new { name = "經參照競態", definition });
        var report = JsonDocument.Parse(await Body(created, HttpStatusCode.Created)).RootElement.GetProperty("id").GetInt64();

        _app.HookMethods = [nameof(IRecordRepository.ListByIdsAsync), nameof(IRecordRepository.ListInScopeAsync)];
        _app.AfterScopeCheck = (partner, () => Change(partner, Sales, new() { [p["phone"]] = "公開電話" }));
        var body = await Body(await _sales.PostAsJsonAsync($"{Base}/reports/{report}/run", new { range = (object?)null }), HttpStatusCode.OK);
        _app.AfterScopeCheck.Should().BeNull("掛鉤要在讀被參照的對象時觸發");
        body.Should().NotContain("機密電話", "查詢當下對象還在範圍外");
        (await Body(await _sales.PostAsJsonAsync($"{Base}/reports/{report}/run", new { range = (object?)null }), HttpStatusCode.OK))
            .Should().Contain("公開電話", "改完之後已在範圍內");
    }

    // ---- 必修 4：明細試算的追溯推得 ----

    private const string PickPackage = """
        {
          "format": "formwright-app", "formatVersion": 35,
          "manifest": { "id": "scope-race-pick", "version": "1.0.0", "name": { "zh-TW": "挑選競態測試" } },
          "modules": [
            { "code": "equip", "key": "srp-equip", "name": { "zh-TW": "設備" }, "kind": "standalone", "titleField": "serial",
              "blocks": [ { "code": "main", "label": { "zh-TW": "基本" }, "fields": [
                { "code": "serial", "type": "text", "label": { "zh-TW": "serial" }, "config": { "required": true } },
                { "code": "model", "type": "text", "label": { "zh-TW": "model" }, "config": {} } ] } ] },
            { "code": "job", "key": "srp-job", "name": { "zh-TW": "工單" }, "kind": "standalone", "titleField": "no",
              "blocks": [ { "code": "main", "label": { "zh-TW": "基本" }, "fields": [
                { "code": "no", "type": "text", "label": { "zh-TW": "no" }, "config": {} } ] } ] },
            { "code": "jline", "key": "srp-jline", "name": { "zh-TW": "工單明細" }, "kind": "standalone", "titleField": "memo",
              "blocks": [ { "code": "main", "label": { "zh-TW": "基本" }, "fields": [
                { "code": "job", "type": "reference", "label": { "zh-TW": "job" }, "config": { "refTarget": { "kind": "module", "key": "job" }, "relation": "detail" } },
                { "code": "memo", "type": "text", "label": { "zh-TW": "memo" }, "config": {} },
                { "code": "model", "type": "text", "label": { "zh-TW": "model" }, "config": { "readOnly": true } },
                { "code": "equip", "type": "reference", "label": { "zh-TW": "equip" }, "config": {
                    "refTarget": { "kind": "module", "key": "equip" }, "relation": "headerTrace",
                    "linePick": { "pickerFields": ["serial"] },
                    "derive": [ { "from": "equip.model", "to": "jline.model" } ] } } ] } ] }
          ]
        }
        """;

    /// <summary>
    /// 必修 4：明細試算的追溯推得沿用挑選判斷那一次（帶範圍）讀到的來源值。設備是業務的（範圍內），挑選判斷查到它之後，
    /// 被改成管理員的（業務範圍外）並改成機密型號；推得不能另外再讀一次、把範圍外的新值帶出來。
    /// </summary>
    [Fact]
    public async Task Line_pick_derive_uses_the_values_read_with_the_scope_check()
    {
        var imported = await _admin.PostAsync($"{Apps}/packages/import", new StringContent(PickPackage, Encoding.UTF8, "application/json"));
        imported.StatusCode.Should().Be(HttpStatusCode.Created, await imported.Content.ReadAsStringAsync());
        (await _admin.PostAsJsonAsync($"{Apps}/packages/scope-race-pick/open", new { })).StatusCode.Should().Be(HttpStatusCode.Created);
        await GrantAsync("srp-equip", "own");
        await GrantAsync("srp-job", "all");
        _app.GrantBusinessGroups("srp-jline");
        var e = await KeysAsync("srp-equip");
        var l = await KeysAsync("srp-jline");
        var equip = await CreateAsync(_sales, "srp-equip", new() { [e["serial"]] = "E-1", [e["model"]] = "公開型號" });

        _app.HookMethods = [nameof(IRecordRepository.ListVisibleIdsAsync), nameof(IRecordRepository.ListInScopeAsync)];
        _app.AfterScopeCheck = (equip, () => Change(equip, "admin", new() { [e["model"]] = "機密型號" }));
        var body = await Body(await _sales.PostAsJsonAsync($"{Base}/modules/srp-jline/rows/preview",
            new { values = new Dictionary<string, object> { [l["equip"]] = equip }, headerValues = new Dictionary<string, object>() }), HttpStatusCode.OK);
        _app.AfterScopeCheck.Should().BeNull("掛鉤要在挑選判斷讀設備時觸發");
        body.Should().NotContain("機密型號", "判斷之後才移出範圍、改成的值不能帶出");
        Text(JsonDocument.Parse(body).RootElement.GetProperty("patch"), l["model"]).Should().Be("公開型號", "沿用判斷當下讀到的值");
    }

    // ---- 必修 6：試跑的 {f:} ----

    /// <summary>
    /// 必修 6：試跑分組與訊息的 {f:} 只用帶範圍那次查詢讀到的值。記錄是管理員的（試跑者只看自己的），批次讀到它之後
    /// 被改成試跑者的、改備註；訊息不能帶出它還在範圍外時的舊備註。
    /// </summary>
    [Fact]
    public async Task Check_scan_field_token_is_read_with_the_scope_check_in_one_query()
    {
        await OpenAsync();
        var m = await CreateModule(_admin);
        var item = await AddField(_admin, m, "text");
        var qty = await AddField(_admin, m, "decimal");
        var note = await AddField(_admin, m, "text");
        await Activate(_admin, m);
        var title = await TitleKey(_admin, m);
        var id = await CreateAsync(_admin, m, new() { [title] = "A", [item.Key] = "A", [qty.Key] = -2, [note.Key] = "機密備註" });
        var key = "scr-" + Guid.NewGuid().ToString("N")[..8];
        (await _admin.PostAsJsonAsync($"{Base}/checks", new
        {
            key, name = Zh(key), moduleKey = m, active = true,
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
            var module = db.Set<Module>().Single(x => x.Key == m);
            db.Set<UserGroupMapping>().Add(new UserGroupMapping { GroupId = group.Id, UserId = user });
            db.Set<GroupProgramPrivilege>().Add(new GroupProgramPrivilege { GroupId = group.Id, ProgramCode = SystemProgramCodes.Designer, CanRead = true });
            db.Set<GroupProgramPrivilege>().Add(new GroupProgramPrivilege { GroupId = group.Id, ProgramCode = module.ProgramCode, CanRead = true });
            db.Set<ModuleDataScope>().Add(new ModuleDataScope { ModuleId = module.Id, GroupId = group.Id, Scope = DataScope.Own });
        });

        _app.HookMethods = [nameof(IRecordRepository.ListBatchByModuleAsync)];
        _app.AfterScopeCheck = (id, () => Change(id, user, new() { [note.Key] = "公開備註" }));
        var body = await Body(await _app.AsUser(user).PostAsync($"{Base}/checks/{key}/scan", null), HttpStatusCode.OK);
        _app.AfterScopeCheck.Should().BeNull("掛鉤要在批次讀到那筆時觸發");
        body.Should().NotContain("機密備註");
        JsonDocument.Parse(body).RootElement.GetProperty("violations").EnumerateArray().Select(v => v.GetProperty("message").GetString())
            .Should().Equal("公開備註 不足");
    }

    // ---- 必修 7：期間鎖定預覽的筆數 ----

    /// <summary>
    /// 必修 7：鎖前預覽回給呼叫者的筆數以帶範圍那次查詢讀到的值重算。單據是管理員的、日期在期間內（計畫員範圍外），
    /// 全量讀取之後被改成計畫員的、日期移到期間外；公開筆數不能照全量讀到的舊日期算進去。
    /// </summary>
    [Fact]
    public async Task Period_lock_preview_counts_with_the_values_read_with_the_scope_check()
    {
        var groupRes = await _admin.PostAsJsonAsync($"{Base}/admin/groups", new { name = $"鎖定-{Guid.NewGuid():N}"[..20], locale = "zh-TW" });
        var lockGroup = JsonDocument.Parse(await Body(groupRes, HttpStatusCode.Created)).RootElement.GetProperty("id").GetInt64();
        (await _admin.PutAsJsonAsync($"{Base}/admin/groups/{lockGroup}/members", new { userIds = new[] { "planner01" } })).EnsureSuccessStatusCode();
        var rig = new PeriodLockRig(_app);
        var d = await rig.SetupAsync([lockGroup]);
        var doc = await rig.DocAsync(d, "2020-11-05");
        Db(db =>
        {
            var moduleId = db.Set<Module>().Single(x => x.Key == d.Key).Id;
            foreach (var g in db.Set<PermissionGroup>().Where(g => g.Key != "mis").Select(g => g.Id).ToList())
                db.Set<ModuleDataScope>().Add(new ModuleDataScope { ModuleId = moduleId, GroupId = g, Scope = DataScope.Own });
        });

        _app.HookMethods = [nameof(IRecordRepository.ListLiveValuesAsync)];
        _app.AfterScopeCheck = (doc, () => Change(doc, "planner01", new() { [d.Date] = "2020-12-15" }));
        var body = await Body(await _app.AsUser("planner01").GetAsync($"{Base}/period-locks/{d.Code}/preview?through=2020-11-30"), HttpStatusCode.OK);
        _app.AfterScopeCheck.Should().BeNull("掛鉤要在全量讀取時觸發");
        var row = JsonDocument.Parse(body).RootElement.GetProperty("members")[0];
        row.GetProperty("scoped").GetBoolean().Should().BeTrue();
        row.GetProperty("records").GetInt32().Should().Be(0, "帶範圍讀到的日期已在期間外");
        row.GetProperty("open").GetInt32().Should().Be(0);
    }

    // ---- 必修 8：表頭與明細分次讀取 ----

    /// <summary>表頭模組與明細模組，業務只看自己的表頭；業務建一張單、一列明細。回傳表頭 Id、明細列 Id 與鍵。</summary>
    private async Task<(string Head, string Line, string LineTitle, long Id, long LineId)> SalesDocWithLineAsync(bool printExport = false)
    {
        await OpenAsync();
        var head = await CreateModule(_admin);
        var line = await CreateModule(_admin);
        await AddField(_admin, line, "reference", new { refTarget = new { kind = "module", key = head }, relation = "detail" });
        foreach (var m in new[] { head, line }) await Activate(_admin, m);
        await GrantAsync(head, "own", printExport: printExport);
        _app.GrantBusinessGroups(line);
        var (headTitle, lineTitle) = (await TitleKey(_admin, head), await TitleKey(_admin, line));
        var res = await _sales.PostAsJsonAsync($"{Base}/modules/{head}/records", new
        {
            values = new Dictionary<string, object> { [headTitle] = "單據" },
            details = new Dictionary<string, object[]> { [line] = [new { values = new Dictionary<string, object> { [lineTitle] = "公開明細" } }] }
        });
        var created = JsonDocument.Parse(await Body(res, HttpStatusCode.Created)).RootElement;
        return (head, line, lineTitle, created.GetProperty("id").GetInt64(),
            created.GetProperty("details").GetProperty(line)[0].GetProperty("id").GetInt64());
    }

    /// <summary>表頭判斷完範圍之後，另一筆交易把整張單（表頭與明細列）移出業務範圍、改明細。</summary>
    private void MoveOutAfterHeaderCheck(long id, long lineId, string lineTitle)
    {
        _app.HookMethods = [nameof(IRecordRepository.ListInScopeAsync)];
        _app.AfterScopeCheck = (id, () =>
        {
            Change(id, "admin", new());
            Change(lineId, "admin", new() { [lineTitle] = "機密明細" }, "機密明細");
        });
    }

    /// <summary>必修 8：單筆讀取的明細列以「範圍經明細欄位回到表頭」一次查；表頭判斷完範圍之後才移出範圍、改的明細不能帶出。</summary>
    [Fact]
    public async Task Record_details_are_read_with_the_header_scope_in_one_query()
    {
        var (_, line, lineTitle, id, lineId) = await SalesDocWithLineAsync();
        MoveOutAfterHeaderCheck(id, lineId, lineTitle);
        var body = await Body(await _sales.GetAsync($"{Base}/records/{id}"), HttpStatusCode.OK);
        _app.AfterScopeCheck.Should().BeNull("掛鉤要在讀表頭時觸發");
        body.Should().NotContain("機密明細");
        JsonDocument.Parse(body).RootElement.GetProperty("details").GetProperty(line).GetArrayLength().Should().Be(0, "讀明細時整張單已在範圍外");
    }

    /// <summary>必修 8：列印的明細迴圈同上（一般路徑是表頭的 Read∩PrintExport 範圍）。</summary>
    [Fact]
    public async Task Print_loop_rows_are_read_with_the_header_scope_in_one_query()
    {
        var (head, line, lineTitle, id, lineId) = await SalesDocWithLineAsync(printExport: true);
        (await _admin.PostAsJsonAsync($"{Base}/modules/{head}/print-templates", new
        {
            key = "race-lines", name = Zh("競態明細"), body = $"<p>{{{{#each {line}}}}}<span>{{{{{lineTitle}}}}}</span>{{{{/each}}}}</p>", active = true
        })).EnsureSuccessStatusCode();
        MoveOutAfterHeaderCheck(id, lineId, lineTitle);
        var body = await Body(await _sales.GetAsync($"{Base}/records/{id}/print/race-lines"), HttpStatusCode.OK);
        _app.AfterScopeCheck.Should().BeNull("掛鉤要在讀表頭時觸發");
        body.Should().NotContain("機密明細");
    }

    // ---- 必修 9：簽核臨時讀取權 ----

    /// <summary>
    /// 必修 9：臨時讀取權只輸出授權成立時的版本。業務沒有一般讀取權、是這張待簽單的可動作者；第一次讀到單據之後，
    /// 另一筆交易改了它（版本變了）。這次不能輸出授權判斷之前讀到的舊版本（當讀不到），再讀一次才照新版本輸出。
    /// </summary>
    [Fact]
    public async Task Approval_grant_reads_only_the_version_current_when_granted()
    {
        (long Id, string Key, long BlockId) status = default;
        var (module, title) = await OwnModuleAsync(fields: async m => status = await AddField(_admin, m, "enum"));
        var (_, _, posted, _) = await ApprovalWorkflowAsync(module, status.Id, status.Key!);
        var created = JsonDocument.Parse(await Body(await _admin.PostAsJsonAsync($"{Base}/modules/{module}/records",
            new { values = new Dictionary<string, object> { [title] = "舊版單據" } }), HttpStatusCode.Created)).RootElement;
        var id = created.GetProperty("id").GetInt64();
        (await _admin.PostAsJsonAsync($"{Base}/records/{id}/approval/submit",
            new { to = posted, recordRowVersion = created.GetProperty("rowVersion").GetString() })).StatusCode.Should().Be(HttpStatusCode.Created);
        Db(db =>
        {
            var code = db.Set<Module>().Single(x => x.Key == module).ProgramCode;
            db.Set<GroupProgramPrivilege>().RemoveRange(db.Set<GroupProgramPrivilege>().Where(g => g.ProgramCode == code));
        });

        _app.HookMethods = [nameof(IRecordRepository.GetAsync)];
        _app.AfterScopeCheck = (id, () => Rewrite(id, title, "新版單據"));
        var res = await _sales.GetAsync($"{Base}/records/{id}");
        var body = await res.Content.ReadAsStringAsync();
        _app.AfterScopeCheck.Should().BeNull("掛鉤要在讀單據時觸發");
        body.Should().NotContain("舊版單據");
        res.StatusCode.Should().Be(HttpStatusCode.NotFound, "授權判斷之後版本變了：當讀不到。" + body);

        var again = JsonDocument.Parse(await Body(await _sales.GetAsync($"{Base}/records/{id}"), HttpStatusCode.OK)).RootElement;
        again.GetProperty("approvalGrant").GetBoolean().Should().BeTrue();
        again.GetProperty("title").GetString().Should().Be("新版單據");
    }
}

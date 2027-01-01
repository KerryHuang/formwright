using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using DynamicModules.Application.Common.Acting;
using DynamicModules.Application.Dynamic.EventService;
using DynamicModules.Application.Dynamic.References;
using DynamicModules.Domain.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.TestSupport;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using Record = DynamicModules.Domain.Entities.Dynamic.Record;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// #539：#538 以外的讀者路徑，同樣只採帶範圍那次查詢的值。做法同 <see cref="ScopedReadRaceTests"/>：記錄是管理員的（業務範圍外），
/// 讀者路徑第一次碰到它的查詢一完成，就模擬另一筆交易把它改成業務的、改名或改值；讀者不能拿到它還在範圍外時的舊值。
/// </summary>
public partial class ScopedReadRaceTests
{
    private const string Secret = "機密對象", Open = "公開對象";

    /// <summary>對象是管理員的、名稱與標題是 <see cref="Secret"/>；回傳 id 與欄位鍵。</summary>
    private async Task<(long Id, Dictionary<string, string> Keys)> SecretPartnerAsync()
    {
        await OpenAsync();
        var p = await KeysAsync("sr-partner");
        return (await CreateAsync(_admin, "sr-partner", new() { [p["name"]] = Secret, [p["phone"]] = "機密電話" }), p);
    }

    /// <summary>第一次碰到 <paramref name="id"/> 的查詢（<paramref name="methods"/> 之一）一完成，就把它改成業務的、標題改成 <see cref="Open"/>。</summary>
    private void FlipOnFirstTouch(long id, string titleKey, params string[] methods)
    {
        _app.HookMethods = [.. methods];
        _app.AfterScopeCheck = (id, () => Change(id, Sales, new() { [titleKey] = Open }, Open));
    }

    private static readonly string[] AnyRead =
        [nameof(IRecordRepository.GetAsync), nameof(IRecordRepository.ListInScopeAsync), nameof(IRecordRepository.ListVisibleIdsAsync), nameof(IRecordRepository.ListExistingAsync)];

    private void Db(Action<DynamicDbContext> act)
    {
        using var scope = _app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
        act(db);
        db.SaveForTests();
    }

    private static async Task<string> Body(HttpResponseMessage res, HttpStatusCode expected)
    {
        var body = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(expected, body);
        return body;
    }

    /// <summary>單筆讀取（GET records/{id}）：值只採帶範圍那次查詢的。</summary>
    [Fact]
    public async Task Record_detail_is_read_with_the_scope_check_in_one_query()
    {
        var (partner, p) = await SecretPartnerAsync();
        _app.HookMethods = [nameof(IRecordRepository.GetAsync)];
        _app.AfterScopeCheck = (partner, () => Change(partner, Sales, new() { [p["name"]] = Open, [p["phone"]] = "公開電話" }, Open));

        var body = await Body(await _sales.GetAsync($"{Base}/records/{partner}"), HttpStatusCode.OK);
        _app.AfterScopeCheck.Should().BeNull("掛鉤要在讀那筆對象時觸發");
        body.Should().NotContain(Secret).And.NotContain("機密電話");
        Text(JsonDocument.Parse(body).RootElement.GetProperty("values"), p["phone"]).Should().Be("公開電話");
    }

    /// <summary>擴充模組以宿主鍵讀取（GET by-host）：同上。</summary>
    [Fact]
    public async Task Record_by_host_is_read_with_the_scope_check_in_one_query()
    {
        await OpenAsync();
        var key = NewKey();
        (await _admin.PostAsJsonAsync($"{Base}/modules", new
        {
            key, name = new Dictionary<string, string> { ["zh-TW"] = "設備擴充" }, kind = "extension", hostEntityKey = "test.entity"
        })).StatusCode.Should().Be(HttpStatusCode.Created);
        var (_, note, _) = await AddField(_admin, key, "text");
        await Activate(_admin, key);
        await GrantAsync(key, "own");
        var created = await _admin.PostAsJsonAsync($"{Base}/modules/{key}/records",
            new { values = new Dictionary<string, string> { [note] = "機密備註" }, hostKey = "E-0005" });
        var id = JsonDocument.Parse(await Body(created, HttpStatusCode.Created)).RootElement.GetProperty("id").GetInt64();

        _app.HookMethods = [nameof(IRecordRepository.GetByHostAsync)];
        _app.AfterScopeCheck = (id, () => Change(id, Sales, new() { [note] = "公開備註" }));
        var body = await Body(await _sales.GetAsync($"{Base}/modules/{key}/records/by-host/E-0005"), HttpStatusCode.OK);
        _app.AfterScopeCheck.Should().BeNull("掛鉤要在以宿主鍵讀取時觸發");
        body.Should().NotContain("機密備註").And.Contain("公開備註");
    }

    /// <summary>新模組（含預設標題欄位），業務只看自己的；回傳模組鍵與標題欄位鍵。</summary>
    private async Task<(string Key, string Title)> OwnModuleAsync(bool printExport = false, bool delete = false, Func<string, Task>? fields = null)
    {
        await OpenAsync();
        var key = await CreateModule(_admin);
        var title = await TitleKey(_admin, key);
        if (fields is not null) await fields(key);
        await Activate(_admin, key);
        await GrantAsync(key, "own", delete, printExport);
        return (key, title);
    }

    /// <summary>列印（GET print）：標題與欄位值只採帶範圍那次查詢的。</summary>
    [Fact]
    public async Task Print_is_read_with_the_scope_check_in_one_query()
    {
        var (module, title) = await OwnModuleAsync(printExport: true);
        (await _admin.PostAsJsonAsync($"{Base}/modules/{module}/print-templates", new
        {
            key = "race-sheet", name = new Dictionary<string, string> { ["zh-TW"] = "競態單" }, body = "<p>{{_title}}</p>", active = true
        })).EnsureSuccessStatusCode();
        var id = await CreateAsync(_admin, module, new() { [title] = Secret });

        FlipOnFirstTouch(id, title, nameof(IRecordRepository.GetAsync));
        var body = await Body(await _sales.GetAsync($"{Base}/records/{id}/print/race-sheet"), HttpStatusCode.OK);
        _app.AfterScopeCheck.Should().BeNull("掛鉤要在讀單據時觸發");
        body.Should().NotContain(Secret).And.Contain(Open);
    }

    /// <summary>附件下載：檔案要列在帶範圍那次查詢讀到的值裡；範圍外時才有的檔案不能下載。</summary>
    [Fact]
    public async Task Attachment_download_lists_files_read_with_the_scope_check()
    {
        long field = 0;
        string fieldKey = "";
        var (module, title) = await OwnModuleAsync(fields: async m => (field, fieldKey, _) = await AddField(_admin, m, "attachment"));
        var id = await CreateAsync(_admin, module, new() { [title] = Secret });
        var form = new MultipartFormDataContent { { new ByteArrayContent([0x89, 0x50, 0x4E, 0x47, 1, 2, 3]), "file", "機密.png" } };
        var up = await _admin.PostAsync($"{Base}/records/{id}/attachments/{field}", form);
        var file = (await JsonOf(up)).GetProperty("id").GetString();

        // 第一次讀到它之後：改成業務的，同時把檔案拿掉（業務看得到的這一版沒有這個檔案）
        _app.HookMethods = [nameof(IRecordRepository.GetAsync)];
        _app.AfterScopeCheck = (id, () => Change(id, Sales, new() { [fieldKey] = "" }));
        var res = await _sales.GetAsync($"{Base}/records/{id}/attachments/{field}/{file}");
        _app.AfterScopeCheck.Should().BeNull("掛鉤要在讀單據時觸發");
        res.StatusCode.Should().Be(HttpStatusCode.NotFound, "檔案只列在範圍外那一版的值裡");
    }

    /// <summary>連動記錄（GET effects）：目標記錄的標題只採帶範圍那次查詢的。</summary>
    [Fact]
    public async Task Effect_target_title_is_read_with_the_scope_check_in_one_query()
    {
        var (partner, p) = await SecretPartnerAsync();
        var o = await KeysAsync("sr-order");
        var order = await CreateAsync(_admin, "sr-order", new() { [o["no"]] = "E-1" });
        Db(db => db.Set<EventFact>().Add(new EventFact
        {
            EventKey = "race", EffectCode = "make", SourceRecordId = order, TargetRecordId = partner, OperationId = Guid.NewGuid().ToString("N"),
            CreatedTime = DateTime.SpecifyKind(DateTime.Now, DateTimeKind.Unspecified)
        }));

        FlipOnFirstTouch(partner, p["name"], AnyRead);
        var body = await Body(await _sales.GetAsync($"{Base}/records/{order}/effects"), HttpStatusCode.OK);
        _app.AfterScopeCheck.Should().BeNull("掛鉤要在讀目標記錄時觸發");
        body.Should().NotContain(Secret);
    }

    /// <summary>帳本沖銷連結（GET ledger）：沖銷單的標題只採帶範圍那次查詢的。</summary>
    [Fact]
    public async Task Ledger_link_title_is_read_with_the_scope_check_in_one_query()
    {
        (long Id, string Key, long BlockId) rev = default, qty = default;
        var (module, title) = await OwnModuleAsync(fields: async m =>
        {
            rev = await AddField(_admin, m, "reference", new { refTarget = new { kind = "module", key = m }, readOnly = true });
            qty = await AddField(_admin, m, "decimal");
        });
        (await _admin.PutAsJsonAsync($"{Base}/modules/{module}/ledger",
            new { reversalFieldId = rev.Id, negate = new[] { qty.Id }, swap = Array.Empty<long[]>(), confirmFreeze = false }))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        var original = await CreateAsync(_admin, module, new() { [title] = "原單" });
        Change(original, Sales, []);
        var reversal = await CreateAsync(_admin, module, new() { [title] = Secret });
        Db(db => db.Set<LedgerReversal>().Add(new LedgerReversal { OriginalRecordId = original, ReversalRecordId = reversal, CreatedTime = DateTime.SpecifyKind(DateTime.Now, DateTimeKind.Unspecified) }));

        FlipOnFirstTouch(reversal, title, AnyRead);
        var body = await Body(await _sales.GetAsync($"{Base}/records/{original}/ledger"), HttpStatusCode.OK);
        _app.AfterScopeCheck.Should().BeNull("掛鉤要在讀沖銷單時觸發");
        body.Should().NotContain(Secret);
    }

    /// <summary>刪除被擋時列出的參照記錄：標題只採帶範圍那次查詢的。</summary>
    [Fact]
    public async Task Delete_blocking_titles_are_read_with_the_scope_check_in_one_query()
    {
        string refKey = "";
        var (memo, title) = await OwnModuleAsync(fields: async m =>
            refKey = (await AddField(_admin, m, "reference", new { refTarget = new { kind = "module", key = "sr-order" } })).Key);
        await GrantAsync("sr-order", "all", delete: true);
        var o = await KeysAsync("sr-order");
        var order = await CreateAsync(_admin, "sr-order", new() { [o["no"]] = "D-1" });
        var note = await CreateAsync(_admin, memo, new() { [title] = Secret, [refKey] = order });
        var version = (await JsonOf(await _sales.GetAsync($"{Base}/records/{order}"))).GetProperty("rowVersion").GetString();

        FlipOnFirstTouch(note, title, nameof(IRecordRepository.ListInScopeAsync));
        var body = await Body(await _sales.DeleteAsync($"{Base}/records/{order}?rowVersion={Uri.EscapeDataString(version!)}"), HttpStatusCode.Conflict);
        _app.AfterScopeCheck.Should().BeNull("掛鉤要在讀擋下刪除的記錄時觸發");
        body.Should().NotContain(Secret);
    }

    /// <summary>在記錄上建任務：任務記下的記錄標題快照只採帶範圍那次查詢的。</summary>
    [Fact]
    public async Task Record_task_title_snapshot_is_read_with_the_scope_check_in_one_query()
    {
        var (partner, p) = await SecretPartnerAsync();
        FlipOnFirstTouch(partner, p["name"], nameof(IRecordRepository.GetAsync));
        var body = await Body(await _sales.PostAsJsonAsync($"{Base}/records/{partner}/tasks", new { title = "跟進" }), HttpStatusCode.Created);
        _app.AfterScopeCheck.Should().BeNull("掛鉤要在讀記錄時觸發");
        body.Should().NotContain(Secret);
        var task = JsonDocument.Parse(body).RootElement.GetProperty("id").GetInt64();
        using var scope = _app.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<DynamicDbContext>().Set<TaskItem>().AsNoTracking().Single(t => t.Id == task)
            .RecordTitleSnapshot.Should().Be(Open);
    }

    /// <summary>任務上的記錄連結：標題只採帶範圍那次查詢的，不用任務清單先讀到的記錄摘要。</summary>
    [Fact]
    public async Task Task_record_link_title_is_read_with_the_scope_check_in_one_query()
    {
        var (partner, p) = await SecretPartnerAsync();
        var created = await _admin.PostAsJsonAsync($"{Base}/records/{partner}/tasks", new { title = "跟進", assigneeUserId = Sales });
        var task = (await JsonOf(created)).GetProperty("id").GetInt64();

        FlipOnFirstTouch(partner, p["name"], nameof(ITaskRepository.ListRecordStubsAsync));
        var body = await Body(await _sales.GetAsync($"{Base}/tasks/{task}"), HttpStatusCode.OK);
        _app.AfterScopeCheck.Should().BeNull("掛鉤要在讀任務的記錄摘要時觸發");
        body.Should().NotContain(Secret);
    }

    /// <summary>錯誤訊息用的記錄標題（LookupReader.VisibleTitleAsync，查表候選、被引用鎖定、結構展開共用）。</summary>
    [Fact]
    public async Task Visible_title_for_messages_is_read_with_the_scope_check_in_one_query()
    {
        var (partner, p) = await SecretPartnerAsync();
        FlipOnFirstTouch(partner, p["name"], nameof(IRecordRepository.GetAsync));
        string? title;
        using (var scope = _app.Services.CreateScope())
        using (ActingScope.Begin(Sales))
            title = await scope.ServiceProvider.GetRequiredService<LookupReader>().VisibleTitleAsync(partner, CancellationToken.None);
        _app.AfterScopeCheck.Should().BeNull("掛鉤要在讀記錄時觸發");
        title.Should().Be(Open);
    }

    /// <summary>
    /// 撞號與跨記錄檢查訊息的記錄標題（MatchDisclosure.TitleAsync）：呼叫端手上那筆是以系統身分、不帶範圍讀到的；
    /// 之後記錄才被移進範圍並改名。訊息只能用帶範圍那次查詢讀到的標題，不能用呼叫端手上的舊標題。
    /// </summary>
    [Fact]
    public async Task Disclosed_title_is_read_with_the_scope_check_not_from_the_callers_copy()
    {
        var (partner, p) = await SecretPartnerAsync();
        Record stale;
        using (var scope = _app.Services.CreateScope())
            stale = scope.ServiceProvider.GetRequiredService<DynamicDbContext>().Set<Record>().AsNoTracking().Single(r => r.Id == partner);
        Change(partner, Sales, new() { [p["name"]] = Open }, Open);

        string? title;
        using (var scope = _app.Services.CreateScope())
        using (ActingScope.Begin(Sales))
        {
            var module = (await scope.ServiceProvider.GetRequiredService<IModuleRepository>().GetByIdAsync(stale.ModuleId, includeChildren: true, CancellationToken.None))!;
            title = await scope.ServiceProvider.GetRequiredService<MatchDisclosure>().TitleAsync(module, stale, CancellationToken.None);
        }
        title.Should().Be(Open);
    }

    /// <summary>
    /// 簽核狀態（GET approval）的可送簽目標依記錄目前狀態算：只用帶範圍那次查詢讀到的狀態。範圍外時是草稿（可送簽到已過帳），
    /// 被移進範圍的同時改成已結案（沒有需簽核的轉移）；不能依範圍外時的草稿狀態列出送簽目標。
    /// </summary>
    [Fact]
    public async Task Approval_submit_targets_follow_the_state_read_with_the_scope_check()
    {
        (long Id, string Key, long BlockId) status = default;
        var (module, title) = await OwnModuleAsync(fields: async m => status = await AddField(_admin, m, "enum"));
        async Task<long> Option(string label) => (await JsonOf(await _admin.PostAsJsonAsync($"{Base}/fields/{status.Id}/options",
            new { label = new Dictionary<string, string> { ["zh-TW"] = label }, color = (string?)null }))).GetProperty("id").GetInt64();
        long draft = await Option("草稿"), posted = await Option("已過帳"), closed = await Option("已結案");
        // 照既有樣板：先掛沒有簽核的狀態流程、建簽核流程，再把轉移改成需簽核
        object Workflow(bool approval) => new
        {
            statusFieldId = status.Id, initialOptionId = draft,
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
            key = "race-flow", name = new Dictionary<string, string> { ["zh-TW"] = "過帳簽核" }, toOptionId = posted, priority = 1, active = true,
            definition = new
            {
                shape = "sequence", when = (object?)null,
                stages = new[] { new { code = "lead", name = new Dictionary<string, string> { ["zh-TW"] = "主管" },
                    approvers = new { source = "group", groupIds = new[] { sales } }, mode = "any", editableFields = Array.Empty<long>(), dueHours = (int?)24, onEmpty = "fallback" } }
            }
        });
        flow.StatusCode.Should().Be(HttpStatusCode.Created, await flow.Content.ReadAsStringAsync());
        var wf = await _admin.PutAsJsonAsync($"{Base}/modules/{module}/workflow", Workflow(true));
        wf.StatusCode.Should().Be(HttpStatusCode.OK, await wf.Content.ReadAsStringAsync());
        var id = await CreateAsync(_admin, module, new() { [title] = Secret });

        _app.HookMethods = [nameof(IRecordRepository.GetAsync)];
        _app.AfterScopeCheck = (id, () => Change(id, Sales, new() { [status.Key!] = $"opt_{closed}" }));
        var body = await Body(await _sales.GetAsync($"{Base}/records/{id}/approval"), HttpStatusCode.OK);
        _app.AfterScopeCheck.Should().BeNull("掛鉤要在讀記錄時觸發");
        JsonDocument.Parse(body).RootElement.GetProperty("submitTargets").EnumerateArray().Should().BeEmpty("已結案沒有需簽核的轉移");
    }

    /// <summary>
    /// #538 審查建議：參照顯示的三種契約。已刪除、不存在 → missing；存在但範圍外 → restricted；都不帶標題。
    /// </summary>
    [Fact]
    public async Task Reference_states_deleted_missing_and_out_of_scope()
    {
        var (hidden, p) = await SecretPartnerAsync();
        var o = await KeysAsync("sr-order");
        var deleted = await CreateAsync(_sales, "sr-partner", new() { [p["name"]] = "已刪對象" });
        Db(db => db.Set<Record>().Single(r => r.Id == deleted).DeleteFlag = true);
        var cases = new Dictionary<string, (long Target, string State)>
        {
            ["deleted"] = (deleted, "missing"), ["outOfScope"] = (hidden, "restricted"), ["absent"] = (999_999_999, "missing")
        };
        foreach (var (name, (target, state)) in cases)
        {
            var order = await CreateAsync(_admin, "sr-order", new() { [o["no"]] = name });
            Change(order, "admin", new() { [o["partner"]] = target.ToString(System.Globalization.CultureInfo.InvariantCulture) });
            var body = await Body(await _sales.GetAsync($"{Base}/records/{order}"), HttpStatusCode.OK);
            var shown = JsonDocument.Parse(body).RootElement.GetProperty("references").GetProperty(o["partner"]);
            shown.GetProperty("state").GetString().Should().Be(state, name);
            (shown.TryGetProperty("title", out var t) ? t.GetString() : null).Should().BeNull(name);
            body.Should().NotContain(Secret).And.NotContain("已刪對象");
        }
    }

    private const string ChainPackage = """
        {
          "format": "formwright-app", "formatVersion": 23,
          "manifest": { "id": "scope-race-chain", "version": "1.0.0", "name": { "zh-TW": "預設鏈身分測試" } },
          "modules": [
            { "code": "partner2", "key": "sr2-partner", "name": { "zh-TW": "對象二" }, "kind": "standalone", "titleField": "name",
              "blocks": [ { "code": "main", "label": { "zh-TW": "基本" }, "collapsed": false, "columns": 2, "fields": [
                { "code": "name", "type": "text", "label": { "zh-TW": "name" }, "config": { "required": true } },
                { "code": "phone", "type": "text", "label": { "zh-TW": "phone" }, "config": {} } ] } ] },
            { "code": "order2", "key": "sr2-order", "name": { "zh-TW": "訂單二" }, "kind": "standalone", "titleField": "no",
              "blocks": [ { "code": "main", "label": { "zh-TW": "基本" }, "collapsed": false, "columns": 2, "fields": [
                { "code": "no", "type": "text", "label": { "zh-TW": "no" }, "config": { "required": true } },
                { "code": "buyer", "type": "reference", "label": { "zh-TW": "buyer" }, "config": { "refTarget": { "kind": "module", "key": "partner2" } } },
                { "code": "userPhone", "type": "text", "label": { "zh-TW": "userPhone" },
                  "config": { "readOnly": true, "defaultChain": [ { "ref": "buyer", "field": "partner2.phone" } ] } },
                { "code": "sysPhone", "type": "text", "label": { "zh-TW": "sysPhone" },
                  "config": { "readOnly": true, "defaultChain": [ { "ref": "buyer", "field": "partner2.phone", "asSystem": true } ] } } ] } ] }
          ]
        }
        """;

    /// <summary>
    /// #538 審查建議：同一次求值以不同身分讀同一個來源欄位（先照使用者權限、再以系統身分），結果不能受先後順序影響。
    /// 業務看不到對象的電話：照使用者權限的那欄是空的；以系統身分的那欄要帶到電話，不能沿用前一欄的使用者權限而變成空的。
    /// </summary>
    [Fact]
    public async Task Default_chain_reads_the_same_source_field_under_each_identity_separately()
    {
        var imported = await _admin.PostAsync($"{Apps}/packages/import", new StringContent(ChainPackage, Encoding.UTF8, "application/json"));
        imported.StatusCode.Should().Be(HttpStatusCode.Created, await imported.Content.ReadAsStringAsync());
        (await _admin.PostAsJsonAsync($"{Apps}/packages/scope-race-chain/open", new { })).StatusCode.Should().Be(HttpStatusCode.Created);
        await GrantAsync("sr2-partner", "all");
        await GrantAsync("sr2-order", "all");
        var p = await KeysAsync("sr2-partner");
        var o = await KeysAsync("sr2-order");
        Db(db =>
        {
            var phone = long.Parse(p["phone"][2..], System.Globalization.CultureInfo.InvariantCulture);
            var group = db.Set<PermissionGroup>().Single(g => g.Key == "sales").Id;
            db.Set<FieldPermission>().Add(new FieldPermission { GroupId = group, FieldId = phone, Access = FieldAccess.Hidden });
        });
        var buyer = await CreateAsync(_admin, "sr2-partner", new() { [p["name"]] = "甲", [p["phone"]] = "電話一" });

        var order = await CreateAsync(_sales, "sr2-order", new() { [o["no"]] = "C-1", [o["buyer"]] = buyer });
        var values = await ValuesAsync(order);
        Text(values, o["sysPhone"]).Should().Be("電話一", "系統身分的預設鏈不看使用者的欄位權限");
        Text(values, o["userPhone"]).Should().BeNull("使用者看不到來源欄位");
    }
}

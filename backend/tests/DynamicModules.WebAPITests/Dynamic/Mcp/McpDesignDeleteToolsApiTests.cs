using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DynamicModules.Domain.Authorization;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Mcp;
using DynamicModules.Domain.Policies;
using DynamicModules.Domain.Reports;
using DynamicModules.Application.Dynamic.McpService.Tools;
using DynamicModules.Domain.Data;
using DynamicModules.TestSupport;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using static DynamicModules.WebAPITests.Dynamic.Mcp.McpTestKit;

namespace DynamicModules.WebAPITests.Dynamic.Mcp;

/// <summary>
/// mcp3d 刪欄位、刪模組經正式 <c>/mcp</c>（mcp3 設計 §7.7、§13 AC-26～AC-29）：地板一律高風險、被擋時回 blockers 不建碼、
/// 預演摘要與確認碼、目標版本改變後確認碼失效、elicitation 刪草稿、政策地板（API 存值要含地板、舊存值讀取時補地板）、
/// 版本不符、AI 看不到的欄位不刪、沒有設計器刪除權。模組、欄位與值全是虛構。
/// </summary>
[Trait("Category", "Postgres")]
public sealed class McpDesignDeleteToolsApiTests : IAsyncLifetime
{
    private static readonly string AllScopes =
        McpScopes.Join([McpScopes.BusinessRead, McpScopes.BusinessWrite, McpScopes.DesignRead, McpScopes.DesignWrite]);

    private TestApp _app = null!;
    private HttpClient _admin = null!;
    private McpClient _ai = null!;
    private string _token = "";

    public async Task InitializeAsync()
    {
        _app = NewApp();
        EnableMcp(_app);
        SetPolicy(_app, PolicyCatalog.McpDesignToolsEnabled, "true");
        _admin = _app.AsUser();
        _token = IssueToken(_app, "admin", AllScopes).Raw;
        _ai = await ConnectAsync(_app, _token);
    }

    public async Task DisposeAsync()
    {
        await _ai.DisposeAsync();
        _app.Dispose();
    }

    private static string NewIdem() => "k-" + Guid.NewGuid().ToString("N");

    private static async Task<CallToolResult> CallRaw(McpClient client, string tool, object args) =>
        await client.CallToolAsync(tool, JsonSerializer.Deserialize<Dictionary<string, object?>>(JsonSerializer.Serialize(args)));

    private async Task<JsonElement> Call(string tool, object args, McpClient? client = null) =>
        (await CallRaw(client ?? _ai, tool, args)).StructuredContent!.Value;

    private static string? Code(JsonElement r) => r.TryGetProperty("error", out var e) ? e.GetProperty("code").GetString() : null;

    private static JsonElement Ok(JsonElement r)
    {
        Code(r).Should().BeNull(r.GetRawText());
        return r;
    }

    private static string ConfirmCode(JsonElement preview) =>
        Ok(preview).GetProperty("meta").GetProperty("confirmation").GetProperty("code").GetString()!;

    private static Dictionary<string, object?> WithCode(Dictionary<string, object?> args, string code) => new(args) { ["confirmationCode"] = code };

    private static Dictionary<string, object?> FieldArgs(long fieldId, int version) =>
        new() { ["fieldId"] = fieldId, ["moduleVersion"] = version, ["idempotencyKey"] = NewIdem() };

    private static Dictionary<string, object?> ModuleArgs(string key, int version) =>
        new() { ["moduleKey"] = key, ["moduleVersion"] = version, ["idempotencyKey"] = NewIdem() };

    /// <summary>擋下項目（<c>error.fields.blockers</c> 是 JSON 陣列字串）的種類。</summary>
    private static List<string> BlockerKinds(JsonElement r) =>
        JsonDocument.Parse(r.GetProperty("error").GetProperty("fields").GetProperty("blockers").GetString()!).RootElement
            .EnumerateArray().Select(b => b.GetProperty("kind").GetString()!).ToList();

    /// <summary>解析後的擋下項目（審查 r2 S2：名稱比對解碼後的字串，不比原始 JSON）。</summary>
    private static List<JsonElement> Blockers(JsonElement r) =>
        JsonDocument.Parse(r.GetProperty("error").GetProperty("fields").GetProperty("blockers").GetString()!).RootElement.EnumerateArray().ToList();

    private static List<string> BlockerNames(JsonElement r) => Blockers(r).Select(b => b.GetProperty("name").GetString()!).ToList();

    /// <summary>遮罩項目只剩種類、通用說明與筆數：沒有 id、模組代碼、模組名稱、報表名稱。</summary>
    private static void ShouldBeMasked(JsonElement b)
    {
        foreach (var prop in new[] { "id", "moduleKey", "moduleName", "reportName" })
            b.TryGetProperty(prop, out var v).Should().BeFalse($"遮罩項目不該有 {prop}：{v}");
        b.GetProperty("name").GetString().Should().Contain("你看不到的引用來源");
    }

    private static string LayoutSortedBy(string? sortKey) => DashboardLayout.Serialize(new DashboardLayout(
        [new DashboardCard("c1", 1, null, "bar", 0, 0, 6, 4, CardOptions.None with { SortKey = sortKey })]));

    /// <summary>有設計器讀取、新增、修改、刪除權的一般使用者（沒有任何模組權限），連線用全部範圍的權杖。</summary>
    private async Task<McpClient> DesignerWithoutModuleRead(string userId)
    {
        EnsureUser(_app, userId, u => (u.IsDemoAccount, u.MustChangePassword) = (false, false));
        AuthDb(db => db.Set<UserProgramPrivilege>().Add(new UserProgramPrivilege
        {
            UserId = userId, ProgramCode = SystemProgramCodes.Designer, CanRead = true, CanAdd = true, CanEdit = true, CanDelete = true,
        }));
        return await ConnectAsync(_app, IssueToken(_app, userId, AllScopes).Raw);
    }

    private async Task<int> VersionOf(string key) =>
        (await JsonOf(await _admin.GetAsync($"{Base}/modules/{key}"))).GetProperty("version").GetInt32();

    private bool FieldExists(long id) => Query(_app, db => db.Set<Field>().Any(f => f.Id == id));

    private bool ModuleExists(string key) => Query(_app, db => db.Set<Module>().Any(m => m.Key == key));

    private int Confirmations() => Query(_app, db => db.Set<McpConfirmation>().Count());

    private List<AuditLogEntry> Audits(string action) =>
        Query(_app, db => db.Set<AuditLogEntry>().AsNoTracking().Where(a => a.Action == action).OrderBy(a => a.Id).ToList());

    /// <summary>直接改授權相關資料（欄位旗標、設計器權限）：測試專用的存檔，不經寫入許可。</summary>
    private void AuthDb(Action<DynamicDbContext> act)
    {
        using var scope = _app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
        act(db);
        db.SaveForTests();
    }

    private async Task Deactivate(long fieldId) =>
        (await _admin.PutAsJsonAsync($"{Base}/fields/{fieldId}/status", new { status = "inactive" })).EnsureSuccessStatusCode();

    /// <summary>啟用中的模組，多一個文字欄位；建一筆有填它的記錄後軟刪除（刪欄位時要永久清除的就是這筆的值）。</summary>
    private async Task<(string Key, long FieldId)> ActiveModuleWithDeletedRecord()
    {
        var key = await CreateModule(_admin);
        var title = await TitleKey(_admin, key);
        var f = await AddField(_admin, key, "text");
        await Activate(_admin, key);
        var res = await _admin.PostAsJsonAsync($"{Base}/modules/{key}/records",
            new { values = new Dictionary<string, object?> { [title] = "舊工單", [f.Key] = "已作廢的備註" } });
        res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
        var record = await JsonOf(res);
        var rv = Uri.EscapeDataString(record.GetProperty("rowVersion").GetString()!);
        (await _admin.DeleteAsync($"{Base}/records/{record.GetProperty("id").GetInt64()}?rowVersion={rv}")).EnsureSuccessStatusCode();
        return (key, f.Id);
    }

    private async Task<(McpClient Client, List<ElicitRequestParams?> Asked)> ElicitingClient(Func<ElicitResult> answer)
    {
        var asked = new List<ElicitRequestParams?>();
        var http = _app.CreateClient();
        var transport = new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = new Uri(http.BaseAddress!, "/mcp"), AdditionalHeaders = new Dictionary<string, string> { ["Authorization"] = $"Bearer {_token}" },
        }, http);
        var client = await McpClient.CreateAsync(transport, new McpClientOptions
        {
            Handlers = new McpClientHandlers
            {
                ElicitationHandler = (request, _) =>
                {
                    asked.Add(request);
                    return ValueTask.FromResult(answer());
                },
            },
        });
        return (client, asked);
    }

    private static ElicitResult Accept() => new()
    {
        Action = "accept", Content = new Dictionary<string, JsonElement> { ["confirm"] = JsonSerializer.SerializeToElement(true) },
    };

    // ───────── AC-26 刪欄位 ─────────

    /// <summary>
    /// AC-26：欄位仍啟用時預演回 conflict、blockers 含 fieldActive、不建碼；停用後預演回清除筆數與確認碼；帶碼送出後欄位不存在；
    /// 稽核預演與確認兩列、級別高風險，另有一列 MCP 通道的 field.delete 子紀錄與確認列同一個 request id。
    /// </summary>
    [Fact]
    public async Task DeleteField_ActiveBlocked_ThenInactivePreviewConfirm_Deleted()
    {
        var (key, fieldId) = await ActiveModuleWithDeletedRecord();

        var blocked = await Call("delete_field", FieldArgs(fieldId, await VersionOf(key)));
        Code(blocked).Should().Be(McpErrorCodes.Conflict, blocked.GetRawText());
        BlockerKinds(blocked).Should().Contain("fieldActive");
        Confirmations().Should().Be(0, "被擋不建確認碼");

        // AI 自己可以停用欄位（§14.1 U-02）
        Ok(await Call("set_field_status", new { fieldId, moduleVersion = await VersionOf(key), status = "inactive", idempotencyKey = NewIdem() }));
        var args = FieldArgs(fieldId, await VersionOf(key));
        var preview = await Call("delete_field", args);
        var code = ConfirmCode(preview);
        var data = preview.GetProperty("data");
        var summary = data.GetProperty("preview");
        var target = summary.GetProperty("target");
        (target.GetProperty("kind").GetString(), target.GetProperty("moduleKey").GetString(), target.GetProperty("fieldId").GetInt64(),
            target.GetProperty("fieldLabel").GetString()).Should().Be(("field", key, fieldId, "欄位"));
        summary.GetProperty("purge").GetProperty("records").GetInt32().Should().Be(1);
        data.GetProperty("notice").GetString().Should().Contain("無法復原");
        FieldExists(fieldId).Should().BeTrue("預演不刪");

        Ok(await Call("delete_field", WithCode(args, code)));

        FieldExists(fieldId).Should().BeFalse();
        var rows = Audits("mcp.deleteField");
        rows.Select(r => (r.ConfirmationOutcome, r.RiskLevel, r.Result)).Should().Equal(
            (null, AuditRiskLevel.HighRisk, AuditResult.Invalid),
            (AuditConfirmationOutcome.Preview, AuditRiskLevel.HighRisk, AuditResult.Success),
            (AuditConfirmationOutcome.Confirmed, AuditRiskLevel.HighRisk, AuditResult.Success));
        (rows[2].TargetKind, rows[2].TargetId).Should().Be(("field", fieldId.ToString()));
        rows[2].ConfirmationId.Should().Be(rows[1].ConfirmationId);
        var child = Audits("field.delete").Should().ContainSingle().Subject;
        (child.Channel, child.RequestId).Should().Be((AuditChannel.Mcp, rows[2].RequestId));
    }

    // ───────── AC-27 版本改變 ─────────

    /// <summary>AC-27：預演後畫面改了同模組（加欄位，模組版本加一），帶碼送出回 confirmation_invalid，欄位還在。</summary>
    [Fact]
    public async Task DeleteField_ModuleChangedAfterPreview_ConfirmationInvalid()
    {
        var key = await CreateModule(_admin);
        var f = await AddField(_admin, key, "text");
        await Deactivate(f.Id);
        var args = FieldArgs(f.Id, await VersionOf(key));
        var code = ConfirmCode(await Call("delete_field", args));

        await AddField(_admin, key, "integer");

        var res = await Call("delete_field", WithCode(args, code));
        Code(res).Should().Be(McpErrorCodes.ConfirmationInvalid, res.GetRawText());
        FieldExists(f.Id).Should().BeTrue();
        Audits("field.delete").Should().BeEmpty();
    }

    /// <summary>
    /// 審查 r1 S1：模組版本不變、只有清除筆數改變（預演後軟刪一筆帶著這個欄位鍵的記錄），確認回 confirmation_invalid，欄位還在。
    /// 記錄留著這個欄位的空值（存檔時空值會被拿掉，這裡直接寫進資料庫模擬既有資料）：不算資料、不擋刪除，但鍵在記錄裡，軟刪除後要一併清除。
    /// </summary>
    [Fact]
    public async Task DeleteField_PurgeCountChangedAfterPreview_SameVersion_ConfirmationInvalid()
    {
        var key = await CreateModule(_admin);
        var title = await TitleKey(_admin, key);
        var f = await AddField(_admin, key, "text");
        await Activate(_admin, key);
        var res = await _admin.PostAsJsonAsync($"{Base}/modules/{key}/records",
            new { values = new Dictionary<string, object?> { [title] = "待作廢的工單" } });
        res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
        var recordId = (await JsonOf(res)).GetProperty("id").GetInt64();
        AuthDb(db =>
        {
            var row = db.Set<DynamicModules.Domain.Entities.Dynamic.Record>().Single(r => r.Id == recordId);
            var values = System.Text.Json.Nodes.JsonNode.Parse(row.ValuesJson)!.AsObject();
            values[f.Key] = "";
            row.ValuesJson = values.ToJsonString();
        });
        await Deactivate(f.Id);
        var version = await VersionOf(key);
        var args = FieldArgs(f.Id, version);
        var preview = await Call("delete_field", args);
        var code = ConfirmCode(preview);
        var before = preview.GetProperty("data").GetProperty("preview").GetProperty("purge").GetProperty("records").GetInt32();

        var rv = Uri.EscapeDataString(Query(_app, db => db.Set<DynamicModules.Domain.Entities.Dynamic.Record>().Single(r => r.Id == recordId).RowVersion));
        (await _admin.DeleteAsync($"{Base}/records/{recordId}?rowVersion={rv}")).EnsureSuccessStatusCode();
        (await VersionOf(key)).Should().Be(version, "軟刪記錄不改模組版本");
        var again = await Call("delete_field", FieldArgs(f.Id, version));
        again.GetProperty("data").GetProperty("preview").GetProperty("purge").GetProperty("records").GetInt32()
            .Should().Be(before + 1, "只有清除筆數改變");

        var confirm = await Call("delete_field", WithCode(args, code));
        Code(confirm).Should().Be(McpErrorCodes.ConfirmationInvalid, confirm.GetRawText());
        FieldExists(f.Id).Should().BeTrue();
        Audits("field.delete").Should().BeEmpty();
    }

    /// <summary>
    /// 審查 r1 M1：預演草稿 A 後，人在設計器刪掉 A、再建同代碼同版本的 B；舊確認碼回 confirmation_invalid，B 還在
    /// （目標版本含模組 id，id 不重用）。刪欄位不會有同樣的情形：重建的欄位是新 id，舊參數只會找不到。
    /// </summary>
    [Fact]
    public async Task DeleteModule_RecreatedSameKeyAfterPreview_ConfirmationInvalid()
    {
        var key = await CreateModule(_admin);
        var version = await VersionOf(key);
        var args = ModuleArgs(key, version);
        var code = ConfirmCode(await Call("delete_module", args));

        (await _admin.DeleteAsync($"{Base}/modules/{key}?purged=0")).StatusCode.Should().Be(HttpStatusCode.OK);
        await CreateModule(_admin, key);
        (await VersionOf(key)).Should().Be(version, "重建的模組從同一個版本開始");

        var res = await Call("delete_module", WithCode(args, code));
        Code(res).Should().Be(McpErrorCodes.ConfirmationInvalid, res.GetRawText());
        ModuleExists(key).Should().BeTrue();
        Audits("module.delete").Should().ContainSingle("只有人在設計器刪 A 那一次");
    }

    /// <summary>
    /// 審查 r1 M2：別人的私人報表與個人檢視引用欄位 F 時，刪除照樣被擋，但 blockers 不帶它們的名稱與 id，只回種類與數量；
    /// 自己的個人檢視照常列出名稱與 id。模組要啟用（檢視讀取規則同檢視清單：草稿模組的檢視讀不到，審查 r2 M4）。
    /// </summary>
    [Fact]
    public async Task DeleteField_OthersPrivateReportAndView_BlockedWithoutNamesOrIds()
    {
        var key = await CreateModule(_admin);
        var f = await AddField(_admin, key, "text");
        await Activate(_admin, key);
        await Deactivate(f.Id);
        var moduleId = Query(_app, db => db.Set<Module>().Single(m => m.Key == key).Id);
        long reportId = 0, secondReportId = 0, otherViewId = 0, myViewId = 0;
        AuthDb(db =>
        {
            var def = new ReportDefinition(1, key, null, [new ReportFieldRef("main", f.Id, null)], [], [], [], null, null, [], "table");
            var report = new Report { OwnerUserId = "sales01", NameI18n = TestI18n.ZhOnly("乙的秘密報表"), DefinitionJson = ReportDefinition.Serialize(def), RowVersion = "x" };
            var other = new ListView { ModuleId = moduleId, OwnerUserId = "sales01", NameI18n = TestI18n.ZhOnly("乙的私人檢視"), Columns = [f.Id] };
            var mine = new ListView { ModuleId = moduleId, OwnerUserId = "admin", NameI18n = TestI18n.ZhOnly("我的檢視"), Columns = [f.Id] };
            var second = new Report { OwnerUserId = "sales01", NameI18n = TestI18n.ZhOnly("乙的第二張報表"), DefinitionJson = ReportDefinition.Serialize(def), RowVersion = "x" };
            db.AddRange(report, second, other, mine);
            db.SaveForTests();
            (reportId, secondReportId, otherViewId, myViewId) = (report.Id, second.Id, other.Id, mine.Id);
        });

        var res = await Call("delete_field", FieldArgs(f.Id, await VersionOf(key)));

        Code(res).Should().Be(McpErrorCodes.Conflict, res.GetRawText());
        Confirmations().Should().Be(0);
        FieldExists(f.Id).Should().BeTrue();
        BlockerNames(res).Should().NotContain(n => n.Contains("乙的秘密報表") || n.Contains("乙的第二張報表") || n.Contains("乙的私人檢視"));
        var blockers = Blockers(res);
        var ids = blockers.Where(b => b.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.Number).Select(b => b.GetProperty("id").GetInt64()).ToList();
        ids.Should().Contain(myViewId).And.NotContain(otherViewId).And.NotContain(reportId).And.NotContain(secondReportId);
        var report = blockers.Should().ContainSingle(b => b.GetProperty("kind").GetString() == "report").Subject;
        ShouldBeMasked(report);
        // 同種類兩個看不到的來源只回一列、筆數 2（遮兩次會被重算成 1）
        report.GetProperty("count").GetInt32().Should().Be(2);
        report.GetProperty("hidden").GetBoolean().Should().BeTrue();
        var views = blockers.Where(b => b.GetProperty("kind").GetString() == "view").ToList();
        views.Should().HaveCount(2);
        views.Should().ContainSingle(b => b.GetProperty("name").GetString() == "我的檢視");
        ShouldBeMasked(views.Single(b => b.GetProperty("name").GetString() != "我的檢視"));
    }

    /// <summary>
    /// 審查 r2 M4：呼叫者有設計器刪除權、沒有模組 A 的讀取權；A 的共用檢視引用欄位 F。刪 F 照樣被擋，檢視只回通用遮罩
    /// （檢視讀取判斷同檢視清單：模組可讀、不是明細、有讀取權）。
    /// </summary>
    [Fact]
    public async Task DeleteField_SharedViewOnModuleCallerCannotRead_Masked()
    {
        var key = await CreateModule(_admin);
        var f = await AddField(_admin, key, "text");
        await Activate(_admin, key);
        await Deactivate(f.Id);
        var moduleId = Query(_app, db => db.Set<Module>().Single(m => m.Key == key).Id);
        long viewId = 0;
        AuthDb(db =>
        {
            var view = new ListView { ModuleId = moduleId, OwnerUserId = null, NameI18n = TestI18n.ZhOnly("讀不到的共用檢視"), Columns = [f.Id] };
            db.Add(view);
            db.SaveForTests();
            viewId = view.Id;
        });
        await using var designer = await DesignerWithoutModuleRead("design07");

        var res = await Call("delete_field", FieldArgs(f.Id, await VersionOf(key)), designer);

        Code(res).Should().Be(McpErrorCodes.Conflict, res.GetRawText());
        Confirmations().Should().Be(0);
        FieldExists(f.Id).Should().BeTrue();
        BlockerNames(res).Should().NotContain(n => n.Contains("讀不到的共用檢視"));
        var view = Blockers(res).Should().ContainSingle(b => b.GetProperty("kind").GetString() == "view").Subject;
        ShouldBeMasked(view);
        view.GetProperty("count").GetInt32().Should().Be(1);
        // 對照：有讀取權的管理員看得到這個共用檢視
        Blockers(await Call("delete_field", FieldArgs(f.Id, await VersionOf(key))))
            .Should().Contain(b => b.GetProperty("kind").GetString() == "view" && b.GetProperty("id").GetInt64() == viewId);
    }

    /// <summary>
    /// 審查 r2 M5：儀表板 D 指派給甲乙，母版與甲的個人版都沒引用 F，只有乙的個人版引用。甲刪 F 照樣被擋，
    /// 個人版只回通用遮罩（不說是哪張儀表板）；甲自己的個人版也引用 F 之後，才列出 D 的名稱與 id。
    /// </summary>
    [Fact]
    public async Task DeleteField_OnlyOthersPersonalDashboard_Masked_OwnPersonalListed()
    {
        var key = await CreateModule(_admin);
        var f = await AddField(_admin, key, "text");
        await Deactivate(f.Id);
        EnsureUser(_app, "sales01", u => (u.IsDemoAccount, u.MustChangePassword) = (false, false));
        long dashboardId = 0;
        AuthDb(db =>
        {
            var group = new PermissionGroup { Key = PermissionGroup.GeneratedKeyPrefix + Guid.NewGuid().ToString("N")[..8], NameI18n = new() };
            db.Set<PermissionGroup>().Add(group);
            db.SaveForTests();
            db.Set<UserGroupMapping>().AddRange(new UserGroupMapping { GroupId = group.Id, UserId = "admin" }, new UserGroupMapping { GroupId = group.Id, UserId = "sales01" });
            var dashboard = new Dashboard
            {
                OwnerUserId = null, NameI18n = TestI18n.ZhOnly("甲乙共用看板"), LayoutJson = LayoutSortedBy(null),
                Assignments = [new DashboardAssignment { GroupId = group.Id }],
            };
            db.Set<Dashboard>().Add(dashboard);
            db.SaveForTests();
            db.Set<DashboardPersonalVersion>().Add(new DashboardPersonalVersion
                { DashboardId = dashboard.Id, UserId = "sales01", LayoutJson = LayoutSortedBy($"main:{f.Id}:"), BaseVersion = 1 });
            dashboardId = dashboard.Id;
        });

        var res = await Call("delete_field", FieldArgs(f.Id, await VersionOf(key)));

        Code(res).Should().Be(McpErrorCodes.Conflict, res.GetRawText());
        Confirmations().Should().Be(0);
        FieldExists(f.Id).Should().BeTrue();
        BlockerNames(res).Should().NotContain(n => n.Contains("甲乙共用看板"));
        Blockers(res).Should().NotContain(b => b.GetProperty("kind").GetString() == "dashboard");
        var personal = Blockers(res).Should().ContainSingle(b => b.GetProperty("kind").GetString() == "personalDashboard").Subject;
        ShouldBeMasked(personal);

        AuthDb(db => db.Set<DashboardPersonalVersion>().Add(new DashboardPersonalVersion
            { DashboardId = dashboardId, UserId = "admin", LayoutJson = LayoutSortedBy($"main:{f.Id}:"), BaseVersion = 1 }));
        var mine = Blockers(await Call("delete_field", FieldArgs(f.Id, await VersionOf(key))))
            .Should().ContainSingle(b => b.GetProperty("kind").GetString() == "personalDashboard").Subject;
        (mine.GetProperty("id").GetInt64(), mine.GetProperty("name").GetString()).Should().Be((dashboardId, "甲乙共用看板"));
    }

    /// <summary>指派給一個新群組的儀表板（母版不引用任何欄位），群組成員為 <paramref name="members"/>；回傳儀表板與群組 id。</summary>
    private (long DashboardId, long GroupId) AssignedDashboard(string name, params string[] members)
    {
        foreach (var m in members.Where(m => m != "admin"))
            EnsureUser(_app, m, u => (u.IsDemoAccount, u.MustChangePassword) = (false, false));
        long dashboardId = 0, groupId = 0;
        AuthDb(db =>
        {
            var group = new PermissionGroup { Key = PermissionGroup.GeneratedKeyPrefix + Guid.NewGuid().ToString("N")[..8], NameI18n = new() };
            db.Set<PermissionGroup>().Add(group);
            db.SaveForTests();
            db.Set<UserGroupMapping>().AddRange(members.Select(m => new UserGroupMapping { GroupId = group.Id, UserId = m }));
            var dashboard = new Dashboard
            {
                OwnerUserId = null, NameI18n = TestI18n.ZhOnly(name), LayoutJson = LayoutSortedBy(null),
                Assignments = [new DashboardAssignment { GroupId = group.Id }],
            };
            db.Set<Dashboard>().Add(dashboard);
            db.SaveForTests();
            (dashboardId, groupId) = (dashboard.Id, group.Id);
        });
        return (dashboardId, groupId);
    }

    private void Personal(long dashboardId, string userId, string layoutJson) =>
        AuthDb(db => db.Set<DashboardPersonalVersion>().Add(new DashboardPersonalVersion
            { DashboardId = dashboardId, UserId = userId, LayoutJson = layoutJson, BaseVersion = 1 }));

    /// <summary>
    /// 審查 r3 M6：甲曾被指派 D、建了引用 F 的個人版；管理員取消指派（個人版保留）並把 D 改名。甲讀 D 是 404，
    /// 刪 F 照樣被擋，個人版來源完全遮罩（不出現 D 的新名稱與 id）。
    /// </summary>
    [Fact]
    public async Task DeleteField_OwnPersonalDashboardAfterUnassigned_Masked()
    {
        var key = await CreateModule(_admin);
        var f = await AddField(_admin, key, "text");
        await Deactivate(f.Id);
        var (dashboardId, _) = AssignedDashboard("原本的看板", "admin");
        Personal(dashboardId, "admin", LayoutSortedBy($"main:{f.Id}:"));
        AuthDb(db =>
        {
            db.Set<DashboardAssignment>().RemoveRange(db.Set<DashboardAssignment>().Where(a => a.DashboardId == dashboardId));
            db.Set<Dashboard>().Single(d => d.Id == dashboardId).NameI18n = TestI18n.ZhOnly("改名後的機密看板");
        });
        (await _admin.GetAsync($"/api/v3/dynamic/dashboards/{dashboardId}")).StatusCode.Should().Be(HttpStatusCode.NotFound);

        var res = await Call("delete_field", FieldArgs(f.Id, await VersionOf(key)));

        Code(res).Should().Be(McpErrorCodes.Conflict, res.GetRawText());
        Confirmations().Should().Be(0);
        FieldExists(f.Id).Should().BeTrue();
        BlockerNames(res).Should().NotContain(n => n.Contains("改名後的機密看板") || n.Contains("原本的看板"));
        ShouldBeMasked(Blockers(res).Should().ContainSingle(b => b.GetProperty("kind").GetString() == "personalDashboard").Subject);
    }

    /// <summary>審查 r3 S3：自己的個人版存在但沒引用 F、只有別人的個人版引用 → 遮罩（無關的個人版不會解開遮罩）。</summary>
    [Fact]
    public async Task DeleteField_OwnPersonalDashboardWithoutReference_OthersReference_Masked()
    {
        var key = await CreateModule(_admin);
        var f = await AddField(_admin, key, "text");
        await Deactivate(f.Id);
        var (dashboardId, _) = AssignedDashboard("兩人看板", "admin", "sales01");
        Personal(dashboardId, "admin", LayoutSortedBy(null));
        Personal(dashboardId, "sales01", LayoutSortedBy($"main:{f.Id}:"));

        var res = await Call("delete_field", FieldArgs(f.Id, await VersionOf(key)));

        Code(res).Should().Be(McpErrorCodes.Conflict, res.GetRawText());
        BlockerNames(res).Should().NotContain(n => n.Contains("兩人看板"));
        ShouldBeMasked(Blockers(res).Should().ContainSingle(b => b.GetProperty("kind").GetString() == "personalDashboard").Subject);
    }

    /// <summary>審查 r3 S3：刪模組時，模組裡任一欄位被自己的個人版引用 → 列出 D 的名稱與 id（目標是模組的全部欄位）。</summary>
    [Fact]
    public async Task DeleteModule_FieldReferencedByOwnPersonalDashboard_Listed()
    {
        var key = await CreateModule(_admin);
        await AddField(_admin, key, "text");
        var second = await AddField(_admin, key, "integer");
        var (dashboardId, _) = AssignedDashboard("模組看板", "admin");
        Personal(dashboardId, "admin", LayoutSortedBy($"main:{second.Id}:"));

        var res = await Call("delete_module", ModuleArgs(key, await VersionOf(key)));

        Code(res).Should().Be(McpErrorCodes.Conflict, res.GetRawText());
        ModuleExists(key).Should().BeTrue();
        var personal = Blockers(res).Should().ContainSingle(b => b.GetProperty("kind").GetString() == "personalDashboard").Subject;
        (personal.GetProperty("id").GetInt64(), personal.GetProperty("name").GetString()).Should().Be((dashboardId, "模組看板"));
    }

    /// <summary>審查 r3 S3：自己的個人版版面讀不出來（盤點當成引用），但母版已不指派給自己 → 遮罩，不揭露母版。</summary>
    [Fact]
    public async Task DeleteField_OwnBrokenPersonalLayout_ParentUnreadable_Masked()
    {
        var key = await CreateModule(_admin);
        var f = await AddField(_admin, key, "text");
        await Deactivate(f.Id);
        var (dashboardId, _) = AssignedDashboard("壞版面的看板", "admin");
        Personal(dashboardId, "admin", "{ not json");
        AuthDb(db => db.Set<DashboardAssignment>().RemoveRange(db.Set<DashboardAssignment>().Where(a => a.DashboardId == dashboardId)));

        var res = await Call("delete_field", FieldArgs(f.Id, await VersionOf(key)));

        Code(res).Should().Be(McpErrorCodes.Conflict, res.GetRawText());
        BlockerNames(res).Should().NotContain(n => n.Contains("壞版面的看板"));
        ShouldBeMasked(Blockers(res).Should().ContainSingle(b => b.GetProperty("kind").GetString() == "personalDashboard").Subject);
    }

    /// <summary>預演時帶的 moduleVersion 已不是現在的版本：stale，不建碼（§7.4）。</summary>
    [Fact]
    public async Task DeleteField_StaleVersion_Stale_NoCode()
    {
        var key = await CreateModule(_admin);
        var f = await AddField(_admin, key, "text");
        await Deactivate(f.Id);

        var res = await Call("delete_field", FieldArgs(f.Id, await VersionOf(key) - 1));

        Code(res).Should().Be(McpErrorCodes.Stale, res.GetRawText());
        Confirmations().Should().Be(0);
    }

    // ───────── AC-28 刪草稿模組 ─────────

    /// <summary>AC-28：AI 建的草稿經 elicitation 同意後刪除；對話框看得到目標與「刪除後無法復原」，碼不回給 AI。</summary>
    [Fact]
    public async Task DeleteModule_AiDraft_ElicitationAccepted_Deleted()
    {
        var key = "m-" + Guid.NewGuid().ToString("N")[..8];
        Ok(await Call("create_modules_from_definition", new
        {
            definition = new
            {
                modules = new[]
                {
                    new
                    {
                        code = "kit", key, name = "工具借用", kind = "standalone", titleField = "name",
                        blocks = new[]
                        {
                            new { code = "main", label = "基本資料", collapsed = false, fields = new[] { new { code = "name", type = "text", label = "工具名稱" } } },
                        },
                    },
                },
            },
            idempotencyKey = NewIdem(),
        }));
        var (client, asked) = await ElicitingClient(Accept);
        await using var _ = client;

        var raw = await CallRaw(client, "delete_module", ModuleArgs(key, await VersionOf(key)));

        Ok(raw.StructuredContent!.Value);
        ModuleExists(key).Should().BeFalse();
        var message = asked.Should().ContainSingle().Subject!.Message;
        message.Should().Contain("delete_module").And.Contain(key).And.Contain("無法復原");
        JsonSerializer.Serialize(raw).Should().NotContain("confirmation\":{\"code");
        Audits("mcp.deleteModule").Select(r => r.ConfirmationOutcome)
            .Should().Equal(AuditConfirmationOutcome.Preview, AuditConfirmationOutcome.Confirmed);
        Audits("module.delete").Should().ContainSingle().Which.Channel.Should().Be(AuditChannel.Mcp);
    }

    /// <summary>AC-28：啟用中的模組預演回 conflict、blockers 含 moduleActive，不建碼、模組還在（AI 不能停用模組）。</summary>
    [Fact]
    public async Task DeleteModule_Active_BlockedModuleActive()
    {
        var key = await CreateModule(_admin);
        await Activate(_admin, key);

        var res = await Call("delete_module", ModuleArgs(key, await VersionOf(key)));

        Code(res).Should().Be(McpErrorCodes.Conflict, res.GetRawText());
        BlockerKinds(res).Should().Contain("moduleActive");
        Confirmations().Should().Be(0);
        ModuleExists(key).Should().BeTrue();
    }

    // ───────── AC-29 地板 ─────────

    /// <summary>AC-29：政策 API 存不含 delete_field 的值回 400；資料庫直接存 mcp3 之前的合法值，寫入類工具照常可用、delete_field 仍是高風險。</summary>
    [Fact]
    public async Task Floor_ApiRequiresFloor_PreMcp3StoredValueStillUsable()
    {
        (await _admin.PutAsJsonAsync($"{Base}/system/policies/mcp.highRiskTools", new { value = new[] { "delete_record", "delete_module" } }))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest);

        SetPolicy(_app, PolicyCatalog.McpHighRiskTools, "delete_record,approve,reject");
        var key = await CreateModule(_admin);
        var block = (await JsonOf(await _admin.GetAsync($"{Base}/modules/{key}"))).GetProperty("blocks")[0].GetProperty("id").GetInt64();

        // 一般寫入直接執行（不是 SystemUnusable 而全部被拒）
        var added = Ok(await Call("add_field", new { moduleKey = key, blockId = block, type = "text", label = "備註", idempotencyKey = NewIdem() }));
        added.GetProperty("meta").TryGetProperty("confirmation", out _).Should().BeFalse();
        var fieldId = added.GetProperty("data").GetProperty("id").GetInt64();
        await Deactivate(fieldId);
        // 地板仍是高風險：第一次只回預演與確認碼
        ConfirmCode(await Call("delete_field", FieldArgs(fieldId, await VersionOf(key))));
        FieldExists(fieldId).Should().BeTrue();
        // 政策頁看到的生效值補上了地板
        var list = await JsonOf(await _admin.GetAsync($"{Base}/system/policies"));
        list.EnumerateArray().Single(p => p.GetProperty("code").GetString() == "mcp.highRiskTools").GetProperty("effective")
            .EnumerateArray().Select(o => o.GetString()).Should().Equal("delete_field", "delete_module", "delete_record", "approve", "reject");
    }

    // ───────── 代為決定與權限 ─────────

    /// <summary>D-01：AI 看不到的欄位（標了不提供給 AI）不能由 AI 刪除，含這類欄位的模組也不行；invalid、不建碼。</summary>
    [Fact]
    public async Task AiHiddenField_DeleteFieldAndModule_Invalid()
    {
        var key = await CreateModule(_admin);
        var f = await AddField(_admin, key, "text");
        await Deactivate(f.Id);
        AuthDb(db => db.Set<Field>().Single(x => x.Id == f.Id).ExcludeFromAi = true);

        var field = await Call("delete_field", FieldArgs(f.Id, await VersionOf(key)));
        Code(field).Should().Be(McpErrorCodes.Invalid, field.GetRawText());
        field.GetProperty("error").GetProperty("fields").TryGetProperty("fieldId", out _).Should().BeTrue();
        var module = await Call("delete_module", ModuleArgs(key, await VersionOf(key)));
        Code(module).Should().Be(McpErrorCodes.Invalid, module.GetRawText());
        Confirmations().Should().Be(0);
        (FieldExists(f.Id), ModuleExists(key)).Should().Be((true, true));
    }

    /// <summary>有設計器新增、修改權但沒有刪除權：預演回 forbidden（通用句），不建碼。</summary>
    [Fact]
    public async Task NoDesignerDelete_Forbidden()
    {
        EnsureUser(_app, "sales01", u => (u.IsDemoAccount, u.MustChangePassword) = (false, false));
        AuthDb(db => db.Set<UserProgramPrivilege>().Add(new UserProgramPrivilege
        {
            UserId = "sales01", ProgramCode = SystemProgramCodes.Designer, CanRead = true, CanAdd = true, CanEdit = true,
        }));
        await using var sales = await ConnectAsync(_app, IssueToken(_app, "sales01", AllScopes).Raw);
        var key = await CreateModule(_admin);

        var res = await Call("delete_module", ModuleArgs(key, await VersionOf(key)), sales);

        Code(res).Should().Be(McpErrorCodes.Forbidden, res.GetRawText());
        Confirmations().Should().Be(0);
        ModuleExists(key).Should().BeTrue();
    }

    /// <summary>刪除工具只在 design.write：只有業務範圍的權杖看不到也叫不動；schema 必填 moduleVersion。</summary>
    [Fact]
    public async Task ToolsList_DeleteToolsDesignWriteOnly_Destructive()
    {
        var tools = await _ai.ListToolsAsync();
        foreach (var name in new[] { "delete_field", "delete_module" })
        {
            var tool = tools.Single(t => t.Name == name);
            tool.ProtocolTool.Annotations!.DestructiveHint.Should().BeTrue(name);
            tool.ProtocolTool.InputSchema.GetProperty("required").EnumerateArray().Select(e => e.GetString()).Should().Contain("moduleVersion");
        }
        await using var business = await ConnectAsync(_app, IssueToken(_app, "admin", McpScopes.Join([McpScopes.BusinessRead, McpScopes.BusinessWrite])).Raw);
        (await business.ListToolsAsync()).Select(t => t.Name).Should().NotContain(["delete_field", "delete_module"]);
    }
}

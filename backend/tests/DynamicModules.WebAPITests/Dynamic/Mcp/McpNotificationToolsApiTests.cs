using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DynamicModules.Application.Common.Time;
using DynamicModules.Application.Dynamic.McpService.Tools;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Mcp;
using DynamicModules.Domain.Policies;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using static DynamicModules.WebAPITests.Dynamic.Mcp.McpApprovalKit;
using static DynamicModules.WebAPITests.Dynamic.Mcp.McpTestKit;

namespace DynamicModules.WebAPITests.Dynamic.Mcp;

/// <summary>
/// 通知工具經正式 <c>/mcp</c>（#82，設計 2026-12-01-mcp-notifications）：<c>list_notifications</c> 只列自己的任務與簽核通知、分頁、
/// 簽核標題遮罩；<c>mark_notifications_read</c> 只標指定的幾則、任一筆找不到整批不標。資料全是測試建的虛構內容。
/// </summary>
[Trait("Category", "Postgres")]
public class McpNotificationToolsApiTests : IAsyncLifetime
{
    private static readonly string WriteScopes = McpScopes.Join([McpScopes.BusinessRead, McpScopes.BusinessWrite]);
    /// <summary>昨天九點（營運時間）：通知要落在保留天數內。</summary>
    private DateTime _base;

    private TestApp _app = null!;
    private McpClient _mcp = null!;

    public async Task InitializeAsync()
    {
        _app = NewApp();
        EnableMcp(_app);
        using (var scope = _app.Services.CreateScope())
            _base = scope.ServiceProvider.GetRequiredService<IBusinessTime>().Now.Date.AddDays(-1).AddHours(9);
        _mcp = await ConnectAsync(_app, IssueToken(_app, UserId, WriteScopes).Raw);
    }

    public async Task DisposeAsync()
    {
        await _mcp.DisposeAsync();
        _app.Dispose();
    }

    private static string NewIdem() => "k-" + Guid.NewGuid().ToString("N");

    private async Task<JsonElement> Call(string tool, object args, McpClient? client = null) =>
        (await (client ?? _mcp).CallToolAsync(tool, JsonSerializer.Deserialize<Dictionary<string, object?>>(JsonSerializer.Serialize(args))))
        .StructuredContent!.Value;

    private static string? Code(JsonElement r) => r.TryGetProperty("error", out var e) ? e.GetProperty("code").GetString() : null;

    private static JsonElement Ok(JsonElement r)
    {
        Code(r).Should().BeNull(r.GetRawText());
        return r;
    }

    private static List<JsonElement> Items(JsonElement r) => Ok(r).GetProperty("data").GetProperty("items").EnumerateArray().ToList();

    private static List<long> Ids(JsonElement r) => Items(r).Select(i => i.GetProperty("id").GetInt64()).ToList();

    private Task<JsonElement> Mark(long[] ids, McpClient? client = null, string? key = null) =>
        Call("mark_notifications_read", new { notificationIds = ids, idempotencyKey = key ?? NewIdem() }, client);

    private long Add(string userId = UserId, string kind = NotificationKinds.TaskAssigned, string title = "虛構任務", string link = "/tasks?open=7",
        int minute = 0, bool read = false, string? sourceType = "task", long? sourceId = 7, string? dataJson = null)
    {
        var row = new Notification
        {
            UserId = userId, Kind = kind, TitleSnapshot = title, Link = link, SourceType = sourceType, SourceId = sourceId, DataJson = dataJson,
            CreatedTime = _base.AddMinutes(minute), ReadTime = read ? _base.AddHours(1) : null,
        };
        Db(_app, db => db.Set<Notification>().Add(row));
        return row.Id;
    }

    private DateTime? ReadTime(long id) => Query(_app, db => db.Set<Notification>().AsNoTracking().Single(n => n.Id == id).ReadTime);

    private List<AuditLogEntry> AuditOf(string action) =>
        Query(_app, db => db.Set<AuditLogEntry>().Where(e => e.Action == action).OrderBy(e => e.Id).ToList());

    // ───────── list_notifications ─────────

    [Fact]
    public async Task List_DefaultsToOwnUnread_NewestFirst()
    {
        var older = Add(minute: 1);
        var newer = Add(minute: 2, link: "/tasks?open=9", sourceId: 9, title: "第二件");
        var done = Add(minute: 3, read: true);
        var others = Add(userId: OtherUserId, minute: 4, title: "別人的任務");

        var r = await Call("list_notifications", new { });

        Ids(r).Should().Equal(newer, older);
        r.GetProperty("meta").GetProperty("total").GetInt32().Should().Be(2);
        var first = Items(r)[0];
        first.GetProperty("kind").GetString().Should().Be(NotificationKinds.TaskAssigned);
        first.GetProperty("title").GetString().Should().Be("第二件");
        first.GetProperty("read").GetBoolean().Should().BeFalse();
        first.GetProperty("createdTime").GetString().Should().StartWith(_base.AddMinutes(2).ToString("yyyy-MM-ddTHH:mm", CultureInfo.InvariantCulture));
        first.GetProperty("target").GetProperty("type").GetString().Should().Be("task");
        first.GetProperty("target").GetProperty("id").GetInt64().Should().Be(9);
        r.GetRawText().Should().NotContain("別人的任務");

        var all = await Call("list_notifications", new { unreadOnly = false });
        Ids(all).Should().Equal(done, newer, older);
        Ids(all).Should().NotContain(others);
        Items(all)[0].GetProperty("read").GetBoolean().Should().BeTrue();
    }

    [Fact]
    public async Task List_Pages_SameTimeOrderedById()
    {
        var a = Add(minute: 1);
        var b = Add(minute: 1);
        var c = Add(minute: 1);

        var first = await Call("list_notifications", new { pageSize = 2 });
        var second = await Call("list_notifications", new { pageSize = 2, page = 2 });

        Ids(first).Should().Equal(c, b);
        first.GetProperty("meta").GetProperty("next").GetProperty("page").GetInt32().Should().Be(2);
        Ids(second).Should().Equal(a);
        second.GetProperty("meta").TryGetProperty("next", out _).Should().BeFalse("沒有下一頁");
    }

    [Fact]
    public async Task List_PageSize_CappedByMaxRows_AndRejectsOutOfRange()
    {
        Add();
        Add();
        Add();
        SetPolicy(_app, PolicyCatalog.McpMaxRows, "2");

        var r = await Call("list_notifications", new { pageSize = 50 });

        Items(r).Should().HaveCount(2);
        r.GetProperty("meta").GetProperty("pageSize").GetInt32().Should().Be(2);
        Code(await Call("list_notifications", new { pageSize = 0 })).Should().Be(McpErrorCodes.InvalidArguments);
        Code(await Call("list_notifications", new { page = 0 })).Should().Be(McpErrorCodes.InvalidArguments);
    }

    [Fact]
    public async Task List_PastRetention_HiddenButKept_AndCannotMark()
    {
        var old = new Notification
        {
            UserId = UserId, Kind = NotificationKinds.TaskAssigned, TitleSnapshot = "很久以前", Link = "/tasks?open=1",
            CreatedTime = new DateTime(2000, 1, 1),
        };
        Db(_app, db => db.Set<Notification>().Add(old));

        var recent = Add();

        var r = await Call("list_notifications", new { unreadOnly = false });

        Ids(r).Should().Equal(recent);
        Query(_app, db => db.Set<Notification>().Count(n => n.Id == old.Id)).Should().Be(1, "唯讀工具只過濾、不清舊通知");
        Code(await Mark([old.Id])).Should().Be(McpErrorCodes.NotFound);
        ReadTime(old.Id).Should().BeNull();
        Ok(await Mark([recent])).GetProperty("data").GetProperty("unreadCount").GetInt32().Should().Be(0, "未讀數不含看不到的通知");
    }

    [Fact]
    public async Task List_OpsAndUnknownKinds_Hidden_AndCannotMark()
    {
        var task = Add();
        var ops = Add(kind: NotificationKinds.OpsIncident, title: "虛構維運事件", link: "/system/ops?tab=incidents&incident=1",
            sourceType: "opsIncident", sourceId: 1);
        var paused = Add(kind: NotificationKinds.OpsRulePaused, title: "虛構規則暫停", link: "", sourceType: "opsIncident", sourceId: 2);
        var unknown = Add(kind: "somethingNew", title: "還沒列進白名單", link: "", sourceType: null, sourceId: null);

        var r = await Call("list_notifications", new { unreadOnly = false });

        Ids(r).Should().Equal(task);
        (await Call("list_notifications", new { })).GetProperty("meta").GetProperty("total").GetInt32().Should().Be(1, "未讀數不含看不到的種類");
        r.GetRawText().Should().NotContain("虛構維運事件").And.NotContain("虛構規則暫停").And.NotContain("還沒列進白名單");
        foreach (var hidden in new[] { ops, paused, unknown })
        {
            Code(await Mark([hidden])).Should().Be(McpErrorCodes.NotFound);
            ReadTime(hidden).Should().BeNull();
        }
    }

    [Fact]
    public async Task List_ApprovalTitle_BlankedWhenModuleHasAiExcludedField()
    {
        var admin = _app.AsUser();
        var rig = await ArrangeAsync(_app, admin);
        var (id, rv) = await NewRecord(admin, rig, title: "虛構標題甲");
        (await RestSubmit(admin, rig, id, rv)).StatusCode.Should().Be(HttpStatusCode.Created);
        EnsureUser(_app, "sales01", u => (u.IsDemoAccount, u.MustChangePassword) = (false, false));
        await using var sales = await ConnectAsync(_app, IssueToken(_app, "sales01", WriteScopes).Raw);

        var before = Items(await Call("list_notifications", new { }, sales)).Should().ContainSingle().Subject;
        before.GetProperty("kind").GetString().Should().Be(NotificationKinds.ApprovalPending);
        before.GetProperty("title").GetString().Should().Be("虛構標題甲");
        before.GetProperty("target").GetProperty("type").GetString().Should().Be("record");
        before.GetProperty("target").GetProperty("id").GetInt64().Should().Be(id);
        before.GetProperty("target").GetProperty("moduleKey").GetString().Should().Be(rig.Module);

        // 沒有連結的簽核通知（收件人沒有讀取權）、通知節點、異常通知（來源 id 不可靠，只認連結）
        var instance = Query(_app, db => db.Set<ApprovalInstance>().Single(i => i.RecordId == id).Id);
        var noLink = Add("sales01", NotificationKinds.ApprovalRejected, "虛構標題甲", "", 1, sourceType: "approval", sourceId: instance);
        var notify = Add("sales01", NotificationKinds.ApprovalNotify, "虛構標題甲", $"/dynamic/{rig.Module}/{id}", 2, sourceType: "approval",
            sourceId: instance, dataJson: """{"v":1,"values":{"f:1":{"t":"通知節點欄位值"}}}""");
        var alert = Add("sales01", NotificationKinds.ApprovalAdminAlert, "虛構標題甲：流程設定錯誤", $"/dynamic/{rig.Module}/{id}", 3,
            sourceType: "approval", sourceId: 999999);
        var orphan = Add("sales01", NotificationKinds.ApprovalRejected, "虛構標題乙", "", 4, sourceType: "approval", sourceId: 999999);

        var visible = Items(await Call("list_notifications", new { }, sales)).ToDictionary(i => i.GetProperty("id").GetInt64());
        visible[noLink].GetProperty("title").GetString().Should().Be("虛構標題甲");
        visible[noLink].TryGetProperty("target", out _).Should().BeFalse();
        visible[notify].GetProperty("title").GetString().Should().Be("虛構標題甲");
        visible[notify].GetRawText().Should().NotContain("通知節點欄位值");
        visible[alert].GetProperty("title").GetString().Should().Be("虛構標題甲：流程設定錯誤");
        visible[orphan].GetProperty("title").GetString().Should().BeEmpty("判斷不出模組就不給標題");

        var module = await JsonOf(await admin.GetAsync($"{Base}/modules/{rig.Module}"));
        var flagged = await admin.PostAsJsonAsync($"{Base}/modules/{rig.Module}/fields", new
        {
            blockId = module.GetProperty("blocks")[0].GetProperty("id").GetInt64(), type = "text",
            label = new Dictionary<string, string> { ["zh-TW"] = "機密" }, config = new { }, excludeFromAi = true,
        });
        flagged.StatusCode.Should().Be(HttpStatusCode.Created, await flagged.Content.ReadAsStringAsync());

        var after = await Call("list_notifications", new { }, sales);
        Items(after).Should().HaveCount(5);
        Items(after).Select(i => i.GetProperty("title").GetString()).Should().OnlyContain(t => t == "");
        after.GetRawText().Should().NotContain("虛構標題");
        var screen = await JsonOf(await _app.AsUser("sales01").GetAsync($"{Base}/notifications"));
        screen.GetRawText().Should().Contain("虛構標題甲", "畫面通道不套 AI 遮罩");
    }

    // ───────── mark_notifications_read ─────────

    [Fact]
    public async Task Mark_OnlyListed_OthersStayUnread_ReplayAndAlreadyRead()
    {
        var a = Add(minute: 1);
        var b = Add(minute: 2);
        var c = Add(minute: 3);
        var key = NewIdem();

        var r = Ok(await Mark([a, b, a], key: key));

        r.GetProperty("data").GetProperty("marked").GetInt32().Should().Be(2);
        r.GetProperty("data").GetProperty("alreadyRead").GetInt32().Should().Be(0);
        r.GetProperty("data").GetProperty("unreadCount").GetInt32().Should().Be(1);
        ReadTime(c).Should().BeNull();
        Ids(await Call("list_notifications", new { })).Should().Equal(c);
        var stamped = ReadTime(a);
        stamped.Should().NotBeNull();

        var replay = Ok(await Mark([a, b, a], key: key));
        replay.GetProperty("meta").GetProperty("replayed").GetBoolean().Should().BeTrue();
        replay.GetProperty("data").GetRawText().Should().Be(r.GetProperty("data").GetRawText());
        Code(await Mark([c], key: key)).Should().Be(McpErrorCodes.IdempotencyKeyReused);
        ReadTime(c).Should().BeNull();

        var again = Ok(await Mark([a, b]));
        again.GetProperty("data").GetProperty("marked").GetInt32().Should().Be(0);
        again.GetProperty("data").GetProperty("alreadyRead").GetInt32().Should().Be(2);
        ReadTime(a).Should().Be(stamped, "已讀時間不變");
    }

    [Fact]
    public async Task Mark_OthersOrMissing_SameError_NothingMarked()
    {
        var mine = Add();
        var others = Add(userId: OtherUserId);

        var mixed = await Mark([mine, others]);
        var missing = await Mark([987654]);
        var theirs = await Mark([others]);

        Code(mixed).Should().Be(McpErrorCodes.NotFound);
        mixed.GetProperty("error").GetRawText().Should().Be(missing.GetProperty("error").GetRawText());
        theirs.GetProperty("error").GetRawText().Should().Be(missing.GetProperty("error").GetRawText());
        ReadTime(mine).Should().BeNull("整批不標");
        ReadTime(others).Should().BeNull();
    }

    [Fact]
    public async Task Mark_ReadOnlyToken_ScopeDenied()
    {
        var id = Add();
        await using var readOnly = await ConnectAsync(_app, IssueToken(_app, UserId, McpScopes.BusinessRead).Raw);

        var tools = (await readOnly.ListToolsAsync()).Select(t => t.Name).ToList();

        tools.Should().Contain("list_notifications").And.NotContain("mark_notifications_read");
        Ids(await Call("list_notifications", new { }, readOnly)).Should().Equal(id);
        Code(await Mark([id], readOnly)).Should().Be(McpErrorCodes.ScopeDenied);
        ReadTime(id).Should().BeNull();
    }

    [Fact]
    public async Task Mark_ArgumentsAndLimit()
    {
        var ids = new[] { Add(), Add(), Add() };
        SetPolicy(_app, PolicyCatalog.McpMaxRows, "2");

        var tooMany = await Mark(ids);
        Code(tooMany).Should().Be(McpErrorCodes.InvalidArguments);
        tooMany.GetProperty("error").GetRawText().Should().Contain("2");
        Code(await Mark([])).Should().Be(McpErrorCodes.InvalidArguments);
        Code(await Mark([0])).Should().Be(McpErrorCodes.InvalidArguments);
        Code(await Call("mark_notifications_read", new { notificationIds = new object[] { ids[0], "x" }, idempotencyKey = NewIdem() }))
            .Should().Be(McpErrorCodes.InvalidArguments);
        Code(await Call("mark_notifications_read", new { idempotencyKey = NewIdem() })).Should().Be(McpErrorCodes.InvalidArguments);
        Code(await Call("mark_notifications_read", new { notificationIds = new[] { ids[0] } })).Should().Be(McpErrorCodes.InvalidArguments);
        ids.Select(ReadTime).Should().OnlyContain(t => t == null);

        // 重複的 id 算一個，所以不超過上限
        Ok(await Mark([ids[0], ids[0], ids[1]]));
        ReadTime(ids[2]).Should().BeNull();
    }

    [Fact]
    public async Task Audit_OneRowEach_KeepsIds_NoTitle()
    {
        var a = Add(title: "稽核不記標題");
        var b = Add(title: "稽核不記標題");

        Ok(await Call("list_notifications", new { }));
        Ok(await Mark([a, b]));
        Ok(await Mark([a]));

        AuditOf("mcp.listNotifications").Should().ContainSingle().Which.Result.Should().Be(AuditResult.Success);
        var rows = AuditOf("mcp.markNotificationsRead");
        rows.Should().HaveCount(2);
        rows.Should().OnlyContain(e => e.Result == AuditResult.Success && e.RiskLevel == AuditRiskLevel.Write && e.TargetKind == "notification");
        rows[0].TargetId.Should().BeNull("多筆時 id 在摘要");
        rows[0].SummaryJson.Should().Contain($"\"notificationIds\":[{a},{b}]").And.NotContain("稽核不記標題");
        rows[1].TargetId.Should().Be(a.ToString());
    }

    [Fact]
    public async Task Audit_RepeatedIds_ListEveryMarkedId_RawCountCapped()
    {
        var (a, b, c) = (Add(), Add(), Add());

        // 原始陣列超過 schema 上限 200：整次拒絕、什麼都不標
        Code(await Mark([.. Enumerable.Repeat(a, 199), b, c])).Should().Be(McpErrorCodes.InvalidArguments);
        new[] { a, b, c }.Select(ReadTime).Should().OnlyContain(t => t == null);

        Ok(await Mark([.. Enumerable.Repeat(a, 198), c, b]));

        AuditOf("mcp.markNotificationsRead").Last().SummaryJson.Should().Contain($"\"notificationIds\":[{a},{b},{c}]");
    }

    /// <summary>政策調到 200、id 位數很大時參數摘要超過長度上限：通知 id 仍要留著，否則事後查不出標了哪幾則。</summary>
    [Fact]
    public async Task Audit_MaxBatchOfLongIds_KeepsEveryId()
    {
        SetPolicy(_app, PolicyCatalog.McpMaxRows, "200");
        var ids = Enumerable.Range(0, 200).Select(i => 900_000_000_000L + i).ToArray();
        Db(_app, db => db.Set<Notification>().AddRange(ids.Select(id => new Notification
        {
            Id = id, UserId = UserId, Kind = NotificationKinds.TaskAssigned, TitleSnapshot = "虛構任務", Link = "", CreatedTime = _base,
        })));

        Ok(await Mark(ids)).GetProperty("data").GetProperty("marked").GetInt32().Should().Be(200);

        AuditOf("mcp.markNotificationsRead").Should().ContainSingle().Which.SummaryJson
            .Should().Contain($"\"notificationIds\":[{string.Join(",", ids)}]");
    }

    [Fact]
    public async Task Mark_AsHighRisk_PreviewThenConfirm_TargetChangeInvalidates()
    {
        SetPolicy(_app, PolicyCatalog.McpHighRiskTools, "mark_notifications_read,delete_record,approve,reject");
        var a = Add();
        var b = Add();
        var others = Add(userId: OtherUserId);
        var args = new Dictionary<string, object?> { ["notificationIds"] = new[] { a, b }, ["idempotencyKey"] = NewIdem() };

        Code(await Call("mark_notifications_read",
            new Dictionary<string, object?> { ["notificationIds"] = new[] { others }, ["idempotencyKey"] = NewIdem() }))
            .Should().Be(McpErrorCodes.NotFound);
        var preview = Ok(await Call("mark_notifications_read", args));
        var code = preview.GetProperty("meta").GetProperty("confirmation").GetProperty("code").GetString()!;
        ReadTime(a).Should().BeNull("預演不寫");

        // 預演後其中一則在畫面被讀了：目標變了，要重新預演
        (await _app.AsUser(UserId).PostAsync($"{Base}/notifications/{b}/read", null)).EnsureSuccessStatusCode();
        Code(await Call("mark_notifications_read", new Dictionary<string, object?>(args) { ["confirmationCode"] = code }))
            .Should().Be(McpErrorCodes.ConfirmationInvalid);
        ReadTime(a).Should().BeNull();

        var retry = new Dictionary<string, object?>(args) { ["idempotencyKey"] = NewIdem() };
        var second = Ok(await Call("mark_notifications_read", retry));
        Ok(await Call("mark_notifications_read", new Dictionary<string, object?>(retry)
        {
            ["confirmationCode"] = second.GetProperty("meta").GetProperty("confirmation").GetProperty("code").GetString(),
        }));
        ReadTime(a).Should().NotBeNull();
    }
}

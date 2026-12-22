using System.Net.Http.Json;
using System.Text.Json;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Mcp;
using FluentAssertions;
using ModelContextProtocol.Client;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using static DynamicModules.WebAPITests.Dynamic.Mcp.McpTestKit;

namespace DynamicModules.WebAPITests.Dynamic.PeriodLocks;

/// <summary>
/// 期間鎖定與 MCP（s3b 設計 §4.5、§4.8；驗收 T-PL9）：MCP 寫入鎖定期間的記錄，錯誤內容與畫面相同、MCP 稽核記一筆失敗；
/// 模組說明工具帶出鎖定組與鎖定日（MCP 只能讀，沒有鎖定、解鎖工具）。
/// </summary>
[Trait("Category", "Postgres")]
public class PeriodLockMcpTests : IAsyncLifetime
{
    private const string User = "sales01";
    private TestApp _app = null!;
    private PeriodLockRig _rig = null!;
    private McpClient _mcp = null!;

    public async Task InitializeAsync()
    {
        _app = NewApp();
        EnableMcp(_app);
        EnsureUser(_app, User, u => (u.IsDemoAccount, u.MustChangePassword) = (false, false));
        _rig = new PeriodLockRig(_app);
        _mcp = await ConnectAsync(_app, IssueToken(_app, User, McpScopes.Join([McpScopes.BusinessRead, McpScopes.BusinessWrite])).Raw);
    }

    public async Task DisposeAsync()
    {
        await _mcp.DisposeAsync();
        _app.Dispose();
    }

    private async Task<JsonElement> Mcp(string tool, object args)
    {
        var dict = JsonSerializer.Deserialize<Dictionary<string, object?>>(JsonSerializer.Serialize(args));
        return (await _mcp.CallToolAsync(tool, dict)).StructuredContent!.Value;
    }

    [Fact]
    public async Task TPL9_McpWriteInLockedPeriod_SameMessageAsRest_AuditedAsFailure()
    {
        var d = await _rig.SetupAsync();
        var id = await _rig.DocAsync(d, "2020-10-15", d.Posted);
        await _rig.LockAsync(d, "2020-10-31");

        var rest = await _rig.SetAsync(id, new() { [d.Note] = "REST" }, _app.AsUser(User));
        var restMessage = await PeriodLockRig.ConflictMessageAsync(rest);
        var record = await _rig.GetAsync(id);
        var mcp = await Mcp("update_record", new
        {
            recordId = id, rowVersion = PeriodLockRig.Rv(record), values = new Dictionary<string, object?> { [d.Note] = "MCP" },
            idempotencyKey = "k-" + Guid.NewGuid().ToString("N"),
        });

        mcp.TryGetProperty("error", out var error).Should().BeTrue(mcp.GetRawText());
        error.GetProperty("message").GetString().Should().Be(restMessage);
        (await _rig.GetAsync(id)).GetProperty("values").TryGetProperty(d.Note, out _).Should().BeFalse("兩邊都沒寫入");
        var row = Query(_app, db => db.Set<AuditLogEntry>().Single(e => e.Action == "mcp.updateRecord"));
        row.Channel.Should().Be(AuditChannel.Mcp);
        row.Result.Should().NotBe(AuditResult.Success);
    }

    /// <summary>
    /// fl1 審查建議 5：MCP 實際補註記——期間鎖定後只補可補欄位照樣成功（同畫面，Q1），和一般欄位混改整筆擋、兩個都沒寫入。
    /// </summary>
    [Fact]
    public async Task TAn9_McpFillsAnnotationInLockedPeriod_MixedEditRejected()
    {
        var d = await _rig.SetupAsync(allowOpen: true);
        var filed = await AddField(_rig.Admin, d.Key, "boolean", new { editableAfterBooking = true });
        var id = await _rig.DocAsync(d, "2020-10-15", d.Posted);
        await _rig.LockAsync(d, "2020-10-31");

        var mixed = await Mcp("update_record", new
        {
            recordId = id, rowVersion = PeriodLockRig.Rv(await _rig.GetAsync(id)),
            values = new Dictionary<string, object?> { [filed.Key] = true, [d.Note] = "MCP" }, idempotencyKey = "k-" + Guid.NewGuid().ToString("N"),
        });
        mixed.TryGetProperty("error", out var error).Should().BeTrue(mixed.GetRawText());
        error.GetProperty("message").GetString().Should().Contain("所屬期間已鎖定");
        var values = (await _rig.GetAsync(id)).GetProperty("values");
        values.TryGetProperty(filed.Key, out _).Should().BeFalse("整筆不寫");
        values.TryGetProperty(d.Note, out _).Should().BeFalse();

        var ok = await Mcp("update_record", new
        {
            recordId = id, rowVersion = PeriodLockRig.Rv(await _rig.GetAsync(id)),
            values = new Dictionary<string, object?> { [filed.Key] = true }, idempotencyKey = "k-" + Guid.NewGuid().ToString("N"),
        });
        ok.TryGetProperty("error", out _).Should().BeFalse(ok.GetRawText());
        (await _rig.GetAsync(id)).GetProperty("values").GetProperty(filed.Key).GetBoolean().Should().BeTrue();
    }

    [Fact]
    public async Task DescribeModule_ShowsLockGroupAndDate_NoLockTool()
    {
        var d = await _rig.SetupAsync();
        await _rig.LockAsync(d, "2020-10-31");

        var described = await Mcp("describe_module", new { moduleKey = d.Key });
        var locks = described.GetProperty("data").GetProperty("periodLocks").EnumerateArray().ToList();
        locks.Should().ContainSingle();
        locks[0].GetProperty("code").GetString().Should().Be(d.Code);
        locks[0].GetProperty("lockedThrough").GetString().Should().Be("2020-10-31");

        var tools = await _mcp.ListToolsAsync();
        tools.Select(t => t.Name).Should().NotContain(n => n.Contains("lock", StringComparison.OrdinalIgnoreCase), "MCP 不提供鎖定、解鎖工具");
    }
}

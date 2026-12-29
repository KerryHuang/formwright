using System.Net.Http.Json;
using System.Text.Json;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Mcp;
using FluentAssertions;
using ModelContextProtocol.Client;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using static DynamicModules.WebAPITests.Dynamic.Mcp.McpTestKit;

namespace DynamicModules.WebAPITests.Dynamic.Mcp;

/// <summary>
/// VG-49：守衛訊息的遮蔽在 HTTP 與 MCP 一致（同一個人、同一筆）；欄位只對 AI 遮蔽時，HTTP 看得到、MCP 看不到。
/// 情境是 VG-11（改小來源數量）、VG-15（目標超量）、VG-21（上游鎖定）。
/// </summary>
[Trait("Category", "Postgres")]
public sealed class McpVisibilityTests : IDisposable
{
    private const string Keeper = ConversionQuantityRig.KeeperUser, Warehouse = ConversionQuantityRig.WarehouseGroup;
    private readonly TestApp _app = NewApp();
    private readonly ConversionQuantityRig _rig;

    public McpVisibilityTests()
    {
        EnableMcp(_app);
        _rig = new ConversionQuantityRig(_app);
    }

    public void Dispose() => _app.Dispose();

    /// <summary>以 MCP 的 update_record 改一筆，回整個工具結果的文字（含錯誤）。</summary>
    private async Task<string> McpUpdateAsync(McpClient mcp, long id, string lineModule, long rowId, string key, decimal value)
    {
        var record = await _rig.GetAsync(id);
        var row = record.GetProperty("details").GetProperty(lineModule).EnumerateArray().Single(x => x.GetProperty("id").GetInt64() == rowId);
        return await CallAsync(mcp, new
        {
            recordId = id, rowVersion = record.GetProperty("rowVersion").GetString(), idempotencyKey = "k-" + Guid.NewGuid().ToString("N"),
            details = new Dictionary<string, object[]>
            {
                [lineModule] = [new { id = rowId, rowVersion = row.GetProperty("rowVersion").GetString(), values = new Dictionary<string, object> { [key] = value } }]
            }
        });
    }

    private static async Task<string> CallAsync(McpClient mcp, object args)
    {
        var dict = JsonSerializer.Deserialize<Dictionary<string, object?>>(JsonSerializer.Serialize(args));
        var node = (await mcp.CallToolAsync("update_record", dict)).StructuredContent!.Value;
        node.TryGetProperty("error", out _).Should().BeTrue(node.GetRawText());
        return System.Text.RegularExpressions.Regex.Unescape(node.GetRawText());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task VG49_GuardMessages_AreMaskedTheSame_AndAiExclusionAppliesToMcpOnly(bool aiOnly)
    {
        var c = await _rig.SetupAsync();
        var tol = await AddField(_rig.Admin, c.SrcLine, "percent");
        VisibilityTestKit.Db(_app, db =>
        {
            var qty = db.Set<Field>().Single(f => f.Id == c.LineQtyId);
            qty.Config = qty.Config with { ToleranceFieldId = tol.Id };
            if (aiOnly) db.Set<Field>().Single(f => f.Id == tol.Id).ExcludeFromAi = true;
        });
        if (!aiOnly) VisibilityTestKit.HideField(_app, tol.Id, Warehouse);
        var key = await _rig.DefineAsync(c);
        var s = await _rig.NewSourceAsync(c, "PO-4901", 100);
        VisibilityTestKit.SetValue(_app, s.LineId, tol.Key, 5m);
        var target = await _rig.ConvertAsync(s, key, (s.LineId, 100));
        var targetRow = (await _rig.TargetLineIdsAsync(c, target)).Single();
        EnsureUser(_app, Keeper, u => (u.IsDemoAccount, u.MustChangePassword) = (false, false));
        await using var mcp = await ConnectAsync(_app, IssueToken(_app, Keeper, McpScopes.Join([McpScopes.BusinessRead, McpScopes.BusinessWrite])).Raw);

        var source = await _rig.GetAsync(s.Id);
        var line = source.GetProperty("details").GetProperty(c.SrcLine)[0];
        var httpBelow = await VisibilityTestKit.OutcomeAsync(await _rig.Keeper.PutAsJsonAsync($"{Base}/records/{s.Id}", new
        {
            values = new { }, rowVersion = source.GetProperty("rowVersion").GetString(),
            details = new Dictionary<string, object[]> { [c.SrcLine] = [new { id = s.LineId, rowVersion = line.GetProperty("rowVersion").GetString(), values = new Dictionary<string, object> { [c.LineQty] = 90 } }] }
        }));
        var httpOver = await VisibilityTestKit.OutcomeAsync(await _rig.SetTargetQtyAsync(_rig.Keeper, c, target, 0, 200));
        httpBelow.Should().Contain(aiOnly ? "允許超轉 5% 的上限" : "允許超轉 …% 的上限");
        httpOver.Should().Contain(aiOnly ? "允許超轉 5%，上限 105" : "允許超轉 …%，上限 …");

        (await McpUpdateAsync(mcp, s.Id, c.SrcLine, s.LineId, c.LineQty, 90)).Should().Contain("允許超轉 …% 的上限").And.NotContain("5%");
        (await McpUpdateAsync(mcp, target, c.DstLine, targetRow, c.DstQty, 200)).Should().Contain("允許超轉 …%，上限 …").And.NotContain("105");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task VG49_LockedUpstream_IsGenericInBoth_AndAiExclusionAppliesToMcpOnly(bool aiOnly)
    {
        const string generic = "此記錄目前不可修改";
        var c = await _rig.SetupAsync(lineTrace: true);
        var key = await _rig.DefineAsync(c);
        var status = await AddField(_rig.Admin, c.Src, "enum");
        async Task<long> Option(string label) => (await JsonOf(await _rig.Admin.PostAsJsonAsync($"{Base}/fields/{status.Id}/options",
            new { label = new Dictionary<string, string> { ["zh-TW"] = label }, color = (string?)null }))).GetProperty("id").GetInt64();
        var (open, closed) = (await Option("開立"), await Option("結案"));
        await ConversionQuantityRig.OkAsync(await _rig.Admin.PutAsJsonAsync($"{Base}/modules/{c.Src}/workflow", new
        {
            statusFieldId = status.Id, initialOptionId = open,
            states = new object[] { new { optionId = open }, new { optionId = closed, readOnly = true, locksDownstream = true } },
            transitions = new[] { new { from = open, to = closed, groupIds = Array.Empty<long>() }, new { from = closed, to = open, groupIds = Array.Empty<long>() } }
        }));
        var s = await _rig.NewSourceAsync(c, "PO-4902", 10);
        var target = await _rig.ConvertAsync(s, key, (s.LineId, 4));
        VisibilityTestKit.SetValue(_app, s.Id, status.Key, $"opt_{closed}");
        if (aiOnly) VisibilityTestKit.Db(_app, db => db.Set<Field>().Single(f => f.Id == status.Id).ExcludeFromAi = true);
        else VisibilityTestKit.HideField(_app, status.Id, Warehouse);
        EnsureUser(_app, Keeper, u => (u.IsDemoAccount, u.MustChangePassword) = (false, false));
        await using var mcp = await ConnectAsync(_app, IssueToken(_app, Keeper, McpScopes.Join([McpScopes.BusinessRead, McpScopes.BusinessWrite])).Raw);

        var http = await VisibilityTestKit.OutcomeAsync(await _rig.SetStatusAsync(c, target, c.Void, _rig.Keeper));
        if (aiOnly) http.Should().Contain("PO-4902");
        else http.Should().Contain(generic).And.NotContain("PO-4902").And.NotContain("TraceUpstreamLocked");

        var record = await _rig.GetAsync(target);
        var tool = await CallAsync(mcp, new
        {
            recordId = target, rowVersion = record.GetProperty("rowVersion").GetString(), idempotencyKey = "k-" + Guid.NewGuid().ToString("N"),
            values = new Dictionary<string, object> { [c.DstStatus] = $"opt_{c.Void}" }
        });
        tool.Should().Contain(generic).And.NotContain("PO-4902").And.NotContain("TraceUpstreamLocked").And.NotContain("上游");
    }
}

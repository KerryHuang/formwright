using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Dynamic.McpService.Writes;
using DynamicModules.Application.Dynamic.NotificationService;
using MediatR;

namespace DynamicModules.Application.Dynamic.McpService.Tools.Write;

/// <summary>
/// <c>mark_notifications_read</c>（#82 設計 D-06～D-08）：只標指定的幾則。一次最多幾則沿用政策 <c>mcp.maxRows</c>（重複的 id 算一個）；
/// 哪些 id 標得到由 <see cref="MarkNotificationsReadRequest"/> 的 handler 決定。
/// </summary>
public sealed class MarkNotificationsReadTool(ISender sender)
    : WriteTool(sender, "mark_notifications_read", McpTexts.MarkNotificationsReadSchema, McpTexts.MarkNotificationsReadDescription)
{
    private const string IdsArgument = "notificationIds";

    public override Task<McpPreview> PreviewAsync(McpToolCall call, CancellationToken ct) =>
        Check(call).Failure is { } failure ? Task.FromResult(McpPreview.Failed(failure)) : base.PreviewAsync(call, ct);

    protected override void Validate(McpArgs a) => ReadIds(a);

    /// <summary>高風險時的目標指紋：指定的幾則與各自的已讀狀態（預演後在畫面被讀掉要重新預演）。</summary>
    protected override async Task<McpWriteTarget> TargetAsync(McpArgs a, CancellationToken ct)
    {
        var ids = ReadIds(a);
        if (a.HasErrors) return McpWriteTarget.Failed(a.Invalid());
        var r = await Sender.Send(new GetNotificationStatesRequest(ids), ct);
        if (r is not { IsSuccess: true, Data: IReadOnlyList<NotificationState> states })
            return McpWriteTarget.Failed(Fail(r) with { TargetKind = McpWriteTargets.Notification, TargetId = Single(ids) });
        var text = string.Join(";", states.Select(s => $"{s.Id}:{s.Read}"));
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..32];
        return new McpWriteTarget("notification:" + hash, McpWriteTargets.Notification, Single(ids));
    }

    public override async Task<McpToolOutcome> RunAsync(McpToolCall call, CancellationToken ct)
    {
        var (ids, failure) = Check(call);
        if (failure is not null) return failure;
        var r = await Sender.Send(new MarkNotificationsReadRequest(ids), ct);
        return Done(r, null, McpWriteTargets.Notification, Single(ids));
    }

    /// <summary>參數結構與一次的上限。</summary>
    private static (IReadOnlyList<long> Ids, McpToolOutcome? Failure) Check(McpToolCall call)
    {
        var a = McpArgs.Of(call.Arguments);
        var ids = ReadIds(a);
        if (a.HasErrors) return (ids, a.Invalid());
        if (ids.Count <= call.Limits.MaxRows) return (ids, null);
        return (ids, McpToolOutcome.InvalidArguments(new Dictionary<string, MessageRef>
        {
            [IdsArgument] = McpMessages.TooManyNotificationIds(call.Limits.MaxRows),
        }));
    }

    /// <summary>
    /// 至少一個正整數；去重並排序（同一批 id 換順序重送仍是同一個請求）。原始陣列最多 <see cref="PagedRequest.MaxPagesSize"/> 項（含重複的；
    /// schema 的 maxItems，伺服器不另驗 schema，在這裡擋）。
    /// </summary>
    private static IReadOnlyList<long> ReadIds(McpArgs a)
    {
        var items = a.Array(IdsArgument);
        var ids = new SortedSet<long>();
        foreach (var e in items ?? [])
            if (e.ValueKind == JsonValueKind.Number && e.TryGetInt64(out var id) && id > 0) ids.Add(id);
            else a.Fail(IdsArgument);
        if (items is null || items.Count is 0 or > PagedRequest.MaxPagesSize) a.Fail(IdsArgument);
        return [.. ids];
    }

    private static string? Single(IReadOnlyList<long> ids) => ids.Count == 1 ? ids[0].ToString(CultureInfo.InvariantCulture) : null;
}

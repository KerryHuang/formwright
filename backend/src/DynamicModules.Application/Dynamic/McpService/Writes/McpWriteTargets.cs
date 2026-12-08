using System.Text.Json;
using DynamicModules.Application.Dynamic.ApprovalService;
using DynamicModules.Application.Dynamic.McpService.Design;
using DynamicModules.Application.Dynamic.McpService.Tools;
using DynamicModules.Application.Dynamic.NotificationService;
using DynamicModules.Application.Dynamic.RecordService.Commands.CreateRecord;
using DynamicModules.Application.Dynamic.RecordService.Commands.DeleteRecord;
using DynamicModules.Application.Dynamic.RecordService.Commands.UpdateRecord;
using DynamicModules.Application.Dynamic.TaskService;

namespace DynamicModules.Application.Dynamic.McpService.Writes;

/// <summary>
/// 寫入工具送的請求 → 稽核目標（mcp2a 計畫判斷 3）。純函式。回應可能是型別物件，也可能是冪等回放的 <see cref="JsonElement"/>，
/// 兩種都從序列化後的 <c>id</c> 讀。不認得的請求型別回 (null, null)。
/// </summary>
public static class McpWriteTargets
{
    public const string Record = "record", Task = "task", ApprovalInstance = "approvalInstance", ApprovalTask = "approvalTask",
        Notification = "notification";

    /// <summary>涵蓋的請求型別（架構測試據此檢查：不是稽核請求、不是確認請求、都是 <c>IIdempotentRequest</c>）。</summary>
    public static IReadOnlyList<Type> Covered { get; } =
    [
        typeof(CreateRecordRequest), typeof(UpdateRecordRequest), typeof(CreateTaskRequest), typeof(CreateRecordTaskRequest),
        typeof(CreateSubtaskRequest), typeof(UpdateTaskRequest), typeof(AddTaskCommentRequest), typeof(SubmitApprovalRequest),
        typeof(WithdrawApprovalRequest), typeof(DeleteRecordRequest), typeof(ApproveTaskRequest), typeof(RejectTaskRequest),
        typeof(MarkNotificationsReadRequest), typeof(McpDesignChangeRequest),
    ];

    public static (string? Kind, string? Id) Of(object request, object? data) => request switch
    {
        CreateRecordRequest => (Record, IdOf(data)),
        UpdateRecordRequest r => (Record, r.Id.ToString()),
        CreateTaskRequest or CreateRecordTaskRequest or CreateSubtaskRequest => (Task, IdOf(data)),
        UpdateTaskRequest r => (Task, r.Id.ToString()),
        AddTaskCommentRequest r => (Task, r.TaskId.ToString()),
        SubmitApprovalRequest r => (Record, r.RecordId.ToString()),
        WithdrawApprovalRequest r => (ApprovalInstance, r.InstanceId.ToString()),
        DeleteRecordRequest r => (Record, r.Id.ToString()),
        ApproveTaskRequest r => (ApprovalTask, r.TaskId.ToString()),
        RejectTaskRequest r => (ApprovalTask, r.TaskId.ToString()),
        // 多則時目標 id 留空，逐則 id 在稽核摘要
        MarkNotificationsReadRequest r => (Notification, r.Ids.Count == 1 ? r.Ids[0].ToString() : null),
        McpDesignChangeRequest r => Design(r.Tool, r.Arguments, data),
        _ => (null, null),
    };

    /// <summary>
    /// 設計寫入的目標（mcp3 設計 §7.1、§7.6）：修改類是迴圈偵測的那個設計物件（種類＋id 或模組代碼，取自參數，迴圈偵測與稽核同一份）；
    /// 新增類是新建出來的物件（回應的 <c>id</c>），檢視與報表的新增同樣。參數讀不到時退回所在模組或欄位。
    /// </summary>
    public static (string? Kind, string? Id) Design(string tool, JsonElement args, object? data)
    {
        var descriptor = Domain.Mcp.McpToolCatalog.Find(tool);
        if (descriptor?.LoopTargetArg is { } arg && ArgText(args, arg) is { } target) return (descriptor.LoopTargetKind, target);
        return tool switch
        {
            "add_block" => (Domain.Mcp.McpLoopTargets.Block, IdOf(data)),
            "add_field" => (Domain.Mcp.McpLoopTargets.Field, IdOf(data)),
            "add_option" => (Domain.Mcp.McpLoopTargets.Field, ArgText(args, "fieldId")),
            "save_view" => (Domain.Mcp.McpLoopTargets.View, IdOf(data)),
            "save_report" => (Domain.Mcp.McpLoopTargets.Report, IdOf(data)),
            _ => ArgText(args, "moduleKey") is { } key ? (Domain.Mcp.McpLoopTargets.Module, key) : (null, null),
        };
    }

    /// <summary>參數的字串或整數值；其他形狀回 null。</summary>
    public static string? ArgText(JsonElement args, string name)
    {
        if (args.ValueKind != JsonValueKind.Object || !args.TryGetProperty(name, out var v)) return null;
        return v.ValueKind switch
        {
            JsonValueKind.String => v.GetString(),
            JsonValueKind.Number when v.TryGetInt64(out var n) => n.ToString(System.Globalization.CultureInfo.InvariantCulture),
            _ => null,
        };
    }

    /// <summary>回應的 <c>id</c>（數字或字串）；讀不到回 null。</summary>
    public static string? IdOf(object? data)
    {
        if (data is null) return null;
        var e = data is JsonElement j ? j : JsonSerializer.SerializeToElement(data, data.GetType(), McpResultFormatter.Json);
        if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty("id", out var id)) return null;
        return id.ValueKind switch
        {
            JsonValueKind.Number => id.GetRawText(),
            JsonValueKind.String => id.GetString(),
            _ => null,
        };
    }
}

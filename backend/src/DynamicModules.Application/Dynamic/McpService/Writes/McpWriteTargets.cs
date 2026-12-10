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

    /// <summary>
    /// 設計寫入「新增」成功列的原因碼（codex 審查 R7）：迴圈計數只算沒有原因碼的成功列，新增不計次（mcp3 設計 §7.6「新增類不偵測」）。
    /// </summary>
    public const string Created = "created";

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
    /// 新增類是新建出來的物件（回應的 <c>id</c>；選項也是，R7），檢視與報表的新增同樣。參數讀不到時退回所在模組。
    /// </summary>
    public static (string? Kind, string? Id) Design(string tool, JsonElement args, object? data)
    {
        var descriptor = Domain.Mcp.McpToolCatalog.Find(tool);
        if (descriptor?.LoopTargetArg is { } arg && ArgText(args, arg) is { } target) return (descriptor.LoopTargetKind, target);
        return tool switch
        {
            "add_block" => (Domain.Mcp.McpLoopTargets.Block, IdOf(data)),
            "add_field" => (Domain.Mcp.McpLoopTargets.Field, IdOf(data)),
            "add_option" => (Domain.Mcp.McpLoopTargets.Option, IdOf(data)),
            "save_view" => (Domain.Mcp.McpLoopTargets.View, IdOf(data)),
            "save_report" => (Domain.Mcp.McpLoopTargets.Report, IdOf(data)),
            // 整份定義（mcp3c）：只有一個模組時目標是它的代碼；多個時 id 留空（同多則通知），逐個模組在子稽核列
            "create_modules_from_definition" => (Domain.Mcp.McpLoopTargets.Module, DefinitionModuleKey(args)),
            // 刪欄位（mcp3d）：目標是被刪的欄位；刪模組照下面的 moduleKey
            "delete_field" => (Domain.Mcp.McpLoopTargets.Field, ArgText(args, "fieldId")),
            _ => ArgText(args, "moduleKey") is { } key ? (Domain.Mcp.McpLoopTargets.Module, key) : (null, null),
        };
    }

    /// <summary>設計寫入的新增類：新增區塊、欄位、選項、整份定義建模組，以及沒帶 id 的檢視與報表（成功列記 <see cref="Created"/>）。</summary>
    public static bool IsDesignCreation(object request) => request is McpDesignChangeRequest r
        && (r.Tool is "add_block" or "add_field" or "add_option" or "create_modules_from_definition"
            || (r.Tool is "save_view" or "save_report" && Domain.Mcp.McpToolCatalog.Find(r.Tool)?.LoopTargetArg is { } arg && ArgText(r.Arguments, arg) is null));

    /// <summary>迴圈目標：記錄與多數設計物件是正整數 id，模組與規則組是模組代碼；工具沒有迴圈參數或沒帶回 null（不偵測）。執行器的預檢與外殼的鎖內重查共用。</summary>
    public static string? LoopTarget(Domain.Mcp.McpToolDescriptor tool, JsonElement args)
    {
        if (tool.LoopTargetArg is not { } arg || args.ValueKind != JsonValueKind.Object || !args.TryGetProperty(arg, out var v)) return null;
        if (Domain.Mcp.McpLoopTargets.IsKeyed(tool.LoopTargetKind)) return v.ValueKind == JsonValueKind.String && v.GetString() is { Length: > 0 } key ? key : null;
        return v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var id) && id >= 1
            ? id.ToString(System.Globalization.CultureInfo.InvariantCulture) : null;
    }

    /// <summary>整份定義只有一個模組時的模組代碼（<c>definition.modules[0].key</c>）；多個、或形狀不對回 null。</summary>
    private static string? DefinitionModuleKey(JsonElement args) =>
        args.ValueKind == JsonValueKind.Object && args.TryGetProperty("definition", out var d) && d.ValueKind == JsonValueKind.Object
        && d.TryGetProperty("modules", out var m) && m is { ValueKind: JsonValueKind.Array } && m.GetArrayLength() == 1
            ? ArgText(m[0], "key") : null;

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

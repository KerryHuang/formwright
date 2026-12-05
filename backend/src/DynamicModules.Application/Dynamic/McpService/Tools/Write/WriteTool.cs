using DynamicModules.Application.Common;
using DynamicModules.Application.Dynamic.McpService.Writes;
using DynamicModules.Application.Dynamic.RecordService.Data;
using DynamicModules.Application.Dynamic.RecordService.Queries.GetRecord;
using DynamicModules.Application.Dynamic.SchemaService.Data;
using DynamicModules.Application.Dynamic.SchemaService.Queries.GetModuleSchema;
using DynamicModules.Application.Dynamic.TaskService;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Mcp;
using MediatR;

namespace DynamicModules.Application.Dynamic.McpService.Tools.Write;

/// <summary>
/// 一般寫入工具的共用基底（mcp2a 計畫判斷 2、5、7、16）。工具只送既有 request、從白名單參數逐欄組請求；權限與實際忽略哪些欄位
/// 全由既有 handler 決定。<c>idempotencyKey</c> 的驗證、上膛與稽核在執行器與 <c>McpWriteAuditBehavior</c>，工具不碰。
/// 成功結果的 <c>data</c> 是 handler 的 <c>Data</c> 原樣（冪等回放時是 <c>JsonElement</c>，不轉型）。
/// </summary>
public abstract class WriteTool(ISender sender, string name, string schema, string description) : IMcpTool
{
    protected ISender Sender => sender;
    public McpToolDescriptor Descriptor { get; } = McpToolCatalog.Find(name)!;
    /// <summary>每個寫入工具都多一個選填的 <c>confirmationCode</c>（mcp2b：管理員可以把任何寫入工具設成高風險，schema 不隨政策變）。</summary>
    public string InputSchemaJson { get; } = WithConfirmationCode(schema);
    public string Description { get; } = description + McpTexts.HighRiskNote;
    public abstract Task<McpToolOutcome> RunAsync(McpToolCall call, CancellationToken ct);
    public bool UsesWritePath => true;

    /// <summary>
    /// 被管理員設成高風險時的預演（mcp2b）：沒有專屬預演的寫入工具，預演就是這次要送的參數（AI 自己送的內容，不含系統資料）；
    /// 目標版本是 <see cref="TargetAsync"/> 讀到的目標指紋（審查 R5），確認時在交易內重讀比對，目標有變就要重新預演。刪除與簽核覆寫成專屬預演。
    /// </summary>
    public virtual async Task<McpPreview> PreviewAsync(McpToolCall call, CancellationToken ct)
    {
        // 參數結構先照執行時的同一份解析驗過（第二次複審 N6）：錯的參數回 invalid_arguments，不讓摘要呈現在型別不對的節點上丟例外
        var parsed = McpArgs.Of(call.Arguments);
        Validate(parsed);
        if (parsed.HasErrors) return McpPreview.Failed(parsed.Invalid());
        var target = await TargetAsync(McpArgs.Of(call.Arguments), ct);
        if (target.Failure is { } failure) return McpPreview.Failed(failure);
        // 摘要由伺服器排（審查 R6）：先目標、再全部參數；物件的鍵依 Ordinal 排序，不照 AI 送來的順序
        var arguments = Canonical(WithoutKey(call.Arguments));
        var descriptive = arguments is System.Text.Json.Nodes.JsonObject o ? await PresentAsync(o, target, ct) : null;
        return new McpPreview(new
        {
            tool = Descriptor.Name,
            target = target.Kind is null ? null : new { kind = target.Kind, id = target.Id },
            arguments,
        }, target.Version, target.Kind, target.Id, Descriptive: descriptive);
    }

    /// <summary>預演前的參數結構驗證：子類別用和 <see cref="RunAsync"/> 同一份解析記錯誤；預設不驗（目標讀取時會驗它要的參數）。</summary>
    protected virtual void Validate(McpArgs a) { }

    /// <summary>
    /// 預演摘要的呈現（複審 N3）：把 <paramref name="arguments"/> 裡有執行意義的值換成正式寫入的正規化形式（就地改），回對話框可以截短的描述性文字位置
    /// （見 <see cref="McpPreview.Descriptive"/>）。預設沒有描述性文字：長字串一律不發對話框。
    /// </summary>
    protected virtual Task<IReadOnlySet<string>?> PresentAsync(System.Text.Json.Nodes.JsonObject arguments, McpWriteTarget target, CancellationToken ct) =>
        Task.FromResult<IReadOnlySet<string>?>(null);

    /// <summary>描述性文字的頂層參數（任務標題、說明、留言、簽核意見）。</summary>
    protected static Task<IReadOnlySet<string>?> TextArguments(params string[] names) =>
        Task.FromResult<IReadOnlySet<string>?>(names.Select(n => McpSummaryPath.Of("arguments", n)).ToHashSet(StringComparer.Ordinal));

    /// <summary>
    /// 記錄寫入的 <c>values</c> 與明細列 <c>details.&lt;明細&gt;[].values</c>：依 describe_module 同一份 schema 判斷欄位型別——文字欄位是描述性的；
    /// 參照欄位照寫入的規則（<see cref="Domain.FieldTypes.Handlers.ReferenceHandler.Coerce"/>）轉成實際的 id；其他（含 schema 沒有的鍵）不截短。
    /// schema 讀不到時沒有描述性文字。
    /// </summary>
    protected async Task<IReadOnlySet<string>?> RecordValuesAsync(string? moduleKey, System.Text.Json.Nodes.JsonObject arguments, CancellationToken ct)
    {
        if (moduleKey is null) return null;
        var r = await Sender.Send(new GetModuleSchemaRequest(moduleKey), ct);
        if (!r.IsSuccess || r.Data is not ModuleSchemaResponse schema) return null;
        var descriptive = new HashSet<string>(StringComparer.Ordinal);
        Present(arguments["values"] as System.Text.Json.Nodes.JsonObject, schema.Blocks.SelectMany(b => b.Fields), McpSummaryPath.Of("arguments", "values"), descriptive);
        if (arguments["details"] is System.Text.Json.Nodes.JsonObject details)
            foreach (var d in schema.Details ?? [])
                if (details[d.ModuleKey] is System.Text.Json.Nodes.JsonArray rows)
                    foreach (var row in rows)
                        Present(row is System.Text.Json.Nodes.JsonObject o ? o["values"] as System.Text.Json.Nodes.JsonObject : null, d.Fields,
                            McpSummaryPath.Key(McpSummaryPath.Item(McpSummaryPath.Of("arguments", "details", d.ModuleKey)), "values"), descriptive);
        return descriptive;
    }

    private static readonly HashSet<FieldType> DescriptiveTypes = [FieldType.Text, FieldType.Textarea];

    private static void Present(System.Text.Json.Nodes.JsonObject? values, IEnumerable<SchemaField> fields, string path, HashSet<string> descriptive)
    {
        if (values is null) return;
        foreach (var f in fields)
        {
            if (!values.TryGetPropertyValue(f.Key, out var v) || v is null) continue;
            if (DescriptiveTypes.Contains(f.Type)) descriptive.Add(McpSummaryPath.Key(path, f.Key));
            else if (f.Type == FieldType.Reference)
                values[f.Key] = System.Text.Json.JsonSerializer.SerializeToNode(
                    Domain.FieldTypes.Handlers.ReferenceHandler.Coerce(System.Text.Json.JsonSerializer.SerializeToElement(v), f.Config.RefTarget));
        }
    }

    private static System.Text.Json.Nodes.JsonNode? Canonical(System.Text.Json.Nodes.JsonNode? node) => node switch
    {
        System.Text.Json.Nodes.JsonObject o => new System.Text.Json.Nodes.JsonObject(o.OrderBy(p => p.Key, StringComparer.Ordinal)
            .Select(p => KeyValuePair.Create(p.Key, Canonical(p.Value?.DeepClone())))),
        System.Text.Json.Nodes.JsonArray a => new System.Text.Json.Nodes.JsonArray(a.Select(x => Canonical(x?.DeepClone())).ToArray()),
        _ => node?.DeepClone(),
    };

    /// <summary>
    /// 這次寫入的既存目標現在的指紋：改記錄是記錄版本，改任務與留言是任務版本加子任務集合；新增類回 <see cref="McpWriteTarget.None"/>。
    /// 參數不對或讀不到目標（不存在、看不到）回失敗，預演不建確認碼。
    /// </summary>
    protected abstract Task<McpWriteTarget> TargetAsync(McpArgs a, CancellationToken ct);

    /// <summary>記錄目標：經 <see cref="GetRecordRequest"/>（同畫面的讀取權限），指紋是記錄版本。</summary>
    protected async Task<McpWriteTarget> RecordTargetAsync(McpArgs a, string arg, CancellationToken ct)
    {
        var id = a.Long(arg, required: true);
        if (a.HasErrors) return McpWriteTarget.Failed(a.Invalid());
        var target = id!.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var r = await Sender.Send(new GetRecordRequest(id.Value), ct);
        return r is { IsSuccess: true, Data: DynamicRecordResponse record }
            ? new McpWriteTarget("record:" + record.RowVersion, McpWriteTargets.Record, target, ModuleKey: record.ModuleKey)
            : McpWriteTarget.Failed(Fail(r) with { TargetKind = McpWriteTargets.Record, TargetId = target });
    }

    /// <summary>
    /// 任務目標：經 <see cref="GetTaskRequest"/>，指紋是任務版本加子任務集合（看得到的子任務 id、版本、狀態，與全部子任務的完成／取消／總數）
    /// 的雜湊——連動會改到子任務，預演後多了子任務或子任務改狀態都要重新預演。
    /// </summary>
    protected async Task<McpWriteTarget> TaskTargetAsync(McpArgs a, CancellationToken ct)
    {
        var id = a.Long("taskId", required: true);
        if (a.HasErrors) return McpWriteTarget.Failed(a.Invalid());
        var target = id!.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var r = await Sender.Send(new GetTaskRequest(id.Value), ct);
        if (r is not { IsSuccess: true, Data: TaskDetailResponse task })
            return McpWriteTarget.Failed(Fail(r) with { TargetKind = McpWriteTargets.Task, TargetId = target });
        var children = string.Join(";", task.Subtasks.OrderBy(c => c.Id).Select(c => $"{c.Id}:{c.Version}:{c.Status}"));
        var progress = task.Progress is { } p ? $"{p.Done}/{p.Cancelled}/{p.Total}" : "-";
        var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(progress + "|" + children)))[..32];
        return new McpWriteTarget($"task:{task.Version}|{hash}", McpWriteTargets.Task, target);
    }

    private static System.Text.Json.Nodes.JsonNode? WithoutKey(System.Text.Json.JsonElement args)
    {
        var node = System.Text.Json.Nodes.JsonNode.Parse(args.GetRawText());
        if (node is System.Text.Json.Nodes.JsonObject o) o.Remove(McpArgs.IdempotencyKey);
        return node;
    }

    /// <summary>s2g4 C-07：確認過的警告鍵（執行器在呼叫工具前放進 <see cref="Common.WriteAcknowledgement"/>）。</summary>
    public const string AcknowledgeArg = "acknowledge";

    private static string WithConfirmationCode(string schema)
    {
        var root = System.Text.Json.Nodes.JsonNode.Parse(schema)!.AsObject();
        root["properties"]!.AsObject()[Confirmations.McpConfirmationArgs.Code] = System.Text.Json.Nodes.JsonNode.Parse(McpTexts.ConfirmationCodePropertyJson);
        root["properties"]!.AsObject()[AcknowledgeArg] = System.Text.Json.Nodes.JsonNode.Parse(McpTexts.AcknowledgePropertyJson);
        return root.ToJsonString();
    }

    /// <summary>不能由寫入改值的欄位型別（計算欄位）。</summary>
    private static readonly HashSet<FieldType> Computed = [FieldType.Formula, FieldType.Rollup, FieldType.AutoNumber];

    /// <summary>
    /// <c>meta.ignoredFields</c>（判斷 7）：這次送了、但依 describe_module 的 schema 不可寫的表頭欄位 key，依 Ordinal 排序、不分原因
    /// （不存在、被遮、隱藏、唯讀、計算欄位一律同樣呈現，AI 無法藉此確認被遮欄位存在，D1）。schema 讀不到時回 null（meta 省略），
    /// 寫入照送。清單只是提示：值照原樣送給寫入請求，實際忽略由 <c>RecordValueProcessor</c> 決定。明細列不計入（已知限制）。
    /// </summary>
    protected async Task<IReadOnlyList<string>?> IgnoredFieldsAsync(string moduleKey, IEnumerable<string> keys, CancellationToken ct)
    {
        var r = await Sender.Send(new GetModuleSchemaRequest(moduleKey), ct);
        if (!r.IsSuccess || r.Data is not ModuleSchemaResponse schema) return null;
        var writable = schema.Blocks.SelectMany(b => b.Fields)
            .Where(f => !f.Config.ReadOnly && !Computed.Contains(f.Type))
            .Select(f => f.Key).ToHashSet(StringComparer.Ordinal);
        return keys.Where(k => !writable.Contains(k)).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
    }

    /// <summary>寫入請求的結果：成功時 <c>data</c> 原樣、<c>meta.ignoredFields</c>（算得出時）；失敗交給執行器對照錯誤代碼。</summary>
    protected static McpToolOutcome Done(ServiceResult r, IReadOnlyList<string>? ignoredFields, string targetKind, string? targetId) =>
        r.IsSuccess
            ? McpToolOutcome.Ok(r.Data, new { ignoredFields }) with { TargetKind = targetKind, TargetId = targetId, ResultCount = 1 }
            : Fail(r) with { TargetKind = targetKind, TargetId = targetId };

    protected static McpToolOutcome Fail(ServiceResult r) => McpToolOutcome.From(r);
}

/// <summary>
/// 寫入工具的目標指紋（審查 R5）：<see cref="Version"/> 存進確認列、確認時在交易內重讀比對。<see cref="None"/> 是新增類工具明確的「沒有既存目標」；
/// <c>request:</c> 開頭的是請求本身帶版本、handler 依現值比對（找不到可在預演時重讀目標的唯讀請求）。
/// <see cref="ModuleKey"/> 是記錄目標所屬的模組（預演摘要依它的 schema 呈現，複審 N3）。
/// </summary>
public sealed record McpWriteTarget(string Version, string? Kind = null, string? Id = null, McpToolOutcome? Failure = null, string? ModuleKey = null)
{
    public static McpWriteTarget None { get; } = new("none");
    public static McpWriteTarget Failed(McpToolOutcome failure) => new("", Failure: failure);
}

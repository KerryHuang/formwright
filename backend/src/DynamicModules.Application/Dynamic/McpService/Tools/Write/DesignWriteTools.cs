using DynamicModules.Application.Common;
using DynamicModules.Application.Dynamic.McpService.Design;
using DynamicModules.Application.Dynamic.McpService.Writes;
using MediatR;

namespace DynamicModules.Application.Dynamic.McpService.Tools.Write;

// mcp3b 逐項設計寫入工具（mcp3 設計 §7.8；範圍 design.write）。工具只驗參數、送冪等外殼 McpDesignChangeRequest；
// 版本比對、AI 看不到的欄位、影響既有資料、權限都在外殼的命令與既有設計器 behavior／handler（工具只依賴 ISender，T4）。

/// <summary>設計寫入工具的共用基底：參數照 <see cref="McpDesignArgs"/> 驗，送 <see cref="McpDesignChangeRequest"/>。</summary>
public abstract class DesignWriteTool(ISender sender, string name, string schema, string description, Func<McpArgs, object?> parse)
    : WriteTool(sender, name, schema, description + McpTexts.DesignWriteNote)
{
    protected override void Validate(McpArgs a) => parse(a);

    /// <summary>
    /// 被管理員設成高風險時的目標指紋：修改類是參數帶的 <c>moduleVersion</c>（外殼在交易內比對現在的版本，<c>request:</c> 開頭，同簽核的寫法）；
    /// 新增類沒有既存目標。種類與 id 和稽核、迴圈偵測同一份（<see cref="McpWriteTargets.Design"/>）。
    /// </summary>
    protected override Task<McpWriteTarget> TargetAsync(McpArgs a, CancellationToken ct)
    {
        parse(a);
        if (a.HasErrors) return Task.FromResult(McpWriteTarget.Failed(a.Invalid()));
        var args = a.Raw;
        var (kind, id) = McpWriteTargets.Design(Descriptor.Name, args, null);
        var version = McpWriteTargets.ArgText(args, McpDesignArgs.ModuleVersion);
        return Task.FromResult(new McpWriteTarget(version is null ? McpWriteTarget.None.Version : "request:" + version, kind, id));
    }

    public override Task<McpToolOutcome> RunAsync(McpToolCall call, CancellationToken ct) => SendAsync(call, null, ct);

    /// <param name="refused">執行前的檢查已經拒絕的結果（<see cref="McpDesignChangeRequest.Refused"/>）；沒有就是 null。</param>
    protected async Task<McpToolOutcome> SendAsync(McpToolCall call, ServiceResult? refused, CancellationToken ct)
    {
        var a = McpArgs.Of(call.Arguments);
        parse(a);
        if (a.HasErrors) return a.Invalid();
        var r = await Sender.Send(new McpDesignChangeRequest(Descriptor.Name, call.Arguments) { Refused = refused }, ct);
        var (kind, id) = McpWriteTargets.Design(Descriptor.Name, call.Arguments, r.IsSuccess ? r.Data : null);
        if (r.IsSuccess) return McpToolOutcome.Ok(r.Data) with { TargetKind = kind, TargetId = id, ResultCount = 1 };
        // 影響既有資料（§7.3 (3)、§11）：fields 帶 code、kind、count，AI 據此停下來請使用者處理
        if (r is { IsConflict: true, Code: McpDesignResults.AffectsExistingData, Params: FieldService.DesignImpact impact })
            return McpToolOutcome.Error(McpErrorCodes.Conflict, McpMessages.AffectsExistingData(impact.Kind, impact.Count),
                new Dictionary<string, MessageRef>(StringComparer.Ordinal)
                {
                    ["code"] = MessageRef.Literal(McpDesignResults.AffectsExistingData), ["kind"] = MessageRef.Literal(impact.Kind),
                    ["count"] = MessageRef.Literal(impact.Count.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                }) with { TargetKind = kind, TargetId = id };
        if (DeleteBlocked(r) is { } blocked) return blocked with { TargetKind = kind, TargetId = id };
        if (r is { IsConflict: true, Code: McpErrorCodes.WriteLoop, Params: McpDesignResults.LoopHit loop })
            return McpToolOutcome.Error(McpErrorCodes.WriteLoop, McpMessages.DesignWriteLoop(loop.Count, loop.Minutes)) with { TargetKind = kind, TargetId = id };
        return Fail(r) with { TargetKind = kind, TargetId = id };
    }

    /// <summary>
    /// 刪除被擋（mcp3d，§7.7、§11）：conflict，訊息照 <c>DeleteMessages.Blocked</c>，<c>fields.blockers</c> 是擋下項目的 JSON 陣列
    /// （種類、所在模組、id、名稱、筆數），AI 據此告訴使用者先處理什麼；呼叫者看不到的來源已由刪除預演遮罩成不帶名稱與 id 的一條（審查 r1 M2）。
    /// 不是刪除被擋回 null。
    /// </summary>
    protected static McpToolOutcome? DeleteBlocked(ServiceResult r) =>
        r is { IsConflict: true, Code: McpDesignResults.DeleteBlockedCode, Data: DeleteService.Data.DeleteCheckResponse check }
            ? McpToolOutcome.Error(McpErrorCodes.Conflict, MessageRef.Literal(DeleteService.DeleteMessages.Blocked),
                new Dictionary<string, MessageRef>(StringComparer.Ordinal)
                {
                    ["blockers"] = MessageRef.Literal(System.Text.Json.JsonSerializer.Serialize(check.Blockers, McpResultFormatter.Json)),
                })
            : null;
}

public sealed class UpdateModuleTool(ISender sender)
    : DesignWriteTool(sender, "update_module", McpTexts.UpdateModuleSchema, McpTexts.UpdateModuleDescription, McpDesignArgs.UpdateModule);

public sealed class AddBlockTool(ISender sender)
    : DesignWriteTool(sender, "add_block", McpTexts.AddBlockSchema, McpTexts.AddBlockDescription, McpDesignArgs.AddBlock);

public sealed class UpdateBlockTool(ISender sender)
    : DesignWriteTool(sender, "update_block", McpTexts.UpdateBlockSchema, McpTexts.UpdateBlockDescription, McpDesignArgs.UpdateBlock);

public sealed class AddFieldTool(ISender sender)
    : DesignWriteTool(sender, "add_field", McpTexts.AddFieldSchema, McpTexts.AddFieldDescription, McpDesignArgs.AddField);

public sealed class UpdateFieldTool(ISender sender)
    : DesignWriteTool(sender, "update_field", McpTexts.UpdateFieldSchema, McpTexts.UpdateFieldDescription, McpDesignArgs.UpdateField);

public sealed class SetFieldStatusTool(ISender sender)
    : DesignWriteTool(sender, "set_field_status", McpTexts.SetFieldStatusSchema, McpTexts.SetFieldStatusDescription, McpDesignArgs.SetFieldStatus);

public sealed class ReorderFieldsTool(ISender sender)
    : DesignWriteTool(sender, "reorder_fields", McpTexts.ReorderFieldsSchema, McpTexts.ReorderFieldsDescription, McpDesignArgs.ReorderFields);

public sealed class AddOptionTool(ISender sender)
    : DesignWriteTool(sender, "add_option", McpTexts.AddOptionSchema, McpTexts.AddOptionDescription, McpDesignArgs.AddOption);

public sealed class UpdateOptionTool(ISender sender)
    : DesignWriteTool(sender, "update_option", McpTexts.UpdateOptionSchema, McpTexts.UpdateOptionDescription, McpDesignArgs.UpdateOption);

public sealed class SaveRulesTool(ISender sender)
    : DesignWriteTool(sender, "save_rules", McpTexts.SaveRulesSchema, McpTexts.SaveRulesDescription, McpDesignArgs.SaveRules);

public sealed class SaveViewTool(ISender sender)
    : DesignWriteTool(sender, "save_view", McpTexts.SaveViewSchema, McpTexts.SaveViewDescription, McpDesignArgs.SaveView);

public sealed class SaveReportTool(ISender sender)
    : DesignWriteTool(sender, "save_report", McpTexts.SaveReportSchema, McpTexts.SaveReportDescription, McpDesignArgs.SaveReport);

/// <summary>
/// <c>create_modules_from_definition</c>（mcp3c，§7.2）：整份定義一次建成草稿。新增類，不偵測迴圈、成功列記 <c>created</c>（§7.6、I-12）；
/// 被管理員設成高風險時沒有既存目標可比對。
/// </summary>
public sealed class CreateModulesFromDefinitionTool(ISender sender)
    : DesignWriteTool(sender, "create_modules_from_definition", McpTexts.CreateModulesFromDefinitionSchema, McpTexts.CreateModulesFromDefinitionDescription,
        McpDefinitionArgs.Parse)
{
    /// <summary>執行前先跑含試算的完整解析（審查 r3 S2：試算在設計上限檢查之後）；通過才交給共用流程送出。
    /// 試算被拒（#275）仍送外殼、帶著拒絕結果：同 key 回放與確認碼照原本的順序先處理，輪到執行時直接回拒絕、不寫入。</summary>
    public override async Task<McpToolOutcome> RunAsync(McpToolCall call, CancellationToken ct)
    {
        var a = McpArgs.Of(call.Arguments);
        var parsed = await McpDefinitionArgs.ParseAsync(a, Sender, ct);
        return a.HasErrors ? a.Invalid() : await SendAsync(call, parsed.Refused, ct);
    }
}

/// <summary>
/// <c>delete_field</c>、<c>delete_module</c> 共用（mcp3d，§7.7）：地板，一律高風險。預演送 <see cref="McpDesignDeletePreviewRequest"/>
/// （設計器刪除權、版本、AI 看不到的欄位、刪除前檢查）：被擋回 conflict 帶 <c>blockers</c>、不建確認碼；可刪回伺服器產生的摘要
/// （目標、將永久清除的筆數、「刪除後無法復原」）與目標版本。確認後照共用流程送外殼，外殼的命令在交易內重跑預演再送既有刪除請求。
/// </summary>
public abstract class DesignDeleteTool(ISender sender, string name, string schema, string description, Func<McpArgs, object?> parse)
    : DesignWriteTool(sender, name, schema, description, parse)
{
    public override async Task<McpPreview> PreviewAsync(McpToolCall call, CancellationToken ct)
    {
        var a = McpArgs.Of(call.Arguments);
        Validate(a);
        if (a.HasErrors) return McpPreview.Failed(a.Invalid());
        var (kind, id) = McpWriteTargets.Design(Descriptor.Name, call.Arguments, null);
        var r = await Sender.Send(new McpDesignDeletePreviewRequest(Descriptor.Name, call.Arguments), ct);
        if (r is not { IsSuccess: true, Data: McpDeletePreview p })
            return McpPreview.Failed((DeleteBlocked(r) ?? Fail(r)) with { TargetKind = kind, TargetId = id });
        // 摘要由伺服器產生（不照 AI 送的參數）：名稱與標籤是描述性文字，對話框可以截短；id、代碼、筆數不截
        object target = p.FieldId is { } fieldId
            ? new { kind = p.Kind, moduleKey = p.ModuleKey, moduleName = p.ModuleName, fieldId, fieldLabel = p.FieldLabel }
            : new { kind = p.Kind, moduleKey = p.ModuleKey, moduleName = p.ModuleName };
        var purge = p.Check.Purge;
        return new McpPreview(new
            {
                tool = Descriptor.Name, target,
                purge = new { records = purge.Records, indexRows = purge.IndexRows, historyRows = purge.HistoryRows },
            }, p.Fingerprint, kind, id, Notice: McpMessages.DeleteIrreversible,
            Descriptive: new HashSet<string>(StringComparer.Ordinal)
            {
                McpSummaryPath.Of("target", "moduleName"), McpSummaryPath.Of("target", "fieldLabel"),
            });
    }
}

public sealed class DeleteFieldTool(ISender sender)
    : DesignDeleteTool(sender, "delete_field", McpTexts.DeleteFieldSchema, McpTexts.DeleteFieldDescription, McpDesignArgs.DeleteField);

public sealed class DeleteModuleTool(ISender sender)
    : DesignDeleteTool(sender, "delete_module", McpTexts.DeleteModuleSchema, McpTexts.DeleteModuleDescription, McpDesignArgs.DeleteModule);

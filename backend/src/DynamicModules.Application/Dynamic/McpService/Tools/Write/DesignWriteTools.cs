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

    public override async Task<McpToolOutcome> RunAsync(McpToolCall call, CancellationToken ct)
    {
        var a = McpArgs.Of(call.Arguments);
        parse(a);
        if (a.HasErrors) return a.Invalid();
        var r = await Sender.Send(new McpDesignChangeRequest(Descriptor.Name, call.Arguments), ct);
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
        if (r is { IsConflict: true, Code: McpErrorCodes.WriteLoop, Params: McpDesignResults.LoopHit loop })
            return McpToolOutcome.Error(McpErrorCodes.WriteLoop, McpMessages.DesignWriteLoop(loop.Count, loop.Minutes)) with { TargetKind = kind, TargetId = id };
        return Fail(r) with { TargetKind = kind, TargetId = id };
    }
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
    /// <summary>執行前先跑含試算的完整解析（審查 r3 S2：試算在設計上限檢查之後）；通過才交給共用流程送出。</summary>
    public override async Task<McpToolOutcome> RunAsync(McpToolCall call, CancellationToken ct)
    {
        var a = McpArgs.Of(call.Arguments);
        return await McpDefinitionArgs.ParseAsync(a, Sender, ct) is null ? a.Invalid() : await base.RunAsync(call, ct);
    }
}

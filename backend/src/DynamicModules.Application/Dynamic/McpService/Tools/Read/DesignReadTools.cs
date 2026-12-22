using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Dynamic.AppService.Data;
using DynamicModules.Application.Dynamic.AppService.Queries;
using DynamicModules.Application.Dynamic.ApprovalService;
using DynamicModules.Application.Dynamic.CheckService;
using DynamicModules.Application.Dynamic.ConversionService.Data;
using DynamicModules.Application.Dynamic.ConversionService.Queries.GetConversions;
using DynamicModules.Application.Dynamic.EventService;
using DynamicModules.Application.Dynamic.McpService.Design;
using DynamicModules.Application.Dynamic.ModuleService.Data;
using DynamicModules.Application.Dynamic.ModuleService.Queries.GetModule;
using DynamicModules.Application.Dynamic.ModuleService.Queries.GetModules;
using DynamicModules.Application.Dynamic.PermissionService.Data;
using DynamicModules.Application.Dynamic.PermissionService.Queries.GetGroups;
using DynamicModules.Application.Dynamic.PermissionService.Queries.GetModulePermissions;
using DynamicModules.Application.Dynamic.PrintService;
using DynamicModules.Application.Dynamic.RuleService.Queries.GetRules;
using DynamicModules.Application.Dynamic.TaskRuleService;
using DynamicModules.Application.Dynamic.ViewService.Queries.GetViews;
using DynamicModules.Application.Dynamic.WorkflowService.Queries.GetWorkflow;
using DynamicModules.Domain.ValueObjects;
using MediatR;

namespace DynamicModules.Application.Dynamic.McpService.Tools.Read;

// 設計讀取工具（mcp3a，mcp3 設計 §7.8；範圍 design.read）。全部只送既有的設計器查詢，權限照各請求原本的宣告（IDesignerRequest、
// ISystemAdminRequest、報表與檢視 handler 自己的規則），工具不另判斷。任何設計工具都不回記錄值（§14.1 U-04）。

/// <summary>狀態與種類的列舉名稱轉 camelCase（<c>Draft</c> → <c>draft</c>），和其他工具的 JSON 一致。</summary>
internal static class DesignText
{
    public static string Camel(string value) => JsonNamingPolicy.CamelCase.ConvertName(value);
}

/// <summary><c>list_design_modules</c>：設計器看得到的全部模組（含草稿、停用、關閉），帶 <c>version</c> 給之後的修改比對。</summary>
public sealed class ListDesignModulesTool(ISender sender)
    : ReadTool(sender, "list_design_modules", McpTexts.NoArgumentsSchema, McpTexts.ListDesignModulesDescription)
{
    public override async Task<McpToolOutcome> RunAsync(McpToolCall call, CancellationToken ct)
    {
        var r = await Sender.Send(new GetModulesRequest(), ct);
        if (!r.IsSuccess) return Fail(r);
        var items = ((IEnumerable<ModuleResponse>)r.Data!).Select(m => new
        {
            key = m.Key, name = m.Name, status = DesignText.Camel(m.Status), kind = m.Kind, detailOf = m.DetailOf, app = m.AppName, version = m.Version,
        }).ToList();
        return McpToolOutcome.Ok(items) with { ResultCount = items.Count };
    }
}

/// <summary>
/// <c>describe_module_design</c>（T-13）：模組設定與 <c>version</c> 一律回；其餘依 <c>include</c> 分段，出廠 <c>fields</c>、<c>rules</c>、<c>views</c>。
/// 欄位帶 <c>excludeFromAi</c> 與 <c>aiMasked</c>（AI 看不到值：標了「不提供給 AI」或依賴它的公式、彙總）；放不下回 <c>result_too_large</c> 加分段提示。
/// 某一段的查詢被拒或找不到（例如沒有這個模組的資料讀取權時，檢視讀不到；明細模組沒有自己的檢視）時，那段不回、列在 <c>meta.unavailable</c>，其他段照回；
/// 沒有狀態流程時 <c>workflow</c> 是 null。
/// </summary>
public sealed class DescribeModuleDesignTool(ISender sender)
    : ReadTool(sender, "describe_module_design", McpTexts.DescribeModuleDesignSchema, McpTexts.DescribeModuleDesignDescription)
{
    public const string Fields = "fields", Rules = "rules", Views = "views", Workflow = "workflow", Flows = "flows", Permissions = "permissions";

    /// <summary>分段（寫死清單：技術限制，§17）；出廠前三項。</summary>
    public static readonly string[] Sections = [Fields, Rules, Views, Workflow, Flows, Permissions];

    private static readonly string[] DefaultSections = [Fields, Rules, Views];

    public override async Task<McpToolOutcome> RunAsync(McpToolCall call, CancellationToken ct)
    {
        var a = McpArgs.Of(call.Arguments);
        var key = a.String("moduleKey", required: true, maxLength: Domain.Entities.Dynamic.Module.KeyMaxLength);
        var include = a.Has("include") ? Include(a) : DefaultSections;
        if (a.HasErrors) return a.Invalid();

        var r = await Sender.Send(new GetModuleRequest(key!), ct);
        if (!r.IsSuccess) return Fail(r) with { TargetKind = "module", TargetId = key };
        var m = (ModuleDetailResponse)r.Data!;

        var data = new Dictionary<string, object?>
        {
            ["module"] = new
            {
                id = m.Id, key = m.Key, name = m.Name, icon = m.Icon, section = m.Section, status = DesignText.Camel(m.Status), kind = m.Kind,
                detailOf = m.DetailOf, hostEntityKey = m.HostEntityKey, titleFieldId = m.TitleFieldId, titleTemplate = m.TitleTemplate,
                tasksEnabled = m.TasksEnabled, version = m.Version,
            },
        };
        var unavailable = new Dictionary<string, string>();

        // notFoundIsEmpty：模組已讀到，這段回「找不到」代表沒有設定（例如沒有狀態流程），回 null 而不是讀不到
        async Task<object?> Section(string name, IRequest<ServiceResult> request, Func<object?, object?>? project = null, bool notFoundIsEmpty = false)
        {
            var s = await Sender.Send(request, ct);
            if (s.IsSuccess) return project is null ? s.Data : project(s.Data);
            if (s.IsNotFound && notFoundIsEmpty) return null;
            unavailable[name] = s.IsNotFound ? McpErrorCodes.NotFound : McpErrorCodes.Forbidden;
            return null;
        }

        foreach (var section in include)
        {
            object? value = section switch
            {
                Fields => await FieldsAsync(m, ct),
                Rules => await Section(Rules, new GetRulesRequest(m.Key)),
                Views => await Section(Views, new GetViewsRequest(m.Key)),
                Workflow => await Section(Workflow, new GetWorkflowRequest(m.Key), notFoundIsEmpty: true),
                Permissions => await Section(Permissions, new GetModulePermissionsRequest(m.Key)),
                _ => new Dictionary<string, object?>
                {
                    ["events"] = await Section("flows.events", new GetEventsRequest(SourceModuleKey: m.Key),
                        d => ((IEnumerable<EventResponse>)d!).Select(x => Named(x.Key, x.Name, x.Active)).ToList()),
                    ["checks"] = await Section("flows.checks", new GetChecksRequest(ModuleKey: m.Key),
                        d => ((IEnumerable<CheckResponse>)d!).Select(x => Named(x.Key, x.Name, x.Active)).ToList()),
                    ["conversions"] = await Section("flows.conversions", new GetConversionsRequest(),
                        d => ((IEnumerable<ConversionResponse>)d!).Where(x => x.SourceModuleKey == m.Key || x.TargetModuleKey == m.Key)
                            .Select(x => new { key = x.Key, name = x.Name, active = x.Active, sourceModuleKey = x.SourceModuleKey, targetModuleKey = x.TargetModuleKey })
                            .ToList()),
                    ["approvalFlows"] = await Section("flows.approvalFlows", new GetApprovalFlowsRequest(m.Key),
                        d => ((IEnumerable<ApprovalFlowResponse>)d!).Select(x => Named(x.Key, x.Name, x.Active)).ToList()),
                    ["printTemplates"] = await Section("flows.printTemplates", new GetPrintTemplateDefinitionsRequest(m.Key),
                        d => ((IEnumerable<PrintTemplateResponse>)d!).Select(x => Named(x.Key, x.Name, x.Active)).ToList()),
                    ["taskRules"] = await Section("flows.taskRules", new GetTaskRulesRequest(m.Key),
                        d => ((IEnumerable<TaskRuleResponse>)d!).Select(x => Named(x.Key, x.Name, x.Active)).ToList()),
                },
            };
            if (section == Fields) data["blocks"] = value;
            else if (!unavailable.ContainsKey(section)) data[section] = value;
        }

        object meta = unavailable.Count == 0 ? new { include } : new { include, unavailable };
        return McpToolOutcome.Ok(data, meta) with
        {
            TargetKind = "module", TargetId = m.Key, ResultCount = 1, OversizeHint = McpTexts.DescribeModuleDesignOversizeHint,
        };
    }

    private static object Named(string key, I18nText name, bool active) => new { key, name, active };

    /// <summary><c>include</c>（有帶時）：只收已知分段名的字串陣列（null 也算錯型別），去重、依 <see cref="Sections"/> 排序；其他形狀或未知名稱記參數錯誤（不略過）。</summary>
    private static string[] Include(McpArgs a)
    {
        var raw = a.Array("include");
        if (raw is null)
        {
            a.Fail("include");  // 只在有帶 include 時才呼叫；明確的 null 不是陣列，不當成「沒帶」
            return [];
        }
        if (raw.Any(e => e.ValueKind != JsonValueKind.String || !Sections.Contains(e.GetString(), StringComparer.Ordinal)))
        {
            a.Fail("include");
            return [];
        }
        var set = raw.Select(e => e.GetString()!).ToHashSet(StringComparer.Ordinal);
        return Sections.Where(set.Contains).ToArray();
    }

    private async Task<object> FieldsAsync(ModuleDetailResponse m, CancellationToken ct)
    {
        var maskResult = await Sender.Send(new GetModuleAiMaskRequest(m.Key), ct);
        // 讀不到遮罩就當成全部看不到（fail closed）：只影響標示，不影響回傳的定義
        var masked = maskResult.IsSuccess ? ((ModuleAiMaskResponse)maskResult.Data!).FieldIds.ToHashSet() : null;
        return m.Blocks.Select(b => new
        {
            id = b.Id, label = b.Label, sequence = b.Sequence, collapsed = b.Collapsed, columns = b.Columns,
            fields = b.Fields.Select(f => new
            {
                id = f.Id, key = f.Key, type = f.Type, label = f.Label, config = f.Config, status = DesignText.Camel(f.Status), sequence = f.Sequence,
                excludeFromAi = f.ExcludeFromAi, aiMasked = masked is null || masked.Contains(f.Id),
                options = f.Options.Select(o => new { id = o.Id, value = o.Value, label = o.Label, color = o.Color, sequence = o.Sequence, active = o.Active }),
            }),
        }).ToList();
    }
}

/// <summary><c>describe_report</c>：一張報表的定義（自己的或分享給自己的，照報表 handler 的規則）；不執行報表、不回資料列。</summary>
public sealed class DescribeReportTool(ISender sender)
    : ReadTool(sender, "describe_report", McpTexts.ReportIdSchema, McpTexts.DescribeReportDescription)
{
    public override async Task<McpToolOutcome> RunAsync(McpToolCall call, CancellationToken ct)
    {
        var a = McpArgs.Of(call.Arguments);
        var id = a.Long("reportId", required: true);
        if (a.HasErrors) return a.Invalid();
        var r = await Sender.Send(new GetDesignReportRequest(id!.Value), ct);
        var targetId = id.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return r.IsSuccess
            ? McpToolOutcome.Ok(r.Data) with { TargetKind = "report", TargetId = targetId, ResultCount = 1 }
            : Fail(r) with { TargetKind = "report", TargetId = targetId };
    }
}

/// <summary><c>list_groups</c>：群組 id、代碼、名稱（給 AI 提權限建議）；不列成員。</summary>
public sealed class ListGroupsTool(ISender sender)
    : ReadTool(sender, "list_groups", McpTexts.NoArgumentsSchema, McpTexts.ListGroupsDescription)
{
    public override async Task<McpToolOutcome> RunAsync(McpToolCall call, CancellationToken ct)
    {
        var r = await Sender.Send(new GetGroupsRequest(), ct);
        if (!r.IsSuccess) return Fail(r);
        var items = ((IEnumerable<GroupResponse>)r.Data!).Select(g => new { id = g.Id, code = g.Key, name = g.Name }).ToList();
        return McpToolOutcome.Ok(items) with { ResultCount = items.Count };
    }
}

/// <summary><c>list_apps</c>：已開啟的積木包與可開啟的套件（系統管理員＋設計器讀取，照兩個請求原本的宣告）；AI 不能開關積木包（mcp3-5 A）。</summary>
public sealed class ListAppsTool(ISender sender)
    : ReadTool(sender, "list_apps", McpTexts.NoArgumentsSchema, McpTexts.ListAppsDescription)
{
    public override async Task<McpToolOutcome> RunAsync(McpToolCall call, CancellationToken ct)
    {
        var opened = await Sender.Send(new GetAppsRequest(), ct);
        if (!opened.IsSuccess) return Fail(opened);
        var packages = await Sender.Send(new GetAppPackagesRequest(), ct);
        if (!packages.IsSuccess) return Fail(packages);
        var apps = ((IEnumerable<AppResponse>)opened.Data!)
            .Select(x => new { code = x.Key, name = x.Name, version = x.PackageVersion, status = x.Status }).ToList();
        var available = ((IEnumerable<AppPackageSummary>)packages.Data!)
            .Select(x => new { code = x.Id, name = x.Name, version = x.Version, status = x.Status }).ToList();
        return McpToolOutcome.Ok(new { apps, packages = available }) with { ResultCount = apps.Count + available.Count };
    }
}

/// <summary>
/// <c>preview_module_definition</c>（mcp3c，§7.2；唯讀、範圍 <c>design.write</c>）：整份定義只驗證不寫入，回 <c>valid</c>、<c>errors</c>、<c>conflicts</c>、<c>summary</c>。
/// 參數形狀與權限、「不提供給 AI」的拒收和建立同一份解析（invalid_arguments）；沒有確認碼，也不強制先預覽再建立（U-01）。
/// </summary>
public sealed class PreviewModuleDefinitionTool(ISender sender)
    : ReadTool(sender, "preview_module_definition", McpTexts.PreviewModuleDefinitionSchema, McpTexts.PreviewModuleDefinitionDescription)
{
    public override async Task<McpToolOutcome> RunAsync(McpToolCall call, CancellationToken ct)
    {
        var a = McpArgs.Of(call.Arguments);
        var parsed = await McpDefinitionArgs.ParseAsync(a, Sender, ct);
        if (parsed.Refused is { } refused) return Fail(refused);
        if (parsed.Package is not { } package) return a.Invalid();
        var r = await Sender.Send(new PreviewModuleDefinitionRequest(package), ct);
        return r.IsSuccess ? McpToolOutcome.Ok(r.Data) with { ResultCount = package.Modules.Count } : Fail(r);
    }
}

using System.Text.Json;
using System.Text.Json.Nodes;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Dynamic.FieldService;
using DynamicModules.Application.Dynamic.FieldService.Commands.AddBlock;
using DynamicModules.Application.Dynamic.FieldService.Commands.AddField;
using DynamicModules.Application.Dynamic.FieldService.Commands.AddOption;
using DynamicModules.Application.Dynamic.FieldService.Commands.ReorderFields;
using DynamicModules.Application.Dynamic.FieldService.Commands.SetFieldStatus;
using DynamicModules.Application.Dynamic.FieldService.Commands.UpdateBlock;
using DynamicModules.Application.Dynamic.FieldService.Commands.UpdateField;
using DynamicModules.Application.Dynamic.FieldService.Commands.UpdateOption;
using DynamicModules.Application.Dynamic.McpService.Tools;
using DynamicModules.Application.Dynamic.ModuleService;
using DynamicModules.Application.Dynamic.ModuleService.Commands.PatchModule;
using DynamicModules.Application.Dynamic.ReportService.Commands.CreateReport;
using DynamicModules.Application.Dynamic.ReportService.Commands.UpdateReport;
using DynamicModules.Application.Dynamic.RuleService.Commands.SaveRules;
using DynamicModules.Application.Dynamic.ViewService.Commands.CreateView;
using DynamicModules.Application.Dynamic.ViewService.Commands.UpdateView;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Reports;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Domain.ValueObjects;
using MediatR;

namespace DynamicModules.Application.Dynamic.McpService.Design;

// mcp3b 的 12 個逐項設計寫入命令（mcp3 設計 §7.8）。順序一律：解析參數 → 權限探測（設計器請求才有）→ 讀現況、比對 moduleVersion（§7.4）
// → AI 看不到的欄位（§7.3 (2)）→ 影響既有資料（§7.3 (3)）→ 送既有請求（巢狀，handler 的守衛照舊）。MCP 專屬的判斷只會收緊，不放寬。

/// <summary>命令的共用工具。</summary>
public abstract class McpDesignCommand(ISender sender) : IMcpDesignCommand
{
    protected ISender Sender => sender;
    public abstract string Tool { get; }
    public abstract Task<ServiceResult> ExecuteAsync(JsonElement arguments, CancellationToken ct);

    /// <summary>工具已用同一份解析驗過參數；這裡再錯只可能是程式錯誤，照 Invalid 回（不丟例外、不放行）。</summary>
    protected static ServiceResult Invalid(McpArgs a) =>
        ServiceResult.Invalid(a.Errors.ToDictionary(kv => kv.Key, kv => new[] { kv.Value }));

    /// <summary>權限探測：失敗回 behavior 的結果（Forbidden），通過回 null。</summary>
    protected async Task<ServiceResult?> DeniedAsync(PermissionAction action, MasterDesignTarget target, CancellationToken ct) =>
        await Sender.Send(new McpDesignAccessProbe(action, [target]), ct) is { IsSuccess: false } denied ? denied : null;

    protected static ServiceResult? Stale(Module module, int expected) => module.Version == expected ? null : McpDesignResults.Stale();

    /// <summary>
    /// 檢視與報表的請求不是設計器請求，behavior 不會判設計器權限（codex 審查 R1）：讀現況之前先確認目前仍可用 <c>design.write</c>
    /// （I-07，與建權杖同一份判斷）；權杖建好後被拿掉設計器權限就回 Forbidden。共用檢視另由 handler 要求設計器修改權。
    /// </summary>
    protected static async Task<ServiceResult?> DesignWriteDeniedAsync(IDynamicAccessGuard guard, CancellationToken ct) =>
        Tokens.McpIssuableScopes.CanWriteDesign(await guard.DesignerActionsAsync(ct)) ? null : ServiceResult.Forbidden();
}

/// <summary><c>update_module</c>：<see cref="PatchModuleRequest"/>（沒送的不改）；換標題欄位或樣板要檢查引用與既有記錄。</summary>
public sealed class UpdateModuleCommand(ISender sender, IModuleRepository modules, McpAiVisibility visibility, DesignChangeImpact impact)
    : McpDesignCommand(sender)
{
    public override string Tool => "update_module";

    public override async Task<ServiceResult> ExecuteAsync(JsonElement arguments, CancellationToken ct)
    {
        var a = McpArgs.Of(arguments);
        if (McpDesignArgs.UpdateModule(a) is not { } args) return Invalid(a);
        if (await DeniedAsync(PermissionAction.Edit, new MasterDesignTarget(ModuleKey: args.ModuleKey), ct) is { } denied) return denied;
        var module = await modules.GetByKeyAsync(args.ModuleKey, includeChildren: true, ct);
        if (module is null) return ServiceResult.NotFound(MessageRef.Of(MessageText.ModuleNotFound));
        if (Stale(module, args.Version) is { } stale) return stale;

        // 解析失敗（未知鍵、型別不對）交給 handler 回同一份錯誤
        var (change, _) = ModulePatchParser.Parse(args.Changes);
        if (change is not null && (change.TitleFieldId.Sent || change.TitleTemplate.Sent))
        {
            var refs = McpDesignReferences.TitleRefs(change.TitleFieldId.Sent ? change.TitleFieldId.Value : null,
                change.TitleTemplate.Sent ? change.TitleTemplate.Value : null);
            if (await visibility.AnyHiddenAsync(refs, ct))
                return McpDesignResults.Masked(McpDesignArgs.Changes + "." + (change.TitleTemplate.Sent ? "titleTemplate" : "titleFieldId"));
            if (await impact.OfTitleAsync(module, (change.TitleFieldId.Sent, change.TitleFieldId.Value),
                    (change.TitleTemplate.Sent, change.TitleTemplate.Value), ct) is { } affected)
                return McpDesignResults.Affects(affected);
        }
        return await Sender.Send(new PatchModuleRequest(args.ModuleKey, MergeName(args.Changes, change, module)), ct);
    }

    /// <summary>名稱逐語系合併（AI 只送繁中時不洗掉其他語系，同其他設計寫入工具）；其他鍵原樣交給 handler。</summary>
    private static JsonElement MergeName(JsonElement changes, ModuleSettingsChange? change, Module module)
    {
        if (change is not { Name: { Sent: true, Value: { } name } }) return changes;
        var node = JsonNode.Parse(changes.GetRawText())!.AsObject();
        node["name"] = JsonSerializer.SerializeToNode(McpDesignArgs.Merge(module.NameI18n, name));
        return JsonSerializer.SerializeToElement(node);
    }
}

/// <summary><c>add_block</c>：<see cref="AddBlockRequest"/>（<c>Designer: true</c>，共用主檔照設計器的歸屬規則）。</summary>
public sealed class AddBlockCommand(ISender sender) : McpDesignCommand(sender)
{
    public override string Tool => "add_block";

    public override async Task<ServiceResult> ExecuteAsync(JsonElement arguments, CancellationToken ct)
    {
        var a = McpArgs.Of(arguments);
        if (McpDesignArgs.AddBlock(a) is not { } args) return Invalid(a);
        return await Sender.Send(new AddBlockRequest(args.ModuleKey, args.Label, Designer: true), ct);
    }
}

/// <summary><c>update_block</c>：<see cref="UpdateBlockRequest"/>；沒送的屬性取現值，標籤逐語系合併。</summary>
public sealed class UpdateBlockCommand(ISender sender, IModuleRepository modules) : McpDesignCommand(sender)
{
    public override string Tool => "update_block";

    public override async Task<ServiceResult> ExecuteAsync(JsonElement arguments, CancellationToken ct)
    {
        var a = McpArgs.Of(arguments);
        if (McpDesignArgs.UpdateBlock(a) is not { } args) return Invalid(a);
        if (await DeniedAsync(PermissionAction.Edit, new MasterDesignTarget(BlockId: args.BlockId), ct) is { } denied) return denied;
        var module = await modules.GetByBlockIdAsync(args.BlockId, ct);
        if (module is null) return ServiceResult.NotFound(MessageRef.Of(MessageText.BlockNotFound));
        if (Stale(module, args.Version) is { } stale) return stale;
        var block = module.Blocks.Single(b => b.Id == args.BlockId);
        return await Sender.Send(new UpdateBlockRequest(args.BlockId, McpDesignArgs.Merge(block.LabelI18n, args.Label),
            args.Collapsed ?? block.Collapsed, args.Columns), ct);
    }
}

/// <summary>
/// <c>add_field</c>：<see cref="AddFieldRequest"/>（<c>Designer: true</c>、<c>ExcludeFromAi: false</c>）。設定不能引用 AI 看不到的欄位；
/// 必填欄位加進已有記錄的模組、或新增公式與彙總欄位（會整批重算，R3）算影響既有資料（mcp3b 從嚴）。
/// </summary>
public sealed class AddFieldCommand(ISender sender, IModuleRepository modules, McpAiVisibility visibility, DesignChangeImpact impact)
    : McpDesignCommand(sender)
{
    public override string Tool => "add_field";

    public override async Task<ServiceResult> ExecuteAsync(JsonElement arguments, CancellationToken ct)
    {
        var a = McpArgs.Of(arguments);
        if (McpDesignArgs.AddField(a) is not { } args) return Invalid(a);
        if (await DeniedAsync(PermissionAction.Add, new MasterDesignTarget(ModuleKey: args.ModuleKey), ct) is { } denied) return denied;
        var module = await modules.GetByKeyAsync(args.ModuleKey, includeChildren: true, ct);
        if (module is null) return ServiceResult.NotFound(MessageRef.Of(MessageText.ModuleNotFound));
        foreach (var (property, ids) in McpDesignReferences.ChangedConfigRefs(null, args.Config))
            if (await visibility.AnyHiddenAsync(ids, ct)) return McpDesignResults.Masked("config." + property);
        if ((await impact.OfRequiredFieldAsync(module, null, args.Config, ct) ?? await impact.OfNewFieldAsync(module, args.Type, ct)) is { } affected)
            return McpDesignResults.Affects(affected);
        return await Sender.Send(new AddFieldRequest(args.ModuleKey, args.BlockId, args.Type, args.Label, args.Config, Designer: true,
            ExcludeFromAi: false), ct);
    }
}

/// <summary>
/// <c>update_field</c>：<see cref="UpdateFieldRequest"/>（<c>Designer: true</c>、型別取現值、<c>ExcludeFromAi: null</c> 不改）。
/// <c>changes.config</c> 以 JSON merge patch 套在現值上組成整份設定；變了的設定不能引用 AI 看不到的欄位；影響既有資料的修改不做。
/// </summary>
public sealed class UpdateFieldCommand(ISender sender, IModuleRepository modules, McpAiVisibility visibility, DesignChangeImpact impact)
    : McpDesignCommand(sender)
{
    public override string Tool => "update_field";

    public override async Task<ServiceResult> ExecuteAsync(JsonElement arguments, CancellationToken ct)
    {
        var a = McpArgs.Of(arguments);
        if (McpDesignArgs.UpdateField(a) is not { } args) return Invalid(a);
        if (await DeniedAsync(PermissionAction.Edit, new MasterDesignTarget(FieldId: args.FieldId), ct) is { } denied) return denied;
        var module = await modules.GetByFieldIdAsync(args.FieldId, ct);
        if (module is null) return ServiceResult.NotFound(MessageRef.Of(MessageText.FieldNotFound));
        if (Stale(module, args.Version) is { } stale) return stale;
        var field = module.Blocks.SelectMany(b => b.Fields).Single(f => f.Id == args.FieldId);

        var config = field.Config;
        if (args.ConfigPatch is { } patch)
        {
            var merged = McpDesignArgs.MergePatch(JsonSerializer.SerializeToNode(field.Config, McpDesignArgs.Strict), patch);
            // 合併後形狀不對（未知鍵、型別不符）：參數錯誤，不略過
            var check = McpArgs.Of(JsonSerializer.SerializeToElement(new JsonObject()));
            if (McpDesignArgs.Read<FieldConfig>(check, "config", JsonSerializer.SerializeToElement(merged)) is not { } next)
                return ServiceResult.Invalid(McpDesignArgs.Changes + ".config", McpMessages.InvalidArgument(McpDesignArgs.Changes + ".config"));
            config = next;
        }
        foreach (var (property, ids) in McpDesignReferences.ChangedConfigRefs(field.Config, config))
            if (await visibility.AnyHiddenAsync(ids, ct)) return McpDesignResults.Masked(McpDesignArgs.Changes + ".config." + property);
        if ((await impact.OfFieldAsync(module, field, config, ct)).FirstOrDefault() is { } affected) return McpDesignResults.Affects(affected);

        return await Sender.Send(new UpdateFieldRequest(args.FieldId, field.Type, McpDesignArgs.Merge(field.LabelI18n, args.Label), config,
            args.BlockId ?? field.BlockId, Designer: true, ExcludeFromAi: null), ct);
    }
}

/// <summary><c>set_field_status</c>：<see cref="SetFieldStatusRequest"/>；重新啟用必填欄位而有記錄沒填算影響既有資料（mcp3b 從嚴）。</summary>
public sealed class SetFieldStatusCommand(ISender sender, IModuleRepository modules, DesignChangeImpact impact) : McpDesignCommand(sender)
{
    public override string Tool => "set_field_status";

    public override async Task<ServiceResult> ExecuteAsync(JsonElement arguments, CancellationToken ct)
    {
        var a = McpArgs.Of(arguments);
        if (McpDesignArgs.SetFieldStatus(a) is not { } args) return Invalid(a);
        if (await DeniedAsync(PermissionAction.Edit, new MasterDesignTarget(FieldId: args.FieldId), ct) is { } denied) return denied;
        var module = await modules.GetByFieldIdAsync(args.FieldId, ct);
        if (module is null) return ServiceResult.NotFound(MessageRef.Of(MessageText.FieldNotFound));
        if (Stale(module, args.Version) is { } stale) return stale;
        var field = module.Blocks.SelectMany(b => b.Fields).Single(f => f.Id == args.FieldId);
        if (field.Status == FieldStatus.Inactive && args.Status == FieldStatus.Active
            && (await impact.OfRequiredFieldAsync(module, field, field.Config, ct) ?? await impact.OfReactivatedAsync(module, field, ct)) is { } affected)
            return McpDesignResults.Affects(affected);
        return await Sender.Send(new SetFieldStatusRequest(args.FieldId, args.Status), ct);
    }
}

/// <summary><c>reorder_fields</c>：<see cref="ReorderFieldsRequest"/>。</summary>
public sealed class ReorderFieldsCommand(ISender sender, IModuleRepository modules) : McpDesignCommand(sender)
{
    public override string Tool => "reorder_fields";

    public override async Task<ServiceResult> ExecuteAsync(JsonElement arguments, CancellationToken ct)
    {
        var a = McpArgs.Of(arguments);
        if (McpDesignArgs.ReorderFields(a) is not { } args) return Invalid(a);
        if (await DeniedAsync(PermissionAction.Edit, new MasterDesignTarget(BlockId: args.BlockId), ct) is { } denied) return denied;
        var module = await modules.GetByBlockIdAsync(args.BlockId, ct);
        if (module is null) return ServiceResult.NotFound(MessageRef.Of(MessageText.BlockNotFound));
        if (Stale(module, args.Version) is { } stale) return stale;
        return await Sender.Send(new ReorderFieldsRequest(args.BlockId, args.FieldIds), ct);
    }
}

/// <summary><c>add_option</c>：<see cref="AddOptionRequest"/>（<c>Designer: true</c>）。</summary>
public sealed class AddOptionCommand(ISender sender) : McpDesignCommand(sender)
{
    public override string Tool => "add_option";

    public override async Task<ServiceResult> ExecuteAsync(JsonElement arguments, CancellationToken ct)
    {
        var a = McpArgs.Of(arguments);
        if (McpDesignArgs.AddOption(a) is not { } args) return Invalid(a);
        return await Sender.Send(new AddOptionRequest(args.FieldId, args.Label, args.Color, Designer: true), ct);
    }
}

/// <summary>
/// <c>update_option</c>：<see cref="UpdateOptionRequest"/>；沒送的屬性取現值，標籤逐語系合併，<c>color</c> 帶 null 是清除。
/// 改名會重寫既有記錄標題時算影響既有資料。
/// </summary>
public sealed class UpdateOptionCommand(ISender sender, IModuleRepository modules, DesignChangeImpact impact, RequestLocale locale)
    : McpDesignCommand(sender)
{
    public override string Tool => "update_option";

    public override async Task<ServiceResult> ExecuteAsync(JsonElement arguments, CancellationToken ct)
    {
        var a = McpArgs.Of(arguments);
        if (McpDesignArgs.UpdateOption(a) is not { } args) return Invalid(a);
        if (await DeniedAsync(PermissionAction.Edit, new MasterDesignTarget(OptionId: args.OptionId), ct) is { } denied) return denied;
        var module = await modules.GetByOptionIdAsync(args.OptionId, ct);
        if (module is null) return ServiceResult.NotFound(MessageRef.Of(MessageText.OptionNotFound));
        if (Stale(module, args.Version) is { } stale) return stale;
        var field = module.Blocks.SelectMany(b => b.Fields).Single(f => f.Options.Any(o => o.Id == args.OptionId));
        var option = field.Options.Single(o => o.Id == args.OptionId);
        var label = McpDesignArgs.Merge(option.LabelI18n, args.Label);
        // 標題樣板用到這個欄位時，改名會重寫既有記錄的標題（R2）
        if (await impact.OfOptionRenameAsync(module, field, option, label, locale.SystemDefault, ct) is { } affected) return McpDesignResults.Affects(affected);
        return await Sender.Send(new UpdateOptionRequest(args.OptionId, label, args.ColorSent ? args.Color : option.Color, args.Active ?? option.Active), ct);
    }
}

/// <summary><c>save_rules</c>：<see cref="SaveRulesRequest"/>（整份取代）；和既有規則不同的規則不能引用 AI 看不到的欄位。</summary>
public sealed class SaveRulesCommand(ISender sender, IModuleRepository modules, McpAiVisibility visibility) : McpDesignCommand(sender)
{
    public override string Tool => "save_rules";

    public override async Task<ServiceResult> ExecuteAsync(JsonElement arguments, CancellationToken ct)
    {
        var a = McpArgs.Of(arguments);
        if (McpDesignArgs.SaveRules(a) is not { } args) return Invalid(a);
        if (await DeniedAsync(PermissionAction.Edit, new MasterDesignTarget(ModuleKey: args.ModuleKey), ct) is { } denied) return denied;
        var module = await modules.GetByKeyAsync(args.ModuleKey, includeChildren: true, ct);
        if (module is null) return ServiceResult.NotFound(MessageRef.Of(MessageText.ModuleNotFound));
        if (Stale(module, args.Version) is { } stale) return stale;
        for (var i = 0; i < args.Rules.Count; i++)
            if (!McpDesignReferences.SameAsExisting(args.Rules[i], module.Rules)
                && await visibility.AnyHiddenAsync(McpDesignReferences.RuleRefs(args.Rules[i], module), ct))
                return McpDesignResults.Masked($"rules[{i}]");
        return await Sender.Send(new SaveRulesRequest(args.ModuleKey, args.Rules), ct);
    }
}

/// <summary>
/// <c>save_view</c>：沒有 <c>viewId</c> 是 <see cref="CreateViewRequest"/>，有是 <see cref="UpdateViewRequest"/>；先確認仍可用 design.write（R1），
/// 其餘權限照檢視 handler（共用檢視要設計器修改權）。
/// 新加入的欄、排序欄、變了的篩選不能引用 AI 看不到的欄位。個人與共用不能互換（handler 規則），修改時帶了不同的 <c>shared</c> 是參數錯誤。
/// </summary>
public sealed class SaveViewCommand(ISender sender, IModuleRepository modules, IListViewRepository views, McpAiVisibility visibility, ICurrentUser user,
    IDynamicAccessGuard guard) : McpDesignCommand(sender)
{
    public override string Tool => "save_view";

    public override async Task<ServiceResult> ExecuteAsync(JsonElement arguments, CancellationToken ct)
    {
        var a = McpArgs.Of(arguments);
        if (McpDesignArgs.SaveView(a) is not { } args) return Invalid(a);
        if (await DesignWriteDeniedAsync(guard, ct) is { } denied) return denied;
        var module = await modules.GetByKeyAsync(args.ModuleKey, includeChildren: false, ct);
        if (module is null) return ServiceResult.NotFound(MessageRef.Of(MessageText.ModuleNotFound));

        ListView? existing = null;
        if (args.ViewId is { } id)
        {
            existing = await views.GetAsync(id, ct);
            // 不存在、別人的、別的模組：交給 handler 回「檢視不存在」，這裡不另外透露
            if (existing is null || existing.ModuleId != module.Id || (existing.OwnerUserId is { } owner && owner != user.UserId)) existing = null;
            else if (args.Shared is { } shared && shared != (existing.OwnerUserId is null))
                return ServiceResult.Invalid("shared", McpMessages.InvalidArgument("shared"));
        }

        var columns = args.Columns.Except(existing?.Columns ?? []).ToHashSet();
        if (await visibility.AnyHiddenAsync(columns, ct)) return McpDesignResults.Masked("columns");
        var sort = args.Sort.Select(s => s.Field).Except(existing?.Sort.Select(s => s.Field) ?? []).ToHashSet();
        if (await visibility.AnyHiddenAsync(sort, ct)) return McpDesignResults.Masked("sort");
        if (args.Filter?.GetRawText() != existing?.Filter?.GetRawText() && await visibility.AnyHiddenAsync(McpDesignReferences.FilterRefs(args.Filter), ct))
            return McpDesignResults.Masked("filter");

        if (args.ViewId is not { } viewId)
            return await Sender.Send(new CreateViewRequest(args.ModuleKey, args.Name!, args.Shared ?? false, args.Columns, args.Filter, args.Sort,
                args.IsDefault), ct);
        var name = existing is null ? args.Name ?? new I18nText() : McpDesignArgs.Merge(existing.NameI18n, args.Name);
        return await Sender.Send(new UpdateViewRequest(viewId, name, args.Columns, args.Filter, args.Sort, args.IsDefault), ct);
    }
}

/// <summary>
/// <c>save_report</c>：沒有 <c>reportId</c> 是 <see cref="CreateReportRequest"/>（報表屬於權杖擁有者，不分享），有是 <see cref="UpdateReportRequest"/>
/// （只有擁有者能改，照 handler）。定義裡新加入的欄位參照不能是 AI 看不到的欄位。
/// </summary>
public sealed class SaveReportCommand(ISender sender, IReportRepository reports, McpAiVisibility visibility, ICurrentUser user,
    IDynamicAccessGuard guard) : McpDesignCommand(sender)
{
    public override string Tool => "save_report";

    public override async Task<ServiceResult> ExecuteAsync(JsonElement arguments, CancellationToken ct)
    {
        var a = McpArgs.Of(arguments);
        if (McpDesignArgs.SaveReport(a) is not { } args) return Invalid(a);
        if (await DesignWriteDeniedAsync(guard, ct) is { } denied) return denied;
        // 別人的報表當成沒有現況（handler 會回不存在或禁止）：差集只用自己報表的既有參照，不拿別人的定義放寬檢查
        var existing = args.ReportId is { } id && await reports.GetAsync(id, ct) is { } found && found.OwnerUserId == user.UserId ? found : null;
        var refs = McpDesignReferences.ReportRefs(JsonSerializer.SerializeToNode(args.Definition, McpDesignArgs.Strict));
        if (existing is not null) refs.ExceptWith(McpDesignReferences.ReportRefs(JsonNode.Parse(existing.DefinitionJson)));
        if (await visibility.AnyHiddenAsync(refs, ct)) return McpDesignResults.Masked("definition");

        if (args.ReportId is not { } reportId) return await Sender.Send(new CreateReportRequest(args.Name, args.Definition), ct);
        var name = existing is null ? args.Name : McpDesignArgs.Merge(existing.NameI18n, args.Name);
        return await Sender.Send(new UpdateReportRequest(reportId, name, args.Definition), ct);
    }
}

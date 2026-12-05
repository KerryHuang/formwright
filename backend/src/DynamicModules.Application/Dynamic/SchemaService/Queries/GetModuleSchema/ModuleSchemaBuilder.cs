using System.Security.Cryptography;
using System.Text;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Dynamic.RecordService.Data;
using DynamicModules.Application.Dynamic.References;
using DynamicModules.Application.Dynamic.SchemaService.Data;
using DynamicModules.Domain.Conditions;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.FieldTypes;
using DynamicModules.Domain.Modules;
using DynamicModules.Domain.Rules;
using DynamicModules.Domain.ValueObjects;
using DynamicModules.Domain.Repositories.Dynamic;
using MediatR;

namespace DynamicModules.Application.Dynamic.SchemaService.Queries.GetModuleSchema;

/// <summary>
/// 組執行期 schema，執行期（GetModuleSchemaHandler）與設計器預覽（GetPreviewSchemaHandler）共用；
/// 權限由呼叫端傳入，這裡不做授權。
/// </summary>
public class ModuleSchemaBuilder(
    IModuleRepository modules, FieldTypeRegistry registry, ReferenceProviderRegistry providers, ILedgerRepository ledgers,
    IConversionRepository conversions)
{
    /// <param name="detailPermissions">明細模組對目前呼叫端的權限；null 表示略過該明細。</param>
    /// <param name="permittedTransitions">使用者能做的狀態轉移；null 表示全部（設計器預覽）。</param>
    /// <param name="guardedPickers">
    /// 有守衛的參照欄位要不要帶 PickUrl。呼叫端查不了來源欄位時不帶：設計器預覽的模組可能還沒啟用，簽核臨時讀取沒有一般讀取權。
    /// </param>
    public async Task<ModuleSchemaResponse> BuildAsync(
        Module module, EffectivePermissions p, Func<Module, Task<EffectivePermissions?>> detailPermissions, CancellationToken ct,
        IReadOnlyCollection<WorkflowTransition>? permittedTransitions = null, bool guardedPickers = true)
    {
        var (titleKey, blocks) = await BuildAsync(module, p, excludeFieldId: null, guardedPickers, ct);
        var rules = await ToSchemaRulesAsync(module, blocks, ct);

        var (details, etagVersion, permHash) = await DetailsAsync(module, p, detailPermissions, guardedPickers, ct);
        var workflow = WorkflowOf(module, blocks, permittedTransitions);
        if (workflow is not null)
            permHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
                permHash + "|" + string.Join(",", workflow.Transitions.Select(t => $"{t.From}>{t.To}{(t.Approval ? "!" : "")}"))))) [..8].ToLowerInvariant();

        // 容許比例的退回值（s2f §8.3）取自轉換定義：併進版本字串，改轉換比例後快取的 schema 不會被 304 沿用
        var (withFallbacks, withFallbackDetails, fallbackTag) = await ToleranceFallbacksAsync(module, blocks, details, ct);
        blocks = withFallbacks;
        details = withFallbackDetails;
        etagVersion += fallbackTag;

        // 帶 PickUrl 的 schema 換版本字串：模組版本沒變，升級前快取的舊 schema 才不會被 304 沿用
        if (blocks.SelectMany(b => b.Fields).Concat(details?.SelectMany(d => d.Fields) ?? []).Any(f => f.Reference?.PickUrl is not null))
            etagVersion += ".pick";

        var closed = module.Status == ModuleStatus.Closed;
        var ledger = await ledgers.IsLedgerModuleAsync(module.Id, ct);
        var allocation = ledger && (await ledgers.GetByModuleAsync(module.Id, ct))?.Definition.Allocation is not null;
        return new ModuleSchemaResponse(
            module.Key, module.ProgramCode, module.NameI18n, module.Icon, titleKey, module.Version, blocks,
            new SchemaPermissions(p.Can(PermissionAction.Read), !closed && p.Can(PermissionAction.Add), !closed && !ledger && p.Can(PermissionAction.Edit),
                !closed && !ledger && p.Can(PermissionAction.Delete), p.Can(PermissionAction.PrintExport), p.Can(PermissionAction.Pricing)), rules, module.Kind, module.HostEntityKey,
            details, workflow, closed, ledger, module.TitleTemplate is not null, module.TasksEnabled,
            module.Workflow?.Transitions.Any(t => t.Approval is { Required: true }) == true)
        { PermHash = permHash, ETagVersion = etagVersion, Allocation = allocation };
    }

    /// <summary>狀態欄位對我隱藏時不外露狀態機。</summary>
    private static SchemaWorkflow? WorkflowOf(
        Module module, List<SchemaBlock> visibleBlocks, IReadOnlyCollection<WorkflowTransition>? permitted)
    {
        if (module.Workflow is not { } wf || !visibleBlocks.SelectMany(b => b.Fields).Any(f => f.Id == wf.StatusFieldId)) return null;
        var allowed = permitted ?? wf.Transitions.Where(t => t.Auto is null).ToList();   // 自動轉移不能手動執行（s2e §4.9）
        return new SchemaWorkflow(wf.StatusFieldKey, $"opt_{wf.InitialOptionId}",
            wf.States.Select(s => new SchemaWorkflowState($"opt_{s.OptionId}", s.ReadOnly, s.Amending is not null, s.Amending?.ReasonRequired == true)).ToList(),
            allowed.Select(t => new SchemaWorkflowTransition($"opt_{t.From}", $"opt_{t.To}", t.Approval is { Required: true })).ToList());
    }

    /// <summary>表頭與明細共用：我看得到的標題欄位 key 與區塊／欄位（excludeFieldId 是明細的表頭欄位）。</summary>
    private async Task<(string? TitleKey, List<SchemaBlock> Blocks)> BuildAsync(
        Module module, EffectivePermissions p, long? excludeFieldId, bool guardedPickers, CancellationToken ct,
        (Module Module, EffectivePermissions Permissions)? header = null)
    {
        // 標題欄位（或標題樣板用到的欄位）對我隱藏時不外露它的 key
        var titleField = module.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Id == module.TitleFieldId);
        var titleKey = titleField is not null && module.TitleVisibleTo(p) ? titleField.Key : null;
        var references = await ReferencesOfAsync(module, p, guardedPickers, header, ct);
        var blocks = module.Blocks
            .OrderBy(b => b.Sequence).ThenBy(b => b.Id)
            .Select(b => new SchemaBlock(b.Id, b.LabelI18n, b.Collapsed, b.Columns,
                b.Fields.Where(f => f.Status == FieldStatus.Active && f.Id != excludeFieldId && p.CanSee(f))
                    .OrderBy(f => f.Sequence).ThenBy(f => f.Id)
                    .Select(f => ToSchemaField(f, p, references.GetValueOrDefault(f.Id))).ToList()))
            .Where(b => b.Fields.Count > 0)
            // 貢獻者已關閉的區塊（欄位全部凍結）預設收起（共用主檔設計 §7）
            .Select(b => b.Fields.All(f => f.LockedBy is not null) ? b with { Collapsed = true } : b)
            .ToList();
        return (titleKey, blocks);
    }

    /// <summary>
    /// 啟用中的明細模組（依 Key 排序）：權限由 detailPermissions 決定、欄位例外取自明細模組。
    /// 回傳 ETag 用的版本字串與併入明細權限的雜湊。
    /// </summary>
    private async Task<(List<SchemaDetail>? Details, string ETagVersion, string PermHash)> DetailsAsync(
        Module parent, EffectivePermissions parentPermissions,
        Func<Module, Task<EffectivePermissions?>> detailPermissions, bool guardedPickers, CancellationToken ct)
    {
        var versions = new List<string> { parent.Version.ToString() };
        var hashes = new List<string> { parentPermissions.Hash };
        var details = new List<SchemaDetail>();
        foreach (var (listed, parentField) in (await modules.ListDetailModulesAsync(parent.Key, ct)).OrderBy(x => x.Child.Key, StringComparer.Ordinal))
        {
            if (!listed.IsReadable()) continue;
            var child = (await modules.GetByIdAsync(listed.Id, includeChildren: true, ct))!;
            if (await detailPermissions(child) is not { } p) continue;

            var (titleKey, blocks) = await BuildAsync(child, p, parentField.Id, guardedPickers, ct, (parent, parentPermissions));
            var fields = blocks.SelectMany(b => b.Fields).ToList();
            details.Add(new SchemaDetail(child.Key, child.NameI18n, parentField.Id, parentField.Key, titleKey,
                fields, await ToSchemaRulesAsync(child, blocks, ct)));
            versions.Add(child.Version.ToString());
            hashes.Add(p.Hash);
        }
        if (details.Count == 0) return (null, versions[0], hashes[0]);
        var combined = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("|", hashes))))[..8].ToLowerInvariant();
        return (details, string.Join(".", versions), combined);
    }

    /// <summary>
    /// 只送啟用中的規則（決策 11）：條件引用我看不到的欄位（或條件解析失敗）整條不送；
    /// 目標拿掉我看不到的欄位與區塊，除 * 外一個不剩就不送。
    /// </summary>
    private async Task<List<SchemaRule>> ToSchemaRulesAsync(Module module, List<SchemaBlock> visibleBlocks, CancellationToken ct)
    {
        var visibleFields = visibleBlocks.SelectMany(b => b.Fields).Select(f => f.Id).ToHashSet();
        var visibleBlockIds = visibleBlocks.Select(b => b.Id).ToHashSet();
        var userIds = await modules.ListUserIdsAsync(ct);
        var result = new List<SchemaRule>();
        foreach (var rule in module.Rules.Where(r => r.Active).OrderBy(r => r.Sequence).ThenBy(r => r.Id))
        {
            if (!RuleReferences.ConditionFieldIdsOf(rule.Condition).All(visibleFields.Contains)) continue;
            if (ConditionParser.Parse(rule.Condition, module, registry, ConditionUsage.Rule, userIds).Error is not null) continue;
            var targets = rule.Targets.Where(t => RuleTarget.TryParse(t, out var target) && target switch
            {
                RecordTarget => true,
                FieldTarget f => visibleFields.Contains(f.FieldId),
                BlockTarget b => visibleBlockIds.Contains(b.BlockId),
                _ => false
            }).ToList();
            if (targets.Count == 0) continue;
            result.Add(new SchemaRule(rule.Kind, rule.Condition, targets,
                rule.OptionIds.Select(id => $"opt_{id}").ToList(), rule.MessageI18n));
        }
        return result;
    }

    /// <summary>我看得到的參照欄位 → 目標名稱與 light 網址；目標已不存在的略過。</summary>
    private async Task<Dictionary<long, SchemaReference>> ReferencesOfAsync(
        Module module, EffectivePermissions p, bool guardedPickers, (Module Module, EffectivePermissions Permissions)? header,
        CancellationToken ct)
    {
        var result = new Dictionary<long, SchemaReference>();
        var fields = module.Blocks.SelectMany(b => b.Fields)
            .Where(f => f is { Type: FieldType.Reference, Status: FieldStatus.Active, Config.RefTarget: not null } && p.CanSee(f));
        foreach (var f in fields)
        {
            var target = f.Config.RefTarget!;
            if (target.Kind == ReferenceTarget.ModuleKind)
            {
                var targetModule = await modules.GetByKeyAsync(target.Key, includeChildren: f.Config.ParentFilter is not null, ct);
                if (targetModule is null) continue;
                var lightUrl = $"/modules/{target.Key}/records/light";
                var linePick = guardedPickers && f.Config.LinePick is not null;
                var pickUrl = linePick ? $"/fields/{f.Id}/line-options"
                    : guardedPickers && (f.Config.RefGuard is not null || f.Config.ParentFilter is not null
                        || f.Config.Lookup?.CandidateFieldId is not null)
                    ? $"{lightUrl}?sourceModule={Uri.EscapeDataString(module.Key)}&sourceField={Uri.EscapeDataString(f.Key)}" : null;
                var parent = guardedPickers ? ParentOf(f, module, p, header, targetModule) : null;
                SchemaParent? lookupParent = null;
                LookupSelfInfo? lookupSelf = null;
                if (guardedPickers && f.Config.Lookup is { CandidateFieldId: not null } lookup)
                {
                    if (lookup.Match.Any(m => m.EqSpecial is not null)) lookupSelf = await LookupSelfOfAsync(module, lookup, ct);
                    else if (parent is null) lookupParent = LookupParentOf(lookup, module, p, header);
                }
                result[f.Id] = new SchemaReference(target.Kind, target.Key, targetModule.NameI18n, lightUrl, pickUrl,
                    parent ?? lookupParent, linePick ? true : null, lookupParent is null ? null : true, lookupSelf);
            }
            else if (providers.Get(target.Key) is { } provider)
                result[f.Id] = new SchemaReference(target.Kind, target.Key, provider.Name, $"/entities/{target.Key}/light");
        }
        return result;
    }

    /// <summary>查表候選的上層欄位（第一個引用本模組或表頭的條件）；空白時照樣可以挑（ParentOptional）。</summary>
    private static SchemaParent? LookupParentOf(
        LookupConfig lookup, Module module, EffectivePermissions p, (Module Module, EffectivePermissions Permissions)? header)
    {
        if (lookup.Match.FirstOrDefault(m => m.EqFieldId is not null) is not { } match) return null;
        var holder = match.EqParent ? header?.Module : module;
        var source = holder?.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Id == match.EqFieldId && f.Status == FieldStatus.Active);
        if (source is null || !(match.EqParent ? header!.Value.Permissions : p).CanSee(source)) return null;
        return new SchemaParent(source.Key, match.EqParent ? ParentFilterConfig.HeaderScope : null, source.LabelI18n);
    }

    private async Task<LookupSelfInfo?> LookupSelfOfAsync(Module module, LookupConfig lookup, CancellationToken ct)
    {
        if (await modules.GetByIdAsync(lookup.ModuleId, includeChildren: true, ct) is not { } detail) return null;
        var own = module.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Id == lookup.Baseline?.FieldId);
        return new LookupSelfInfo(detail.Key, LookupReader.KeyOfField(lookup.CandidateFieldId!.Value),
            lookup.Baseline is { RefFieldId: null } ? own?.Key : null,
            lookup.ActiveFieldId is { } active ? LookupReader.KeyOfField(active) : null, lookup.Except);
    }

    /// <summary>上層欄位看得到、設定仍有效時才告訴表單監聽哪個欄位；否則挑選清單由伺服器回空（fail closed）。</summary>
    private static SchemaParent? ParentOf(
        Field field, Module module, EffectivePermissions p, (Module Module, EffectivePermissions Permissions)? header, Module target)
    {
        if (ParentFilterRules.Resolve(field.Config, module, header?.Module, target) is not var (source, _)) return null;
        var onHeader = field.Config.ParentFilter!.OnHeader;
        var visible = onHeader ? header!.Value.Permissions.CanSee(source) : p.CanSee(source);
        return visible ? new SchemaParent(source.Key, field.Config.ParentFilter.Scope, source.LabelI18n) : null;
    }

    /// <summary>唯讀欄位複製一份 Config 設 ReadOnly；選項 Active = 啟用且我能選（決策 3）。</summary>
    /// <summary>被 toleranceField 指到的欄位補上 <see cref="SchemaField.ToleranceFallbackPercent"/>；沒有這種欄位時原樣回傳、版本字串不變。</summary>
    private async Task<(List<SchemaBlock> Blocks, List<SchemaDetail>? Details, string Tag)> ToleranceFallbacksAsync(
        Module module, List<SchemaBlock> blocks, List<SchemaDetail>? details, CancellationToken ct)
    {
        var targets = new Dictionary<long, (Module Line, Field Qty)>();
        void Collect(Module m)
        {
            foreach (var qty in m.Blocks.SelectMany(b => b.Fields).Where(f => f.Config.ToleranceFieldId is not null))
                targets[qty.Config.ToleranceFieldId!.Value] = (m, qty);
        }
        Collect(module);
        foreach (var d in details ?? [])
            if (await modules.GetByKeyAsync(d.ModuleKey, includeChildren: true, ct) is { } child) Collect(child);
        if (targets.Count == 0) return (blocks, details, "");

        var all = await conversions.ListAsync(ct);
        var fallbacks = targets.ToDictionary(t => t.Key, t => ConversionService.TolerancePercent.FallbackOf(all, t.Value.Line, t.Value.Qty));
        SchemaField With(SchemaField f) => fallbacks.TryGetValue(f.Id, out var v) ? f with { ToleranceFallbackPercent = v } : f;
        var tag = ".tol" + string.Join("-", fallbacks.OrderBy(kv => kv.Key).Select(kv => kv.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        return (blocks.Select(b => b with { Fields = b.Fields.Select(With).ToList() }).ToList(),
            details?.Select(d => d with { Fields = d.Fields.Select(With).ToList() }).ToList(), tag);
    }

    private static SchemaField ToSchemaField(Field f, EffectivePermissions p, SchemaReference? reference) =>
        new(f.Id, f.Key, f.Type, f.LabelI18n,
            p.CanWrite(f) || f.Config.ReadOnly ? f.Config : f.Config with { ReadOnly = true },
            f.Options.OrderBy(o => o.Sequence).ThenBy(o => o.Id)
                .Select(o => new SchemaOption($"opt_{o.Id}", o.LabelI18n, o.Color,
                    o.Active && !p.UnselectableOptionIds.Contains(o.Id))).ToList(),
            reference,
            p.Frozen.TryGetValue(f.Id, out var owner) ? new SchemaLock(owner.AppKey, owner.AppName) : null);
}

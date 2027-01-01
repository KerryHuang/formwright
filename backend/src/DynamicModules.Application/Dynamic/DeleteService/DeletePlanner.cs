using DynamicModules.Domain.Approvals;
using DynamicModules.Application.Dynamic.DeleteService.Data;
using DynamicModules.Application.Dynamic.EventService;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Formulas;
using DynamicModules.Domain.Modules;
using DynamicModules.Domain.Reports;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Domain.Rules;
using DynamicModules.Domain.ValueObjects;

namespace DynamicModules.Application.Dynamic.DeleteService;

/// <summary>
/// 刪除應用程式時的共用主檔豁免（共用主檔設計 §7 刪除第 2、4 點）：MasterModuleKeys 是它 requires.masters 的主檔模組，
/// 擁有者在刪除集合裡的轉換、事件引用到它們時視為集合內（主檔模組本身不會被刪）；ExemptFieldIds 是它貢獻的欄位
/// （含清除集合），它們對成員模組的參照與設定引用不構成阻擋。OwnedConversionIds 是它的整合建立的轉換（#179）：
/// 跟著擁有者一起移除，掛在夥伴的來源模組上也不構成阻擋。以 id 認，不以代號認（同代號重建的是客戶的，審查必修 1）。
/// </summary>
public record AppDeleteScope(IReadOnlySet<string> MasterModuleKeys, IReadOnlySet<long> ExemptFieldIds)
{
    public IReadOnlySet<long> OwnedConversionIds { get; init; } = new HashSet<long>();

    /// <summary>
    /// 卸除集合（s2e §4.15）：一起卸除的整合欄位、事件、檢查（轉換併入 <see cref="OwnedConversionIds"/>）。只豁免兩件事：
    /// 集合內欄位的啟用狀態，與集合內項目之間的引用；集合外引用由 <see cref="DeletePlanner.UninstallFieldBlockersAsync"/> 以完整欄位規劃照常阻擋。
    /// </summary>
    public IReadOnlySet<long> UninstallFieldIds { get; init; } = new HashSet<long>();
    public IReadOnlySet<long> UninstallSourceIds { get; init; } = new HashSet<long>();
    public IReadOnlySet<long> UninstallEventIds { get; init; } = new HashSet<long>();
    public IReadOnlySet<long> UninstallCheckIds { get; init; } = new HashSet<long>();

    internal bool Exempt(long fieldId) => ExemptFieldIds.Contains(fieldId) || UninstallFieldIds.Contains(fieldId);
}

/// <summary>刪除計畫：檢查結果，加上實際要刪的目標 Id（執行時重新載入追蹤實體）。</summary>
public record DeletePlan(DeleteCheckResponse Check, long ModuleId, IReadOnlyList<long> FieldIds, IReadOnlyList<long> BlockIds);

/// <summary>
/// 盤點模組、欄位、區塊能不能刪（未啟用、無資料、未被引用，規則見設計文件）並算出清除筆數。
/// 只讀取，不修改；命令與預檢共用，確保預告與實際行為一致。
/// </summary>
public class DeletePlanner(IDeletionRepository data, IApprovalFlowRepository approvalFlows, DynamicModules.Application.Common.RequestLocale requestLocale,
    TraceService.TraceTotalDependencies traceTotals, PlanService.PlanFieldGuard plans)
{
    /// <param name="alsoDeleting">
    /// 同一個動作一起刪除的模組鍵（刪除整個應用程式時是全部成員）。集合內的模組彼此的引用不算被引用，
    /// 模組本身的狀態也不另擋（應用程式已先確認是關閉的）；其餘規則不變。只對 <see cref="DeleteTarget.Module"/> 有意義。
    /// </param>
    /// <param name="scope">刪除應用程式時的共用主檔豁免；其他情況為 null。</param>
    public async Task<DeletePlan?> PlanAsync(
        DeleteTarget target, string? key, long id, CancellationToken ct, IReadOnlySet<string>? alsoDeleting = null,
        AppDeleteScope? scope = null)
    {
        var all = await data.ListModulesAsync(ct);
        var module = target switch
        {
            DeleteTarget.Module => all.FirstOrDefault(m => m.Key == key),
            DeleteTarget.Field => all.FirstOrDefault(m => m.Blocks.Any(b => b.Fields.Any(f => f.Id == id))),
            _ => all.FirstOrDefault(m => m.Blocks.Any(b => b.Id == id))
        };
        if (module is null) return null;

        var blockers = new List<DeleteBlocker>();
        var views = await data.ListViewsAsync(ct);
        var reports = await data.ListReportsAsync(ct);
        var dashboards = await data.ListDashboardLayoutsAsync(ct);
        var conversions = await data.ListConversionsAsync(ct);
        IReadOnlyList<Field> fields;
        IReadOnlyList<Block> blocks;
        switch (target)
        {
            case DeleteTarget.Module:
                fields = module.Blocks.SelectMany(b => b.Fields).ToList();
                blocks = module.Blocks;
                await ModuleBlockersAsync(module, fields, all, reports, dashboards, conversions, blockers, alsoDeleting, scope, ct);
                break;
            case DeleteTarget.Field:
                fields = module.Blocks.SelectMany(b => b.Fields).Where(f => f.Id == id).ToList();
                blocks = [];
                await FieldBlockersAsync(module, fields, [], all, views, reports, dashboards, conversions, blockers, ct);
                break;
            default:
                var block = module.Blocks.Single(b => b.Id == id);
                fields = block.Fields;
                blocks = [block];
                if (module.Blocks.Count == 1)
                    blockers.Add(new(DeleteBlockerKind.LastBlock, module.Key, block.Id, Name(block.LabelI18n, $"#{block.Id}")));
                await FieldBlockersAsync(module, fields, [block.Id], all, views, reports, dashboards, conversions, blockers, ct);
                break;
        }

        await AddEffectBlockersAsync(target, module, fields, all, alsoDeleting, scope, blockers, ct);

        var fieldIds = fields.Select(f => f.Id).ToList();
        var purge = target == DeleteTarget.Module
            ? new PurgeCounts(await data.CountRecordsAsync(module.Id, deleted: true, ct),
                await data.CountIndexRowsByModuleAsync(module.Id, ct), await data.CountHistoryRowsByModuleAsync(module.Id, ct))
            : await FieldPurgeAsync(module, fields, ct);
        var distinct = WithModuleNames(blockers, all);
        return new DeletePlan(new DeleteCheckResponse(distinct.Count == 0, distinct, purge), module.Id, fieldIds,
            blocks.Select(b => b.Id).ToList());
    }

    private async Task<PurgeCounts> FieldPurgeAsync(Module module, IReadOnlyList<Field> fields, CancellationToken ct)
    {
        var keys = fields.Select(f => f.Key).ToList();
        var ids = fields.Select(f => f.Id).ToList();
        // 軟刪除記錄中帶有這些欄位值的筆數（清除時從 ValuesJson 拿掉）
        var soft = (await data.ListRecordsWithKeysAsync(module.Id, keys, ct)).Count(r => r.DeleteFlag);
        return new PurgeCounts(soft, await data.CountIndexRowsByFieldsAsync(ids, ct), await data.CountHistoryRowsByFieldsAsync(ids, ct));
    }

    private async Task ModuleBlockersAsync(
        Module module, IReadOnlyList<Field> fields, List<Module> all, List<Report> reports, List<DashboardLayoutSource> dashboards,
        List<Conversion> conversions, List<DeleteBlocker> blockers, IReadOnlySet<string>? alsoDeleting, AppDeleteScope? scope, CancellationToken ct)
    {
        if (alsoDeleting is null && module.Status is ModuleStatus.Active or ModuleStatus.Closed)
            blockers.Add(new(DeleteBlockerKind.ModuleActive, module.Key, module.Id, Name(module.NameI18n, module.Key)));
        var live = await data.CountRecordsAsync(module.Id, deleted: false, ct);
        if (live > 0)
            blockers.Add(new(DeleteBlockerKind.LiveRecords, module.Key, module.Id, Name(module.NameI18n, module.Key), live));

        var ownIds = fields.Select(f => f.Id).ToHashSet();
        foreach (var other in all.Where(m => m.Id != module.Id && alsoDeleting?.Contains(m.Key) != true))
            foreach (var f in other.Blocks.SelectMany(b => b.Fields).Where(f => scope?.Exempt(f.Id) != true))
            {
                if (f is { Type: FieldType.Reference, Config.RefTarget: { Kind: ReferenceTarget.ModuleKind } t } && t.Key == module.Key)
                    blockers.Add(FieldBlocker(DeleteBlockerKind.ReferenceField, other, f));
                AddFieldSourceBlockers(other, f, ownIds, blockers);
            }

        // 履約來源的模組（s2e §4.4 依賴保護）：列出被引用的追溯與加總欄位，同欄位層。刪整個積木包時由刪除流程一併清掉來源列，不擋
        if (alsoDeleting is null)
        {
            // 自動轉移的明細模組（s2e §4.9）：表頭不在這次一起刪除時擋
            if (WorkflowService.Auto.AutoTransitionRules.FieldIdsOnLines(module, all).Count > 0)
                blockers.Add(new(DeleteBlockerKind.AutoTransition, module.Key, module.Id, Name(module.NameI18n, module.Key)));
            var used = (await traceTotals.SourcesOfModuleAsync(module.Id, ct)).SelectMany(s => new[] { s.TraceFieldId, s.SumFieldId }).ToHashSet();
            foreach (var f in fields.Where(f => used.Contains(f.Id)))
                blockers.Add(FieldBlocker(DeleteBlockerKind.TraceTotalSource, module, f));
        }

        AddReportBlockers(reports, ownIds, [module.Key], blockers);
        AddDashboardBlockers(dashboards, ownIds, blockers);
        // 轉換定義的來源、目標與明細模組全在這次一起刪除的集合內：定義跟著應用程式一起移除（ModuleRemover），不算引用
        var outside = alsoDeleting is null ? conversions : conversions.Where(c => !InsideSet(c, all, alsoDeleting, scope)).ToList();
        AddConversionBlockers(outside, all, ownIds, [module.Id], [module.Key], blockers);
    }

    /// <summary>事件、跨記錄檢查、分錄設定引用了要刪的模組或欄位。同一個動作一起刪除的集合內的引用不算（ModuleRemover 會一起移除）。</summary>
    private async Task AddEffectBlockersAsync(
        DeleteTarget target, Module module, IReadOnlyList<Field> fields, List<Module> all,
        IReadOnlySet<string>? alsoDeleting, AppDeleteScope? scope, List<DeleteBlocker> blockers, CancellationToken ct)
    {
        var ids = fields.Select(f => f.Id).ToHashSet();
        var isModule = target == DeleteTarget.Module;
        bool Inside(IEnumerable<string> keys) => alsoDeleting is not null && keys.All(alsoDeleting.Contains);
        string? KeyOf(long moduleId) => all.FirstOrDefault(m => m.Id == moduleId)?.Key;
        // 擁有者（來源模組）在刪除集合裡、其餘引用的模組在集合或主檔模組裡：事件隨應用程式刪除
        bool OwnedInside(string? source, IEnumerable<string> keys) =>
            alsoDeleting is not null && source is not null && alsoDeleting.Contains(source)
            && keys.All(k => alsoDeleting.Contains(k) || scope?.MasterModuleKeys.Contains(k) == true);

        foreach (var e in (await data.ListEventsAsync(ct)).Where(e => scope?.UninstallEventIds.Contains(e.Id) != true))
        {
            var refs = EffectReferences.Of(e, KeyOf(e.SourceModuleId) ?? "");
            if ((isModule && refs.ModuleKeys.Contains(module.Key) || refs.FieldIds.Overlaps(ids))
                && !(isModule && (Inside(refs.ModuleKeys) || OwnedInside(KeyOf(e.SourceModuleId), refs.ModuleKeys))))
                blockers.Add(new(DeleteBlockerKind.Event, KeyOf(e.SourceModuleId), e.Id, Name(e.NameI18n, e.Key)));
        }
        foreach (var c in (await data.ListChecksAsync(ct)).Where(c => scope?.UninstallCheckIds.Contains(c.Id) != true))
        {
            var key = KeyOf(c.ModuleId);
            if ((isModule && c.ModuleId == module.Id || EffectReferences.Of(c).Overlaps(ids)) && !(isModule && key is not null && Inside([key])))
                blockers.Add(new(DeleteBlockerKind.Check, key, c.Id, Name(c.NameI18n, c.Key)));
        }
        foreach (var l in await data.ListLedgersAsync(ct))
        {
            var key = KeyOf(l.ModuleId);
            // 佔用帳佔的餘額分錄模組（審查 R3）：兩邊都在刪除集合內才放行
            var balanceKey = l.Definition.Allocation is { } alloc ? KeyOf(alloc.BalanceModuleId) : null;
            if ((isModule && (l.ModuleId == module.Id || l.Definition.Allocation?.BalanceModuleId == module.Id) || EffectReferences.Of(l).Overlaps(ids))
                && !(isModule && key is not null && Inside(balanceKey is null ? [key] : [key, balanceKey])))
                blockers.Add(new(DeleteBlockerKind.Ledger, key, l.Id, ModuleLabel(all, key)));
        }
        // 計畫（s4p4，T-P51）：跟著宣告它的應用程式一起移除時不算；移除夥伴應用程式（scope）時，只為了夥伴才引用的欄位也不算（D-121）
        var removing = isModule || scope is not null;
        foreach (var p in await plans.ListAsync(ct))
        {
            var owner = p.LogModuleId is { } log ? KeyOf(log) : null;
            if ((isModule && p.ModuleIds.Contains(module.Id) || (removing ? p.FieldIds.Except(p.Partner) : p.FieldIds).Any(ids.Contains)) && !(isModule && owner is not null && Inside([owner])))
                blockers.Add(new(DeleteBlockerKind.Plan, owner, p.LogModuleId ?? 0, Name(p.Name, p.Key)));
        }
    }

    /// <summary>
    /// 轉換在一起刪除的集合內：引用的模組全在集合內；或擁有者（來源模組）在集合內、其餘是主檔模組（共用主檔設計 §7 刪除第 2 點）。
    /// </summary>
    private bool InsideSet(Conversion c, List<Module> all, IReadOnlySet<string> keys, AppDeleteScope? scope = null)
    {
        if (scope?.OwnedConversionIds.Contains(c.Id) == true) return true;
        var d = c.Definition;
        var source = all.FirstOrDefault(m => m.Id == c.SourceModuleId)?.Key;
        var moduleKeys = new List<string?>
        {
            source, all.FirstOrDefault(m => m.Id == c.TargetModuleId)?.Key,
            d.Lines?.SourceModuleKey, d.Lines?.TargetModuleKey
        };
        if (moduleKeys.Where(k => k is not null).All(k => keys.Contains(k!))) return true;
        return scope is not null && source is not null && keys.Contains(source)
               && moduleKeys.Where(k => k is not null).All(k => keys.Contains(k!) || scope.MasterModuleKeys.Contains(k!));
    }

    /// <summary>
    /// 刪除應用程式時，它貢獻的欄位被應用程式以外的東西引用（客戶自己建的公式、規則、檢視、報表、儀表板、轉換、事件；共用主檔設計 §7 刪除第 1 點）。
    /// exempt 裡的欄位（它自己的貢獻）互相引用、ownReportIds（它自己的報表）、擁有者在集合內的轉換與事件都不算。
    /// </summary>
    public async Task<List<DeleteBlocker>> ContributionBlockersAsync(
        IReadOnlySet<long> contributed, IReadOnlySet<long> ownReportIds, IReadOnlySet<string> alsoDeleting, AppDeleteScope scope, CancellationToken ct)
    {
        var blockers = new List<DeleteBlocker>();
        if (contributed.Count == 0) return blockers;
        var all = await data.ListModulesAsync(ct);
        string? KeyOf(long moduleId) => all.FirstOrDefault(m => m.Id == moduleId)?.Key;
        foreach (var m in all.Where(m => !alsoDeleting.Contains(m.Key)))
        {
            foreach (var f in m.Blocks.SelectMany(b => b.Fields).Where(f => !scope.Exempt(f.Id)))
                AddFieldSourceBlockers(m, f, contributed, blockers);
            if (m.TitleFieldIds().Any(contributed.Contains)) blockers.Add(new(DeleteBlockerKind.TitleField, m.Key, m.Id, Name(m.NameI18n, m.Key)));
            if (m.SubjectPersonFieldId is { } sp && contributed.Contains(sp) || m.SubjectDepartmentFieldId is { } sd && contributed.Contains(sd))
                blockers.Add(new(DeleteBlockerKind.Subject, m.Key, m.Id, Name(m.NameI18n, m.Key)));
            foreach (var r in m.Rules.Where(r => RuleReferences.FieldIdsOf(r).Overlaps(contributed)))
                blockers.Add(new(DeleteBlockerKind.Rule, m.Key, r.Id, Name(r.MessageI18n, $"{r.Kind} #{r.Id}")));
            if (m.Workflow is { } w && contributed.Contains(w.StatusFieldId))
                blockers.Add(new(DeleteBlockerKind.Workflow, m.Key, w.Id, Name(m.NameI18n, m.Key)));
        }
        foreach (var v in await data.ListViewsAsync(ct))
        {
            if (KeyOf(v.ModuleId) is { } vk && alsoDeleting.Contains(vk)) continue;
            var refs = v.Columns.Concat(v.Sort.Select(s => s.Field)).ToHashSet();
            if (v.Filter is { } filter) refs.UnionWith(RuleReferences.ConditionFieldIdsOf(filter));
            if (refs.Overlaps(contributed)) blockers.Add(new(DeleteBlockerKind.View, KeyOf(v.ModuleId), v.Id, Name(v.NameI18n, $"#{v.Id}")));
        }
        AddReportBlockers((await data.ListReportsAsync(ct)).Where(r => !ownReportIds.Contains(r.Id)).ToList(), contributed, [], blockers);
        AddDashboardBlockers(await data.ListDashboardLayoutsAsync(ct), contributed, blockers);
        AddConversionBlockers((await data.ListConversionsAsync(ct)).Where(c => !InsideSet(c, all, alsoDeleting, scope)).ToList(), all, contributed, [], [], blockers);
        foreach (var e in (await data.ListEventsAsync(ct)).Where(e => !scope.UninstallEventIds.Contains(e.Id)))
        {
            var source = KeyOf(e.SourceModuleId);
            if (source is not null && alsoDeleting.Contains(source)) continue;
            if (EffectReferences.Of(e, source ?? "").FieldIds.Overlaps(contributed))
                blockers.Add(new(DeleteBlockerKind.Event, source, e.Id, Name(e.NameI18n, e.Key)));
        }
        // 檢查所屬的模組也在刪除集合內：它隨模組一起移除，不算外部引用（審查必修 9）；主檔模組上的檢查照樣阻擋，它自己裝的除外（在 UninstallCheckIds 裡）
        foreach (var c in (await data.ListChecksAsync(ct))
                     .Where(c => !scope.UninstallCheckIds.Contains(c.Id) && !(KeyOf(c.ModuleId) is { } ck && alsoDeleting.Contains(ck)) && EffectReferences.Of(c).Overlaps(contributed)))
            blockers.Add(new(DeleteBlockerKind.Check, KeyOf(c.ModuleId), c.Id, Name(c.NameI18n, c.Key)));
        // 帳簿同理：擁有者模組在刪除集合內就隨模組移除（待決 4）
        foreach (var l in (await data.ListLedgersAsync(ct))
                     .Where(l => !(KeyOf(l.ModuleId) is { } lk && alsoDeleting.Contains(lk)) && EffectReferences.Of(l).Overlaps(contributed)))
            blockers.Add(new(DeleteBlockerKind.Ledger, KeyOf(l.ModuleId), l.Id, ModuleLabel(all, KeyOf(l.ModuleId))));
        return WithModuleNames(blockers, all);
    }

    /// <summary>
    /// 卸除整合欄位（s2e §4.15）：每個欄位走和刪欄位相同的完整規劃（<see cref="FieldBlockersAsync"/>、<see cref="AddEffectBlockersAsync"/>），
    /// 只豁免集合內欄位的啟用狀態與集合內項目之間的引用；一起刪除的模組上的引用、它自己的報表跟著移除，不算阻擋。預檢與執行共用。
    /// </summary>
    public async Task<List<DeleteBlocker>> UninstallFieldBlockersAsync(
        IReadOnlyList<(Module Module, Field Field)> uninstall, IReadOnlySet<long> ownReportIds, IReadOnlySet<string> alsoDeleting,
        AppDeleteScope scope, CancellationToken ct)
    {
        var blockers = new List<DeleteBlocker>();
        if (uninstall.Count == 0) return blockers;
        var all = await data.ListModulesAsync(ct);
        var views = await data.ListViewsAsync(ct);
        var reports = (await data.ListReportsAsync(ct)).Where(r => !ownReportIds.Contains(r.Id)).ToList();
        var dashboards = await data.ListDashboardLayoutsAsync(ct);
        var conversions = (await data.ListConversionsAsync(ct)).Where(c => !InsideSet(c, all, alsoDeleting, scope)).ToList();
        foreach (var group in uninstall.GroupBy(x => x.Module.Id))
        {
            if (all.FirstOrDefault(m => m.Id == group.Key) is not { } module) continue;
            var ids = group.Select(x => x.Field.Id).ToHashSet();
            var fields = module.Blocks.SelectMany(b => b.Fields).Where(f => ids.Contains(f.Id)).ToList();
            await FieldBlockersAsync(module, fields, [], all, views, reports, dashboards, conversions, blockers, ct, scope);
            await AddEffectBlockersAsync(DeleteTarget.Field, module, fields, all, alsoDeleting, scope, blockers, ct);
        }
        return WithModuleNames(blockers.Where(b => b.ModuleKey is null || !alsoDeleting.Contains(b.ModuleKey)), all);
    }

    /// <summary>
    /// 刪欄位或區塊：targetFields 是要刪的欄位，blockIds 是要刪的區塊（欄位刪除時為空）。
    /// scope（卸除整合欄位時）：集合內欄位不擋啟用狀態，集合內欄位、履約來源、轉換之間的引用不算。
    /// </summary>
    private async Task FieldBlockersAsync(
        Module module, IReadOnlyList<Field> targetFields, IReadOnlyCollection<long> blockIds, List<Module> all,
        List<ListView> views, List<Report> reports, List<DashboardLayoutSource> dashboards, List<Conversion> conversions,
        List<DeleteBlocker> blockers, CancellationToken ct, AppDeleteScope? scope = null)
    {
        var ids = targetFields.Select(f => f.Id).ToHashSet();
        bool Inside(Field f) => ids.Contains(f.Id) || scope?.UninstallFieldIds.Contains(f.Id) == true;
        foreach (var f in targetFields)
        {
            if (f.Status == FieldStatus.Active && scope?.UninstallFieldIds.Contains(f.Id) != true)
                blockers.Add(FieldBlocker(DeleteBlockerKind.FieldActive, module, f));
            if (module.TitleFieldIds().Contains(f.Id))
                blockers.Add(FieldBlocker(DeleteBlockerKind.TitleField, module, f));
            if (module.SubjectPersonFieldId == f.Id || module.SubjectDepartmentFieldId == f.Id)
                blockers.Add(FieldBlocker(DeleteBlockerKind.Subject, module, f));
        }

        // 衍生欄位（公式、彙總）的值由其他欄位算出，不算資料；其餘看未軟刪除記錄是否有非空值
        var dataFields = targetFields.Where(f => f.Type is not (FieldType.Formula or FieldType.Rollup)).ToList();
        var counts = await data.CountLiveRecordsWithValueAsync(module.Id, dataFields.Select(f => f.Key).ToList(), ct);
        foreach (var f in dataFields.Where(f => counts.ContainsKey(f.Key)))
            blockers.Add(FieldBlocker(DeleteBlockerKind.FieldData, module, f) with { Count = counts[f.Key] });

        // 引用來源：停用的公式、規則、欄位也算（重新啟用時會壞掉）；一起被刪的欄位互相引用不算
        foreach (var m in all)
            foreach (var f in m.Blocks.SelectMany(b => b.Fields).Where(f => !Inside(f)))
                AddFieldSourceBlockers(m, f, ids, blockers);
        foreach (var m in all)
            foreach (var r in m.Rules)
            {
                var hitsField = RuleReferences.FieldIdsOf(r).Overlaps(ids);
                var hitsBlock = r.Targets.Any(t => RuleTarget.TryParse(t, out var rt) && rt is BlockTarget b && blockIds.Contains(b.BlockId));
                if (hitsField || hitsBlock)
                    blockers.Add(new(DeleteBlockerKind.Rule, m.Key, r.Id, Name(r.MessageI18n, $"{r.Kind} #{r.Id}")));
            }
        foreach (var v in views)
        {
            var refs = v.Columns.Concat(v.Sort.Select(s => s.Field)).ToHashSet();
            if (v.Filter is { } filter) refs.UnionWith(RuleReferences.ConditionFieldIdsOf(filter));
            if (refs.Overlaps(ids))
                blockers.Add(new(DeleteBlockerKind.View, all.FirstOrDefault(m => m.Id == v.ModuleId)?.Key, v.Id, Name(v.NameI18n, $"#{v.Id}")));
        }
        AddReportBlockers(reports, ids, [], blockers);
        AddDashboardBlockers(dashboards, ids, blockers);
        AddConversionBlockers(conversions, all, ids, [], [], blockers);
        foreach (var m in all.Where(m => m.Workflow is { } w && ids.Contains(w.StatusFieldId)))
            blockers.Add(new(DeleteBlockerKind.Workflow, m.Key, m.Workflow!.Id, Name(m.NameI18n, m.Key)));
        // 簽核流程的目前版本，以及進行中實例綁定或快照裡的版本（簽核設計 §8.6）
        foreach (var (flowId, flowKey, def) in await approvalFlows.ListDefinitionsInUseAsync(module.Id, ct))
            if (FieldClosure.ReferencedFields(def).Any(ids.Contains))
                blockers.Add(new(DeleteBlockerKind.ApprovalFlow, module.Key, flowId, flowKey));
        // 自動轉移條件引用的欄位與明細的表頭參照（s2e §4.9）
        var autoUsed = WorkflowService.Auto.AutoTransitionRules.FieldIdsOnLines(module, all);
        autoUsed.UnionWith(WorkflowService.Auto.AutoTransitionRules.HeaderFieldIds(module));   // 表頭條件（s3c K-05）
        foreach (var f in targetFields.Where(f => autoUsed.Contains(f.Id)))
            blockers.Add(FieldBlocker(DeleteBlockerKind.AutoTransition, module, f));
        // 履約來源引用的欄位（追溯、加總、目標與其上下限，s2e §4.4）；可手選追溯 derive 的目標欄位（§4.3）
        var traced = await traceTotals.FieldIdsAsync(ct, scope?.UninstallSourceIds, scope?.OwnedConversionIds);
        foreach (var f in targetFields.Where(f => traced.Contains(f.Id)))
            blockers.Add(FieldBlocker(DeleteBlockerKind.TraceTotalSource, module, f));
        foreach (var m in all)
            foreach (var f in m.Blocks.SelectMany(b => b.Fields).Where(f => !Inside(f) && f.Config.Derive?.Any(d => ids.Contains(d.To)) == true))
                blockers.Add(FieldBlocker(DeleteBlockerKind.LineTraceDerive, m, f));
        // 任務規則的觸發欄位、負責人、到期基準與條件（停用的規則也算，重新啟用時會壞掉）
        foreach (var rule in await data.ListTaskRulesAsync(ct))
            if (rule.ModuleId == module.Id && TaskRuleReferences.FieldIdsOf(rule).Overlaps(ids))
                blockers.Add(new(DeleteBlockerKind.TaskRule, module.Key, rule.Id, Name(rule.NameI18n, rule.Key)));
    }

    /// <summary>f 是否是公式、彙總或預設帶值設定，引用了 targetIds 裡的欄位。</summary>
    private void AddFieldSourceBlockers(Module owner, Field f, IReadOnlySet<long> targetIds, List<DeleteBlocker> blockers)
    {
        if (f.Type == FieldType.Formula && FormulaGraph.RefsOf(f).Overlaps(targetIds))
            blockers.Add(FieldBlocker(DeleteBlockerKind.Formula, owner, f));
        if (f.Type == FieldType.Rollup && ModuleRelations.RollupRefsOf(f).Overlaps(targetIds))
            blockers.Add(FieldBlocker(DeleteBlockerKind.Rollup, owner, f));
        if (f.Config.ParentDefaultFieldId is { } p && targetIds.Contains(p))
            blockers.Add(FieldBlocker(DeleteBlockerKind.ParentDefault, owner, f));
        if (f.Config.Fill is { } fill && fill.Map.Any(m => targetIds.Contains(m.From) || targetIds.Contains(m.To)
                || m.Convert is { } c && (c.Multiply is { } mul && targetIds.Contains(mul.FieldId) || c.Divide is { } div && targetIds.Contains(div.FieldId))))
            blockers.Add(FieldBlocker(DeleteBlockerKind.Fill, owner, f));
        // 目標狀態守衛引用的狀態欄位：沿用「帶值」這個阻擋類型（都是參照欄位的設定引用了別的欄位）
        else if (f.Config.RefGuard is { } guards && guards.Any(g => targetIds.Contains(g.FieldId)))
            blockers.Add(FieldBlocker(DeleteBlockerKind.Fill, owner, f));
        if (f.Config.ParentFilter is { } filter && (targetIds.Contains(filter.SourceFieldId) || targetIds.Contains(filter.TargetFieldId)))
            blockers.Add(FieldBlocker(DeleteBlockerKind.ParentFilter, owner, f));
        if (f.Config.ToleranceFieldId is { } t && targetIds.Contains(t))
            blockers.Add(FieldBlocker(DeleteBlockerKind.ToleranceField, owner, f));
        if (f.Config.DefaultChain?.Any(l => l.FieldIds().Any(targetIds.Contains)) == true
            || f.Config.Lookup?.FieldIds().Any(targetIds.Contains) == true
            || f.Config.ScaleFrom?.FieldIds().Any(targetIds.Contains) == true
            || f.Config.PerUnitOfFieldId is { } u && targetIds.Contains(u)
            || f.Config.FromUser is { } from && targetIds.Contains(from.FieldId))
            blockers.Add(FieldBlocker(DeleteBlockerKind.DefaultChain, owner, f));
    }

    /// <summary>轉換定義引用了這些欄位（對應、追溯、數量、固定值、明細條件欄位），或引用了這些模組（來源、目標、明細模組）。</summary>
    private void AddConversionBlockers(
        List<Conversion> conversions, List<Module> all, IReadOnlySet<long> fieldIds, IReadOnlyCollection<long> moduleIds,
        IReadOnlyCollection<string> moduleKeys, List<DeleteBlocker> blockers)
    {
        foreach (var c in conversions)
        {
            var d = c.Definition;
            var refs = d.Header.Copy.SelectMany(m => new[] { m.From, m.To }).Append(d.Header.SourceFieldId)
                .Concat((d.Header.Set ?? []).Select(v => v.FieldId)).ToList();
            if (d.Lines is { } l)
                refs.AddRange(l.Copy.SelectMany(m => new[] { m.From, m.To }).Concat([l.Quantity.From, l.Quantity.To, l.SourceLineFieldId]));
            // 明細條件（pb1 TD-06）：via 與條件欄位；選項只能停用不能刪，停用後由執行前重驗判成失效
            foreach (var w in (d.Lines?.AnyOf ?? []).Prepend(d.Lines?.Where).OfType<ConversionLineWhere>())   // s3c K-11：anyOf 同 where
                refs.AddRange(w.ViaFieldId is { } via ? [via, w.FieldId] : [w.FieldId]);
            // 子表（s2g5 D-109，fix2 C4）：複製的欄位、追溯欄位與兩個子表模組
            var sub = d.Lines?.SubLines;
            if (sub is not null)
            {
                refs.AddRange(sub.Copy.SelectMany(m => new[] { m.From, m.To }));
                if (sub.SourceFieldId is { } subTrace) refs.Add(subTrace);
                if (sub.Quantity is { } subQty) refs.AddRange([subQty.From, subQty.To]);
            }
            var hitsModule = moduleIds.Contains(c.SourceModuleId) || moduleIds.Contains(c.TargetModuleId)
                             || (d.Lines is { } lines && (moduleKeys.Contains(lines.SourceModuleKey) || moduleKeys.Contains(lines.TargetModuleKey)))
                             || (sub is not null && (moduleKeys.Contains(sub.SourceModuleKey) || moduleKeys.Contains(sub.TargetModuleKey)));
            // 刪模組時，被刪模組自己的欄位出現在定義裡也算引用（定義是屬於這個模組關係的）
            if (hitsModule || refs.Any(fieldIds.Contains))
                blockers.Add(new(DeleteBlockerKind.Conversion, all.FirstOrDefault(m => m.Id == c.SourceModuleId)?.Key, c.Id, Name(c.NameI18n, c.Key)));
        }
    }

    private void AddReportBlockers(List<Report> reports, IReadOnlySet<long> fieldIds, IReadOnlyCollection<string> moduleKeys, List<DeleteBlocker> blockers)
    {
        foreach (var r in reports)
        {
            var refs = ReportReferences.TryOf(r.DefinitionJson);
            // 定義讀不出來時無法證明沒引用，視為引用（fail-closed）
            if (refs is null || refs.FieldIds.Overlaps(fieldIds) || moduleKeys.Any(refs.ModuleKeys.Contains))
                blockers.Add(new(DeleteBlockerKind.Report, null, r.Id, Name(r.NameI18n, $"#{r.Id}")));
        }
    }

    /// <summary>儀表板卡片的排序鍵可指向欄位；指派版、自己的儀表板、個人版都算。版面讀不出來時視為引用（fail-closed）。</summary>
    private void AddDashboardBlockers(List<DashboardLayoutSource> dashboards, IReadOnlySet<long> fieldIds, List<DeleteBlocker> blockers)
    {
        foreach (var d in dashboards)
        {
            var refs = DashboardReferences.TryFieldIdsOf(d.LayoutJson);
            if (refs is null || refs.Overlaps(fieldIds))
                blockers.Add(new(d.IsPersonal ? DeleteBlockerKind.PersonalDashboard : DeleteBlockerKind.Dashboard, null, d.Id, Name(d.Name, $"#{d.Id}")));
        }
    }

    /// <summary>
    /// 去重，並替有模組代碼的原因帶模組顯示名稱（前端不顯示代碼）。Name 本身就是模組名的原因（模組啟用中、還有記錄、狀態機等）不重複帶。
    /// </summary>
    private List<DeleteBlocker> WithModuleNames(IEnumerable<DeleteBlocker> blockers, List<Module> all) =>
        blockers.DistinctBy(b => (b.Kind, b.ModuleKey, b.Id))
            .Select(b => b.ModuleName is null && b.ModuleKey is { } mk && all.FirstOrDefault(m => m.Key == mk) is { } owner
                && b.Kind is not (DeleteBlockerKind.ModuleActive or DeleteBlockerKind.LiveRecords) && Name(owner.NameI18n, owner.Key) is var label && label != b.Name
                ? b with { ModuleName = label } : b).ToList();

    private string ModuleLabel(List<Module> all, string? key) =>
        all.FirstOrDefault(m => m.Key == key) is { } m ? Name(m.NameI18n, m.Key) : key ?? "";

    private DeleteBlocker FieldBlocker(string kind, Module m, Field f) =>
        new(kind, m.Key, f.Id, Name(f.LabelI18n, f.Key), ModuleName: Name(m.NameI18n, m.Key));

    private string Name(I18nText? text, string fallback)
    {
        var resolved = text?.Resolve(requestLocale.Current);
        return string.IsNullOrWhiteSpace(resolved) ? fallback : resolved;
    }
}

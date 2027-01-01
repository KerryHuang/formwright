using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Security;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Modules;
using DynamicModules.Domain.Reports;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Domain.ValueObjects;

namespace DynamicModules.Application.Dynamic.ReportService;

/// <summary>一個模組與目前使用者對它的有效權限。</summary>
public sealed record ReportSide(Module Module, EffectivePermissions Perms, IReadOnlySet<long>? DetailRollups = null);

/// <summary>
/// 參照目標：同一個明細模組可以同時被一般參照與明細追溯指到，兩者判準不同（一般參照另外要明細自身的授權，vg1 U4），所以分開記。
/// </summary>
public readonly record struct ReportTargetKey(string Module, bool LineTrace)
{
    public static ReportTargetKey Of(Field reference) => new(reference.Config.RefTarget!.Key, reference.Config.Relation == ReferenceRelation.LineTrace);
}

/// <summary>定義涉及的模組：主、子、沿參照帶出的目標。不存在或未啟用的模組不在其中。</summary>
public sealed record ReportModuleSet(ReportSide? Main, ReportSide? Child, IReadOnlyDictionary<ReportTargetKey, ReportSide> Targets);

/// <summary>載入報表涉及的模組並逐一授權（與 <see cref="ReportRunner"/> 同一套路徑：明細子模組走表頭授權）。</summary>
public class ReportModuleLoader(IModuleRepository modules, IDynamicAccessGuard guard, TaskReportSource taskReports)
{
    /// <summary>
    /// 任何涉及的模組沒有 <paramref name="action"/> 權限就回 Denied。<paramref name="lenient"/> 時改為逐模組判斷：沒權限的模組不放進結果，
    /// 一併載入直接參照欄位的目標，且停用欄位的目標也載入（用於依觀看者遮蔽定義：停用不改變看得到什麼）。匯出時直接參照欄位的目標同樣要有 PrintExport，否則報表會繞過匯出權限。
    /// </summary>
    /// <param name="grants">匯出時和取數共用的授權；沒給（只判斷能不能匯出）就自己建一份。</param>
    public async Task<(ReportModuleSet? Set, ServiceResult? Denied)> LoadAsync(
        ReportDefinition d, PermissionAction action, CancellationToken ct, bool lenient = false, ReportGrants? grants = null)
    {
        var export = action != PermissionAction.PrintExport ? null : grants ?? new ReportGrants(guard, forExport: true);
        // 任務資料來源：虛擬模組，權限照任務可見範圍（載入時套），不看動作與 lenient（驗證、遮蔽、匯出都走這裡）
        if (ReportDatasets.IsTask(d.Dataset))
            return (new ReportModuleSet(new ReportSide(await taskReports.CatalogAsync(d.Dataset!, ct), TaskReportSource.Permissions), null,
                new Dictionary<ReportTargetKey, ReportSide>()), null);
        var withReferenceTargets = lenient || action == PermissionAction.PrintExport;
        var rollupSources = new Dictionary<long, Module?>();
        var main = await ActiveAsync(d.MainModuleKey, ct);
        ReportSide? mainSide = null;
        if (main is not null)
        {
            var access = await AccessAsync(main, null, action, export, ct);
            if (access.Permissions is null && !lenient) return (null, access.Denied);
            if (access.Permissions is not null) mainSide = new ReportSide(main, access.Permissions, await ReportRollups.DetailRollupsAsync(modules, main, rollupSources, ct));
        }

        Module? child = d.Child is null ? null : await ActiveAsync(d.Child.ModuleKey, ct);
        ReportSide? childSide = null;
        if (child is not null)
        {
            Module? parent = null;
            if (ModuleRelations.ParentKeyOf(child) is { } parentKey)
                parent = parentKey == main?.Key ? main : await ActiveAsync(parentKey, ct);
            if (parent is not null || ModuleRelations.ParentKeyOf(child) is null)
            {
                var access = await AccessAsync(child, parent, action, export, ct);
                if (access.Permissions is null && !lenient) return (null, access.Denied);
                if (access.Permissions is not null) childSide = new ReportSide(child, access.Permissions, await ReportRollups.DetailRollupsAsync(modules, child, rollupSources, ct));
            }
        }

        var targets = new Dictionary<ReportTargetKey, ReportSide>();
        async Task<ServiceResult?> AddTargetAsync(Field reference)
        {
            var key = ReportTargetKey.Of(reference);
            if (targets.ContainsKey(key) || await ActiveAsync(key.Module, ct) is not { } module) return null;
            // 目標是明細或子表（經明細追溯參照）時依根表頭授權（#539 修正第二、三輪，同 ReportRunner）：根表頭與其下每一層都要有權限，
            // 欄位遮罩用目標那一層 AuthorizeDetailAsync 的結果；任一層不存在或停用當成沒有權限。一般參照另外要明細自身的授權（同 IRecordGate.OpenReferencedAsync）
            var access = await TargetAccessAsync(module, key.LineTrace, action, export, ct);
            if (access.Permissions is not null) targets[key] = new ReportSide(module, access.Permissions, await ReportRollups.DetailRollupsAsync(modules, module, rollupSources, ct));
            return access.Permissions is null && !lenient ? access.Denied : null;
        }

        var refs = ReportRunner.AllRefs(d);
        foreach (var r in refs.Where(r => r.ViaFieldId is not null))
        {
            var source = r.Source == "main" ? main : r.Source == "child" ? child : null;
            var via = source?.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Id == r.ViaFieldId && (lenient || f.Status == FieldStatus.Active));
            if (via?.Config.RefTarget is not { Kind: ReferenceTarget.ModuleKind }) continue;
            if (await AddTargetAsync(via) is { } denied) return (null, denied);
        }
        if (withReferenceTargets)
            foreach (var r in refs.Where(r => r.ViaFieldId is null))
            {
                var source = r.Source == "main" ? main : r.Source == "child" ? child : null;
                var field = source?.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Id == r.FieldId && (lenient || f.Status == FieldStatus.Active));
                if (field is not { Type: FieldType.Reference, Config.RefTarget: { Kind: ReferenceTarget.ModuleKind } }) continue;
                if (await AddTargetAsync(field) is { } denied) return (null, denied);
            }
        return (new ReportModuleSet(mainSide, childSide, targets), null);
    }

    private async Task<AccessResult> AccessAsync(Module module, Module? parent, PermissionAction action, ReportGrants? export, CancellationToken ct)
    {
        if (export is not null) return await export.ExportAsync(module, parent, ct) is { } perms ? new AccessResult(perms, null) : new AccessResult(null, ServiceResult.Forbidden());
        return parent is null ? await guard.AuthorizeAsync(module, action, ct) : await guard.AuthorizeDetailAsync(parent, module, action, ct);
    }

    private async Task<AccessResult> TargetAccessAsync(Module module, bool lineTrace, PermissionAction action, ReportGrants? export, CancellationToken ct)
    {
        if (!ModuleRelations.IsDetail(module)) return await AccessAsync(module, null, action, export, ct);
        if (await DetailChain.OfAsync(module, k => ActiveAsync(k, ct)) is not { } chain) return new AccessResult(null, ServiceResult.Forbidden());
        AccessResult? last = null;
        var layers = await chain.AuthorizeAsync(
            async root => (last = await AccessAsync(root, null, action, export, ct)).Permissions,
            async (parent, layer) => (last = await AccessAsync(layer, parent, action, export, ct)).Permissions);
        if (layers is null) return last!;
        if (lineTrace) return new AccessResult(layers[^1], null);
        var own = await AccessAsync(module, null, action, export, ct);
        return own.Permissions is { } perms ? new AccessResult(layers[^1].Within(perms), null) : own;
    }

    private async Task<Module?> ActiveAsync(string key, CancellationToken ct) =>
        await modules.GetByKeyAsync(key, includeChildren: true, ct) is { } m && m.IsReadable() ? m : null;
}

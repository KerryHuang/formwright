using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Dynamic.RecordService.Data;
using DynamicModules.Application.Dynamic.References;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Modules;
using DynamicModules.Domain.Repositories.Dynamic;

namespace DynamicModules.Application.Dynamic.RecordService;

/// <summary>表頭回應裡的明細（已定決策 3）：每個啟用中明細模組的未刪除列，依 Id 遞增，照明細模組的權限過濾欄位。</summary>
public class DetailReader(IModuleRepository modules, IRecordRepository records, IDynamicAccessGuard guard, ReferenceResolver resolver,
    ITraceTotalRepository traceTotals, TraceService.TraceTotalActivity traceActivity)
{
    /// <param name="permissionsOf">給了就用它算每個明細模組的權限，不經過 guard（簽核人的臨時讀取權，設計 §10.1）。</param>
    /// <param name="referenceAccess">給了就用它判斷被參照模組能不能顯示標題（簽核人的臨時讀取，設計 §10.1）。</param>
    /// <returns>表頭沒有啟用中的明細模組時回 null（回應省略 details）。</returns>
    public async Task<IReadOnlyDictionary<string, IReadOnlyList<DynamicRecordResponse>>?> ReadAsync(
        Module parent, Record parentRecord, PermissionAction action, CancellationToken ct,
        Func<Module, Task<EffectivePermissions?>>? permissionsOf = null,
        Func<Module, CancellationToken, Task<EffectivePermissions?>>? referenceAccess = null)
    {
        var children = await DetailWriter.ReadableDetailModulesAsync(modules, parent, ct);
        if (children.Count == 0) return null;
        var result = new Dictionary<string, IReadOnlyList<DynamicRecordResponse>>();
        foreach (var child in children)
        {
            var p = permissionsOf is not null ? await permissionsOf(child) : (await guard.AuthorizeDetailAsync(parent, child, action, ct)).Permissions;
            if (p is null) continue;
            var parentField = ModuleRelations.DetailFieldOf(child)!;
            var rows = await records.ListByRefAsync(parentField.Id, parentRecord.Id.ToString(), ct);
            var refs = referenceAccess is null
                ? await resolver.ResolveAsync(child, p, rows, ct)
                : await resolver.ResolveAsync(child, p, rows, referenceAccess, ct);
            var manual = await ManualTraceFieldsAsync(parent, parentRecord, child, p, ct);
            result[child.Key] = rows.Select(r => r.ToResponse(child.Key, p, child, refs.GetValueOrDefault(r.Id)) with { ManualTraceFields = manual }).ToList();
        }
        return result;
    }

    /// <summary>
    /// 明細列目前可人工改的履約欄位代號（s2e §4.4「讀取」）：manual 是 baseline、沒有 Active 來源、讀者可寫（履約欄位本身是唯讀設定，不看它）、
    /// 有編輯權、表頭不在唯讀狀態。沒有履約欄位時回 null（回應省略）。同一張表頭底下每列相同。
    /// </summary>
    private async Task<IReadOnlyList<string>?> ManualTraceFieldsAsync(Module parent, Record parentRecord, Module child, EffectivePermissions p, CancellationToken ct)
    {
        var fields = TraceService.TraceTotalSnapshot.TraceFields(child);
        if (fields.Count == 0) return null;
        if (!p.Can(PermissionAction.Edit) || parent.Workflow?.IsLocked(RecordValueProcessor.Parse(parentRecord.ValuesJson)) == true) return [];
        var active = await traceActivity.ActiveTargetFieldsAsync(await traceTotals.ListSourcesAsync(ct), ct);
        return fields.Where(f => f.Config.TraceTotal!.AllowsBaseline && !active.Contains(f.Id) && p.CanWrite(f)).Select(f => f.Key).ToList();
    }
}

using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Dynamic.RecordService.Data;
using DynamicModules.Application.Dynamic.References;
using DynamicModules.Domain.Authorization;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Modules;
using DynamicModules.Domain.Repositories.Dynamic;

namespace DynamicModules.Application.Dynamic.RecordService;

/// <summary>表頭回應裡的明細（已定決策 3）：每個啟用中明細模組的未刪除列，依 Id 遞增，照明細模組的權限過濾欄位。</summary>
public class DetailReader(IModuleRepository modules, IRecordRepository records, IDynamicAccessGuard guard, ReferenceResolver resolver,
    ITraceTotalRepository traceTotals, TraceService.TraceTotalActivity traceActivity,
    Domain.FieldTypes.FieldTypeRegistry registry, Common.Time.IBusinessTime time, AllocationService.DueMarks dueMarks,
    WorkflowService.StateEditGate stateEdit, ScaleFromResolver scales)
{
    /// <param name="permissionsOf">給了就用它算每個明細模組的權限，不經過 guard（簽核人的臨時讀取權，設計 §10.1）。</param>
    /// <param name="referenceAccess">給了就用它判斷被參照模組能不能顯示標題（簽核人的臨時讀取，設計 §10.1）。</param>
    /// <param name="stateLocked">子表遞迴用：最上層表頭對讀者是否被狀態的可修改群組鎖住（gr1 設計 §6）；最上層呼叫不給，由這裡算一次。</param>
    /// <param name="parentScope">子表遞迴用：上一層明細列讀取時套的範圍；最上層呼叫不給，由明細權限依表頭取。</param>
    /// <param name="loss">讀取（Read）時給：明細或子表列因上層當下不在範圍內被排除就記在這裡，呼叫端據此不回不完整的內容（#539 修正第三輪）。</param>
    /// <returns>表頭沒有啟用中的明細模組時回 null（回應省略 details）。</returns>
    /// <remarks>
    /// 讀取（Read）時明細列只採「範圍經明細欄位回到表頭」那一次查詢讀到的（#539 修正第一輪）：表頭判斷完範圍、再讀明細之間表頭移出範圍，
    /// 明細就不輸出。新增、修改回應的是寫入者自己剛寫的內容（可能還沒存檔），照舊讀。臨時讀取權的範圍是全部，查到的和不帶範圍相同。
    /// </remarks>
    public async Task<IReadOnlyDictionary<string, IReadOnlyList<DynamicRecordResponse>>?> ReadAsync(
        Module parent, Record parentRecord, PermissionAction action, CancellationToken ct,
        Func<Module, Task<EffectivePermissions?>>? permissionsOf = null,
        Func<Module, CancellationToken, Task<EffectivePermissions?>>? referenceAccess = null, bool? stateLocked = null,
        RecordScope? parentScope = null, ScopeLoss? loss = null)
    {
        var children = await DetailWriter.ReadableDetailModulesAsync(modules, parent, ct);
        if (children.Count == 0) return null;
        // 明細模組沒有自己的狀態機：直接以明細當入口時看不到表頭，人工輸入一律關閉（fail closed）
        var locked = stateLocked ?? (ModuleRelations.IsDetail(parent) || await stateEdit.LockedAsync(parent, parentRecord, ct));
        var result = new Dictionary<string, IReadOnlyList<DynamicRecordResponse>>();
        foreach (var child in children)
        {
            var p = permissionsOf is not null ? await permissionsOf(child) : (await guard.AuthorizeDetailAsync(parent, child, action, ct)).Permissions;
            if (p is null) continue;
            var parentField = ModuleRelations.DetailFieldOf(child)!;
            var rowsScope = (parentScope ?? p.RowsScope(parent)).UnderParent(parentField);
            var rows = action == PermissionAction.Read
                ? (loss ?? new ScopeLoss()).Rows(await records.ListByRefInScopeAsync(parentField.Id, parentRecord.Id.ToString(), rowsScope, ct))
                : await records.ListByRefAsync(parentField.Id, parentRecord.Id.ToString(), ct);
            var refs = referenceAccess is null
                ? await resolver.ResolveAsync(child, p, rows, ct)
                : await resolver.ResolveAsync(child, p, rows, referenceAccess, ct);
            var manual = await ManualTraceFieldsAsync(parent, parentRecord, child, p, rows, locked, ct);
            var ruleReadOnly = manual is not null && manual.Values.Any(m => m.Count > 0) ? await RuleReadOnlyAsync(child, ct) : null;
            var due = await dueMarks.ForAsync(child, rows, p.HiddenFieldIds, ct);
            var responses = rows.Select(r => r.ToResponse(child.Key, p, child, refs.GetValueOrDefault(r.Id))
                with { ManualTraceFields = manual is null ? null : ruleReadOnly is null ? manual[r.Id] : ruleReadOnly(r, manual[r.Id]), DueState = due.GetValueOrDefault(r.Id) }).ToList();
            var headerValues = RecordValueProcessor.Parse(parentRecord.ValuesJson);
            for (var i = 0; i < rows.Count; i++)
                responses[i] = await scales.WithAmountScalesAsync(child, rows[i], responses[i], headerValues, ct);
            // 子表（s2g5 C-05）：明細列帶回自己的子表列；授權同表頭（guard 往上找到最上層表頭），表頭本身是明細時不再往下
            if (!ModuleRelations.IsDetail(parent) && (await DetailWriter.ReadableDetailModulesAsync(modules, child, ct)).Count > 0)
                for (var i = 0; i < rows.Count; i++)
                    responses[i] = responses[i] with { Details = await ReadAsync(child, rows[i], action, ct, permissionsOf, referenceAccess, locked, rowsScope, loss) };
            result[child.Key] = responses;
        }
        return result;
    }

    /// <summary>規則唯讀（審查建議 4）：每一列以它的保存值算規則，被唯讀的履約欄位不開放，同人工輸入寫入路徑。</summary>
    private async Task<Func<Record, IReadOnlyList<string>, IReadOnlyList<string>>> RuleReadOnlyAsync(Module child, CancellationToken ct)
    {
        var userIds = await modules.ListUserIdsAsync(ct);
        var today = time.Today;
        return (row, manual) =>
        {
            var values = RecordValueProcessor.Parse(row.ValuesJson);
            var locked = Domain.Rules.RuleEngine.Evaluate(child, values, values, registry, userIds, today).ReadOnlyFieldIds;
            return locked.Count == 0 ? manual : manual.Where(k => child.Blocks.SelectMany(b => b.Fields).First(f => f.Key == k) is var f && !locked.Contains(f.Id)).ToList();
        };
    }

    /// <summary>
    /// 每一列目前可人工改的履約欄位代號（s2e §4.4「讀取」）：manual 是 baseline、沒有適用的 Active 來源（§4.12 逐列看 where）、讀者可寫（履約欄位本身是唯讀設定，不看它）、
    /// 有編輯權、表頭不在唯讀狀態、表頭沒有被狀態的可修改群組鎖住（<paramref name="stateLocked"/>，gr1 設計 §6）。沒有履約欄位時回 null（回應省略）。
    /// 規則唯讀逐列另外排除（<see cref="RuleReadOnlyAsync"/>）。
    /// </summary>
    private async Task<Dictionary<long, IReadOnlyList<string>>?> ManualTraceFieldsAsync(
        Module parent, Record parentRecord, Module child, EffectivePermissions p, IReadOnlyList<Record> rows, bool stateLocked, CancellationToken ct)
    {
        var fields = TraceService.TraceTotalSnapshot.TraceFields(child);
        if (fields.Count == 0) return null;
        if (!p.Can(PermissionAction.Edit) || stateLocked || parent.Workflow?.IsLocked(RecordValueProcessor.Parse(parentRecord.ValuesJson)) == true)
            return rows.ToDictionary(r => r.Id, _ => (IReadOnlyList<string>)[]);
        var candidates = fields.Where(f => f.Config.TraceTotal!.AllowsBaseline && p.CanWrite(f)).ToList();
        var active = candidates.Count == 0 ? [] : await traceActivity.ActiveSourcesAsync(await traceTotals.ListSourcesAsync(ct), ct);
        var result = new Dictionary<long, IReadOnlyList<string>>();
        foreach (var row in rows)
        {
            var values = RecordValueProcessor.Parse(row.ValuesJson);
            var open = new List<string>();
            // 逐列看適用條件（s2e §4.12）；判斷用的欄位失效（null）不列入（讀取不回 409，fail closed）
            // 讀者判斷不了條件時也不列入（vg1 設計 §7.4）：清單不隨看不到的條件值改變
            foreach (var f in candidates)
                if (await traceActivity.CanJudgeAsync(child, f, active, p.CanSee, values, ct)
                    && await traceActivity.LockedAsync(child, f, active, values, ct) == false) open.Add(f.Key);
            result[row.Id] = open;
        }
        return result;
    }

    /// <summary>
    /// 目前使用者以修改權看這筆表頭，明細（含子表）有沒有任何一格可人工改的履約欄位：和 <see cref="ReadAsync"/> 帶回的 manualTraceFields
    /// 同一份判斷（逐列適用條件、規則唯讀），給編輯等級用（fl1 第四次複審 M6）。表頭唯讀狀態、不在可修改群組時一律 false。
    /// </summary>
    public async Task<bool> ManualTraceOpenAsync(Module parent, Record parentRecord, CancellationToken ct, bool? stateLocked = null)
    {
        var locked = stateLocked ?? (ModuleRelations.IsDetail(parent) || await stateEdit.LockedAsync(parent, parentRecord, ct));
        foreach (var child in await DetailWriter.ReadableDetailModulesAsync(modules, parent, ct))
        {
            if ((await guard.AuthorizeDetailAsync(parent, child, PermissionAction.Edit, ct)).Permissions is not { } p) continue;
            var rows = await records.ListByRefAsync(ModuleRelations.DetailFieldOf(child)!.Id, parentRecord.Id.ToString(), ct);
            if (await ManualTraceFieldsAsync(parent, parentRecord, child, p, rows, locked, ct) is { } manual && manual.Values.Any(m => m.Count > 0))
            {
                var ruleReadOnly = await RuleReadOnlyAsync(child, ct);
                if (rows.Any(r => ruleReadOnly(r, manual[r.Id]).Count > 0)) return true;
            }
            if (!ModuleRelations.IsDetail(parent) && (await DetailWriter.ReadableDetailModulesAsync(modules, child, ct)).Count > 0)
                foreach (var row in rows)
                    if (await ManualTraceOpenAsync(child, row, ct, locked)) return true;
        }
        return false;
    }
}

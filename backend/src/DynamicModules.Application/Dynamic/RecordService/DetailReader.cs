using System.Globalization;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Dynamic.RecordService.Data;
using DynamicModules.Application.Dynamic.References;
using DynamicModules.Domain.Authorization;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.FieldTypes.Handlers;
using DynamicModules.Domain.Modules;
using DynamicModules.Domain.Repositories.Dynamic;

namespace DynamicModules.Application.Dynamic.RecordService;

/// <summary>表頭回應裡的明細（已定決策 3）：每個啟用中明細模組的未刪除列，依 Id 遞增，照明細模組的權限過濾欄位。</summary>
public class DetailReader(IModuleRepository modules, IRecordRepository records, IDynamicAccessGuard guard, ReferenceResolver resolver,
    ITraceTotalRepository traceTotals, TraceService.TraceTotalActivity traceActivity,
    Domain.FieldTypes.FieldTypeRegistry registry, Common.Time.IBusinessTime time, AllocationService.DueMarks dueMarks,
    WorkflowService.StateEditGate stateEdit, ScaleFromResolver scales, PlanService.PlanOutputText planOutputs)
{
    /// <param name="permissionsOf">給了就用它算每個明細模組的權限，不經過 guard（簽核人的臨時讀取權，設計 §10.1）。</param>
    /// <param name="referenceAccess">給了就用它判斷被參照模組能不能顯示標題（簽核人的臨時讀取，設計 §10.1）。</param>
    /// <param name="loss">讀取（Read）時給：明細或子表列因上層當下不在範圍內被排除就記在這裡，呼叫端據此不回不完整的內容（#539 修正第三輪）。</param>
    /// <returns>表頭沒有啟用中的明細模組時回 null（回應省略 details）。</returns>
    /// <remarks>
    /// 讀取（Read）時明細列只採「範圍經明細欄位回到表頭」那一次查詢讀到的（#539 修正第一輪）：表頭判斷完範圍、再讀明細之間表頭移出範圍，
    /// 明細就不輸出。新增、修改回應的是寫入者自己剛寫的內容（可能還沒存檔），照舊讀。臨時讀取權的範圍是全部，查到的和不帶範圍相同。
    /// </remarks>
    public async Task<IReadOnlyDictionary<string, IReadOnlyList<DynamicRecordResponse>>?> ReadAsync(
        Module parent, Record parentRecord, PermissionAction action, CancellationToken ct,
        Func<Module, Task<EffectivePermissions?>>? permissionsOf = null,
        Func<Module, CancellationToken, Task<EffectivePermissions?>>? referenceAccess = null, ScopeLoss? loss = null)
    {
        var children = await DetailWriter.ReadableDetailModulesAsync(modules, parent, ct);
        if (children.Count == 0) return null;
        // 明細模組沒有自己的狀態機：直接以明細當入口時看不到表頭，人工輸入一律關閉（fail closed）
        var locked = ModuleRelations.IsDetail(parent) || await stateEdit.LockedAsync(parent, parentRecord, ct);
        var level = new Level(action, locked, permissionsOf, referenceAccess, loss ?? new ScopeLoss());
        return (await LevelAsync(parent, [parentRecord], children, level, null, ct))[parentRecord.Id];
    }

    /// <summary>整個讀取共用的輸入；<paramref name="StateLocked"/> 是最上層表頭對讀者是否被狀態的可修改群組鎖住（gr1 設計 §6），只算一次。</summary>
    private sealed record Level(PermissionAction Action, bool StateLocked, Func<Module, Task<EffectivePermissions?>>? PermissionsOf,
        Func<Module, CancellationToken, Task<EffectivePermissions?>>? ReferenceAccess, ScopeLoss Loss);

    /// <summary>
    /// 一層的明細：<paramref name="parents"/> 全部一起處理，每個明細模組只授權、查詢一次，子表的次數不隨明細列數成長（#589）。
    /// 回傳每個上層列自己的明細。<paramref name="parentScope"/> 是上一層明細列讀取時套的範圍；最上層是 null，由明細權限依表頭取。
    /// </summary>
    private async Task<Dictionary<long, Dictionary<string, IReadOnlyList<DynamicRecordResponse>>>> LevelAsync(
        Module parent, IReadOnlyList<Record> parents, IReadOnlyList<Module> children, Level level, RecordScope? parentScope, CancellationToken ct)
    {
        var result = parents.ToDictionary(x => x.Id, _ => new Dictionary<string, IReadOnlyList<DynamicRecordResponse>>());
        var parentValues = parents.ToDictionary(x => x.Id, x => RecordValueProcessor.Parse(x.ValuesJson));
        foreach (var child in children)
        {
            var p = level.PermissionsOf is not null
                ? await level.PermissionsOf(child)
                : (await guard.AuthorizeDetailAsync(parent, child, level.Action, ct)).Permissions;
            if (p is null) continue;
            var parentField = ModuleRelations.DetailFieldOf(child)!;
            var rowsScope = (parentScope ?? p.RowsScope(parent)).UnderParent(parentField);
            var keys = KeysOf(parents);
            // 單一上層照舊用單鍵查詢
            var rows = level.Action == PermissionAction.Read
                ? level.Loss.Rows(keys is [var scoped]
                    ? await records.ListByRefInScopeAsync(parentField.Id, scoped, rowsScope, ct)
                    : await records.ListByRefKeysInScopeAsync(parentField.Id, keys, rowsScope, ct))
                : await RowsAsync(parentField, keys, ct);
            var owners = OwnersOf(parents, parentField, rows);
            var refs = level.ReferenceAccess is null
                ? await resolver.ResolveAsync(child, p, rows, ct)
                : await resolver.ResolveAsync(child, p, rows, level.ReferenceAccess, ct);
            var manual = await ManualTraceFieldsAsync(child, p, rows,
                r => level.StateLocked || parent.Workflow?.IsLocked(parentValues[owners[r.Id]]) == true, ct);
            var ruleReadOnly = manual is not null && manual.Values.Any(m => m.Count > 0) ? await RuleReadOnlyAsync(child, ct) : null;
            var due = await dueMarks.ForAsync(child, rows, p.HiddenFieldIds, ct);
            var responses = rows.Select(r => r.ToResponse(child.Key, p, child, refs.GetValueOrDefault(r.Id))
                with { ManualTraceFields = manual is null ? null : ruleReadOnly is null ? manual[r.Id] : ruleReadOnly(r, manual[r.Id]), DueState = due.GetValueOrDefault(r.Id) }).ToList();
            if (child.PlanKey is not null) responses = [.. await planOutputs.ApplyAsync(child, p, rows, responses, ct)];
            for (var i = 0; i < rows.Count; i++)
                responses[i] = await scales.WithAmountScalesAsync(child, rows[i], responses[i], parentValues[owners[rows[i].Id]], ct);
            // 子表（s2g5 C-05）：明細列帶回自己的子表列；授權同表頭（guard 往上找到最上層表頭），表頭本身是明細時不再往下
            if (rows.Count > 0 && !ModuleRelations.IsDetail(parent)
                && await DetailWriter.ReadableDetailModulesAsync(modules, child, ct) is { Count: > 0 } subs)
            {
                var nested = await LevelAsync(child, rows, subs, level, rowsScope, ct);
                for (var i = 0; i < rows.Count; i++) responses[i] = responses[i] with { Details = nested[rows[i].Id] };
            }
            var byParent = rows.Select((r, i) => (Parent: owners[r.Id], Response: responses[i])).ToLookup(x => x.Parent, x => x.Response);
            foreach (var x in parents) result[x.Id][child.Key] = byParent[x.Id].ToList();
        }
        return result;
    }

    private static List<string> KeysOf(IReadOnlyList<Record> parents) => parents.Select(x => x.Id.ToString(CultureInfo.InvariantCulture)).ToList();

    /// <summary>指向這些上層列的明細列（不套範圍；寫入回應與編輯等級用）。</summary>
    private Task<IReadOnlyList<Record>> RowsAsync(Field parentField, List<string> keys, CancellationToken ct) =>
        keys is [var only] ? records.ListByRefAsync(parentField.Id, only, ct) : records.ListByRefKeysAsync(parentField.Id, keys, ct);

    /// <summary>明細列 Id → 它所屬的上層列 Id（依明細欄位的值）。</summary>
    private static Dictionary<long, long> OwnersOf(IReadOnlyList<Record> parents, Field parentField, IReadOnlyList<Record> rows)
    {
        if (parents is [var only]) return rows.ToDictionary(r => r.Id, _ => only.Id);
        var byKey = parents.ToDictionary(x => x.Id.ToString(CultureInfo.InvariantCulture), x => x.Id);
        return rows.ToDictionary(r => r.Id,
            r => byKey[ReferenceHandler.KeyOf(RecordValueProcessor.Parse(r.ValuesJson)[parentField.Key]!.Value)!]);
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
    /// 有編輯權、表頭不在唯讀狀態、表頭沒有被狀態的可修改群組鎖住（<paramref name="locked"/>，gr1 設計 §6，逐列看它的上層）。沒有履約欄位時回 null（回應省略）。
    /// 規則唯讀逐列另外排除（<see cref="RuleReadOnlyAsync"/>）。
    /// </summary>
    private async Task<Dictionary<long, IReadOnlyList<string>>?> ManualTraceFieldsAsync(
        Module child, EffectivePermissions p, IReadOnlyList<Record> rows, Func<Record, bool> locked, CancellationToken ct)
    {
        var fields = TraceService.TraceTotalSnapshot.TraceFields(child);
        if (fields.Count == 0) return null;
        var result = rows.ToDictionary(r => r.Id, _ => (IReadOnlyList<string>)[]);
        if (!p.Can(PermissionAction.Edit)) return result;
        var editable = rows.Where(r => !locked(r)).ToList();
        if (editable.Count == 0) return result;
        var candidates = fields.Where(f => f.Config.TraceTotal!.AllowsBaseline && p.CanWrite(f)).ToList();
        var active = candidates.Count == 0 ? [] : await traceActivity.ActiveSourcesAsync(await traceTotals.ListSourcesAsync(ct), ct);
        // 逐列看適用條件（s2e §4.12）；判斷用的欄位失效不列入（讀取不回 409，fail closed）
        // 讀者判斷不了條件時也不列入（vg1 設計 §7.4）：清單不隨看不到的條件值改變
        var open = await traceActivity.OpenFieldsAsync(child, candidates, active, p.CanSee, editable.Select(r => RecordValueProcessor.Parse(r.ValuesJson)).ToList(), ct);
        for (var i = 0; i < editable.Count; i++) result[editable[i].Id] = open[i].Select(f => f.Key).ToList();
        return result;
    }

    /// <summary>
    /// 目前使用者以修改權看這筆表頭，明細（含子表）有沒有任何一格可人工改的履約欄位：和 <see cref="ReadAsync"/> 帶回的 manualTraceFields
    /// 同一份判斷（逐列適用條件、規則唯讀），給編輯等級用（fl1 第四次複審 M6）。表頭唯讀狀態、不在可修改群組時一律 false。
    /// </summary>
    public async Task<bool> ManualTraceOpenAsync(Module parent, Record parentRecord, CancellationToken ct) =>
        await ManualTraceOpenAsync(parent, [parentRecord],
            ModuleRelations.IsDetail(parent) || await stateEdit.LockedAsync(parent, parentRecord, ct), ct);

    /// <summary>一層一起判斷，查詢次數不隨上層列數成長（#589）。</summary>
    private async Task<bool> ManualTraceOpenAsync(Module parent, IReadOnlyList<Record> parents, bool stateLocked, CancellationToken ct)
    {
        foreach (var child in await DetailWriter.ReadableDetailModulesAsync(modules, parent, ct))
        {
            if ((await guard.AuthorizeDetailAsync(parent, child, PermissionAction.Edit, ct)).Permissions is not { } p) continue;
            var parentField = ModuleRelations.DetailFieldOf(child)!;
            var rows = await RowsAsync(parentField, KeysOf(parents), ct);
            var owners = OwnersOf(parents, parentField, rows);
            var parentValues = parents.ToDictionary(x => x.Id, x => RecordValueProcessor.Parse(x.ValuesJson));
            if (await ManualTraceFieldsAsync(child, p, rows,
                    r => stateLocked || parent.Workflow?.IsLocked(parentValues[owners[r.Id]]) == true, ct) is { } manual
                && manual.Values.Any(m => m.Count > 0))
            {
                var ruleReadOnly = await RuleReadOnlyAsync(child, ct);
                if (rows.Any(r => ruleReadOnly(r, manual[r.Id]).Count > 0)) return true;
            }
            if (rows.Count > 0 && !ModuleRelations.IsDetail(parent)
                && (await DetailWriter.ReadableDetailModulesAsync(modules, child, ct)).Count > 0
                && await ManualTraceOpenAsync(child, rows, stateLocked, ct)) return true;
        }
        return false;
    }
}

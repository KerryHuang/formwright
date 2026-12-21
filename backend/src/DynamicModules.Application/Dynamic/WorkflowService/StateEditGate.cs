using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Common.Time;
using DynamicModules.Application.Dynamic.FieldService.Data;
using DynamicModules.Application.Dynamic.RecordService;
using DynamicModules.Domain.Authorization;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.FieldTypes;
using DynamicModules.Domain.Repositories.Dynamic;

namespace DynamicModules.Application.Dynamic.WorkflowService;

/// <summary>
/// 逐群組配對的結果：<see cref="Bypass"/> 為 true 時不受限（系統管理員）；否則 <see cref="Scopes"/> 是「在清單裡、有修改權」的每個群組
/// 各自的資料範圍，記錄落在任一個範圍內才能改。空清單＝不能改。
/// </summary>
public sealed record StateEditPlan(bool Bypass, IReadOnlyList<RecordScope> Scopes)
{
    public static readonly StateEditPlan Denied = new(false, []);
}

/// <summary>
/// 狀態的可修改群組（gr1 設計 §4、§6）：狀態設了群組清單時，只有清單裡的群組能修改、刪除處於這個狀態的記錄（明細看表頭），
/// 逐群組配對該群組自己的資料範圍（不用聯集範圍，群組混搭時不放寬，T-03）。判斷以請求前存著的狀態為準。
/// 系統身分、系統管理員不受限；個人授權不屬於任何群組，不採計（T-06）。讀不到權限輸入一律不能改（fail closed）。
/// 被擋回 403 <see cref="Code"/>（T-04）：這是「誰能改」的權限拒絕，不靜默忽略。
/// </summary>
public sealed class StateEditGate(
    IDynamicAccessGuard guard, IModuleRepository modules, FieldTypeRegistry registry, IBusinessTime time)
{
    public const string Code = "StateEditForbidden";

    /// <summary>
    /// 純函式：狀態的群組清單 <paramref name="editGroups"/> 對這位使用者的配對。<paramref name="grantModule"/> 是動作與範圍的來源模組（明細傳表頭）。
    /// 群組要同時：使用者在裡面、在清單裡、對模組有修改權；範圍取該群組自己的（共用主檔模組取修改動作的範圍，沒有修改範圍列的群組不採計）。
    /// </summary>
    public static StateEditPlan Plan(IReadOnlyCollection<long> editGroups, PermissionInputs? inputs, Module grantModule)
    {
        if (inputs is null) return StateEditPlan.Denied;
        if (inputs.User.IsSystemAdmin) return new StateEditPlan(true, []);
        var actionScopes = (inputs.ActionScopes ?? []).Where(s => s.ModuleId == grantModule.Id).ToList();
        var scopes = new List<RecordScope>();
        foreach (var g in inputs.GroupIds.Distinct().Where(editGroups.Contains))
        {
            if (!inputs.GroupPrivileges.Any(p => p.GroupId == g && p.ProgramCode == grantModule.ProgramCode && p.CanEdit)) continue;
            List<DataScope> own;
            if (actionScopes.Count > 0)
            {
                own = actionScopes.Where(s => s.GroupId == g && s.Action == PermissionAction.Edit).Select(s => s.Scope).ToList();
                if (own.Count == 0) continue;
            }
            else own = [inputs.Scopes.FirstOrDefault(s => s.ModuleId == grantModule.Id && s.GroupId == g)?.Scope ?? DataScope.All];
            scopes.Add(ScopeExpansion.Expand(own, grantModule, inputs));
        }
        return new StateEditPlan(false, scopes);
    }

    /// <summary>記錄（表頭）請求前的狀態；沒有狀態的既有記錄視為起始狀態（同 <see cref="WorkflowEnforcer"/>）。</summary>
    public static long StateOf(Workflow wf, IReadOnlyDictionary<string, JsonElement?> values) => wf.StateOf(values) ?? wf.InitialOptionId;

    /// <summary>表頭記錄所處的狀態設了群組清單時回清單；否則 null（不受限，不查權限）。</summary>
    public static IReadOnlyList<long>? GroupsOf(Module header, IReadOnlyDictionary<string, JsonElement?> values) =>
        header.Workflow is { } wf ? wf.EditGroupsOf(StateOf(wf, values)) : null;

    /// <summary>目前使用者不能修改這筆（表頭）記錄：狀態設了清單、而且沒有任何配對成立。給讀單筆的 stateEditLocked 與明細的人工輸入清單用。</summary>
    public async Task<bool> LockedAsync(Module header, Record record, CancellationToken ct) =>
        GroupsOf(header, RecordValueProcessor.Parse(record.ValuesJson)) is not null && !await guard.StateEditAllowedAsync(header, record, ct);

    /// <summary>附件增減、刪除記錄：這些動作本身就是修改，被鎖就 403；不受限回 null。</summary>
    public async Task<ServiceResult?> RejectAsync(Module header, Record record, CancellationToken ct) =>
        await LockedAsync(header, record, ct) ? Forbidden(header, RecordValueProcessor.Parse(record.ValuesJson)) : null;

    /// <summary>
    /// 修改記錄（gr1 設計 §6）：請求「有修改」才判斷——表頭任一非狀態、非「這次狀態變更才必填」、非計算欄位的值和存著的不同
    /// （使用者看不到的欄位不比對，同 <c>RejectFrozenChanges</c>），或帶了任何明細列。只改狀態、原值送回照常通過。
    /// </summary>
    public async Task<ServiceResult?> RejectUpdateAsync(
        Module header, Record record, IReadOnlyDictionary<string, JsonElement?> previous, IReadOnlyDictionary<string, JsonElement?> values,
        bool hasDetailRows, EffectivePermissions perms, CancellationToken ct)
    {
        if (GroupsOf(header, previous) is null) return null;
        if (!hasDetailRows && !await HeaderEditedAsync(header, previous, values, perms, ct)) return null;
        return await guard.StateEditAllowedAsync(header, record, ct) ? null : Forbidden(header, previous);
    }

    private async Task<bool> HeaderEditedAsync(
        Module module, IReadOnlyDictionary<string, JsonElement?> previous, IReadOnlyDictionary<string, JsonElement?> values,
        EffectivePermissions perms, CancellationToken ct)
    {
        var wf = module.Workflow!;
        var userIds = await modules.ListUserIdsAsync(ct);
        var withStatus = EventService.EventFactLock.RequiredByStatusChange(module, previous, values, registry, userIds, time.Today);
        foreach (var field in module.Blocks.SelectMany(b => b.Fields).Where(f => f.Status == FieldStatus.Active))
        {
            if (field.Id == wf.StatusFieldId || withStatus.Contains(field.Key) || FieldRules.IsComputed(field.Type)
                || !values.TryGetValue(field.Key, out var raw) || !perms.CanSee(field)) continue;
            var prev = previous.GetValueOrDefault(field.Key);
            if (Same(raw, prev)) continue;
            var ctx = new FieldTypeContext(field.Options.Select(o => o.Id).ToHashSet(), field.Options.Select(o => o.Id).ToHashSet(),
                field.Options.ToDictionary(o => o.Id, o => o.Sequence), prev, userIds, null);
            var normalized = registry.Get(field.Type).Normalize(raw, field, ctx);
            if (normalized.IsValid && Same(normalized.Value, prev)) continue;
            return true;
        }
        return false;
    }

    /// <summary>空值（沒有、null）視為相同；字串、數字依值比，其餘比原文。</summary>
    private static bool Same(JsonElement? a, JsonElement? b)
    {
        var x = a is { ValueKind: not (JsonValueKind.Null or JsonValueKind.Undefined) } ? a : null;
        var y = b is { ValueKind: not (JsonValueKind.Null or JsonValueKind.Undefined) } ? b : null;
        if (x is null || y is null) return x is null && y is null;
        return (x.Value.ValueKind, y.Value.ValueKind) switch
        {
            (JsonValueKind.String, JsonValueKind.String) => x.Value.GetString() == y.Value.GetString(),
            (JsonValueKind.Number, JsonValueKind.Number) => x.Value.GetDecimal() == y.Value.GetDecimal(),
            _ => x.Value.GetRawText() == y.Value.GetRawText(),
        };
    }

    /// <summary>403：訊息帶狀態名稱（使用者本來就看得到狀態，不洩漏）。</summary>
    private static ServiceResult Forbidden(Module header, IReadOnlyDictionary<string, JsonElement?> values)
    {
        var wf = header.Workflow!;
        var state = StateOf(wf, values);
        object label = (object?)header.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Id == wf.StatusFieldId)?.Options
            .FirstOrDefault(o => o.Id == state)?.LabelI18n ?? state.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return ServiceResult.Forbidden(MessageRef.Of(MessageText.StateEditForbidden, label), Code);
    }
}

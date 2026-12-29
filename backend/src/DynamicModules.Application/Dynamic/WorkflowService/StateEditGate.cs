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
    IDynamicAccessGuard guard, IModuleRepository modules, IRecordRepository records, FieldTypeRegistry registry, IBusinessTime time,
    ISystemIdentity system, ICurrentUser user)
{
    public const string Code = "StateEditForbidden";

    /// <summary>
    /// 純函式：狀態的群組清單 <paramref name="editGroups"/> 對這位使用者的配對。<paramref name="grantModule"/> 是動作與範圍的來源模組（明細傳表頭）。
    /// 群組要同時：使用者在裡面、在清單裡、對模組有修改權；範圍取該群組自己的。
    /// <paramref name="sharedMaster"/>（由應用程式種類判斷的共用主檔身分，不看權限輸入有沒有逐動作範圍）為 true 時一定要有該群組的修改動作範圍列，
    /// 逐動作範圍整份缺失、空集合或只有其他動作都不採計（fail closed，P1-06）；一般模組有逐動作範圍時同樣取修改列。
    /// 同群組範圍只算該授權群組自己的成員（<paramref name="groupMembers"/>），不用使用者所有群組的成員聯集；讀不到成員就不採計（P1-03）。
    /// </summary>
    public static StateEditPlan Plan(IReadOnlyCollection<long> editGroups, PermissionInputs? inputs, Module grantModule,
        bool sharedMaster = false, IReadOnlyDictionary<long, IReadOnlySet<string>>? groupMembers = null)
    {
        if (inputs is null) return StateEditPlan.Denied;
        if (inputs.User.IsSystemAdmin) return new StateEditPlan(true, []);
        var actionScopes = (inputs.ActionScopes ?? []).Where(s => s.ModuleId == grantModule.Id).ToList();
        var scopes = new List<RecordScope>();
        foreach (var g in inputs.GroupIds.Distinct().Where(editGroups.Contains))
        {
            if (!inputs.GroupPrivileges.Any(p => p.GroupId == g && p.ProgramCode == grantModule.ProgramCode && p.CanEdit)) continue;
            List<DataScope> own;
            if (sharedMaster || actionScopes.Count > 0)
            {
                own = actionScopes.Where(s => s.GroupId == g && s.Action == PermissionAction.Edit).Select(s => s.Scope).ToList();
                if (own.Count == 0) continue;
            }
            else own = [inputs.Scopes.FirstOrDefault(s => s.ModuleId == grantModule.Id && s.GroupId == g)?.Scope ?? DataScope.All];
            var expandWith = inputs;
            if (own.Contains(DataScope.Group))
            {
                if (groupMembers?.GetValueOrDefault(g) is not { } members) continue;
                expandWith = inputs with { GroupMateUserIds = members.Append(inputs.User.UserId).ToHashSet() };
            }
            scopes.Add(ScopeExpansion.Expand(own, grantModule, expandWith));
        }
        return new StateEditPlan(false, scopes);
    }

    /// <summary>候選群組裡有同群組範圍時才需要逐群組成員（給 <see cref="Plan"/>）；判斷方式與 Plan 相同。</summary>
    public static bool NeedsGroupMembers(IReadOnlyCollection<long> editGroups, PermissionInputs? inputs, Module grantModule) =>
        inputs is { User.IsSystemAdmin: false }
        && (inputs.Scopes.Any(s => s.ModuleId == grantModule.Id && editGroups.Contains(s.GroupId) && s.Scope == DataScope.Group)
            || (inputs.ActionScopes ?? []).Any(s => s.ModuleId == grantModule.Id && editGroups.Contains(s.GroupId) && s.Scope == DataScope.Group));

    /// <summary>記錄（表頭）請求前的狀態；沒有狀態的既有記錄視為起始狀態（同 <see cref="WorkflowEnforcer"/>）。</summary>
    public static long StateOf(Workflow wf, IReadOnlyDictionary<string, JsonElement?> values) => wf.StateOf(values) ?? wf.InitialOptionId;

    /// <summary>表頭記錄所處的狀態設了群組清單時回清單；否則 null（不受限，不查權限）。</summary>
    public static IReadOnlyList<long>? GroupsOf(Module header, IReadOnlyDictionary<string, JsonElement?> values) =>
        header.Workflow is { } wf ? wf.EditGroupsOf(StateOf(wf, values)) : null;

    /// <summary>目前使用者不能修改這筆（表頭）記錄：狀態設了清單、而且沒有任何配對成立。給讀單筆的 stateEditLocked 與明細的人工輸入清單用。</summary>
    public async Task<bool> LockedAsync(Module header, Record record, CancellationToken ct) =>
        GroupsOf(header, RecordValueProcessor.Parse(record.ValuesJson)) is not null && !await guard.StateEditAllowedAsync(header, record, ct);

    /// <summary>附件增減、刪除記錄：這些動作本身就是修改，被鎖就 403；不受限回 null。狀態欄位看不到時用不帶狀態名稱的訊息。</summary>
    public async Task<ServiceResult?> RejectAsync(Module header, Record record, CancellationToken ct) =>
        await LockedAsync(header, record, ct)
            ? Forbidden(header, RecordValueProcessor.Parse(record.ValuesJson), await StatusVisibleAsync(header, record, ct))
            : null;

    /// <summary>
    /// 這筆記錄的狀態目前使用者看得到（gr1 修正第二輪 P1-05）：有表頭模組的讀取權、記錄在讀取範圍內、狀態欄位沒被隱藏，三者都成立才回狀態名稱。
    /// 修改、附件、刪除用的是各自動作的權限，不能拿來判斷看不看得到；讀不到權限一律當成看不到。
    /// 修改的拒絕訊息要不要帶狀態類別（取消類、唯讀，fl1 第四次複審 M3）也用這一份。判斷的是訊息的讀者（見 <see cref="AsReaderAsync"/>）。
    /// </summary>
    public Task<bool> StatusVisibleAsync(Module header, Record record, CancellationToken ct) =>
        AsReaderAsync(async () =>
            (await guard.AuthorizeAsync(header, PermissionAction.Read, ct)).Permissions is { } p
            && header.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Id == header.Workflow?.StatusFieldId) is { } status && p.CanSee(status)
            && await records.InScopeAsync(p, record, ct), ct);

    /// <summary>
    /// 這筆記錄目前使用者看得到（#549）：有表頭模組的讀取權、記錄在讀取範圍內；不看狀態欄位。給「已記帳」這類不帶狀態、但揭露別張單據存在與處境的訊息用。
    /// 讀不到權限一律當成看不到；判斷的是訊息的讀者（見 <see cref="AsReaderAsync"/>）。
    /// </summary>
    public Task<bool> RecordVisibleAsync(Module header, Record record, CancellationToken ct) =>
        AsReaderAsync(async () =>
            (await guard.AuthorizeAsync(header, PermissionAction.Read, ct)).Permissions is { } p && await records.InScopeAsync(p, record, ct), ct);

    /// <summary>
    /// 以訊息的讀者判斷（#550）：系統身分的寫入（事件效果、簽核轉移、自動轉移）被擋時，訊息回給發動的使用者，所以暫時離開系統身分、以原操作者判斷，
    /// 不能因系統身分看得到一切就回帶狀態的訊息。只有沒有任何身分（排程）時照舊回帶原因的訊息；身分不是使用者（資料饋送「feed:…」這類）
    /// 時查不到權限，一律不透露——那些訊息會存成略過原因，讀得到目標模組的人都看得到（比照 ReferenceLockStage 的 #280 做法）。
    /// </summary>
    private async Task<bool> AsReaderAsync(Func<Task<bool>> visible, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(user.UserId)) return true;
        if (!system.Active) return await visible();
        using var asOperator = system.Suspend();
        return await visible();
    }

    /// <summary>
    /// 連帶刪除或清空參照會動到的記錄（明細傳表頭模組與表頭記錄）：目前使用者不能修改就回通用的 403（P1-04），
    /// 訊息不帶記錄與狀態——那些記錄使用者不一定看得到。
    /// </summary>
    public async Task<ServiceResult?> RejectAffectedAsync(Module header, Record record, CancellationToken ct) =>
        await LockedAsync(header, record, ct) ? ServiceResult.Forbidden(MessageRef.Of(MessageText.DeleteStateEditReferenced), Code) : null;

    /// <summary>
    /// 修改記錄（gr1 設計 §6）：請求「有修改」才判斷——表頭任一非狀態、非「這次狀態變更才必填」、非計算欄位的值和存著的不同
    /// （使用者看不到的欄位不比對，同 <c>RejectFrozenChanges</c>），或帶了任何明細列。只改狀態、原值送回照常通過。
    /// </summary>
    public async Task<ServiceResult?> RejectUpdateAsync(
        Module header, Record record, IReadOnlyDictionary<string, JsonElement?> previous, IReadOnlyDictionary<string, JsonElement?> values,
        bool hasDetailRows, EffectivePermissions perms, CancellationToken ct)
    {
        if (GroupsOf(header, previous) is null) return null;
        if (!hasDetailRows && !await HeaderEditedAsync(header, previous, values, perms, true, ct)) return null;
        return await guard.StateEditAllowedAsync(header, record, ct) ? null : Forbidden(header, previous, await StatusVisibleAsync(header, record, ct));
    }

    /// <summary>
    /// 寫入前的第二道（P1-02）：<see cref="RejectUpdateAsync"/> 只在狀態欄位可寫、請求真的換狀態時給「這次狀態變更才必填」豁免；
    /// 處理完（丟掉不可寫的欄位、規則求值）實際要存的狀態若和原本相同，豁免就不成立，改用不豁免的判斷再擋一次。
    /// </summary>
    public async Task<ServiceResult?> RejectUnchangedStatusAsync(
        Module header, Record record, IReadOnlyDictionary<string, JsonElement?> previous, IReadOnlyDictionary<string, JsonElement?> request,
        IReadOnlyDictionary<string, JsonElement?> final, EffectivePermissions perms, CancellationToken ct)
    {
        if (GroupsOf(header, previous) is null || header.Workflow is not { } wf) return null;
        if (StateOf(wf, final) != StateOf(wf, previous) || !await HeaderEditedAsync(header, previous, request, perms, false, ct)) return null;
        return await guard.StateEditAllowedAsync(header, record, ct) ? null : Forbidden(header, previous, await StatusVisibleAsync(header, record, ct));
    }

    /// <param name="statusExempt">
    /// 是否考慮「這次狀態變更才必填」的豁免；考慮時也只在狀態欄位對使用者可寫（欄位權限、欄位設定、規則唯讀都算）、
    /// 而且請求的狀態和存著的不同時才成立（P1-02）。
    /// </param>
    private async Task<bool> HeaderEditedAsync(
        Module module, IReadOnlyDictionary<string, JsonElement?> previous, IReadOnlyDictionary<string, JsonElement?> values,
        EffectivePermissions perms, bool statusExempt, CancellationToken ct)
    {
        var wf = module.Workflow!;
        var userIds = await modules.ListUserIdsAsync(ct);
        var fields = module.Blocks.SelectMany(b => b.Fields).ToList();
        IReadOnlySet<string> withStatus = new HashSet<string>();
        if (statusExempt && fields.FirstOrDefault(f => f.Id == wf.StatusFieldId) is { } statusField
            && values.TryGetValue(statusField.Key, out var nextStatus)
            && RecordValueProcessor.WritablePredicate(module, previous, perms, registry, userIds, time.Today)(statusField)
            && !SameValue(statusField, nextStatus, previous.GetValueOrDefault(statusField.Key), userIds))
            withStatus = EventService.EventFactLock.RequiredByStatusChange(module, previous, values, registry, userIds, time.Today);
        foreach (var field in fields.Where(f => f.Status == FieldStatus.Active))
        {
            if (field.Id == wf.StatusFieldId || withStatus.Contains(field.Key) || FieldRules.IsComputed(field.Type)
                || !values.TryGetValue(field.Key, out var raw) || !perms.CanSee(field)) continue;
            if (SameValue(field, raw, previous.GetValueOrDefault(field.Key), userIds)) continue;
            return true;
        }
        return false;
    }

    /// <summary>請求的值和存著的值相同：先比原文，不同再照欄位型別正規化後比（正規化失敗算不同）。</summary>
    private bool SameValue(Field field, JsonElement? raw, JsonElement? prev, IReadOnlySet<string> userIds)
    {
        if (Same(raw, prev)) return true;
        var ctx = new FieldTypeContext(field.Options.Select(o => o.Id).ToHashSet(), field.Options.Select(o => o.Id).ToHashSet(),
            field.Options.ToDictionary(o => o.Id, o => o.Sequence), prev, userIds, null);
        var normalized = registry.Get(field.Type).Normalize(raw, field, ctx);
        return normalized.IsValid && Same(normalized.Value, prev);
    }

    /// <summary>空值（沒有、null）視為相同；字串、數字依值比（超出 decimal 範圍比不了就算不同，P2-04），其餘比原文。</summary>
    private static bool Same(JsonElement? a, JsonElement? b)
    {
        var x = a is { ValueKind: not (JsonValueKind.Null or JsonValueKind.Undefined) } ? a : null;
        var y = b is { ValueKind: not (JsonValueKind.Null or JsonValueKind.Undefined) } ? b : null;
        if (x is null || y is null) return x is null && y is null;
        return (x.Value.ValueKind, y.Value.ValueKind) switch
        {
            (JsonValueKind.String, JsonValueKind.String) => x.Value.GetString() == y.Value.GetString(),
            (JsonValueKind.Number, JsonValueKind.Number) => x.Value.TryGetDecimal(out var dx) && y.Value.TryGetDecimal(out var dy) && dx == dy,
            (JsonValueKind.Array, JsonValueKind.Array) => Domain.FieldTypes.JsonContent.SameArray(x.Value, y.Value),
            _ => x.Value.GetRawText() == y.Value.GetRawText(),
        };
    }

    /// <summary>403：狀態看得到時訊息帶狀態名稱；看不到時用不帶任何原因的通用訊息（P1-05，不洩漏隱藏的狀態）。</summary>
    private static ServiceResult Forbidden(Module header, IReadOnlyDictionary<string, JsonElement?> values, bool statusVisible)
    {
        if (!statusVisible) return ServiceResult.Forbidden(MessageRef.Of(MessageText.StateEditForbiddenGeneric), Code);
        var wf = header.Workflow!;
        var state = StateOf(wf, values);
        object label = (object?)header.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Id == wf.StatusFieldId)?.Options
            .FirstOrDefault(o => o.Id == state)?.LabelI18n ?? state.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return ServiceResult.Forbidden(MessageRef.Of(MessageText.StateEditForbidden, label), Code);
    }
}

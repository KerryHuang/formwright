using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Localization;
using System.Text.Json;
using System.Text.RegularExpressions;
using DynamicModules.Domain.Approvals;
using DynamicModules.Domain.Conditions;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.FieldTypes;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Domain.ValueObjects;

namespace DynamicModules.Application.Dynamic.ApprovalService;

/// <summary>
/// 流程定義的結構驗證（設計 §4.3、§6.1、§9.2 的定義時限制）；錯誤鍵 shape、when、rejectTo、fallbackApprovers、stages、
/// stages[i].code／name／when／approvers／mode／editableFields／dueHours／onEmpty。跨流程與入口的約束在 ApprovalConstraints。
/// </summary>
public sealed partial class ApprovalDefinitionValidator(
    IPermissionRepository permissions, FieldTypeRegistry registry, ApprovalEditableFields editableFields,
    ISharedMasterRepository shared, ApprovalPolicies approvalPolicies, Common.RequiredTextGuard requiredText,
    IMessageCatalog messages, RequestLocale requestLocale)
{
    /// <summary>
    /// previous 是這個流程目前版本的定義（新流程為 null）：數值上限「改嚴只管之後」，超過上限而且比舊版大才擋（政策設計 §3.5）。
    /// shape 是 graph 時走 ApprovalDefinitionValidator.Graph.cs。
    /// </summary>
    public async Task<Dictionary<string, MessageRef[]>> ValidateAsync(
        Module module, Workflow wf, ApprovalDefinition d, ApprovalDefinition? previous, CancellationToken ct) =>
        (await ValidateWithWarningsAsync(module, wf, d, previous, ct)).Errors;

    /// <summary>同 <see cref="ValidateAsync"/>，另回警告 W1–W3（鍵不含 definition. 前綴，同錯誤鍵）；有任何錯誤時警告為空。</summary>
    public async Task<(Dictionary<string, MessageRef[]> Errors, List<ApprovalFlowWarning> Warnings)> ValidateWithWarningsAsync(
        Module module, Workflow wf, ApprovalDefinition d, ApprovalDefinition? previous, CancellationToken ct)
    {
        var limits = await approvalPolicies.LimitsAsync(module.Id, ct);
        var errors = new Dictionary<string, MessageRef[]>();
        var warnings = new List<(string Key, string Rule, MessageRef Message)>();

        var users = await permissions.ListUsersAsync(ct);
        var activeUsers = users.Where(u => u.IsActive).Select(u => u.UserId).ToHashSet();
        var allUserIds = users.Select(u => u.UserId).ToHashSet();
        var groupIds = (await permissions.ListGroupsAsync(ct)).Select(g => g.Id).ToHashSet();
        var fields = module.Blocks.SelectMany(b => b.Fields).ToDictionary(f => f.Id);

        var nonEditable = await editableFields.NonEditableAsync(module, wf, ct);
        var hiddenRows = (await permissions.LoadModuleRowsAsync(module, ct)).FieldPermissions.Where(p => p.Access == FieldAccess.Hidden).ToList();
        var restricted = fields.Values.Where(f => f.VisibilityRestricted).ToList();
        var grants = restricted.Count == 0 ? [] : (await shared.ListFieldGrantsAsync(restricted.Select(f => f.Id).ToList(), ct))
            .GroupBy(g => g.FieldId).ToDictionary(g => g.Key, g => g.Select(x => x.GroupId).ToHashSet());
        var groupsOf = (await permissions.ListMembershipsAsync(ct)).ToLookup(m => m.UserId, m => m.GroupId);
        var x = new Run(module, d, previous, limits, registry, errors, allUserIds, activeUsers, groupIds, fields, nonEditable, hiddenRows, grants, groupsOf, restricted, warnings, requiredText);

        if (d.Shape is not (ApprovalShapes.Sequence or ApprovalShapes.Graph)) x.Err("shape", MessageRef.Of(MessageText.ApprovalShapeInvalid));
        if (x.ConditionError(d.When) is { } we) x.Err("when", MessageRef.Of(MessageText.ApprovalWhenInvalid, we));
        if (d.RejectTo is { } rt && wf.States.All(s => s.OptionId != rt)) x.Err("rejectTo", MessageRef.Of(MessageText.ApprovalRejectToInvalidState));
        if (d.FallbackApprovers is { } fb)
        {
            if (fb.Source is not (ApprovalSources.Users or ApprovalSources.Group or ApprovalSources.Manager)) x.Err("fallbackApprovers", MessageRef.Of(MessageText.ApprovalFallbackSourceInvalid));
            else if (x.SourceError(fb, previous?.FallbackApprovers) is { } fe) x.Err("fallbackApprovers", fe);
        }

        if (d.Shape == ApprovalShapes.Graph) GraphErrors(x);
        else
        {
            // sequence 不帶 nodes、edges：夾帶的簽核節點會被 ApprovalDefinitionRefs 算進引用、重新比對後也會誤判（#25）
            if (d.Nodes is not null || d.Edges is not null) x.Err("shape", MessageRef.Of(MessageText.ApprovalShapeInvalid));
            SequenceErrors(x);
        }
        var lc = requestLocale.Current;
        return (errors, errors.Count > 0 ? [] : warnings.Select(w => new ApprovalFlowWarning(w.Key, w.Rule, w.Message.Resolve(messages, lc))).ToList());
    }

    private static void SequenceErrors(Run x)
    {
        var (d, previous, limits) = (x.D, x.Previous, x.Limits);
        var stages = d.Stages ?? [];
        if (stages.Count == 0 || (stages.Count > limits.MaxStages && stages.Count > (previous?.Stages?.Count ?? 0)))
            x.Err("stages", ApprovalMessages.StagesCountRef(limits.MaxStages, previous is not null));
        else if (stages.Select(s => s.Code).Distinct().Count() != stages.Count) x.Err("stages", MessageRef.Of(MessageText.ApprovalStageCodeDuplicate));

        for (var i = 0; i < stages.Count; i++)
        {
            var s = stages[i];
            var p = $"stages[{i}]";
            var before = s.Code is null ? null : previous?.Stages?.FirstOrDefault(y => y.Code == s.Code);
            if (!ApprovalCodes.IsValid(s.Code)) x.Err($"{p}.code", MessageRef.Of(MessageText.ApprovalStageCodeInvalid));
            if (x.Text(s.Name, before?.Name, MessageRef.Of(MessageText.SubjectStageName)) is { } nameError) x.Err($"{p}.name", nameError);
            x.StageErrors(s, p, before);
        }
    }

    /// <summary>一次驗證要用的資料與檢查方法：sequence 的關卡與 graph 的簽核節點共用同一組屬性規則（G9）。</summary>
    private sealed class Run(
        Module module, ApprovalDefinition d, ApprovalDefinition? previous, ApprovalLimitSet limits, FieldTypeRegistry registry,
        Dictionary<string, MessageRef[]> errors, HashSet<string> allUserIds, HashSet<string> activeUsers, HashSet<long> groupIds,
        Dictionary<long, Field> fields, HashSet<long> nonEditable, List<FieldPermission> hiddenRows,
        Dictionary<long, HashSet<long>> grants, ILookup<string, long> groupsOf, List<Field> restricted, List<(string Key, string Rule, MessageRef Message)> warnings,
        Common.RequiredTextGuard requiredText)
    {
        /// <summary>必填的多語文字（政策 locale.requiredText）；stored 是舊版同一節點或關卡的值，沒改就不檢查新增的必填語系（§3.5）。</summary>
        public MessageRef? Text(Domain.ValueObjects.I18nText? incoming, Domain.ValueObjects.I18nText? stored, MessageRef subject) =>
            requiredText.CheckRef(incoming, stored, subject);

        public ApprovalDefinition D => d;
        public ApprovalDefinition? Previous => previous;
        public ApprovalLimitSet Limits => limits;
        public Dictionary<long, Field> Fields => fields;
        public HashSet<string> ActiveUsers => activeUsers;
        public HashSet<long> GroupIds => groupIds;

        public void Err(string key, MessageRef message) => errors.TryAdd(key, [message]);

        public void Warn(string key, string rule, MessageRef message) => warnings.Add((key, rule, message));

        /// <summary>關卡（或簽核節點）從略過條件起的屬性檢查；p 是錯誤鍵前綴，before 是舊版同一關（改嚴只管之後）。代號與名稱由呼叫端檢查。</summary>
        public void StageErrors(ApprovalStageDef s, string p, ApprovalStageDef? before)
        {
            if (ConditionError(s.When) is { } se) Err($"{p}.when", MessageRef.Of(MessageText.ApprovalWhenInvalid, se));
            if (s.Approvers is null) Err($"{p}.approvers", MessageRef.Of(MessageText.ApprovalSourceInvalid));
            else if (SourceError(s.Approvers, before?.Approvers, before is null) is { } ae) Err($"{p}.approvers", ae);
            if (s.Mode is not (ApprovalModes.All or ApprovalModes.Any)) Err($"{p}.mode", MessageRef.Of(MessageText.ApprovalModeInvalid));
            if (s.DueHours is { } h && (h < 1 || (h > limits.MaxDueHours && h > (before?.DueHours ?? 0))))
                Err($"{p}.dueHours", ApprovalMessages.DueHoursRef(limits.MaxDueHours, previous is not null));
            if (s.OnEmpty is not (ApprovalOnEmpty.Fallback or ApprovalOnEmpty.Skip)) Err($"{p}.onEmpty", MessageRef.Of(MessageText.ApprovalOnEmptyInvalid));
            else if (s.OnEmpty == ApprovalOnEmpty.Skip && s.Approvers is { } src && (src.CandidatesUnmatched || src.UnmatchedGroups is { Count: > 0 }))
                Err($"{p}.onEmpty", MessageRef.Of(MessageText.ApprovalSkipUnmatched));
            if ((s.EditableFields ?? []).Any(id => !fields.TryGetValue(id, out var f) || f.Status != FieldStatus.Active || nonEditable.Contains(id)))
                Err($"{p}.editableFields", MessageRef.Of(MessageText.ApprovalEditableFieldNotAllowed));
            else if (s.Approvers is not null && (s.EditableFields ?? []).Count > 0
                     && (s.EditableFields ?? []).Any(HiddenForDerivable(s, d.FallbackApprovers, hiddenRows, grants, groupsOf, restricted).Contains)) Err($"{p}.editableFields", MessageRef.Of(MessageText.ApprovalEditableFieldRestricted));
        }

        /// <summary>上一版有略過標記的發起人自選關卡（sequence 的關卡或 graph 的簽核節點），代碼在這一版已不存在。</summary>
        private bool RenamedUnmatchedPick()
        {
            if (previous is null) return false;
            static bool Marked(ApproverSource? s) => s is { Source: ApprovalSources.InitiatorPick, CandidatesUnmatched: true };
            var oldMarked = (previous.Stages ?? []).Where(o => Marked(o.Approvers)).Select(o => o.Code)
                .Concat((previous.Nodes ?? []).Where(o => o is { Kind: ApprovalNodeKinds.Approval } && Marked(o.AsStage().Approvers)).Select(o => o.Id));
            var current = (d.Stages ?? []).Select(o => o.Code).Concat((d.Nodes ?? []).Select(o => o?.Id)).ToHashSet();
            return oldMarked.Any(c => !current.Contains(c));
        }

        public MessageRef? ConditionError(JsonElement? when)
        {
            if (when is not { } w || w.ValueKind == JsonValueKind.Null) return null;
            var parsed = ConditionParser.Parse(w, module, registry, ConditionUsage.Rule, allUserIds);
            return parsed.ErrorKey is { } key ? MessageRef.Of(key, parsed.ErrorArgs ?? []) : null;
        }

        /// <summary>newCode：這一關在上一版找不到同代碼（新增或改了代碼），略過標記的檢查改看「上一版有標記、這一版已不存在的關卡」（票 #9）。</summary>
        public MessageRef? SourceError(ApproverSource a, ApproverSource? old, bool newCode = false)
        {
            switch (a.Source)
            {
                case ApprovalSources.Users:
                    var ids = a.UserIds ?? [];
                    var oldCount = old?.Source == ApprovalSources.Users ? old.UserIds?.Count ?? 0 : 0;
                    if (ids.Count == 0 || (ids.Count > limits.MaxApprovers && ids.Count > oldCount)) return ApprovalMessages.UsersCountRef(limits.MaxApprovers, previous is not null);
                    return ids.All(activeUsers.Contains) ? null : MessageRef.Of(MessageText.ApprovalUsersInactive);
                case ApprovalSources.Group:
                    // 開啟套件時略過的群組記成對不上的單位（§14.4）：全部被略過時 GroupIds 為空，仍算有來源，執行時整關交給備援
                    var g = a.GroupIds ?? [];
                    return g.Count + (a.UnmatchedGroups?.Count ?? 0) > 0 && g.All(groupIds.Contains) ? null : MessageRef.Of(MessageText.ApprovalGroupsMissing);
                case ApprovalSources.Manager:
                    var oldLevel = old?.Source == ApprovalSources.Manager ? old.Level ?? 0 : 0;
                    return a.Level is { } lv && lv >= 1 && (lv <= limits.MaxManagerLevel || lv <= oldLevel) ? null : ApprovalMessages.ManagerLevelRef(limits.MaxManagerLevel, previous is not null);
                case ApprovalSources.UserField:
                    if (a.FieldId is not { } fid || !fields.TryGetValue(fid, out var uf) || uf is not { Type: FieldType.User, Status: FieldStatus.Active })
                        return MessageRef.Of(MessageText.ApprovalUserFieldMissing);
                    // 候選群組在開啟時被略過（CandidatesUnmatched）：執行時不看候選、一律交給備援，所以允許候選清單為空（§14.4）
                    var cg = a.CandidateGroupIds ?? [];
                    if (cg.Count == 0 && !a.CandidatesUnmatched) return MessageRef.Of(MessageText.ApprovalUserFieldNeedsCandidates);
                    return cg.All(groupIds.Contains) ? null : MessageRef.Of(MessageText.ApprovalCandidateGroupsMissing);
                case ApprovalSources.InitiatorPick:
                    var oldMax = old?.Source == ApprovalSources.InitiatorPick ? old.Max ?? 0 : 0;
                    if (a.Min is not { } min || a.Max is not { } max || min < 1 || min > max || (max > limits.MaxApprovers && max > oldMax))
                        return ApprovalMessages.PickRangeRef(limits.MaxApprovers, previous is not null);
                    // 原本候選群組被開啟套件略過（空候選 + 標記）：只清標記會變成「任何人都可被選」，要先選候選群組。沒被略過過的來源，空候選仍是「不限」（§6.1）
                    // 改關卡代碼時上一版同代碼比對不到：上一版有標記的自選關卡若已不在這一版，保守當成它改名而來（防誤操作，寧可擋；先選候選群組或保留標記即可）
                    var wasUnmatched = old is { Source: ApprovalSources.InitiatorPick, CandidatesUnmatched: true } || (newCode && RenamedUnmatchedPick());
                    if (wasUnmatched && !a.CandidatesUnmatched && (a.CandidateGroupIds ?? []).Count == 0)
                        return MessageRef.Of(MessageText.ApprovalPickCandidatesStillRequired);
                    return (a.CandidateGroupIds ?? []).All(groupIds.Contains) ? null : MessageRef.Of(MessageText.ApprovalCandidateGroupsMissing);
                default:
                    return MessageRef.Of(MessageText.ApprovalSourceInvalid);
            }
        }
    }

    /// <summary>
    /// 這一關存檔時推得出的簽核人看不到的欄位（裁決 22，主控修正輪 1）。推得出的群組集合：來源是群組時每個群組各一組；
    /// 來源是指定使用者時每位使用者所屬的群組各一組；流程的備援也照這兩條算。一組群組看不到 = 其中有群組設為 Hidden，
    /// 或欄位限定可見而這組群組都沒有可見列（與 PermissionResolver 相同）。主管、使用者欄位、發起人自選推不出人選，不在存檔時擋，
    /// 靠執行期同意時依簽核人本人的權限回 400。
    /// </summary>
    private static HashSet<long> HiddenForDerivable(
        ApprovalStageDef stage, ApproverSource? fallback, List<FieldPermission> hiddenRows, Dictionary<long, HashSet<long>> grants,
        ILookup<string, long> groupsOf, IReadOnlyList<Field> restricted)
    {
        var ids = new HashSet<long>();
        foreach (var source in new[] { stage.Approvers, fallback })
        {
            IEnumerable<HashSet<long>> sets = source?.Source switch
            {
                ApprovalSources.Group => (source.GroupIds ?? []).Select(g => new HashSet<long> { g }),
                ApprovalSources.Users => (source.UserIds ?? []).Select(u => groupsOf[u].ToHashSet()),
                _ => []
            };
            foreach (var set in sets)
            {
                ids.UnionWith(hiddenRows.Where(p => set.Contains(p.GroupId)).Select(p => p.FieldId));
                ids.UnionWith(restricted.Where(f => !grants.TryGetValue(f.Id, out var gs) || !gs.Overlaps(set)).Select(f => f.Id));
            }
        }
        return ids;
    }
}

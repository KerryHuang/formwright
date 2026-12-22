using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Common.Time;
using DynamicModules.Application.Dynamic.RecordService;
using DynamicModules.Application.Dynamic.RecordService.Data;
using DynamicModules.Domain.Approvals;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.FieldTypes;
using DynamicModules.Domain.Modules;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Domain.Rules;
using DynamicModules.Domain.ValueObjects;

namespace DynamicModules.Application.Dynamic.ApprovalService;

/// <summary>送出的目標：記錄、模組、狀態機、目前狀態、轉移的簽核設定與記錄值。</summary>
public sealed record SubmitTarget(Record Record, Module Module, Workflow Workflow, long From, TransitionApproval Approval,
    Dictionary<string, JsonElement?> Values);

/// <summary>送出資格（設計 §5.2 第 1 點）：送出與預覽共用，預覽的資格就是送出的資格。</summary>
public sealed class ApprovalSubmitEligibility(
    IModuleRepository modules, IRecordRepository records, IDynamicAccessGuard guard, IPermissionRepository permissions, ICurrentUser user,
    WorkflowService.TransitionAccess access)
{
    /// <summary>記錄存在、是表頭、模組可寫、有 Edit 且在資料範圍內。</summary>
    /// <param name="preview">
    /// 送出前預覽（唯讀、沒有交易與 RowVersion 保護）：交出的記錄只採 Edit 範圍判斷那一次查詢讀到的（不追蹤，#539 修正第一輪），
    /// 第一次讀取只用來定位。實際送出照舊交出追蹤中的記錄，由送出的交易與 RowVersion 保護。
    /// </param>
    public async Task<(Record? Record, Module? Module, ServiceResult? Failure)> LoadAsync(long recordId, CancellationToken ct, bool preview = false)
    {
        // 看不到這筆（也沒有修改權限）就和不存在相同（#15）；看得到之後才回 Closed 的 409、缺修改權限的 403
        if (await RecordReadGate.ForActionAsync(recordId, PermissionAction.Edit, records, modules, guard, ct) is not { } gate)
            return (null, null, RecordReadGate.NotFound());
        var (record, module, access) = gate;
        if (await ModuleGate.RejectUnwritableAsync(module, guard, ct) is { } blocked) return (null, null, blocked);
        if (access.Permissions is not { } perms) return (null, null, access.Denied!);
        if (preview)
            return await records.ReadInScopeAsync(perms, record, ct) is { } seen ? (seen, module, null) : (null, null, RecordReadGate.NotFound());
        if (!await records.InScopeAsync(perms, record, ct)) return (null, null, RecordReadGate.NotFound());
        return (record, module, null);
    }

    /// <summary>從目前狀態到 to 是已定義、需簽核的轉移，而且使用者在轉移的群組內（或為系統管理員，且政策 approval.adminBypassTransitionGroups 開啟）。</summary>
    public async Task<(SubmitTarget? Target, ServiceResult? Failure)> TransitionAsync(Record record, Module module, long to, CancellationToken ct)
    {
        if (module.Workflow is not { } wf) return (null, ServiceResult.Invalid("to", ApprovalMessages.NotApprovalTransition));
        ServiceResult Bad(MessageRef message) => ServiceResult.Invalid(new Dictionary<string, MessageRef[]> { [wf.StatusFieldKey] = [message] });
        var values = RecordValueProcessor.Parse(record.ValuesJson);
        var from = wf.StateOf(values) ?? wf.InitialOptionId;
        if (wf.Find(from, to) is not { } transition) return (null, Bad(MessageRef.Of(MessageText.WorkflowNotAllowed)));
        if (transition.Approval is not { Required: true } approval) return (null, Bad(ApprovalMessages.NotApprovalTransition));
        if (transition.GroupIds.Count > 0)
        {
            var inputs = await permissions.LoadInputsAsync(user.UserId, module, ct);
            if (inputs is null || !(await access.BypassGroupsAsync(inputs, ct) || inputs.GroupIds.Any(transition.GroupIds.Contains)))
                return (null, Bad(MessageRef.Of(MessageText.WorkflowNotPermitted)));
        }
        return (new SubmitTarget(record, module, wf, from, approval, values), null);
    }
}

/// <summary>
/// 送出預覽與設計器試算（設計 §5.4）：和送出相同的比對與解析，不寫入。
/// 記錄預覽：條件引用對發起人隱藏的欄位 → conditional、不列簽核人；條件不成立的關卡不列（不說會跳過、也不說理由）。
/// 設計器試算：所有關卡都列，跳過的標 skip，用了備援的標 UsesFallback。
/// </summary>
public sealed class ApprovalPreviewer(
    IApprovalFlowRepository flows, IModuleRepository modules, ApproverResolver resolver, IPermissionRepository permissions,
    FieldTypeRegistry registry, IBusinessTime time, IDynamicAccessGuard guard, ApprovalHiddenFields hiddenFields)
{
    /// <summary>flowSet 省略時用目標狀態上目前的流程；設計器試算草稿時由呼叫端給（Key 對應 FlowKey 回報）。</summary>
    public async Task<ServiceResult> PreviewAsync(Module module, long to, TransitionApproval approval,
        IReadOnlyDictionary<string, JsonElement?> values, string initiator, bool designer, CancellationToken ct,
        IReadOnlyList<(string Key, FlowSnapshotEntry Entry)>? flowSet = null)
    {
        flowSet ??= (await flows.ListCurrentByModuleAsync(module.Id, ct)).Where(f => f.Flow.ToOptionId == to)
            .Select(f => (f.Flow.Key, new FlowSnapshotEntry(f.Flow.Id, f.VersionId, f.Flow.Priority, f.Flow.Active, f.Flow.NameI18n, f.Definition)))
            .ToList();
        var snapshot = flowSet.Select(x => x.Entry).ToList();
        var userIds = await modules.ListUserIdsAsync(ct);
        var (match, undecidable) = ApprovalRouter.Match(snapshot, module, values, registry, time.Today, userIds);
        if (undecidable is not null) return ServiceResult.Conflict(ApprovalMessages.FlowConditionUndecidable(undecidable.Name));
        if (match is null)
            return ServiceResult.Success(new ApprovalPreviewResponse(
                approval.NoMatch == ApprovalNoMatch.Direct ? ApprovalPreviewOutcomes.Direct : ApprovalPreviewOutcomes.Blocked, null, [], []));

        var users = await permissions.ListUsersAsync(ct);
        var names = users.ToDictionary(u => u.UserId, u => string.IsNullOrEmpty(u.DisplayName) ? u.UserId : u.DisplayName);
        UserRef Ref(string id) => new(id, names.GetValueOrDefault(id) ?? id);
        // 記錄預覽的發起人就是目前使用者：有 Read 用 guard 的隱藏集合（含明細來源隱藏），沒有就自己算；
        // 讀不到權限輸入時所有條件都當成看不到（fail closed）
        IReadOnlySet<long>? hidden = null;
        if (!designer)
            hidden = (await guard.AuthorizeAsync(module, PermissionAction.Read, ct)).Permissions?.HiddenFieldIds
                ?? await hiddenFields.ForUserAsync(module, initiator, ct);

        var ctx = await resolver.ContextAsync(module, initiator, values, null, ct);
        var def = match.Definition;
        var stages = new List<PreviewStage>();
        var picks = new List<PickRequirement>();
        void AddPick(ApprovalStageDef s)
        {
            if (picks.Any(p => p.StageCode == s.Code)) return;
            var allowed = ApproverResolver.Candidates(ctx, s.Approvers);
            var candidates = ctx.Org.ActiveUsers.Where(u => (ctx.AllowSelfApproval || u != initiator) && (allowed is null || allowed.Contains(u)))
                .Order(StringComparer.Ordinal).Select(Ref).ToList();
            var (min, max) = ApproverResolver.PickRange(ctx, s.Approvers);
            picks.Add(new PickRequirement(s.Code, s.Name, min, max, candidates));
        }
        // 一關（sequence 的關卡或 graph 的簽核節點）在預覽裡的樣子；略過的標 Skip，由呼叫端決定列不列（只有設計器列）
        PreviewStage Evaluate(ApprovalStageDef s)
        {
            // 條件引用隱藏欄位，或簽核人取自隱藏的使用者欄位 → conditional、不列簽核人
            if (!designer && (s.When is { ValueKind: JsonValueKind.Object } w && (hidden is null || RuleReferences.ConditionFieldIdsOf(w).Any(hidden.Contains))
                || s.Approvers is { Source: ApprovalSources.UserField, FieldId: var fid } && (hidden is null || fid is { } f && hidden.Contains(f))))
                return new PreviewStage(s.Code, s.Name, PreviewStatuses.Conditional, [], false);
            if (!ApprovalRouter.Holds(s.When, module, values, registry, time.Today, userIds))
                return new PreviewStage(s.Code, s.Name, PreviewStatuses.Skip, [], false);
            if (s.Approvers.Source == ApprovalSources.InitiatorPick && !s.Approvers.CandidatesUnmatched)
                return new PreviewStage(s.Code, s.Name, PreviewStatuses.Pick, [], false);
            var resolution = ApproverResolver.Resolve(ctx, s.Name, s.Mode, s.Approvers, def.FallbackApprovers, s.OnEmpty);
            if (resolution.AllUnitsEmpty) return new PreviewStage(s.Code, s.Name, PreviewStatuses.Skip, [], false);
            // 解析失敗（找不到人、超過上限）送出時會回 409；預覽照列這一關、不列簽核人
            var approvers = resolution.Seats.SelectMany(x => x.UserIds).Distinct(StringComparer.Ordinal).Select(Ref).ToList();
            return new PreviewStage(s.Code, s.Name, PreviewStatuses.Enter, approvers,
                resolution.Seats.Any(x => x.Reason == ApprovalTaskReason.Fallback),
                designer && resolution.Error is { } err ? ProblemOf(err) : null);
        }
        bool NeedsPick(ApprovalStageDef s) => !designer && s.Approvers.Source == ApprovalSources.InitiatorPick && !s.Approvers.CandidatesUnmatched;

        var flowKey = designer ? flowSet.First(x => x.Entry.FlowId == match.FlowId).Key : null;
        if (def.Shape == ApprovalShapes.Graph)
        {
            // 結構不合法或含不支援的節點型別：預覽不寫入、不登記異常通知（U12）；送出時才通知
            var g = ApprovalGraphRuntime.Build(def, ApprovalGraphMode.SupportedKinds, out _);
            if (g is null) return ServiceResult.Conflict(ApprovalMessages.GraphPreviewInvalid(match.Name));
            var evaluated = new Dictionary<string, PreviewStage>();
            PreviewStage NodeStage(string id) => evaluated.TryGetValue(id, out var e) ? e : evaluated[id] = Evaluate(g.Node(id).AsStage());
            // 條件節點的出線引用發起人看不到的欄位（讀不到權限輸入時都當成看不到）；設計器沒有隱藏
            bool Hidden(JsonElement w) => !designer && (hidden is null || RuleReferences.ConditionFieldIdsOf(w).Any(hidden.Contains));
            var walk = ApprovalGraphPreview.Walk(g, ApprovalGraphMode.Eval(module, values, registry, time.Today, userIds), Hidden,
                n => NodeStage(n.Id).Status == PreviewStatuses.Skip);
            if (walk.UndecidableNodeId is not null) return ServiceResult.Conflict(ApprovalMessages.FlowConditionUndecidable(match.Name));
            // 送出驗證要求定義中每一個自選節點都選人（J25），不只路徑上的
            foreach (var n in def.Nodes!.Where(n => n.Kind == ApprovalNodeKinds.Approval && NeedsPick(n.AsStage()))) AddPick(n.AsStage());
            foreach (var step in walk.Steps)
            {
                if (step.Undecided)
                {
                    // U9：只標「依條件決定」，不帶條件內容；名稱是節點名稱，沒有就空（前端顯示「依條件決定」）
                    stages.Add(new PreviewStage(step.NodeId, g.Node(step.NodeId).Name ?? new I18nText(), PreviewStatuses.Conditional, [], false, AnyGroup: step.AnyGroup));
                    continue;
                }
                var stage = NodeStage(step.NodeId);
                if (stage.Status == PreviewStatuses.Skip && !designer) continue;
                // 設計器只列路徑上會進入的自選節點（同 sequence）
                if (stage.Status == PreviewStatuses.Pick) AddPick(g.Node(step.NodeId).AsStage());
                stages.Add(stage with { AnyGroup = step.AnyGroup });
            }
            return ServiceResult.Success(new ApprovalPreviewResponse(ApprovalPreviewOutcomes.Flow, match.Name, stages, picks, flowKey,
                new PreviewPath(walk.NodeIds, walk.EdgeIds)));
        }

        // 形狀不是 sequence 也不是 graph：預覽不回空的成功結果（送出時回 409＋異常通知）
        if (def.Shape != ApprovalShapes.Sequence) return ServiceResult.Conflict(ApprovalMessages.GraphPreviewInvalid(match.Name));
        foreach (var s in def.Stages)
        {
            // 送出驗證（PickErrors）對所有自選關卡都要求人選，不論條件是否成立、是否引用隱藏欄位：預覽一律列出人選要求（只說要選人、不說會不會進入）
            if (NeedsPick(s)) AddPick(s);
            var stage = Evaluate(s);
            if (stage.Status == PreviewStatuses.Skip && !designer) continue;
            if (stage.Status == PreviewStatuses.Pick) AddPick(s);
            stages.Add(stage);
        }
        return ServiceResult.Success(new ApprovalPreviewResponse(ApprovalPreviewOutcomes.Flow, match.Name, stages, picks, flowKey));
    }

    /// <summary>解析錯誤的訊息鍵對應成問題代碼；其他錯誤一律當成找不到人。</summary>
    private static string ProblemOf(MessageRef error) =>
        error.Key == MessageText.ApprovalTooManyApprovers ? PreviewProblems.TooManyApprovers : PreviewProblems.NoApprover;
}

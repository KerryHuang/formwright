using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Localization;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Common.Time;
using DynamicModules.Application.Dynamic.RecordService;
using DynamicModules.Domain.Approvals;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.FieldTypes;
using DynamicModules.Domain.Repositories.Dynamic;
using MediatR;

namespace DynamicModules.Application.Dynamic.ApprovalService;

/// <summary>graph 實例動作取得處理權的範圍（計畫 fg2 J16）：Task 不比對請求的版本、資料庫目前值條件更新並重試；Instance 比對請求版本、不重試。sequence 不看這個。</summary>
public enum ClaimScope { Task, Instance }

/// <summary>動作的共同前置與載入（設計 §7、§8.4）。</summary>
public sealed class ApprovalActionSupport(
    IApprovalInstanceRepository repo, IModuleRepository modules, IRecordRepository records, ApprovalPolicies policies, ApprovalReader reader)
{
    /// <summary>
    /// 呼叫者是這個實例的簽核管理員（設計 §7.8）；實例、模組或記錄不存在回 false（LoadAsync 的 authorize 回 403，實例不存在才 404）。
    /// 已關閉的模組改看 Read 軸（見 <see cref="ApprovalReader.ManagerGateAsync"/>），fail closed。
    /// </summary>
    public async Task<bool> ManagerGateAsync(long instanceId, CancellationToken ct)
    {
        if (await repo.GetAsync(instanceId, ct) is not { } inst) return false;
        var module = await modules.GetByIdAsync(inst.ModuleId, includeChildren: false, ct);
        var record = await records.GetAsync(inst.RecordId, ct);
        return module is not null && record is not null && await reader.ManagerGateAsync(module, record, ct);
    }

    /// <summary>意見檢查（字數上限讀政策）；通過回 null。</summary>
    public async Task<MessageRef?> CommentErrorAsync(string? comment, bool required, CancellationToken ct) =>
        ApprovalActionRules.CommentError(comment, required, await policies.CommentLengthAsync(ct));

    /// <summary>
    /// Runtime、RuntimeErrors：graph 實例（<see cref="ApprovalGraphMode.Applies"/>）載入時做的結構再驗與能力守門（計畫 fg2 J7）；通過才有 Runtime。
    /// sequence 與備援實例兩者都是 null、空。用 init 屬性而不是 positional 參數，免得所有 5 元解構都要改。
    /// </summary>
    public sealed record Loaded(ApprovalInstance Inst, Module Module, ApprovalDefinition Definition, List<ApprovalStageRun> Runs, List<ApprovalTask> Tasks)
    {
        public ApprovalGraphRuntime? Runtime { get; init; }
        public IReadOnlyList<GraphIssue> RuntimeErrors { get; init; } = [];
    }

    /// <summary>
    /// 要讀圖才能做的動作（同意、加簽、退回上一關）的前置（J7、U11）：graph 實例結構再驗不過，就在任何寫入之前登記異常通知並回 409。
    /// 撤回、終止、退回發起人、轉交、改派不呼叫它，結構壞掉也照常做，否則這張單會永遠停在簽核中。sequence 與結構有效回 null。
    /// </summary>
    public static ServiceResult? RequireRuntime(Loaded loaded, ApprovalEngine engine) =>
        loaded.Runtime is null && ApprovalGraphMode.Applies(loaded.Inst, loaded.Definition)
            ? engine.RuntimeInvalid(loaded.Inst, $"流程圖結構不合法：{string.Join("、", loaded.RuntimeErrors.Select(e => $"{e.Code} {e.Key}"))}",
                ApprovalMessages.GraphRuntimeInvalid)
            : null;

    /// <summary>
    /// graph 實例的晚到動作（實例不是 pending、或自己的任務已不是 open）選哪一則 409（U13、J17）：
    /// 實例已退回 → 「單據已退回」；自己的任務因任一到齊被取消 → 「其他分支已完成，不需處理」；其他 → 「這一關已由他人處理」。
    /// me 為 null（實例層動作）時只看實例。sequence 不呼叫，仍一律 <see cref="ApprovalMessages.StageHandled"/>。
    /// </summary>
    public static ServiceResult LateConflict(ApprovalInstance inst, ApprovalTask? me, IReadOnlyList<ApprovalStageRun> runs)
    {
        if (inst.Status == ApprovalInstanceStatus.Rejected) return ServiceResult.Conflict(ApprovalMessages.InstanceReturned);
        if (me is not null && runs.FirstOrDefault(r => r.Id == me.StageRunId)?.CloseReason == ApprovalCloseReasons.BranchCancelled)
            return ServiceResult.Conflict(ApprovalMessages.BranchCompleted);
        return ServiceResult.Conflict(ApprovalMessages.StageHandled);
    }

    /// <summary>自己的任務已不是 open（已由他人處理）的 409：graph 走 <see cref="LateConflict"/>，sequence 照第一版。</summary>
    public static ServiceResult TaskNotOpen(ApprovalInstance inst, ApprovalDefinition def, ApprovalTask me, IReadOnlyList<ApprovalStageRun> runs) =>
        ApprovalGraphMode.Applies(inst, def) ? LateConflict(inst, me, runs) : ServiceResult.Conflict(ApprovalMessages.StageHandled);

    /// <summary>
    /// 不存在 404；模組 Closed 409；實例不是 pending 409；RowVersion 條件更新失敗 409。成功時實例的 RowVersion 已換新。
    /// mine：呼叫者自己的任務；版本對不上而這個任務仍是 open，代表是拿舊畫面（例如會簽另一席剛同意），回「請重新整理」而不是「已由他人處理」。
    /// graph 實例（計畫 fg2 J16、J17）：處理權依 scope 取得（任務層不比對請求版本、重試；實例層比對請求版本、不重試），取得後先 reload 這個實例
    /// 追蹤中的全部物件再判斷實例是否仍 pending，所有狀態檢查都在處理權之後。sequence 的順序與訊息完全照第一版。
    /// </summary>
    public async Task<(Loaded? Value, ServiceResult? Failure)> LoadAsync(long instanceId, string rowVersion, CancellationToken ct,
        Func<ApprovalInstance, ServiceResult?>? authorize = null, ApprovalTask? mine = null, ClaimScope scope = ClaimScope.Instance)
    {
        var inst = await repo.GetAsync(instanceId, ct);
        if (inst is null) return (null, ServiceResult.NotFound(ApprovalMessages.TaskNotFound));
        if (authorize?.Invoke(inst) is { } denied) return (null, denied);
        var module = await modules.GetByIdAsync(inst.ModuleId, includeChildren: true, ct);
        if (module is null) return (null, ServiceResult.NotFound(ApprovalMessages.TaskNotFound));
        if (!module.IsWritable())
            return (null, module.Status == ModuleStatus.Closed ? ServiceResult.Conflict(ModuleGate.Closed) : ServiceResult.NotFound(ApprovalMessages.TaskNotFound));
        // 判斷是不是 graph 要先取定義；但 sequence 維持「先判 pending、再取定義」的原順序，
        // 免得「已結束而且快照找不到綁定版本」的 sequence 實例從 StageHandled 變成 FlowVersionMissing（審查 plan-rev2 S1）
        var def = ApprovalEngine.DefinitionOf(inst);
        var graph = def is not null && ApprovalGraphMode.Applies(inst, def);
        if (!graph && inst.Status != ApprovalInstanceStatus.Pending) return (null, ServiceResult.Conflict(ApprovalMessages.StageHandled));
        if (def is null) return (null, ServiceResult.Conflict(ApprovalMessages.FlowVersionMissing));
        var next = Guid.NewGuid().ToString();
        if (graph)
        {
            if (await ClaimAsync(inst, rowVersion, next, scope, ct) is { } lost) return (null, lost);
            // 處理權之後：先把追蹤中的物件換成資料庫目前的值（EF 不會用查詢結果覆蓋已追蹤的物件），再判斷實例是否仍在簽核中
            await repo.ReloadTrackedAsync(inst.Id, ct);
            var graphRuns = await repo.ListRunsAsync(inst.Id, ct);
            if (inst.Status != ApprovalInstanceStatus.Pending) return (null, LateConflict(inst, mine, graphRuns));
            var runtime = ApprovalGraphRuntime.Build(def, ApprovalGraphMode.SupportedKinds, out var errors);
            return (new Loaded(inst, module, def, graphRuns, await repo.ListTasksAsync(inst.Id, ct)) { Runtime = runtime, RuntimeErrors = errors }, null);
        }
        if (!await repo.TryBumpRowVersionAsync(inst.Id, rowVersion, next, ct))
            return (null, ServiceResult.Conflict(mine is { Status: ApprovalTaskStatus.Open } ? ApprovalMessages.StateChanged : ApprovalMessages.StageHandled,
                mine is { Status: ApprovalTaskStatus.Open } ? "stale" : null));
        inst.RowVersion = next;
        return (new Loaded(inst, module, def, await repo.ListRunsAsync(inst.Id, ct), await repo.ListTasksAsync(inst.Id, ct)), null);
    }

    /// <summary>
    /// graph 實例的處理權（J16）：換掉實例的 RowVersion，同一張單同時只有一個請求能往下寫。成功回 null，失敗回要給使用者的 409。
    /// 任務層：每次讀資料庫目前的版本再條件更新，失敗退避後重試，用完回 <see cref="ApprovalMessages.Busy"/>。
    /// 實例層（撤回、終止）：比對請求的版本、不重試；失敗時先 reload 實例，已不在簽核中回晚到訊息，否則請使用者重新整理。
    /// </summary>
    private async Task<ServiceResult?> ClaimAsync(ApprovalInstance inst, string requestRowVersion, string next, ClaimScope scope, CancellationToken ct)
    {
        if (scope == ClaimScope.Instance)
        {
            if (await repo.TryBumpRowVersionAsync(inst.Id, requestRowVersion, next, ct)) return null;
            await repo.ReloadTrackedAsync(inst.Id, ct);
            return inst.Status != ApprovalInstanceStatus.Pending ? LateConflict(inst, null, []) : ServiceResult.Conflict(ApprovalMessages.InstanceChanged);
        }
        for (var attempt = 1; ; attempt++)
        {
            if (await repo.GetRowVersionAsync(inst.Id, ct) is not { } current) return ServiceResult.NotFound(ApprovalMessages.TaskNotFound);
            if (await repo.TryBumpRowVersionAsync(inst.Id, current, next, ct)) return null;
            if (attempt >= ApprovalGraphLimits.MaxClaimAttempts) return ServiceResult.Conflict(ApprovalMessages.Busy);
            await Task.Delay(ApprovalGraphLimits.ClaimBackoffMs << (attempt - 1), ct);
        }
    }

    public async Task<Dictionary<string, JsonElement?>> ValuesAsync(long recordId, CancellationToken ct) =>
        (await records.GetAsync(recordId, ct)) is { } r ? RecordValueProcessor.Parse(r.ValuesJson) : [];

    public static ServiceResult Bad(string key, MessageRef message) => ServiceResult.Invalid(key, message);

    /// <summary>
    /// 會簽一人一票（設計 §7.7）：同一人在同一關已經同意過，不能再處理（同意或退回）另一個任務。
    /// 「同意過」看負責人或代理任務的本人（計畫 J9）：不論以本人或代理身分，同一關只算一票。
    /// </summary>
    public static bool AlreadyApprovedInStage(IEnumerable<ApprovalTask> tasks, ApprovalTask me, string userId) =>
        tasks.Any(t => t.StageRunId == me.StageRunId && t.Id != me.Id && t.Status == ApprovalTaskStatus.Approved && ApprovalActionRules.IsActor(t, userId));
}

/// <summary>加簽計畫：加簽對象（已去重）與方式（all 會簽、any 或簽）。</summary>
public sealed record AddSignPlan(IReadOnlyList<string> UserIds, string Mode);

/// <summary>
/// 同意的核心（設計 §7.2、§8.2；計畫 J5）：或簽任一人、會簽全部席位；關卡完成就推進，沒有下一關就核准並執行轉移。
/// 加簽（設計 §7.6）是同意的一種：同樣的可編輯欄位、重新比對、一人一票，只是歷程寫 add-sign、並多建一筆排隊的加簽關卡。
/// </summary>
public sealed class ApprovalApprover(
    IApprovalInstanceRepository repo, ApprovalActionSupport support, ApprovalEngine engine, ApprovalTransitionRunner runner,
    ICurrentUser user, IBusinessTime time, IUnitOfWork uow, IModuleRepository modules, FieldTypeRegistry registry,
    IDynamicAccessGuard guard, IRecordRepository records, ApprovalReadGrant grant, ApprovalPolicies policies, IMessageCatalog messages,
    ApprovalNotifier notifier)
{
    public async Task<ServiceResult> ApproveAsync(long taskId, string rowVersion, string? comment, Dictionary<string, JsonElement?>? requestValues,
        AddSignPlan? addSign, CancellationToken ct)
    {
        var task = await repo.GetTaskAsync(taskId, ct);
        if (task is null) return ServiceResult.NotFound(ApprovalMessages.TaskNotFound);
        if (await support.CommentErrorAsync(comment, required: false, ct) is { } ce) return ApprovalActionSupport.Bad("comment", ce);
        var (loaded, failure) = await support.LoadAsync(task.InstanceId, rowVersion, ct,
            _ => ApprovalActionRules.IsActor(task, user.UserId) ? null : ServiceResult.Forbidden(), task, ClaimScope.Task);
        if (failure is not null) return failure;
        var (inst, module, def, runs, tasks) = loaded!;
        var me = tasks.Single(t => t.Id == task.Id);
        if (me.Status != ApprovalTaskStatus.Open) return ApprovalActionSupport.TaskNotOpen(inst, def, me, runs);
        var run = runs.Single(r => r.Id == me.StageRunId);
        var stageTasks = tasks.Where(t => t.StageRunId == run.Id).ToList();
        if (ApprovalActionSupport.AlreadyApprovedInStage(tasks, me, user.UserId)) return ServiceResult.Conflict(ApprovalMessages.StageHandled);
        // graph：同意與加簽都要重新比對路線、沿出線推進，結構再驗不過就先停（J7、U11）
        if (ApprovalActionSupport.RequireRuntime(loaded!, engine) is { } invalid) return invalid;
        // 加簽總數在處理權之後再算一次（J16 第 3 點）：載入前那一次只是快速失敗，兩條分支同時加簽時各自都看到「上限減一」；
        // sequence 的處理權比對請求版本，前後看到同一份資料，結果必然相同
        if (addSign is not null && await AddSignLimitErrorAsync(inst, ct) is { } limit) return limit;

        var values = requestValues ?? [];
        var stageDef = ApprovalDefinitionRefs.Steps(def).FirstOrDefault(s => s.Code == run.StageCode);
        var editable = (stageDef?.EditableFields ?? []).Select(id => $"f_{id}").ToHashSet();
        var outside = values.Keys.Where(k => !editable.Contains(k)).ToList();
        if (outside.Count > 0) return ServiceResult.Invalid(outside.ToDictionary(k => k, _ => new[] { ApprovalMessages.NotEditableField }));
        IReadOnlySet<long>? hidden = null;
        if (values.Count > 0)
        {
            (var blocked, hidden) = await BlockedKeysAsync(module, inst.RecordId, values.Keys, ct);
            if (blocked.Count > 0) return ServiceResult.Invalid(blocked.ToDictionary(b => b.Key, b => new[] { b.Value }));
        }

        // 可編輯欄位的豁免：送出時的狀態是簽核鎖定狀態就不放行（設計 §8.5）
        if (values.Count > 0 && (module.Workflow is { } wf ? ApprovalRuntimeCheck.VerifyEditable(wf, inst.FromOptionId) : ApprovalMessages.NoWorkflowReason) is { } locked)
            return engine.RuntimeInvalid(inst, locked);
        // 先寫可編輯欄位，再用當下的記錄值重新比對路線（設計 §5.5 第 1 點、§8.2 第 1、2 步）
        if (values.Count > 0 && await runner.RunAsync(inst, null, new ApproverValues(values, hidden!), ct) is { IsSuccess: false } written) return written;
        var current = await support.ValuesAsync(inst.RecordId, ct);
        var check = ApprovalRouter.Recheck(inst, runs, module, current, registry, time.Today, await modules.ListUserIdsAsync(ct), loaded!.Runtime);
        if (check.Undecidable is { } undecidable) return ServiceResult.Conflict(ApprovalMessages.FlowConditionUndecidable(undecidable.Name));
        // graph 的條件節點無法判斷（而且路線沒有別處改變）：不走預設線，停下並通知系統管理員（§8.8）；這次同意不寫入，整筆回滾
        if (check.UndecidableNode is { } badNode)
            return engine.RuntimeInvalid(inst, $"重新比對時條件節點 {badNode.Id} 無法判斷（引用的欄位或選項已不在）",
                ApprovalMessages.ConditionNodeUndecidable((object?)badNode.Name ?? badNode.Id));
        if (check.Changed)
        {
            // 這次同意不計入；回 200 讓交易提交，重來的實例才建得起來
            var (fresh, rerouted, rerouteFailure) = await engine.RerouteAsync(inst, check, module, current, ct, values.Keys);
            if (rerouteFailure is not null) return rerouteFailure;
            await uow.CommitAsync(ct);
            return ServiceResult.Success(new ApprovalActionResponse(rerouted, fresh?.Id ?? inst.Id, fresh?.RowVersion ?? inst.RowVersion, check.NewFlow?.Name, NeedsResubmit: fresh is null));
        }

        var now = time.Now;
        var onBehalfOf = ApprovalActionRules.OnBehalfOf(me, user.UserId);
        me.Status = ApprovalTaskStatus.Approved;
        me.ActedTime = now;
        if (addSign is null)
            engine.Log(inst, ApprovalActions.Approve, user.UserId, run.Id, me.Id, ApproveTaskHandler.Clean(comment),
                data: values.Count > 0 ? JsonSerializer.Serialize(values.Keys) : null, onBehalfOf: onBehalfOf);
        else
        {
            // 位置在寫這次的 add-sign 歷程之前算：同一關先前加簽出的關卡數
            var priorAddSigns = (await repo.ListActionsAsync([inst.Id], ct)).Count(a => a.Action == ApprovalActions.AddSign && a.StageRunId == run.Id);
            engine.Log(inst, ApprovalActions.AddSign, user.UserId, run.Id, me.Id, ApproveTaskHandler.Clean(comment), targets: [.. addSign.UserIds],
                data: values.Count > 0 ? JsonSerializer.Serialize(new { mode = addSign.Mode, editedKeys = values.Keys }) : JsonSerializer.Serialize(new { mode = addSign.Mode }),
                onBehalfOf: onBehalfOf);
            // 排隊中的加簽關卡：這一關完成後、下一個定義關卡之前依 Seq 啟動（設計 §7.6「插在目前關卡之後」；a3c 審查 S1）。
            // 位置緊接目前關卡與它先前加簽出的關卡（同一關先加簽的先簽）；排在後面的其他排隊關卡（例如巢狀加簽時，上一層其他人的加簽）順延一號
            var added = new ApprovalStageRun
            {
                InstanceId = inst.Id, StageCode = null, NameSnapshot = ApprovalMessages.AddSignStageName(messages), Mode = addSign.Mode,
                Status = ApprovalStageStatus.Queued, AddedByUserId = user.UserId, AddSignUserIds = [.. addSign.UserIds]
            };
            if (ApprovalGraphMode.Applies(inst, def))
            {
                // graph（J10、J11）：加簽列掛在主節點（這一關若本身是加簽，主節點沿用它的）、同一分支段，StageCode 維持 null。
                // 並行時別條分支的列也在後面，不能用「目前關卡之後只有排隊關卡」的位置算法：只重排同段同主節點的排隊加簽，
                // 目標順序與第一版相同（先前加簽的在前、新的緊接其後、其餘排在後面），再依序編成目前最大 Seq 之後的號碼，Seq 只增不減
                added.NodeId = run.NodeId;
                added.NodeKind = ApprovalNodeKinds.Approval;
                added.BranchKey = run.BranchKey;
                var line = runs.Where(r => r.Status == ApprovalStageStatus.Queued && r.NodeId == run.NodeId && (r.BranchKey ?? "") == (run.BranchKey ?? ""))
                    .OrderBy(r => r.Seq).ToList();
                line.Insert(Math.Min(priorAddSigns, line.Count), added);
                var tail = runs.Max(r => r.Seq);
                foreach (var r in line) r.Seq = ++tail;
            }
            else
            {
                added.Seq = run.Seq + 1 + priorAddSigns;
                foreach (var later in runs.Where(r => r.Status == ApprovalStageStatus.Queued && r.Seq >= added.Seq)) later.Seq++;
            }
            repo.AddRun(added);
        }

        bool complete;
        if (run.Mode == ApprovalModes.All)
        {
            foreach (var t in stageTasks.Where(t => t.SeatKey == me.SeatKey && t.Status == ApprovalTaskStatus.Open)) t.Status = ApprovalTaskStatus.Closed;
            complete = stageTasks.GroupBy(t => t.SeatKey).All(g => g.Any(t => t.Status == ApprovalTaskStatus.Approved));
        }
        else
        {
            ApprovalRunClosing.CloseOpen(stageTasks);
            complete = true;
        }

        var outcome = ApprovalOutcomes.Advanced;
        if (complete)
        {
            run.Status = ApprovalStageStatus.Approved;
            run.CompletedTime = now;
            await uow.CommitAsync(ct);
            // 先啟動排隊的加簽關卡；備援實例沒有排隊的就核准並轉移（設計 §5.5 第 5 點）；graph 沿節點的出線推進——都在 AdvanceAsync 裡處理
            var (completed, advanceFailure) = await engine.AdvanceAsync(inst, module, current, run, ct);
            if (advanceFailure is not null) return advanceFailure;
            if (completed) outcome = ApprovalOutcomes.Approved;
        }
        await uow.CommitAsync(ct);
        await notifier.RetractPendingAsync(inst, ct);
        return ServiceResult.Success(new ApprovalActionResponse(outcome, inst.Id, inst.RowVersion));
    }

    /// <summary>關卡數以歷程的 add-sign 筆數計（J4）：退回後重來的加簽關卡不再算一次；達上限回 400。</summary>
    internal async Task<ServiceResult?> AddSignLimitErrorAsync(ApprovalInstance inst, CancellationToken ct)
    {
        var maxStages = await policies.MaxAddSignStagesAsync(inst.ModuleId, ct);
        return (await repo.ListActionsAsync([inst.Id], ct)).Count(a => a.Action == ApprovalActions.AddSign) >= maxStages
            ? ApprovalActionSupport.Bad("userIds", ApprovalMessages.AddSignLimit(maxStages))
            : null;
    }

    /// <summary>
    /// 這位簽核人不能寫的鍵（設計 §9.2「欄位對該簽核人隱藏時，不能編輯」；裁決 22 執行期；a4b4 審查 U3 加上唯讀）：隱藏回隱藏的訊息，
    /// 欄位例外唯讀或應用程式關閉而凍結回唯讀的訊息。與簽核檢視共用同一個來源（有 Read 用 Read、沒有用臨時讀取權、再沒有用自己的欄位例外；
    /// 見 ApprovalReadGrant.HiddenFieldIdsAsync／UnwritableFieldIdsAsync），所以畫面上列為可編輯的欄位，同意時一定能改；
    /// 讀不到權限輸入時全部當成隱藏（fail closed）。一併交出看不到的欄位，寫入時以他的可見性判斷；沒有被擋的鍵時一定有值。
    /// </summary>
    private async Task<(Dictionary<string, MessageRef> Blocked, IReadOnlySet<long>? Hidden)> BlockedKeysAsync(Module module, long recordId, IEnumerable<string> keys, CancellationToken ct)
    {
        var record = await records.GetAsync(recordId, ct);
        var read = module.IsReadable() ? (await guard.AuthorizeAsync(module, PermissionAction.Read, ct)).Permissions : null;
        var granted = record is not null && read is null ? await grant.ForRecordAsync(module, record, ct) : null;
        var hidden = record is null ? null : await grant.HiddenFieldIdsAsync(module, read, granted, ct);
        var unwritable = record is null ? null : await grant.UnwritableFieldIdsAsync(module, read, granted, ct);
        var blocked = new Dictionary<string, MessageRef>();
        foreach (var k in keys)
        {
            var id = long.TryParse(k.AsSpan(2), out var parsed) ? parsed : (long?)null;
            if (hidden is null || id is null || hidden.Contains(id.Value)) blocked[k] = ApprovalMessages.FieldHiddenForApprover;
            else if (unwritable is null || unwritable.Contains(id.Value)) blocked[k] = ApprovalMessages.FieldReadOnlyForApprover;
        }
        return (blocked, hidden);
    }
}

/// <summary>同意（設計 §7.2、§8.2）；實際流程在 <see cref="ApprovalApprover"/>。</summary>
public class ApproveTaskHandler(ApprovalApprover approver) : IRequestHandler<ApproveTaskRequest, ServiceResult>
{
    public Task<ServiceResult> Handle(ApproveTaskRequest request, CancellationToken ct) =>
        approver.ApproveAsync(request.TaskId, request.RowVersion, request.Comment, request.Values, null, ct);

    internal static string? Clean(string? comment) => string.IsNullOrWhiteSpace(comment) ? null : comment;
}

/// <summary>
/// 同意並加簽（設計 §7.6）：輸入檢查（人數、方式、對象、關卡數上限）在載入實例之前做完，400 不換 rowVersion；
/// 對象規則用 <see cref="ApprovalActionRules.TargetError"/> 的前三條（存在且啟用、不是自己、發起人依 A12），「這關已有票」不適用——加簽是新的一關。
/// </summary>
public class AddSignTaskHandler(
    IApprovalInstanceRepository repo, ApprovalApprover approver, ApprovalPolicies policies, IPermissionRepository permissions, ICurrentUser user)
    : IRequestHandler<AddSignTaskRequest, ServiceResult>
{
    public async Task<ServiceResult> Handle(AddSignTaskRequest request, CancellationToken ct)
    {
        var task = await repo.GetTaskAsync(request.TaskId, ct);
        if (task is null) return ServiceResult.NotFound(ApprovalMessages.TaskNotFound);
        if (!ApprovalActionRules.IsActor(task, user.UserId)) return ServiceResult.Forbidden();
        if (request.Mode is not (ApprovalModes.All or ApprovalModes.Any)) return ApprovalActionSupport.Bad("mode", ApprovalMessages.AddSignModeInvalid);
        var userIds = request.UserIds.Where(u => !string.IsNullOrWhiteSpace(u)).Distinct(StringComparer.Ordinal).ToList();
        if (userIds.Count == 0) return ApprovalActionSupport.Bad("userIds", ApprovalMessages.AddSignUsersRequired);
        var inst = await repo.GetAsync(task.InstanceId, ct);
        if (inst is null) return ServiceResult.NotFound(ApprovalMessages.TaskNotFound);
        var maxUsers = await policies.MaxAddSignUsersAsync(inst.ModuleId, ct);
        if (userIds.Count > maxUsers) return ApprovalActionSupport.Bad("userIds", ApprovalMessages.AddSignTooManyUsers(maxUsers));

        var activeUsers = (await permissions.ListUsersAsync(ct)).Where(u => u.IsActive).Select(u => u.UserId).ToHashSet(StringComparer.Ordinal);
        var allowSelf = await policies.AllowSelfApprovalAsync(inst.ModuleId, ct);
        foreach (var target in userIds)
            if (ApprovalActionRules.TargetError(target, user.UserId, inst.InitiatorUserId, allowSelf, activeUsers, []) is { } bad)
                return ApprovalActionSupport.Bad("userIds", bad);

        // 載入實例之前先快速失敗（sequence 的回應順序因此不變）；graph 的防線是處理權之後再算的那一次（J16 第 3 點）
        if (await approver.AddSignLimitErrorAsync(inst, ct) is { } limit) return limit;

        return await approver.ApproveAsync(request.TaskId, request.RowVersion, request.Comment, request.Values, new AddSignPlan(userIds, request.Mode), ct);
    }
}

/// <summary>退回發起人或上一關（設計 §7.3、§8.3）；意見必填。</summary>
public class RejectTaskHandler(
    IApprovalInstanceRepository repo, ApprovalActionSupport support, ApprovalEngine engine, ApprovalTransitionRunner runner,
    ApprovalNotifier notifier, ApprovalWriteContext context, ICurrentUser user, IBusinessTime time, IUnitOfWork uow, IMessageCatalog messages)
    : IRequestHandler<RejectTaskRequest, ServiceResult>
{
    public const string ToInitiator = "initiator", ToPrevious = "previous";

    public async Task<ServiceResult> Handle(RejectTaskRequest request, CancellationToken ct)
    {
        var task = await repo.GetTaskAsync(request.TaskId, ct);
        if (task is null) return ServiceResult.NotFound(ApprovalMessages.TaskNotFound);
        if (await support.CommentErrorAsync(request.Comment, required: true, ct) is { } ce) return ApprovalActionSupport.Bad("comment", ce);
        if (request.To is not (ToInitiator or ToPrevious)) return ApprovalActionSupport.Bad("to", ApprovalMessages.RejectTargetInvalid);
        var (loaded, failure) = await support.LoadAsync(task.InstanceId, request.RowVersion, ct,
            _ => ApprovalActionRules.IsActor(task, user.UserId) ? null : ServiceResult.Forbidden(), task, ClaimScope.Task);
        if (failure is not null) return failure;
        var (inst, module, def, runs, tasks) = loaded!;
        var me = tasks.Single(t => t.Id == task.Id);
        if (me.Status != ApprovalTaskStatus.Open) return ApprovalActionSupport.TaskNotOpen(inst, def, me, runs);
        if (ApprovalActionSupport.AlreadyApprovedInStage(tasks, me, user.UserId)) return ServiceResult.Conflict(ApprovalMessages.StageHandled);
        var run = runs.Single(r => r.Id == me.StageRunId);
        var now = time.Now;
        var onBehalfOf = ApprovalActionRules.OnBehalfOf(me, user.UserId);
        var graph = ApprovalGraphMode.Applies(inst, def);

        if (request.To == ToPrevious)
        {
            // graph：上一關要讀圖，結構再驗不過就先停（J7）；退回發起人不讀圖，不在這裡擋（U11）
            if (ApprovalActionSupport.RequireRuntime(loaded!, engine) is { } invalid) return invalid;
            var previous = graph ? ApprovalGraphPath.Previous(runs, run) : ApprovalPath.Previous(runs, run);
            if (previous is null) return ApprovalActionSupport.Bad("to", ApprovalMessages.NoPreviousStage);
            if (graph) ReturnInBranch(me, run, tasks, runs, now);
            else Reject(me, run, tasks, runs, now, ApprovalStageStatus.Returned);
            engine.Log(inst, ApprovalActions.Return, user.UserId, run.Id, me.Id, request.Comment, onBehalfOf: onBehalfOf);
            await uow.CommitAsync(ct);
            var restartSeq = runs.Max(r => r.Seq) + 1;
            var restart = await engine.RestartStageAsync(inst, module, await support.ValuesAsync(inst.RecordId, ct), previous, restartSeq, ct);
            if (restart is not null) return restart;
            // 被退回的是加簽關卡：排回隊伍，退回目標重簽後再簽一次（a3c 審查 M1）。只是重排、不是新的加簽，所以不寫 add-sign 歷程、不計入關卡數上限；
            // 再往前退時 CloseQueued 會把它關掉
            if (run.StageCode is null)
                repo.AddRun(new ApprovalStageRun
                {
                    InstanceId = inst.Id, Seq = restartSeq + 1, StageCode = null, NameSnapshot = ApprovalMessages.AddSignStageName(messages), Mode = run.Mode,
                    Status = ApprovalStageStatus.Queued, AddedByUserId = run.AddedByUserId, AddSignUserIds = [.. run.AddSignUserIds ?? []],
                    NodeId = run.NodeId, NodeKind = run.NodeKind, BranchKey = run.BranchKey   // graph 欄位（J10）；sequence 都是 null
                });
            // 設計 §12「被退回」：發起人也要知道（上一關的新負責人由 RestartStageAsync 通知）
            await notifier.NotifyAsync(NotificationKinds.ApprovalReturned, inst, [inst.InitiatorUserId], user.UserId, ct);
            await uow.CommitAsync(ct);
            await notifier.RetractPendingAsync(inst, ct);
            return ServiceResult.Success(new ApprovalActionResponse(ApprovalOutcomes.Returned, inst.Id, inst.RowVersion));
        }

        if (graph) RejectInstance(me, tasks, runs, now);
        else Reject(me, run, tasks, runs, now, ApprovalStageStatus.Closed);
        inst.Status = ApprovalInstanceStatus.Rejected;
        inst.CompletedTime = now;
        inst.CurrentStageRunId = null;
        context.Touch(inst.RecordId);
        engine.Log(inst, ApprovalActions.Reject, user.UserId, run.Id, me.Id, request.Comment, onBehalfOf: onBehalfOf);
        if (def.RejectTo is { } rt && rt != inst.FromOptionId)
        {
            // 執行前再驗（設計 §5.2、§8.3）：退回轉移已定義、不需簽核、不會讓單據不簽就進入鎖定狀態
            var reason = module.Workflow is { } wf ? ApprovalRuntimeCheck.Verify(wf, inst.FromOptionId, rt, isReject: true) : ApprovalMessages.NoWorkflowReason;
            if (reason is not null) return engine.RuntimeInvalid(inst, reason);
            if (await runner.RunAsync(inst, rt, null, ct) is { IsSuccess: false } moved) return moved;
        }
        await notifier.NotifyAsync(NotificationKinds.ApprovalRejected, inst, [inst.InitiatorUserId], user.UserId, ct);
        await uow.CommitAsync(ct);
        await notifier.RetractPendingAsync(inst, ct);
        return ServiceResult.Success(new ApprovalActionResponse(ApprovalOutcomes.Rejected, inst.Id, inst.RowVersion));
    }

    /// <summary>
    /// graph 退回上一關（§8.4）：只關這一列的 open 任務與同段同主節點的排隊加簽，被退回的列 returned；
    /// 第一版的 Reject 以整個實例為範圍，並行時會把別條分支的待簽一起關掉。
    /// </summary>
    private static void ReturnInBranch(ApprovalTask me, ApprovalStageRun run, List<ApprovalTask> tasks, List<ApprovalStageRun> runs, DateTime now)
    {
        me.Status = ApprovalTaskStatus.Rejected;
        me.ActedTime = now;
        ApprovalRunClosing.CloseOpen(tasks.Where(t => t.StageRunId == run.Id));
        run.Status = ApprovalStageStatus.Returned;
        run.CompletedTime = now;
        ApprovalRunClosing.CloseQueued(runs.Where(r => r.NodeId == run.NodeId && (r.BranchKey ?? "") == (run.BranchKey ?? "")), now);
    }

    /// <summary>graph 退回發起人（§8.4）：整張單據結束，所有 open 任務與還在走的執行線（含被退回的這一列）都關閉，原因 instanceEnded。</summary>
    private static void RejectInstance(ApprovalTask me, List<ApprovalTask> tasks, List<ApprovalStageRun> runs, DateTime now)
    {
        me.Status = ApprovalTaskStatus.Rejected;
        me.ActedTime = now;
        ApprovalRunClosing.CloseOpen(tasks);
        ApprovalRunClosing.CloseLive(runs, now);
    }

    private static void Reject(ApprovalTask me, ApprovalStageRun run, List<ApprovalTask> tasks, List<ApprovalStageRun> runs, DateTime now, string runStatus)
    {
        me.Status = ApprovalTaskStatus.Rejected;
        me.ActedTime = now;
        ApprovalRunClosing.CloseOpen(tasks);
        run.Status = runStatus;
        run.CompletedTime = now;
        ApprovalRunClosing.CloseQueued(runs, now);
    }
}

/// <summary>撤回（設計 §7.4）：只有發起人；目前關卡還沒有任何同意或退回。</summary>
public class WithdrawApprovalHandler(
    ApprovalActionSupport support, ApprovalEngine engine, ApprovalNotifier notifier, ApprovalWriteContext context,
    ICurrentUser user, IBusinessTime time, IUnitOfWork uow) : IRequestHandler<WithdrawApprovalRequest, ServiceResult>
{
    public async Task<ServiceResult> Handle(WithdrawApprovalRequest request, CancellationToken ct)
    {
        if (await support.CommentErrorAsync(request.Comment, required: false, ct) is { } ce) return ApprovalActionSupport.Bad("comment", ce);
        var (loaded, failure) = await support.LoadAsync(request.InstanceId, request.RowVersion, ct,
            i => i.InitiatorUserId == user.UserId ? null : ServiceResult.Forbidden());
        if (failure is not null) return failure;
        var (inst, _, def, runs, tasks) = loaded!;
        var graph = ApprovalGraphMode.Applies(inst, def);   // 撤回不讀圖（U11）：結構壞掉也能撤回，資格只看節點實例與任務
        var current = runs.FirstOrDefault(r => r.Id == inst.CurrentStageRunId) ?? runs.LastOrDefault(r => r.Status == ApprovalStageStatus.Active);
        var currentTasks = tasks.Where(t => t.StageRunId == current?.Id).ToList();
        var acted = graph ? !ApprovalGraphPath.CanWithdraw(runs, tasks) : currentTasks.Any(t => t.Status is ApprovalTaskStatus.Approved or ApprovalTaskStatus.Rejected);
        if (acted) return ServiceResult.Conflict(ApprovalMessages.CannotWithdraw);

        var now = time.Now;
        var notify = tasks.Where(t => t.Status == ApprovalTaskStatus.Open).Select(t => t.AssigneeUserId).ToList();
        ApprovalRunClosing.CloseOpen(tasks);
        if (graph) ApprovalRunClosing.CloseLive(runs, now);
        else
        {
            if (current is not null)
            {
                current.Status = ApprovalStageStatus.Closed;
                current.CompletedTime = now;
            }
            ApprovalRunClosing.CloseQueued(runs, now);
        }
        inst.Status = ApprovalInstanceStatus.Withdrawn;
        inst.CompletedTime = now;
        inst.CurrentStageRunId = null;
        context.Touch(inst.RecordId);
        engine.Log(inst, ApprovalActions.Withdraw, user.UserId, current?.Id, comment: ApproveTaskHandler.Clean(request.Comment));
        await notifier.NotifyAsync(NotificationKinds.ApprovalWithdrawn, inst, notify, user.UserId, ct);
        await uow.CommitAsync(ct);
        await notifier.RetractPendingAsync(inst, ct);
        return ServiceResult.Success(new ApprovalActionResponse(ApprovalOutcomes.Withdrawn, inst.Id, inst.RowVersion));
    }
}

/// <summary>轉交（設計 §7.5）：把自己這個任務交給另一位使用者；對象規則見 <see cref="ApprovalActionRules.TargetError"/>。</summary>
public class TransferTaskHandler(
    IApprovalInstanceRepository repo, ApprovalActionSupport support, ApprovalHandover handover, ApprovalPolicies policies,
    IPermissionRepository permissions, ICurrentUser user, IUnitOfWork uow, ApprovalNotifier notifier)
    : IRequestHandler<TransferTaskRequest, ServiceResult>
{
    public async Task<ServiceResult> Handle(TransferTaskRequest request, CancellationToken ct)
    {
        var task = await repo.GetTaskAsync(request.TaskId, ct);
        if (task is null) return ServiceResult.NotFound(ApprovalMessages.TaskNotFound);
        if (await support.CommentErrorAsync(request.Comment, required: false, ct) is { } ce) return ApprovalActionSupport.Bad("comment", ce);
        var (loaded, failure) = await support.LoadAsync(task.InstanceId, request.RowVersion, ct,
            _ => ApprovalActionRules.IsActor(task, user.UserId) ? null : ServiceResult.Forbidden(), task, ClaimScope.Task);
        if (failure is not null) return failure;
        var (inst, _, def, runs, tasks) = loaded!;
        var me = tasks.Single(t => t.Id == task.Id);
        if (me.Status != ApprovalTaskStatus.Open) return ApprovalActionSupport.TaskNotOpen(inst, def, me, runs);
        if (ApprovalActionSupport.AlreadyApprovedInStage(tasks, me, user.UserId)) return ServiceResult.Conflict(ApprovalMessages.StageHandled);

        var activeUsers = (await permissions.ListUsersAsync(ct)).Where(u => u.IsActive).Select(u => u.UserId).ToHashSet(StringComparer.Ordinal);
        var allowSelf = await policies.AllowSelfApprovalAsync(inst.ModuleId, ct);
        if (ApprovalActionRules.TargetError(request.UserId, user.UserId, inst.InitiatorUserId, allowSelf, activeUsers,
                tasks.Where(t => t.StageRunId == me.StageRunId)) is { } bad)
            return ApprovalActionSupport.Bad("userId", bad);

        await handover.HandOverAsync(inst, me, request.UserId, ApprovalActions.Transfer, user.UserId, ApprovalActionRules.OnBehalfOf(me, user.UserId),
            ApproveTaskHandler.Clean(request.Comment), ct);
        await uow.CommitAsync(ct);
        await notifier.RetractPendingAsync(inst, ct);
        return ServiceResult.Success(new ApprovalActionResponse(ApprovalOutcomes.Transferred, inst.Id, inst.RowVersion));
    }
}

/// <summary>簽核管理員終止（設計 §7.8）：全部 open 任務與 active、queued 關卡實例關閉；記錄狀態不動；意見必填（U4）。</summary>
public class CancelApprovalHandler(
    ApprovalActionSupport support, ApprovalEngine engine, ApprovalNotifier notifier, ApprovalWriteContext context,
    ICurrentUser user, IBusinessTime time, IUnitOfWork uow) : IRequestHandler<CancelApprovalRequest, ServiceResult>
{
    public async Task<ServiceResult> Handle(CancelApprovalRequest request, CancellationToken ct)
    {
        if (await support.CommentErrorAsync(request.Comment, required: true, ct) is { } ce) return ApprovalActionSupport.Bad("comment", ce);
        var manager = await support.ManagerGateAsync(request.InstanceId, ct);
        var (loaded, failure) = await support.LoadAsync(request.InstanceId, request.RowVersion, ct, _ => manager ? null : ServiceResult.Forbidden());
        if (failure is not null) return failure;
        var (inst, _, def, runs, tasks) = loaded!;

        var now = time.Now;
        var currentRun = inst.CurrentStageRunId;
        var notify = tasks.Where(t => t.Status == ApprovalTaskStatus.Open).Select(t => t.AssigneeUserId).Append(inst.InitiatorUserId).ToList();
        ApprovalRunClosing.CloseOpen(tasks);
        if (ApprovalGraphMode.Applies(inst, def)) ApprovalRunClosing.CloseLive(runs, now);   // 連匯合等待中的列一起關；終止不讀圖（U11）
        else
            foreach (var run in runs.Where(r => r.Status is ApprovalStageStatus.Active or ApprovalStageStatus.Queued))
            {
                run.Status = ApprovalStageStatus.Closed;
                run.CompletedTime = now;
            }
        inst.Status = ApprovalInstanceStatus.Cancelled;
        inst.CompletedTime = now;
        inst.CurrentStageRunId = null;
        context.Touch(inst.RecordId);
        engine.Log(inst, ApprovalActions.Cancel, user.UserId, currentRun, comment: ApproveTaskHandler.Clean(request.Comment));
        await notifier.NotifyAsync(NotificationKinds.ApprovalCancelled, inst, notify, user.UserId, ct);
        await uow.CommitAsync(ct);
        await notifier.RetractPendingAsync(inst, ct);
        return ServiceResult.Success(new ApprovalActionResponse(ApprovalOutcomes.Cancelled, inst.Id, inst.RowVersion));
    }
}

/// <summary>
/// 簽核管理員改派（設計 §7.8）：把某個 open 任務換成另一位使用者，離職或不在的人的待簽靠它搬走。對象規則同轉交，
/// 管理員不是任務的負責人，所以沒有「不能交給自己」這條（可以改派給自己，除非他是發起人或這關已有票）。
/// 原負責人收到通知（使用者裁決 2026-11-14）：他已失去讀取權，所以只帶單號與對象姓名、不帶連結。
/// </summary>
public class ReassignTaskHandler(
    IApprovalInstanceRepository repo, ApprovalActionSupport support, ApprovalHandover handover, ApprovalPolicies policies, ApprovalNotifier notifier,
    IPermissionRepository permissions, ICurrentUser user, IUnitOfWork uow) : IRequestHandler<ReassignTaskRequest, ServiceResult>
{
    public async Task<ServiceResult> Handle(ReassignTaskRequest request, CancellationToken ct)
    {
        var task = await repo.GetTaskAsync(request.TaskId, ct);
        if (task is null) return ServiceResult.NotFound(ApprovalMessages.TaskNotFound);
        if (await support.CommentErrorAsync(request.Comment, required: false, ct) is { } ce) return ApprovalActionSupport.Bad("comment", ce);
        var manager = await support.ManagerGateAsync(task.InstanceId, ct);
        var (loaded, failure) = await support.LoadAsync(task.InstanceId, request.RowVersion, ct, _ => manager ? null : ServiceResult.Forbidden(), task, ClaimScope.Task);
        if (failure is not null) return failure;
        var (inst, _, def, runs, tasks) = loaded!;   // 保留 runs 給晚到訊息用（審查 plan-rev2 S2）
        var me = tasks.Single(t => t.Id == task.Id);
        if (me.Status != ApprovalTaskStatus.Open) return ApprovalActionSupport.TaskNotOpen(inst, def, me, runs);

        var users = await permissions.ListUsersAsync(ct);
        var activeUsers = users.Where(u => u.IsActive).Select(u => u.UserId).ToHashSet(StringComparer.Ordinal);
        var allowSelf = await policies.AllowSelfApprovalAsync(inst.ModuleId, ct);
        if (ApprovalActionRules.TargetError(request.UserId, null, inst.InitiatorUserId, allowSelf, activeUsers,
                tasks.Where(t => t.StageRunId == me.StageRunId)) is { } bad)
            return ApprovalActionSupport.Bad("userId", bad);

        var previous = me.AssigneeUserId;
        await handover.HandOverAsync(inst, me, request.UserId, ApprovalActions.Reassign, user.UserId, null,
            ApproveTaskHandler.Clean(request.Comment), ct);
        var targetName = users.FirstOrDefault(u => u.UserId == request.UserId)?.DisplayName ?? request.UserId;
        await notifier.NotifyAsync(NotificationKinds.ApprovalReassignedAway, inst, [previous], user.UserId, ct,
            title: $"{inst.TitleSnapshot} → {targetName}", withLink: false);
        await uow.CommitAsync(ct);
        await notifier.RetractPendingAsync(inst, ct);
        return ServiceResult.Success(new ApprovalActionResponse(ApprovalOutcomes.Reassigned, inst.Id, inst.RowVersion));
    }
}

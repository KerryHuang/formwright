using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Common.Time;
using DynamicModules.Application.Dynamic.RecordService.Data;
using DynamicModules.Application.Dynamic.References;
using DynamicModules.Application.Dynamic.Rollups;
using DynamicModules.Application.Dynamic.WorkflowService;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.FieldTypes;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Domain.Modules;
using DynamicModules.Domain.Rules;
using MediatR;

namespace DynamicModules.Application.Dynamic.RecordService.Commands.UpdateRecord;

public class UpdateRecordHandler(
    IModuleRepository modules, IRecordRepository records, FieldTypeRegistry registry,
    ICurrentUser user, IBusinessTime time, IDynamicAccessGuard guard, ReferenceValidator refs, ReferenceFill fill, ReferenceResolver resolver,
    DetailWriter details, DetailReader detailReader, RollupRecalc rollups, RecordHistoryWriter history, WorkflowEnforcer workflow,
    Dynamic.LedgerService.LedgerGate ledgerGate, Dynamic.EventService.EventFactLock factLock, Dynamic.ApprovalService.ApprovalGate approvalGate,
    RequestLocale locale, Dynamic.ApprovalService.ApprovalLockService approvalLock, Common.Localization.IMessageCatalog messages,
    LinePickStep linePick, AmendService.AmendRequestContext amendContext, AmendService.AmendmentHistoryScope amendmentHistory,
    IRecordAmendmentRepository amendments, DefaultChainFill chainFill, FromUserFill fromUser, LookupFill lookupFill, LookupCandidates lookupCandidates, ScaleFromResolver scales, ScaleFromCheck scaleCheck, PerUnitPrice perUnit,
    LookupHints hints, PeriodLockService.PeriodLockGuard periodLock, WorkCalendarService.FormulaEnvSource envs, IUnitOfWork uow,
    StateEditGate stateEdit)
    : IRequestHandler<UpdateRecordRequest, ServiceResult>
{
    public async Task<ServiceResult> Handle(UpdateRecordRequest request, CancellationToken ct)
    {
        // 看不到這筆（也沒有修改權限）就和不存在相同（#15）；看得到之後才回 Closed 的 409、缺權限的 403
        if (await RecordReadGate.ForActionAsync(request.Id, PermissionAction.Edit, records, modules, guard, ct) is not { } gate)
            return RecordReadGate.NotFound();
        var (record, module, access) = gate;
        if (await ModuleGate.RejectUnwritableAsync(module, guard, ct) is { } blocked) return blocked;
        if (access.Permissions is not { } perms) return access.Denied!;
        if (!await records.InScopeAsync(perms, record, ct)) return RecordReadGate.NotFound();
        // 狀態的可修改群組（gr1 設計 §4.4、§6）：和修改權同屬「誰能改」，排在所有 409／400 類的鎖之前；以請求前的狀態判斷
        if (await stateEdit.RejectUpdateAsync(module, record, RecordValueProcessor.Parse(record.ValuesJson), request.Values,
                request.Details?.Values.Any(rows => rows.Count > 0) == true, perms, ct) is { } stateLocked) return stateLocked;
        if (await ledgerGate.RejectWriteAsync(module, ct) is { } ledgerLocked) return ledgerLocked;
        if (await approvalGate.RejectAsync(module, record, RecordValueProcessor.Parse(record.ValuesJson), request.Values, false, ct,
                request.Details?.Values.Any(rows => rows.Count > 0) == true) is { } approvalBlocked) return approvalBlocked;
        // 依保存值比較差異的鎖只看使用者能看能寫的輸入（fl1 審查 P1-01）
        var permitted = RecordValueProcessor.PermittedInput(module, request.Values, perms, request.SystemKeys);
        // 期間鎖定第一道（s3b 設計 §4.5）：所屬期間已鎖定的記錄（明細看表頭）不能改；改依據欄位回 400、其餘 409
        var touchesDetails = request.Details?.Values.Any(rows => rows.Count > 0) == true;
        if (await periodLock.RejectLockedAsync(module, RecordValueProcessor.Parse(record.ValuesJson), permitted, ct, touchesDetails) is { } periodLocked)
            return periodLocked;
        amendContext.Reason = request.AmendReason;
        var saved = RecordValueProcessor.Parse(record.ValuesJson);
        // 進入變更狀態的請求只能改狀態（s2f 設計 §4.2 第 4 條），排在事實鎖之前：有事實的單改了內容也回這句，不回事實鎖的 409
        if (EntersAmendingWithEdits(module, saved, request)) return AmendService.AmendMessages.EditWithTransition();
        // 變更狀態中事實鎖不擋（s2f 設計 §4.3）：以請求開始前的狀態判定
        var amending = AmendService.AmendGate.IsAmending(module.Workflow, saved);
        var frozen = !amending && await factLock.IsFrozenAsync(record.Id, ct);
        // 已記帳：表頭只改狀態（含隨狀態變更才必填的欄位，例如取消原因）與入帳後仍可補的註記欄位（fl1）；明細只放行既有列的履約欄位人工輸入（s2e §4.13）
        IReadOnlySet<string>? withStatus = null;
        var annotations = Dynamic.EventService.EventFactLock.AnnotationKeysOf(module);
        var wfLocked = module.Workflow is { } lockWf && lockWf.IsLocked(saved);
        var required = frozen || wfLocked
            ? Dynamic.EventService.EventFactLock.RequiredByStatusChange(module, saved, request.Values, registry, await modules.ListUserIdsAsync(ct), time.Today)
            : new HashSet<string>();
        if (frozen)
        {
            if (await factLock.RejectEditAsync(module, record.Id, permitted.Keys, request.Details, ct, required) is { } factLocked) return factLocked;
            withStatus = new HashSet<string>([.. required, .. annotations]);
        }
        // 這次請求實際改到的表頭鍵（使用者能寫、與保存值不同；計算與系統欄位不算）：B' 的整筆判斷與「純補註記」都看它（fl1 審查 N1、N3）
        var changed = ActuallyChanged(module, permitted, saved);
        // 取消類狀態優先（fl1 D-05 B'）：不論有沒有事件事實，處於取消類狀態的單據改註記欄位回 400，不靜默忽略（審查 N1）
        if (module.Workflow is { } cancelWf && cancelWf.IsCancelled(saved) && changed.Any(annotations.Contains))
            return ServiceResult.Invalid(RecordValueProcessor.RecordErrorKey, MessageRef.Of(MessageText.BookedAnnotationStateLocked));
        // 唯讀但不是取消類的狀態（沒有事實鎖時；有事實鎖時 RejectEditAsync 已整筆判過）：註記與其他欄位混改整筆 409，不部分成功（審查 N1）。
        // 只改其他欄位照舊由 Process 忽略（既有行為）
        if (!frozen && wfLocked && changed.Any(annotations.Contains)
            && changed.Any(k => k != module.Workflow!.StatusFieldKey && !required.Contains(k) && !annotations.Contains(k)))
            return ServiceResult.Conflict(MessageRef.Of(MessageText.ReadOnlyStateMixedEdit));
        // 鎖住的單（已記帳、唯讀狀態、所屬期間已鎖定）這次只補註記：公式、彙總、帶值一律保留保存值，不順帶重算已固定的資料（審查 N3）
        var annotationOnly = !touchesDetails && changed.Count > 0 && changed.All(annotations.Contains)
            && (frozen || wfLocked || await periodLock.IsLockedAsync(module, saved, ct));
        if (record.RowVersion != request.RowVersion) return ServiceResult.Stale();

        var userIds = await modules.ListUserIdsAsync(ct);
        var previous = RecordValueProcessor.Parse(record.ValuesJson);
        // 變更中存檔的歷程列（含明細）記下未結束的變更紀錄（s2f 設計 §4.6）
        using var inAmendment = amending && await amendments.GetOpenAsync(record.Id, ct) is { } open ? amendmentHistory.Enter(open.Id) : null;
        // 決策 4 第 2 步：表頭被全單唯讀鎖住時整個請求擋下，只改明細也一樣
        if (RuleEngine.Evaluate(module, previous, previous, registry, userIds, time.Today).ReadOnlyAll)
            return ServiceResult.Invalid(RecordValueProcessor.RecordErrorKey, MessageRef.Of(MessageText.RecordReadOnly));

        // 狀態機的唯讀狀態：除了狀態欄位，明細也不能動（表頭欄位由 Process 忽略）
        if (module.Workflow is { } wf && wf.IsLocked(previous) && request.Details?.Values.Any(rows => rows.Count > 0) == true)
            return ServiceResult.Invalid(RecordValueProcessor.RecordErrorKey, MessageRef.Of(MessageText.WorkflowLockedDetails));

        // 可手選明細追溯的推得、鎖與凍結（s2e §4.3）排在參照驗證與帶值之前：推得的參照以系統身分驗證，推得的品項仍觸發它自己的帶值
        var input = new Dictionary<string, JsonElement?>(request.Values);
        var picked = await linePick.ApplyAsync(module, record.Id, input, previous, request.SystemKeys, mirror: false,
            RecordValueProcessor.WritablePredicate(module, previous, perms, registry, userIds, time.Today), ct, canSee: perms.CanSee);
        if (picked.Result is { } pickFailed) return pickFailed;
        var validRefKeys = await refs.ValidKeysAsync(module, input, previous, ct, picked.DerivedReferenceIds);
        RecordValueProcessor.RejectFrozenInput(module, request.Values, previous, userIds, registry, perms, validRefKeys, request.SystemKeys, locale.SystemDefault);
        var dropped = RecordValueProcessor.DropUnwritable(module, input, perms,
            RecordValueProcessor.WritablePredicate(module, previous, perms, registry, userIds, time.Today),
            new HashSet<string>([.. request.SystemKeys ?? new HashSet<string>(), .. picked.SystemKeys]));
        validRefKeys = RecordValueProcessor.Without(validRefKeys, dropped);
        var systemKeys = new HashSet<string>(await fill.ApplyAsync(module, input, previous, validRefKeys,
            RecordValueProcessor.WritablePredicate(module, previous, perms, registry, userIds, time.Today), ct));
        var refFilled = systemKeys.ToHashSet();
        var chainDefaults = new Dictionary<string, JsonElement?>();
        systemKeys.UnionWith(await chainFill.ApplyAsync(module, input, previous, validRefKeys, null, new HashSet<long>(),
            RecordValueProcessor.WritablePredicate(module, previous, perms, registry, userIds, time.Today), ct, chainDefaults));
        systemKeys.UnionWith(picked.SystemKeys);
        if (request.SystemKeys is not null) systemKeys.UnionWith(request.SystemKeys);
        // 查表帶值不寫 fromUser 欄位；fromUser 在它之後讀這次實際會保存的依據值，follow 欄位手改回 400（HRM 設計 §7.2、§7.4，審查 r2 P2）
        var noLookup = new HashSet<string>([.. request.SystemKeys ?? new HashSet<string>(), .. picked.SystemKeys, .. FromUserFields.TargetKeys(module)]);
        var writable = RecordValueProcessor.WritablePredicate(module, previous, perms, registry, userIds, time.Today);
        var beforeLookup = FromUserFields.FeedsLookup(module) ? new Dictionary<string, JsonElement?>(input) : null;
        var looked = await lookupFill.ApplyAsync(module, input, previous, null, record.Id, noLookup, writable, ct);
        var fromUserResult = await fromUser.ApplyAsync(module, input, previous, validRefKeys, perms.Frozen, ct);
        if (fromUserResult.Errors.Count > 0) return ServiceResult.Invalid(fromUserResult.Errors);
        validRefKeys = fromUserResult.ValidRefKeys;
        systemKeys.UnionWith(fromUserResult.SystemKeys);
        if (beforeLookup is not null && fromUserResult.SystemKeys.Count > 0)
        {
            // 第一次查表的結果連同系統帶值標記一起丟掉，只留補跑實際寫入的（HRM 設計 §7.4 第 17 條，複審 r5 必修 1）
            FromUserFields.ResetForRefill(input, beforeLookup, fromUserResult.SystemKeys);
            looked = await lookupFill.ApplyAsync(module, input, previous, null, record.Id, noLookup, writable, ct);
        }
        systemKeys.UnionWith(looked);
        systemKeys.UnionWith(await perUnit.ApplyAsync(module, input, previous, null, record.Id, refFilled, chainDefaults,
            RecordValueProcessor.WritablePredicate(module, previous, perms, registry, userIds, time.Today), ct,
            new HashSet<string>([.. request.SystemKeys ?? new HashSet<string>(), .. picked.SystemKeys])));
        WorkflowEnforcer.SeedMissingState(module, previous, input, systemKeys);
        // 簽核鎖定中的記錄（寫入前與寫入後都在鎖定狀態）：鎖定的計算欄位保留舊值（設計 §9.3，第一道）
        var (keepComputed, keepDetailRows) = await KeptComputedAsync(module, previous, input, ct);
        var merged = new Dictionary<string, JsonElement?>(previous);
        foreach (var (key, value) in input) merged[key] = value;
        var scaleOverrides = await scales.FormulaOverridesAsync(module, merged, null, ct);
        var formulaEnv = await envs.ForAsync(module, ct);
        var plan = await details.PrepareAsync(module, record, PermissionAction.Edit, request.Details, perms, ct,
            () => Task.FromResult<IReadOnlyDictionary<string, JsonElement?>>(RecordValueProcessor.Process(
                module, input, previous, userIds, registry, perms, new RuleContext(time.Today, locale.Current, messages, locale.SystemDefault, formulaEnv), validRefKeys, systemKeys: systemKeys,
                frozen: frozen, keepComputed: keepComputed, frozenWritable: withStatus, scaleOverrides: scaleOverrides).values), keepDetailRows);
        if (plan.Failure is { } failure) return failure;
        var (values, errors) = RecordValueProcessor.Process(
            module, input, previous, userIds, registry, perms, new RuleContext(time.Today, locale.Current, messages, locale.SystemDefault, formulaEnv), validRefKeys, plan.RollupValues, systemKeys: systemKeys, frozen: frozen, keepComputed: keepComputed, frozenWritable: withStatus, scaleOverrides: scaleOverrides,
            requiredMissing: request.RequiredMissing, requiredAnyway: picked.SkippedKeys);
        if (annotationOnly) values = KeepAllButAnnotations(previous, values, annotations);
        LinePickStep.CheckDerivedUnchanged(module, previous, values, request.SystemKeys, mirror: false,
            e => e.Resolve(messages, locale.Current), errors);
        await refs.AddParentErrorsAsync(module, values, previous, perms, null, errors, ct);
        await lookupCandidates.AddErrorsAsync(module, values, previous, null, record.Id, plan.Sets, null, errors, ct);
        await scaleCheck.AddErrorsAsync(module, values, previous, null, null, errors, ct);
        await scaleCheck.AddParentNarrowedErrorsAsync(module, values, previous,
            [.. plan.Sets.Select(s => (s.Child, (IReadOnlyList<IReadOnlyDictionary<string, JsonElement?>>)s.FinalRows()))], errors, ct);
        await linePick.AddHeaderMatchErrorsAsync(module, values, previous, plan.Sets, e => e.Resolve(messages, locale.Current), errors, ct);
        foreach (var (key, messages) in plan.Errors) errors[key] = messages;
        // 自動轉移的手動執行一律 409（s2e §4.9），不論其他欄位有沒有錯
        var flow = await workflow.CheckAsync(module, record.Id, previous, values, ct);
        if (flow.Conflict is { } autoManual) return autoManual;
        if (errors.Count == 0)
            foreach (var (key, messages) in flow.Errors) errors[key] = messages;
        if (errors.Count > 0) return ServiceResult.Invalid(errors);
        // 狀態的可修改群組第二道（gr1 P1-02）：實際要存的狀態沒變，「這次狀態變更才必填」的豁免就不成立
        if (await stateEdit.RejectUnchangedStatusAsync(module, record, previous, request.Values, values, perms, ct) is { } statusUnchanged)
            return statusUnchanged;
        // 期間鎖定第一道：把日期改進鎖定期間（400，鍵為依據欄位）
        if (await periodLock.RejectDateChangeAsync(module, values, previous, ct) is { } dateLocked) return dateLocked;

        FieldLocks.Restore(module, perms.Frozen, previous, values);   // 生命週期鎖第二道：凍結欄位落地時蓋回舊值
        if (module.Kind != ModuleKind.Extension) record.Title = RecordValueProcessor.TitleOf(module, values, locale.SystemDefault);
        record.ValuesJson = RecordValueProcessor.Serialize(values);
        history.Updated(record, module, previous, values);
        record.RowVersion = Guid.NewGuid().ToString();
        record.StampModified(user.UserId, time.Now);
        await records.ReplaceIndexAsync(record, RecordIndexer.Build(module, values, registry), ct);
        await details.ApplyAsync(plan, record, ct);
        await rollups.AfterHeaderSaveAsync(module, record, previous, values, plan, ct);
        // 寫入範圍檢查（HRM 設計 §8.3）：落盤後用同一個範圍述詞查改完的這筆，不在範圍內整筆回滾
        if (WriteScopeCheck.Applies(module, perms))
        {
            await uow.CommitAsync(ct);
            if (await WriteScopeCheck.RejectAsync(records, module, perms, record, ct) is { } outOfScope) return outOfScope;
        }
        var shown = await resolver.ResolveAsync(module, perms, [record], ct);
        return ServiceResult.Success(record.ToResponse(module.Key, perms, module, shown.GetValueOrDefault(record.Id))
            with
            {
                Details = await detailReader.ReadAsync(module, record, PermissionAction.Edit, ct), Hints = await hints.ForAsync(module, values, perms, ct),
                StateEditLocked = await stateEdit.LockedAsync(module, record, ct) ? true : null,
                AnnotationsClosed = RecordValueProcessor.AnnotationsClosed(module, record) ? true : null
            });
    }

    /// <summary>
    /// 請求實際改到的表頭鍵：本模組啟用中、不是計算或系統欄位（公式、彙總、自動編號、附件、履約），且與保存值不同（同事實鎖的比較：數字比數值、空與沒有相同）。
    /// <paramref name="permitted"/> 已濾掉使用者不能寫的欄位（P1-01）。
    /// </summary>
    private static List<string> ActuallyChanged(Module module, IReadOnlyDictionary<string, JsonElement?> permitted, IReadOnlyDictionary<string, JsonElement?> saved)
    {
        var fields = module.Blocks.SelectMany(b => b.Fields).Where(f => f.Status == FieldStatus.Active
                && f.Type is not (FieldType.Formula or FieldType.Rollup or FieldType.AutoNumber or FieldType.Attachment) && f.Config.TraceTotal is null)
            .Select(f => f.Key).ToHashSet();
        return permitted.Where(kv => fields.Contains(kv.Key) && !Dynamic.EventService.EventFactLock.Same(kv.Value, saved.GetValueOrDefault(kv.Key)))
            .Select(kv => kv.Key).ToList();
    }

    /// <summary>只補註記時要存的值：保存值，只換上註記欄位這次算出的值（其餘欄位含公式、彙總不重算）。</summary>
    private static Dictionary<string, JsonElement?> KeepAllButAnnotations(
        IReadOnlyDictionary<string, JsonElement?> previous, IReadOnlyDictionary<string, JsonElement?> values, IReadOnlySet<string> annotations)
    {
        var kept = new Dictionary<string, JsonElement?>(previous);
        foreach (var key in annotations)
            if (values.TryGetValue(key, out var v)) kept[key] = v;
        return kept;
    }

    /// <summary>目標狀態是另一個變更狀態，且請求同時改了狀態以外的表頭值（與保存值不同）或送了明細列。</summary>
    private static bool EntersAmendingWithEdits(Module module, IReadOnlyDictionary<string, JsonElement?> saved, UpdateRecordRequest request)
    {
        if (module.Workflow is not { } wf || !request.Values.ContainsKey(wf.StatusFieldKey)) return false;
        var to = wf.StateOf(request.Values);
        if (to is null || to == wf.StateOf(saved) || !wf.IsAmendingState(to)) return false;
        if (request.Details?.Values.Any(rows => rows.Count > 0) == true) return true;
        // 提早回錯（在事實鎖之前，訊息才精準）；整個請求的權威檢查在 AmendmentRecorder.OpenAsync，同一個判斷 AmendGate.HeaderEdited
        var after = new Dictionary<string, JsonElement?>(saved);
        foreach (var (k, v) in request.Values) after[k] = v;
        return AmendService.AmendGate.HeaderEdited(module, saved, after);
    }

    /// <summary>寫入前與寫入後都在簽核鎖定狀態時，回傳鎖定欄位中的公式與彙總；解鎖的那次寫入不保留，照目前公式重算。</summary>
    private async Task<(IReadOnlySet<long>? Keep, bool DetailRows)> KeptComputedAsync(
        Module module, IReadOnlyDictionary<string, JsonElement?> previous, IReadOnlyDictionary<string, JsonElement?> input, CancellationToken ct)
    {
        if (module.Workflow is not { } wf) return (null, false);
        var locked = await approvalLock.ForModuleAsync(module, null, ct);
        var after = input.ContainsKey(wf.StatusFieldKey) ? wf.StateOf(input) : wf.StateOf(previous);
        if (!locked.IsLockedState(wf.StateOf(previous)) || !locked.IsLockedState(after)) return (null, false);
        var keep = module.Blocks.SelectMany(b => b.Fields)
            .Where(f => f.Type is FieldType.Formula or FieldType.Rollup && locked.FieldIds.Contains(f.Id)).Select(f => f.Id).ToHashSet();
        return (keep.Count == 0 ? null : keep, locked.DetailRowsLocked);
    }
}

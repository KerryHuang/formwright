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
    IRecordAmendmentRepository amendments, DefaultChainFill chainFill, FromUserFill fromUser, LookupFill lookupFill, LookupCandidateCheck lookupCandidates, ScaleFromResolver scales, AmountScaleResponses amountScales, ScaleFromCheck scaleCheck, ErrorAudience audience, PerUnitPrice perUnit,
    LookupHints hints, PeriodLockService.PeriodLockGuard periodLock, WorkCalendarService.FormulaEnvSource envs, IUnitOfWork uow,
    StateEditGate stateEdit, ISystemIdentity system, RecordEditAccess editAccess, Common.Behaviors.WriteResponseRefresh refreshResponse,
    PlanService.PlanRunGuard planRuns, PlanService.PlanOutputText planOutputs, Common.Visibility.IRecordGate gate)
    : IRequestHandler<UpdateRecordRequest, ServiceResult>
{
    public async Task<ServiceResult> Handle(UpdateRecordRequest request, CancellationToken ct)
    {
        // 看不到這筆（也沒有修改權限）就和不存在相同（#15）；看得到之後才回 Closed 的 409、缺權限的 403
        if (await RecordReadGate.ForActionAsync(request.Id, PermissionAction.Edit, records, modules, guard, ct) is not { } opened)
            return RecordReadGate.NotFound();
        var (record, module, access) = opened;
        if (await ModuleGate.RejectUnwritableAsync(module, guard, ct) is { } blocked) return blocked;
        if (access.Permissions is not { } perms) return access.Denied!;
        if (!await records.InScopeAsync(perms, record, ct)) return RecordReadGate.NotFound();
        // 狀態的可修改群組（gr1 設計 §4.4、§6）：和修改權同屬「誰能改」，排在所有 409／400 類的鎖之前；以請求前的狀態判斷
        if (await stateEdit.RejectUpdateAsync(module, record, RecordValueProcessor.Parse(record.ValuesJson), request.Values,
                request.Details?.Values.Any(rows => rows.Count > 0) == true, perms, ct) is { } stateLocked) return stateLocked;
        if (await ledgerGate.RejectWriteAsync(module, ct) is { } ledgerLocked) return ledgerLocked;
        var saved = RecordValueProcessor.Parse(record.ValuesJson);
        if (await planRuns.RejectUpdateAsync(module, saved, request.Values, request.Details, perms, ct) is { } planLocked) return planLocked;
        // 狀態欄位對使用者實際不可寫（欄位設定、規則唯讀、生命週期鎖；系統填入的另計）時，請求帶的狀態之後一定被丟掉，不算這次的變更（第四次複審 M2）：
        // 期間鎖定的註記豁免、純補註記、混改判斷、隨狀態必填都只看實際會生效的輸入
        var statusWritable = await StatusWritableAsync(module, saved, perms, request.SystemKeys, ct);
        // 狀態欄位看不到的人：簽核入口與「進入變更狀態只能改狀態」只看丟掉狀態後的輸入，送不同的候選狀態回應要一樣，不能反推目前狀態（#550）；
        // 看得到但不可寫的人照舊被需簽核轉移擋下（400，整筆不存，簽核設計 §5.3）
        var effective = !statusWritable && module.Workflow is { } inputWf && request.Values.ContainsKey(inputWf.StatusFieldKey)
                && !await stateEdit.StatusVisibleAsync(module, record, ct)
            ? request.Values.Where(kv => kv.Key != inputWf.StatusFieldKey).ToDictionary(kv => kv.Key, kv => kv.Value)
            : request.Values;
        // 簽核中「請先撤回／不可修改」與下面「進入變更狀態只能改狀態」的分辨，只看欄位權限可寫的欄位：欄位權限看不到或唯讀的輸入之後一定被丟掉，
        // 留著比較會讓回應隨隱藏值不同而能反推它（#555）。狀態鍵照上面 effective 的判斷保留（看得到但不可寫照舊被需簽核轉移擋下）
        var writableKeys = RecordValueProcessor.PermittedInput(module, effective, perms, request.SystemKeys).Keys.ToHashSet();
        effective = effective.Where(kv => writableKeys.Contains(kv.Key) || kv.Key == module.Workflow?.StatusFieldKey)
            .ToDictionary(kv => kv.Key, kv => kv.Value);
        if (await approvalGate.RejectAsync(module, record, saved, effective, false, ct,
                request.Details?.Values.Any(rows => rows.Count > 0) == true) is { } approvalBlocked) return approvalBlocked;
        // 依保存值比較差異的鎖只看使用者能看能寫的輸入（fl1 審查 P1-01）
        var permitted = RecordValueProcessor.PermittedInput(module, request.Values, perms, request.SystemKeys);
        if (!statusWritable && module.Workflow is { } droppedWf && permitted.ContainsKey(droppedWf.StatusFieldKey))
            permitted = permitted.Where(kv => kv.Key != droppedWf.StatusFieldKey).ToDictionary(kv => kv.Key, kv => kv.Value);
        // 期間鎖定第一道（s3b 設計 §4.5）：所屬期間已鎖定的記錄（明細看表頭）不能改；改依據欄位回 400、其餘 409
        var touchesDetails = request.Details?.Values.Any(rows => rows.Count > 0) == true;
        if (await periodLock.RejectLockedAsync(module, record.Id, RecordValueProcessor.Parse(record.ValuesJson), permitted, ct, touchesDetails) is { } periodLocked)
            return periodLocked;
        amendContext.Reason = request.AmendReason;
        // 進入變更狀態的請求只能改狀態（s2f 設計 §4.2 第 4 條），排在事實鎖之前：有事實的單改了內容也回這句，不回事實鎖的 409
        if (EntersAmendingWithEdits(module, saved, effective, request.Details)) return AmendService.AmendMessages.EditWithTransition();
        // 變更狀態中事實鎖不擋（s2f 設計 §4.3）：以請求開始前的狀態判定
        var amending = AmendService.AmendGate.IsAmending(module.Workflow, saved);
        var frozen = !amending && await factLock.IsFrozenAsync(record.Id, ct);
        // 已記帳：表頭只改狀態（含隨狀態變更才必填的欄位，例如取消原因）與入帳後仍可補的註記欄位（fl1）；明細只放行既有列的履約欄位人工輸入（s2e §4.13）
        IReadOnlySet<string>? withStatus = null;
        var annotations = Dynamic.EventService.EventFactLock.AnnotationKeysOf(module);
        var wfLocked = module.Workflow is { } lockWf && lockWf.IsLocked(saved);
        // 隨狀態必填（required）只在狀態欄位實際可寫、而且是合法轉移時成立（fl1 第三次複審 R3）；豁免（along）只給其中使用者自己寫得進去的欄位（第四次複審 M1）。
        // 混改判斷、丟棄不可寫輸入、Process 共用 along；required 另在最後檢查有沒有值
        var (required, along) = frozen || wfLocked
            ? await AlongStatusAsync(module, saved, permitted, perms, request.SystemKeys, statusWritable, ct)
            : (new HashSet<string>(), new HashSet<string>());
        if (frozen)
        {
            if (await factLock.RejectEditAsync(module, record.Id, permitted.Keys, request.Details, ct, along) is { } factLocked) return factLocked;
            withStatus = new HashSet<string>([.. along, .. annotations]);
        }
        // 這次請求實際改到的表頭鍵（使用者能寫、與保存值不同；計算與系統欄位不算）：B' 的整筆判斷與「純補註記」都看它（fl1 審查 N1、N3），
        // 與期間鎖定入口的註記豁免同一套差異判斷（R4）
        var changed = Dynamic.EventService.EventFactLock.ChangedKeys(module, permitted, saved);
        // 取消類狀態優先（fl1 D-05 B'）：不論有沒有事件事實，處於取消類狀態的單據改註記欄位回 400，不靜默忽略（審查 N1）；
        // 狀態看不到的人收到不帶原因的通用訊息（第四次複審 M3，使用者裁決 2026-12-23）
        if (module.Workflow is { } cancelWf && cancelWf.IsCancelled(saved) && changed.Any(annotations.Contains))
            return ServiceResult.Invalid(RecordValueProcessor.RecordErrorKey, MessageRef.Of(
                await stateEdit.StatusVisibleAsync(module, record, ct) ? MessageText.BookedAnnotationStateLocked : MessageText.RecordReadOnly));
        // 唯讀但不是取消類的狀態（沒有事實鎖時；有事實鎖時 RejectEditAsync 已整筆判過）：註記與其他欄位混改整筆 409，不部分成功（審查 N1）。
        // 只改其他欄位照舊由 Process 忽略（既有行為）
        if (!frozen && wfLocked && changed.Any(annotations.Contains)
            && changed.Any(k => k != module.Workflow!.StatusFieldKey && !along.Contains(k) && !annotations.Contains(k)))
            return await MixedEditAsync(module, record, ct);
        // 鎖住的單（已記帳、唯讀狀態、所屬期間已鎖定）這次只補註記：公式、彙總、帶值一律保留保存值，不順帶重算已固定的資料（審查 N3）；
        // 從表頭求值、明細準備起就用保存快照，明細不會因表頭重算而被改寫（R2）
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

        // 狀態機的唯讀狀態：除了狀態欄位，明細也不能動（表頭欄位由 Process 忽略）；狀態看不到的人收到不帶原因的通用訊息（#546）
        if (module.Workflow is { } wf && wf.IsLocked(previous) && request.Details?.Values.Any(rows => rows.Count > 0) == true)
            return ServiceResult.Invalid(RecordValueProcessor.RecordErrorKey, MessageRef.Of(
                await stateEdit.StatusVisibleAsync(module, record, ct) ? MessageText.WorkflowLockedDetails : MessageText.RecordReadOnly));

        // 錯誤能帶哪些欄位，看收到它的人：簽核人送值看他看得到的，其他系統身分的寫入看原操作者
        var shownTo = request.ByOperator is { } sender
            ? ErrorReader.Fixed(perms with { HiddenFieldIds = perms.HiddenFieldIds.Union(sender.HiddenFieldIds).ToHashSet() }) : audience.Of(module, record, perms);
        var filled = await FillInputAsync(request, module, record, previous, perms, userIds, along, shownTo, ct);
        if (filled.Failure is { } fillFailed) return fillFailed;
        var (input, validRefKeys, systemKeys, picked) = (filled.Input, filled.ValidRefKeys, filled.SystemKeys, filled.Picked);
        WorkflowEnforcer.SeedMissingState(module, previous, input, systemKeys);
        // 簽核鎖定中的記錄（寫入前與寫入後都在鎖定狀態）：鎖定的計算欄位保留舊值（設計 §9.3，第一道）
        var (keepComputed, keepDetailRows) = await KeptComputedAsync(module, previous, input, ct);
        var merged = new Dictionary<string, JsonElement?>(previous);
        foreach (var (key, value) in input) merged[key] = value;
        var scaleOverrides = await scales.FormulaOverridesAsync(module, merged, null, ct);
        var formulaEnv = await envs.ForAsync(module, ct);
        // 純補註記：表頭照已記帳的方式求值（不重算公式、不套彙總，只有註記欄位可寫），明細拿到的表頭是保存快照（R2）
        var headerFrozen = frozen || annotationOnly;
        var headerWritable = annotationOnly ? annotations : withStatus;
        var plan = await details.PrepareAsync(module, record, PermissionAction.Edit, request.Details, perms, ct,
            () => Task.FromResult<IReadOnlyDictionary<string, JsonElement?>>(annotationOnly ? previous : RecordValueProcessor.Process(
                module, input, previous, userIds, registry, perms, new RuleContext(time.Today, locale.Current, messages, locale.SystemDefault, formulaEnv), validRefKeys, systemKeys: systemKeys,
                frozen: frozen, keepComputed: keepComputed, frozenWritable: withStatus, scaleOverrides: scaleOverrides, alongStatus: along).values), keepDetailRows, reader: shownTo);
        if (plan.Failure is { } failure) return failure;
        var (values, errors) = RecordValueProcessor.Process(
            module, input, previous, userIds, registry, perms, new RuleContext(time.Today, locale.Current, messages, locale.SystemDefault, formulaEnv), validRefKeys,
            annotationOnly ? null : plan.RollupValues, systemKeys: systemKeys, frozen: headerFrozen, keepComputed: keepComputed, frozenWritable: headerWritable, scaleOverrides: scaleOverrides,
            requiredMissing: request.RequiredMissing, requiredAnyway: picked.SkippedKeys, alongStatus: along);
        if (annotationOnly)
        {
            // 寫入前再確認：純補註記不得產生任何明細變更（R2）
            if (plan.Sets.Any(s => s.Changes.Count > 0)) return await MixedEditAsync(module, record, ct);
            values = KeepAllButAnnotations(previous, values, annotations);
        }
        await LinePickStep.CheckDerivedUnchangedAsync(module, previous, values, request.SystemKeys, mirror: false, shownTo,
            e => e.Resolve(messages, locale.Current), errors, ct);
        await refs.AddParentErrorsAsync(module, values, previous, shownTo, null, errors, ct);
        await lookupCandidates.AddErrorsAsync(module, values, previous, shownTo, null, record.Id, plan.Sets, null, errors, ct);
        // 位數錯誤帶不帶來源名稱，看送值的人讀不讀得到來源
        using (request.ByOperator is null ? null : system.Suspend())
            await scaleCheck.AddErrorsAsync(module, values, previous, shownTo, null, null, errors, ct);
        await scaleCheck.AddParentNarrowedErrorsAsync(module, values, previous, shownTo,
            [.. plan.Sets.Select(s => (s.Child, s.Reader, (IReadOnlyList<IReadOnlyDictionary<string, JsonElement?>>)s.FinalRows()))], errors, ct);
        await linePick.AddHeaderMatchErrorsAsync(module, values, previous, plan.Sets, shownTo, e => e.Resolve(messages, locale.Current), errors, ct);
        foreach (var (key, messages) in plan.Errors) errors[key] = messages;
        // 合法轉移真的成立時，隨狀態必填的欄位在最後要存的值上要有值（第四次複審 M1）：使用者寫不進去的（不在 along）Process 不查必填，這裡補查；
        // 看不到的欄位不給鍵也不給名稱，掛在整筆
        if (module.Workflow is { } doneWf && doneWf.StateOf(values) != doneWf.StateOf(previous))
            foreach (var field in module.Blocks.SelectMany(b => b.Fields)
                         .Where(f => required.Contains(f.Key) && !along.Contains(f.Key) && IsBlank(values.GetValueOrDefault(f.Key))))
                if (perms.CanSee(field)) errors.TryAdd(field.Key, [messages.Get(locale.Current, MessageText.Required)]);
                else errors.TryAdd(RecordValueProcessor.RecordErrorKey, [messages.Get(locale.Current, MessageText.RecordReadOnly)]);
        // 自動轉移的手動執行一律 409（s2e §4.9），不論其他欄位有沒有錯
        var flow = await workflow.CheckAsync(module, record.Id, previous, values, ct);
        if (flow.Conflict is { } autoManual) return autoManual;
        if (errors.Count == 0)
            foreach (var (key, messages) in flow.Errors) errors[key] = messages;
        if (errors.Count > 0) return ServiceResult.Invalid(errors);
        // 狀態的可修改群組第二道（gr1 P1-02）：實際要存的狀態沒變，「這次狀態變更才必填」的豁免就不成立
        if (await stateEdit.RejectUnchangedStatusAsync(module, record, previous, request.Values, values, perms, ct) is { } statusUnchanged)
            return statusUnchanged;
        // 隨狀態必填的豁免同理（R3）：實際要存的狀態沒變，豁免不成立，改了這些欄位就整筆擋
        if (along.Count > 0 && module.Workflow is { } finalWf && finalWf.StateOf(values) == finalWf.StateOf(previous)
            && changed.Any(k => along.Contains(k) && !annotations.Contains(k)))
            return frozen ? ServiceResult.Conflict(Dynamic.EventService.EventFactLock.EditMessage) : await MixedEditAsync(module, record, ct);
        // 期間鎖定第一道：把日期改進鎖定期間（400，鍵為依據欄位）
        if (await periodLock.RejectDateChangeAsync(module, record.Id, values, previous, ct) is { } dateLocked) return dateLocked;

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
        // 編輯等級要等事件等寫入後階段跑完才算（第四次複審 M5）：這次修改才產生事件事實（首次過帳）時，handler 回傳當下還查不到事實
        refreshResponse.After(request, async (done, after) => done.Data is DynamicRecordResponse response
            ? ServiceResult.Success(response with
            {
                EditAccess = await editAccess.ForAsync(module, record, perms,
                    !AmendService.AmendGate.IsAmending(module.Workflow, RecordValueProcessor.Parse(record.ValuesJson)) && await factLock.IsFrozenAsync(record.Id, after),
                    false, after)
            })
            : done);
        var written = gate.Written(module, perms, record);
        return ServiceResult.Success(await amountScales.WithAsync(module, record, (await planOutputs.ApplyAsync(module, perms, [record], [written.ToResponse(shown.GetValueOrDefault(record.Id))], ct))[0]
            with
            {
                Details = await detailReader.ReadAsync(written, PermissionAction.Edit, ct), Hints = await hints.ForAsync(module, values, perms, ct),
                StateEditLocked = await stateEdit.LockedAsync(module, record, ct) ? true : null
            }, null, ct));
    }

    /// <summary>送來的值補完手選推得、帶值鏈與查表後的結果；Failure 有值時整個請求以它結束。</summary>
    private sealed record Filled(ServiceResult? Failure, Dictionary<string, JsonElement?> Input,
        IReadOnlyDictionary<long, IReadOnlySet<string>> ValidRefKeys, HashSet<string> SystemKeys, LinePickStep.Outcome Picked)
    {
        public static Filled Fail(ServiceResult failure) => new(failure, [], new Dictionary<long, IReadOnlySet<string>>(), [], null!);
    }

    /// <summary>
    /// 驗證送來的參照並帶值。值是人送的（<see cref="UpdateRecordRequest.ByOperator"/>）時整段暫時離開系統身分：
    /// 挑選條件、參照範圍與帶入的來源值都以送的人判斷，和他自己存檔的結果相同（vg1 設計 §7.3）。
    /// </summary>
    private async Task<Filled> FillInputAsync(UpdateRecordRequest request, Module module, Record record,
        Dictionary<string, JsonElement?> previous, EffectivePermissions perms, IReadOnlySet<string> userIds, IReadOnlySet<string> along, ErrorReader reader, CancellationToken ct)
    {
        var byOperator = request.ByOperator;
        // 沒有開放手選的明細追溯只收系統寫的值：人送來的一律擋，清空與送原值也算，所以排在略過空值、相同值的檢查之前
        if (byOperator is not null && module.Blocks.SelectMany(b => b.Fields).Where(f => f.Status == FieldStatus.Active
                && f.Config is { Relation: ReferenceRelation.LineTrace, LinePick: null } && byOperator.Keys.Contains(f.Key)).Select(f => f.Key).ToList() is { Count: > 0 } traces)
            return Filled.Fail(ServiceResult.Invalid(traces.ToDictionary(k => k, _ => new[] { MessageRef.Of(FieldErrors.RefNotFound) })));
        using var asOperator = byOperator is null ? null : system.Suspend();
        // 可手選明細追溯的推得、鎖與凍結（s2e §4.3）排在參照驗證與帶值之前：推得的參照以系統身分驗證，推得的品項仍觸發它自己的帶值
        var input = new Dictionary<string, JsonElement?>(request.Values);
        var writable = RecordValueProcessor.WritablePredicate(module, previous, perms, registry, userIds, time.Today, along);
        var picked = await linePick.ApplyAsync(module, record.Id, input, previous, request.SystemKeys, mirror: false, writable, reader, ct,
            canSee: f => perms.CanSee(f) && byOperator?.HiddenFieldIds.Contains(f.Id) != true, operatorKeys: byOperator?.Keys);
        if (picked.Result is { } pickFailed) return Filled.Fail(pickFailed);
        var validRefKeys = await refs.ValidKeysAsync(module, input, previous, ct, picked.DerivedReferenceIds);
        RecordValueProcessor.RejectFrozenInput(module, request.Values, previous, userIds, registry, perms, validRefKeys, request.SystemKeys, locale.SystemDefault);
        var dropped = RecordValueProcessor.DropUnwritable(module, input, perms, writable,
            new HashSet<string>([.. request.SystemKeys ?? new HashSet<string>(), .. picked.SystemKeys]));
        validRefKeys = RecordValueProcessor.Without(validRefKeys, dropped);
        var systemKeys = new HashSet<string>(await fill.ApplyAsync(module, input, previous, validRefKeys, writable, ct));
        var refFilled = systemKeys.ToHashSet();
        var chainDefaults = new Dictionary<string, JsonElement?>();
        systemKeys.UnionWith(await chainFill.ApplyAsync(module, input, previous, validRefKeys, null, new HashSet<long>(), writable, reader, ct, chainDefaults));
        systemKeys.UnionWith(picked.SystemKeys);
        if (request.SystemKeys is not null) systemKeys.UnionWith(request.SystemKeys);
        // 查表帶值不寫 fromUser 欄位；fromUser 在它之後讀這次實際會保存的依據值，follow 欄位手改回 400（HRM 設計 §7.2、§7.4，審查 r2 P2）
        var noLookup = new HashSet<string>([.. request.SystemKeys ?? new HashSet<string>(), .. picked.SystemKeys, .. FromUserFields.TargetKeys(module)]);
        var beforeLookup = FromUserFields.FeedsLookup(module) ? new Dictionary<string, JsonElement?>(input) : null;
        var looked = await lookupFill.ApplyAsync(module, input, previous, null, record.Id, noLookup, writable, ct);
        var fromUserResult = await fromUser.ApplyAsync(module, input, previous, validRefKeys, perms.Frozen, reader, ct);
        if (fromUserResult.Errors.Count > 0) return Filled.Fail(ServiceResult.Invalid(fromUserResult.Errors));
        validRefKeys = fromUserResult.ValidRefKeys;
        systemKeys.UnionWith(fromUserResult.SystemKeys);
        if (beforeLookup is not null && fromUserResult.SystemKeys.Count > 0)
        {
            // 第一次查表的結果連同系統帶值標記一起丟掉，只留補跑實際寫入的（HRM 設計 §7.4 第 17 條，複審 r5 必修 1）
            FromUserFields.ResetForRefill(input, beforeLookup, fromUserResult.SystemKeys);
            looked = await lookupFill.ApplyAsync(module, input, previous, null, record.Id, noLookup, writable, ct);
        }
        systemKeys.UnionWith(looked);
        systemKeys.UnionWith(await perUnit.ApplyAsync(module, input, previous, null, record.Id, refFilled, chainDefaults, writable, ct,
            new HashSet<string>([.. request.SystemKeys ?? new HashSet<string>(), .. picked.SystemKeys])));
        return new Filled(null, input, validRefKeys, systemKeys, picked);
    }

    /// <summary>唯讀狀態混改的整筆 409：狀態看得到時說是唯讀狀態，看不到時不帶原因（第四次複審 M3）。</summary>
    private async Task<ServiceResult> MixedEditAsync(Module module, Record record, CancellationToken ct) =>
        ServiceResult.Conflict(MessageRef.Of(await stateEdit.StatusVisibleAsync(module, record, ct)
            ? MessageText.ReadOnlyStateMixedEdit : MessageText.AnnotationOnlyMixedEdit));

    private static bool IsBlank(JsonElement? v) =>
        Dynamic.EventService.EventFactLock.Same(v, null) || v is { ValueKind: JsonValueKind.Array } a && a.GetArrayLength() == 0;

    /// <summary>狀態欄位對使用者實際可寫：系統填入，或欄位權限、欄位設定、規則唯讀（以保存值求值）、生命週期鎖都不擋。沒有狀態機回 false。</summary>
    private async Task<bool> StatusWritableAsync(Module module, IReadOnlyDictionary<string, JsonElement?> saved, EffectivePermissions perms,
        IReadOnlySet<string>? systemKeys, CancellationToken ct)
    {
        if (module.Workflow is not { } wf || module.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Id == wf.StatusFieldId) is not { } statusField) return false;
        if (systemKeys?.Contains(statusField.Key) == true) return true;
        return !perms.Frozen.ContainsKey(statusField.Id)
            && RecordValueProcessor.WritablePredicate(module, saved, perms, registry, await modules.ListUserIdsAsync(ct), time.Today)(statusField);
    }

    /// <summary>只補註記時要存的值：保存值，只換上註記欄位這次算出的值、清空的就移除（其餘欄位含公式、彙總不重算）。</summary>
    private static Dictionary<string, JsonElement?> KeepAllButAnnotations(
        IReadOnlyDictionary<string, JsonElement?> previous, IReadOnlyDictionary<string, JsonElement?> values, IReadOnlySet<string> annotations)
    {
        var kept = new Dictionary<string, JsonElement?>(previous);
        // 清空的註記在 values 裡已經沒有鍵（Process 正規化成 null 就移除），保存值也要跟著移除，不能留舊值（fl1 第三次複審 R1）
        foreach (var key in annotations)
            if (values.TryGetValue(key, out var v)) kept[key] = v;
            else kept.Remove(key);
        return kept;
    }

    /// <summary>
    /// 隨這次狀態變更才必填的欄位（<see cref="Dynamic.EventService.EventFactLock.RequiredByStatusChange"/>，Required），只在狀態欄位對使用者實際可寫
    /// （<paramref name="statusWritable"/>）、請求真的換狀態、而且是使用者能做的轉移（不需簽核；系統身分只要是已定義的轉移）時成立，否則空集合（fl1 第三次複審 R3）。
    /// Along 是其中使用者自己寫得進去的欄位（欄位權限、設定唯讀、規則唯讀、生命週期鎖都不擋；系統填入的另計）：只有它們取得唯讀狀態與已記帳的寫入豁免（第四次複審 M1）。
    /// </summary>
    private async Task<(IReadOnlySet<string> Required, IReadOnlySet<string> Along)> AlongStatusAsync(Module module, IReadOnlyDictionary<string, JsonElement?> saved,
        IReadOnlyDictionary<string, JsonElement?> permitted, EffectivePermissions perms, IReadOnlySet<string>? systemKeys, bool statusWritable, CancellationToken ct)
    {
        (IReadOnlySet<string>, IReadOnlySet<string>) none = (new HashSet<string>(), new HashSet<string>());
        if (module.Workflow is not { } wf || !statusWritable || !permitted.ContainsKey(wf.StatusFieldKey)) return none;
        var from = wf.StateOf(saved) ?? wf.InitialOptionId;
        if (wf.StateOf(permitted) is not { } to || to == from) return none;
        var legal = system.Active
            ? wf.Find(from, to) is not null
            : (await workflow.PermittedTransitionsAsync(module, perms, ct))?.Any(t => t.From == from && t.To == to && t.Approval is not { Required: true }) == true;
        if (!legal) return none;
        var userIds = await modules.ListUserIdsAsync(ct);
        var required = Dynamic.EventService.EventFactLock.RequiredByStatusChange(module, saved, permitted, registry, userIds, time.Today);
        var writable = RecordValueProcessor.WritablePredicate(module, saved, perms, registry, userIds, time.Today, required);
        var along = module.Blocks.SelectMany(b => b.Fields)
            .Where(f => required.Contains(f.Key) && (systemKeys?.Contains(f.Key) == true || (!perms.Frozen.ContainsKey(f.Id) && writable(f))))
            .Select(f => f.Key).ToHashSet();
        return (required, along);
    }

    /// <summary>目標狀態是另一個變更狀態，且請求同時改了狀態以外的表頭值（與保存值不同）或送了明細列。</summary>
    private static bool EntersAmendingWithEdits(Module module, IReadOnlyDictionary<string, JsonElement?> saved,
        IReadOnlyDictionary<string, JsonElement?> values, Dictionary<string, List<DetailRowInput>>? details)
    {
        if (module.Workflow is not { } wf || !values.ContainsKey(wf.StatusFieldKey)) return false;
        var to = wf.StateOf(values);
        if (to is null || to == wf.StateOf(saved) || !wf.IsAmendingState(to)) return false;
        if (details?.Values.Any(rows => rows.Count > 0) == true) return true;
        // 提早回錯（在事實鎖之前，訊息才精準）；整個請求的權威檢查在 AmendmentRecorder.OpenAsync，同一個判斷 AmendGate.HeaderEdited
        var after = new Dictionary<string, JsonElement?>(saved);
        foreach (var (k, v) in values) after[k] = v;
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

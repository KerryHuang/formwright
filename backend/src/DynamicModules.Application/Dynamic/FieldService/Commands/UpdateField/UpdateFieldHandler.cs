using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Common.Time;
using DynamicModules.Application.Dynamic.FieldService.Data;
using DynamicModules.Application.Dynamic.ModuleService.Data;
using DynamicModules.Application.Dynamic.RecordService;
using DynamicModules.Application.Dynamic.Rollups;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.FieldTypes;
using DynamicModules.Domain.Modules;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Domain.ValueObjects;
using MediatR;

namespace DynamicModules.Application.Dynamic.FieldService.Commands.UpdateField;

public class UpdateFieldHandler(
    IModuleRepository modules, IRecordRepository records, IUnitOfWork uow, FieldTypeRegistry registry, ICurrentUser user, IBusinessTime time,
    RollupRecalc rollups, Rollups.FrozenRecordsLoader loader, Dynamic.LedgerService.ImmutableDataGuard immutable,
    Dynamic.ApprovalService.PendingApprovalGuard pending, Dynamic.ApprovalService.ApprovalClosureRecheck closureRecheck,
    Dynamic.CheckService.CheckFieldGuard checkGuard, Common.Security.FieldLocks locks,
    Dynamic.EventService.EventValidator eventValidator, Dynamic.EventService.EventHiddenGuard hiddenGuard,
    Dynamic.AppService.SharedMasters.MasterDesigner masterDesigner, RequiredTextGuard requiredText, Common.RequestLocale requestLocale,
    Common.Security.PermissionAdminGate gate, TraceService.TraceTotalDependencies traceTotals, ILedgerRepository ledgers,
    AllocationService.AllocationFieldGuard allocationFields, PlanService.PlanFieldGuard planFields, PeriodLockService.PeriodLockDesignGuard periodLocks,
    WorkCalendarService.FormulaScheduleCheck scheduleCheck, Common.Behaviors.AnnotationChangeContext annotations, PlanService.PlanMaskGuard planMasks,
    TraceService.TraceTotalRecompute traceRecompute)
    : IRequestHandler<UpdateFieldRequest, ServiceResult>
{
    public async Task<ServiceResult> Handle(UpdateFieldRequest request, CancellationToken ct)
    {
        var module = await modules.GetByFieldIdAsync(request.FieldId, ct);
        if (module is null) return ServiceResult.NotFound(MessageRef.Of(MessageText.FieldNotFound));
        var oldBlock = module.Blocks.Single(b => b.Fields.Any(f => f.Id == request.FieldId));
        var field = oldBlock.Fields.Single(f => f.Id == request.FieldId);
        // 「不提供給 AI」和現值不同才要權限設定（null＝不改、相同值不經 gate；mcp1a 計畫判斷 4）；寫入在最後存檔的 gate 許可內
        var aiFlag = request.ExcludeFromAi is { } flag && flag != field.ExcludeFromAi ? flag : (bool?)null;
        if (aiFlag is not null && await gate.CheckAsync(ct) is var aiCheck && aiCheck != Common.Security.PermissionAdminCheck.Allowed)
            return Common.Security.PermissionAdminGate.Denied(aiCheck);

        if (request.Type != field.Type
            && await periodLocks.DateFieldInUseAsync([field.Id], MessageText.PeriodLockFieldChangeType, ct) is { } periodLockDate)
            return FieldRules.Invalid("Type", periodLockDate);
        if (request.Type != field.Type) return FieldRules.Invalid("Type", "欄位型別建立後不能更改");
        if (requiredText.CheckRef(request.Label, field.LabelI18n, MessageRef.Of(MessageText.SubjectName)) is { } labelError) return FieldRules.Invalid("Label", labelError);
        var newBlock = module.Blocks.FirstOrDefault(b => b.Id == request.BlockId);
        if (newBlock is null) return FieldRules.Invalid("BlockId", "區塊不屬於此模組");
        // 共用主檔模組：歸屬在建立時決定，跨歸屬、拖進孤兒區塊、拖出孤兒欄位都不行（共用主檔 §5.4）
        if (await masterDesigner.RejectMoveAsync(module, field, newBlock.Id, ct) is { } moved) return moved;

        // 設計器編不了 refGuard、存檔時也不帶：請求沒帶就保留原值，不讓存檔靜默拿掉守衛
        var requested = request.Config.RefGuard is null && field.Config.RefGuard is { } kept
            ? request.Config with { RefGuard = kept }
            : request.Config;
        // 可手選追溯與履約設定只能由積木包定義（s2e T-23）：沒帶保留、帶了不同 400
        var (keptPick, pickLocked) = FieldRules.KeepLinePick(field, requested, request.Designer);
        if (pickLocked is not null) return pickLocked;
        var (keptTotal, totalLocked) = FieldRules.KeepTraceTotal(field, keptPick, request.Designer);
        if (totalLocked is not null) return totalLocked;
        var (keptLocks, settingLocked) = FieldRules.KeepLockSettings(field, keptTotal, request.Designer);
        if (settingLocked is not null) return settingLocked;
        requested = FieldRules.KeepToleranceSettings(field, keptLocks);
        var (keptSystem, systemLocked) = FieldRules.KeepAsSystem(field, requested, request.Designer);
        if (systemLocked is not null) return systemLocked;
        requested = keptSystem;
        // 明細追溯欄位（D-17）：會寫值的設定最先擋，訊息才講得出原因（後面的通用檢查會先以別的理由拒絕，審查 T6 建議 9）
        if (field.Type == FieldType.Reference && (field.Config.Relation == ReferenceRelation.LineTrace || requested.Relation == ReferenceRelation.LineTrace)
            && FieldRules.CheckLineTraceValueSettings(requested) is { } traceValue) return traceValue;
        var invalid = FieldRules.CheckDefault(registry, field, requested, await modules.ListUserIdsAsync(ct), out var config);
        if (invalid is not null) return invalid;
        if (request.Designer && await masterDesigner.RejectUpdateAsync(module, field, config, ct) is { } masterRule) return masterRule;
        // 履約來源引用的欄位不能改位數與計算設定（s2e §4.4、T-A9）。例外：積木包升級套用欄位項目、只改公式（型別、位數、結果型別不變），
        // 而且這個欄位只當加總來源（兼作上下限、追溯、條件的不行）時放行；整個升級套完後重算引用到的履約值並檢查（ac2r 設計 §18）
        var traced = (field.Config.Scale != config.Scale || field.Config.Formula != config.Formula || field.Config.ResultType != config.ResultType
                || RollupChanged(field.Config.Rollup, config.Rollup))
            && (await traceTotals.FieldIdsAsync(ct)).Contains(field.Id);
        if (traced && (!request.PackageFormulaUpgrade || field.Type != FieldType.Formula
                || field.Config.Scale != config.Scale || field.Config.ResultType != config.ResultType
                || (await traceTotals.FieldIdsAsync(ct, exceptSums: true)).Contains(field.Id)))
            return FieldRules.InvalidRef("Config", MessageText.FieldUsedByTraceTotal);
        // 自動轉移條件引用的欄位不能改位數與計算設定（s2e §4.9「依賴保護」）
        if ((field.Config.Scale != config.Scale || field.Config.Formula != config.Formula || field.Config.ResultType != config.ResultType)
            && ((await WorkflowService.Auto.AutoTransitionRules.FieldIdsOnLinesAsync(module, modules, ct)).Contains(field.Id)
                || WorkflowService.Auto.AutoTransitionRules.HeaderFieldIds(module).Contains(field.Id)))
            return FieldRules.InvalidRef("Config", MessageText.FieldUsedByAutoTransition);
        // 樣板與套件路徑改履約設定時驗欄位層規則（審查 M3）；設計器路徑已由 KeepTraceTotal 鎖住
        if (!request.Designer && await FieldRules.CheckTraceTotalChangeAsync(module, field, config, ledgers, ct) is { } badTotal) return badTotal;

        var badDynamic = FieldRules.CheckDynamicDefaults(
            module, field, config, await FieldRules.ParentOfAsync(module, modules, ct));
        if (badDynamic is not null) return badDynamic;

        if (config.ReadOnly && module.Workflow?.StatusFieldId == field.Id)
            return FieldRules.Invalid("Config.ReadOnly", "狀態流程的狀態欄位不能設為唯讀");

        var badFill = await FieldRules.CheckFillAsync(module, field, field.Id, config, modules, requestLocale.Current, ct);
        if (badFill is not null) return badFill;

        var badGuard = await FieldRules.CheckRefGuardAsync(field, config, modules, ct);
        if (badGuard is not null) return badGuard;

        var badParent = await FieldRules.CheckParentFilterAsync(module, field, field.Id, config, modules, ct);
        if (badParent is not null) return badParent;

        // 容許比例與帶值鏈有變才驗，既有定義不因後來被引用欄位的變化突然存不了
        if (config.ToleranceFieldId != field.Config.ToleranceFieldId && FieldRules.CheckToleranceField(module, field.Id, config) is { } badTolerance)
            return badTolerance;
        if (config.Lookup is { } lookup && !FieldRules.SameLookup(lookup, field.Config.Lookup)
            && await FieldRules.CheckLookupAsync(module, field, config, lookup, modules, requestLocale.Current, ct) is { } badLookup) return badLookup;
        if (!request.SkipLookupCycleCheck && config.Lookup is { } cycleLookup && !FieldRules.SameLookup(cycleLookup, field.Config.Lookup)
            && FieldRules.CheckLookupCycle(module, field, request.Label.Resolve(requestLocale.Current), cycleLookup) is { } lookupCycle) return lookupCycle;
        if (!FieldRules.SameScaleFrom(config.ScaleFrom, field.Config.ScaleFrom)
            && await FieldRules.CheckScaleFromAsync(module, field.Type, config, modules, requestLocale.Current, ct) is { } badScale) return badScale;
        if (config.PerUnitOfFieldId != field.Config.PerUnitOfFieldId
            && FieldRules.CheckPerUnitOf(module, field.Id, field.Type, config, requestLocale.Current) is { } badUnit) return badUnit;
        if (!Equals(config.FromUser, field.Config.FromUser)
            && FieldRules.CheckFromUser(module, field.Type, config, requestLocale.Current) is { } badFrom) return badFrom;
        if (!FieldRules.SameDefaultChain(config.DefaultChain, field.Config.DefaultChain)
            && await FieldRules.CheckDefaultChainAsync(module, field, config, modules, requestLocale.Current, ct) is { } badChain) return badChain;
        if (FieldRules.CheckAsSystemReadOnly(config) is { } notReadOnly) return notReadOnly;

        if (field.Type == FieldType.Reference)
        {
            var wasLineTrace = ReferenceRelations.IsTrace(field.Config.Relation);
            if (FieldRules.CheckLineTrace(config, request.Designer, wasLineTrace) is { } badTrace) return badTrace;
            if (await FieldRules.CheckLinePickAsync(module, field.Id, config, modules, ct) is { } badPick) return badPick;
            if (config.RefTarget != field.Config.RefTarget)
                return FieldRules.Invalid("Config.RefTarget", FieldRules.RefTargetLockedError);
            if ((config.Relation ?? ReferenceRelation.Lookup) != (field.Config.Relation ?? ReferenceRelation.Lookup))
                return FieldRules.Invalid("Config.Relation", FieldRules.RelationLockedError);
            if (config.Relation == ReferenceRelation.Detail)
                config = config with { Required = true, OnDelete = ReferenceOnDelete.Cascade };
            var bad = FieldRules.CheckReference(config, targetOk: true);
            if (bad is not null) return bad;
        }

        if (field.Type == FieldType.Formula)
        {
            var bad = FieldRules.CheckFormula(module, field.Id, config, await FieldRules.FormulaParentAsync(module, modules, ct));
            if (bad is not null) return bad;
            // 明細公式引用這個表頭公式（s3c K-03）：不能改成依賴彙總（彙總在明細之後才算）
            if (ModuleRelations.DependsOnRollup(module, new Field { Id = field.Id, Type = field.Type, Config = config })
                && await FieldRules.DetailFormulaUsingAsync(module, field.Id, modules, ct) is { } user)
                return ServiceResult.Invalid("Config.Formula", MessageRef.Of(MessageText.FormulaParentDependsOnRollup, user.LabelI18n));
            if (await scheduleCheck.CheckAsync(config.Formula, ct) is { } unknownSchedule) return unknownSchedule;
            // 改公式後可能變成引用隱藏／限定可見欄位的衍生公式：新變成看不到的欄位若被事件複製且沒有 allowHiddenSource，拒絕這次修改（第三輪 4）
            if (field.Config.Formula != config.Formula)
            {
                var before = await eventValidator.HiddenAsync(module, ct);
                var original = field.Config;
                field.Config = config;
                HashSet<long> after;
                try { after = await eventValidator.HiddenAsync(module, ct); }
                finally { field.Config = original; }
                if (await hiddenGuard.FindViolationAsync(module, after.Except(before).ToHashSet(), ct) is { } violation)
                    return FieldRules.Invalid("Config.Formula", violation);
            }
            var probe = new Field { Id = field.Id, Type = FieldType.Formula, Config = config };
            if (ModuleRelations.DependsOnRollup(module, probe)
                && (await modules.ListRollupsBySourceModuleAsync(module.Id, ct))
                    .Any(x => ModuleRelations.RollupDependenciesOf(module, x.Rollup).Contains(field.Id)))
                return FieldRules.Invalid("Config.Formula", "公式不正確：被彙總欄位引用的公式不能引用彙總欄位");
        }

        var badScope = FieldRules.CheckScope(module, field.Type, config);
        if (badScope is not null) return badScope;
        if (config.Scope != field.Config.Scope) return FieldRules.Invalid("Config.Scope", FieldRules.ScopeLockedError);

        if (field.Type == FieldType.Rollup)
        {
            var (badRollup, derived) = await FieldRules.CheckRollupAsync(module, config, modules, registry, ct);
            if (badRollup is not null) return badRollup;
            config = derived;
        }

        var (badDependent, rederived) = await RecheckDependentRollupsAsync(module, field, config, ct);
        if (badDependent is not null) return badDependent;

        // 下面的重算會把值寫回記錄：公式變了 → 本模組與以它為來源的彙總父模組；彙總變了 → 本模組；
        // 依賴它的彙總重推了型別或小數位 → 那些父模組。任何一個是 Closed 都擋（資料唯讀），純改標籤等不重算的變更不受影響
        var formulaChanged = field.Type == FieldType.Formula
            && (field.Config.Formula != config.Formula || field.Config.Scale != config.Scale || field.Config.ResultType != config.ResultType);
        if (formulaChanged && await ClosedDataGuard.RejectFormulaRecalcAsync(module, modules, ct) is { } closedFormula) return closedFormula;
        if (!formulaChanged
            && field is { Type: FieldType.Rollup, Status: FieldStatus.Active } && RollupChanged(field.Config.Rollup, config.Rollup)
            && ClosedDataGuard.Reject(module) is { } closedRollup)
            return closedRollup;
        if ((formulaChanged || field is { Type: FieldType.Rollup, Status: FieldStatus.Active } && RollupChanged(field.Config.Rollup, config.Rollup))
            && await immutable.RejectAsync(module, ct) is { } ledgerFrozen) return ledgerFrozen;
        // 簽核中的記錄不能被定義變更改寫值：公式與彙總重算、帶值對應改變、數字欄位小數位改變
        var fillChanged = !FillEquals(field.Config.Fill, config.Fill);
        var numberScaleChanged = ScaledNumber.Applies(field) && ScaledNumber.ScaleOf(field.Type, field.Config) != ScaledNumber.ScaleOf(field.Type, config);
        if ((formulaChanged || field is { Type: FieldType.Rollup, Status: FieldStatus.Active } && RollupChanged(field.Config.Rollup, config.Rollup)
                || fillChanged || numberScaleChanged)
            && await pending.RejectValueRewriteAsync(module, ct) is { } pendingApproval) return pendingApproval;
        // 公式、彙總、帶值改變後，可編輯欄位不能因此落進流程條件的上游閉包；鎖定帶值不能指向可編輯欄位。在整批重算之前比對，擋下時不寫任何值
        var rollupChanged = field is { Type: FieldType.Rollup, Status: FieldStatus.Active } && RollupChanged(field.Config.Rollup, config.Rollup);
        if ((formulaChanged || rollupChanged || fillChanged)
            && await closureRecheck.RejectNewAsync(module, field, config, field.Status, ct) is { } closureHit) return closureHit;
        if (fillChanged && await closureRecheck.RejectLockFillIntoEditableAsync(module, config, ct) is { } fillEditable) return fillEditable;
        foreach (var parentId in rederived.Select(r => r.ParentId).Distinct())
            if (await modules.GetByIdAsync(parentId, includeChildren: false, ct) is { } parent && ClosedDataGuard.Reject(parent) is { } closedParent)
                return closedParent;

        if (await checkGuard.RejectAsync(field, config, ct) is { } checkLocked) return checkLocked;
        if (await allocationFields.RejectConfigAsync(field, config, ct) is { } allocationLocked) return allocationLocked;
        // 計畫引用的欄位與執行紀錄（s4p4，s4p 設計 §8.3、T-P51）
        if (await planFields.RejectConfigAsync(field, config, request.Designer, ct) is { } planLocked) return planLocked;
        if (PlanService.PlanRunGuard.RestrictedField(module, field.Type, config, field.Config) is { } planRun) return planRun;
        if (await planMasks.RejectAsync("Config", PlanService.PlanMaskGuard.RefsOf(field.Type, config), ct) is { } planMasked) return planMasked;
        if (numberScaleChanged && PlanService.PlanRunGuard.IsRunLog(module) && await immutable.RejectAsync(module, ct) is { } planFrozen) return planFrozen;

        var now = time.Now;
        if (newBlock.Id != oldBlock.Id)
        {
            field.Sequence = newBlock.Fields.Select(f => f.Sequence).DefaultIfEmpty(0).Max() + 1;
            oldBlock.Fields.Remove(field);
            newBlock.Fields.Add(field);
            field.BlockId = newBlock.Id;
        }

        field.LabelI18n = request.Label;
        var wasIndexed = RecordIndexer.ShouldIndex(field);
        var old = field.Config;
        field.Config = config;
        if (config.EditableAfterBooking && !old.EditableAfterBooking) annotations.Flagged(field.Id);   // 資格由 AnnotationGuardBehavior 在存檔後判斷（fl1 §4.3）
        var isIndexed = RecordIndexer.ShouldIndex(field);
        // 索引列跟著設定走：同一個命令內重建，不留下「設定已改、索引未改」的狀態（報表 SQL 聚合只信索引）
        if (wasIndexed != isIndexed || isIndexed && IndexShapeChanged(field, old))
            await RecordIndexBackfill.RebuildAsync(records, module, field, registry, ct);

        // 彙總對象的型別或小數位變了：寫回重推的 ResultType、Scale；公式重算會連帶重算這些父模組，否則逐一重算
        var rederivedParents = new List<Module>();
        foreach (var group in rederived.GroupBy(r => r.ParentId))
        {
            var parent = (await modules.GetByIdAsync(group.Key, includeChildren: true, ct))!;
            foreach (var (_, rollupId, derivedConfig) in group)
            {
                var rollup = parent.Blocks.SelectMany(b => b.Fields).Single(f => f.Id == rollupId);
                var before = rollup.Config;
                rollup.Config = derivedConfig;
                // 固定的父記錄不重算，索引不會被改寫到，要在這裡重建（#607）
                if (RecordIndexer.ShouldIndex(rollup) && IndexShapeChanged(rollup, before))
                    await RecordIndexBackfill.RebuildAsync(records, parent, rollup, registry, ct);
            }
            parent.TouchVersion(user.UserId, now);
            rederivedParents.Add(parent);
        }

        int? preserved = null;   // 只算被修改的模組本身；連帶重算的父模組不加
        if (field.Type == FieldType.Formula
            && (old.Formula != config.Formula || old.Scale != config.Scale || old.ResultType != config.ResultType))
            preserved = await FormulaRecalc.RecalculateAsync(module, records, registry, rollups, loader, time.Today, ct, locks, modules);
        else
        {
            if (field is { Type: FieldType.Rollup, Status: FieldStatus.Active } && RollupChanged(old.Rollup, config.Rollup))
                preserved = await rollups.RecalculateModuleAsync(module, time.Today, ct);
            foreach (var parent in rederivedParents)
                await rollups.RecalculateModuleAsync(parent, time.Today, ct);
        }
        field.StampModified(user.UserId, now);
        module.TouchVersion(user.UserId, now);
        if (aiFlag is { } newFlag)
        {
            var saved = await gate.RunAsync(async () =>
            {
                field.ExcludeFromAi = newFlag;
                await uow.CommitAsync(ct);
                return ServiceResult.Success();
            }, ct);
            if (!saved.IsSuccess) return saved;
        }
        else await uow.CommitAsync(ct);
        // 走到這裡的引用欄位只有升級改公式：履約加總讀的是記錄保存值，要跟著重算。升級外層已開批次，延到新版的規則都套完才重算與檢查
        if (traced)
        {
            using var batch = traceRecompute.BeginBatch();
            traceRecompute.SumFormulaChanged(module.Id, (await traceTotals.SourcesOfModuleAsync(module.Id, ct))
                .Where(s => s.SumFieldId == field.Id).Select(s => s.TargetModuleId));
            await batch.CompleteAsync(ct);
        }
        return ServiceResult.Success(field.ToResponse() with { PreservedRecordCount = preserved });
    }

    /// <summary>
    /// 欄位被啟用中彙總引用（來源、彙總對象、條件）時，用新設定重驗那些彙總：條件失效或推導失敗回 400（彙總設定的訊息），
    /// 否則回傳 ResultType 或 Scale 有變的彙總與重推後的設定。CheckRollupAsync 取得的來源模組是同一個追蹤中的實體，所以暫時換上新設定。
    /// </summary>
    private async Task<(ServiceResult? Error, List<(long ParentId, long RollupId, FieldConfig Config)> Rederived)>
        RecheckDependentRollupsAsync(Module module, Field field, FieldConfig config, CancellationToken ct)
    {
        var rederived = new List<(long, long, FieldConfig)>();
        var dependents = (await modules.ListRollupsBySourceModuleAsync(module.Id, ct))
            .Where(x => ModuleRelations.RollupRefsOf(x.Rollup).Contains(field.Id)).ToList();
        if (dependents.Count == 0) return (null, rederived);

        var previous = field.Config;
        field.Config = config;
        try
        {
            foreach (var (parent, rollup, _) in dependents)
            {
                var (bad, derived) = await FieldRules.CheckRollupAsync(parent, rollup.Config, modules, registry, ct);
                if (bad is not null) return (bad, rederived);
                if (derived.ResultType != rollup.Config.ResultType || derived.Scale != rollup.Config.Scale)
                    rederived.Add((parent.Id, rollup.Id, derived));
            }
        }
        finally
        {
            field.Config = previous;
        }
        return (null, rederived);
    }

    private static bool FillEquals(FillConfig? a, FillConfig? b) =>
        a is null || b is null ? a is null && b is null : a.Mode == b.Mode && a.Map.SequenceEqual(b.Map);

    /// <summary>
    /// 索引列的欄位或換算方式變了：小數位（ScaledValue 用舊 Scale 換算），或公式、彙總的結果在數字與日期之間改型別
    /// （已固定的記錄不重算，舊型別的索引列要清掉、改回來要補上，#597、#607）。<paramref name="field"/> 帶的是新設定。
    /// </summary>
    private static bool IndexShapeChanged(Field field, FieldConfig old) =>
        ScaledNumber.Applies(field) && ScaledNumber.ScaleOf(field.Type, old) != ScaledNumber.ScaleOf(field)
        || field.Type is FieldType.Formula or FieldType.Rollup && (old.ResultType == "date") != (field.Config.ResultType == "date");

    /// <summary>JsonElement 的相等比的是文件參照，條件改比原始文字。</summary>
    private static bool RollupChanged(RollupConfig? a, RollupConfig? b) =>
        a is null || b is null
            ? a != b
            : a with { Condition = null } != b with { Condition = null } || a.Condition?.GetRawText() != b.Condition?.GetRawText();
}

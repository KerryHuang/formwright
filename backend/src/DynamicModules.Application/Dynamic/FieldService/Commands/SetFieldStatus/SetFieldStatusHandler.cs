using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Common.Time;
using DynamicModules.Application.Dynamic.FieldService.Data;
using DynamicModules.Application.Dynamic.ModuleService.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Application.Dynamic.RecordService;
using DynamicModules.Application.Dynamic.Rollups;
using DynamicModules.Domain.FieldTypes;
using DynamicModules.Domain.Formulas;
using DynamicModules.Domain.Modules;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Domain.Rules;
using MediatR;

namespace DynamicModules.Application.Dynamic.FieldService.Commands.SetFieldStatus;

public class SetFieldStatusHandler(IModuleRepository modules, IRecordRepository records, IUnitOfWork uow, FieldTypeRegistry registry,
    ICurrentUser user, IBusinessTime time, RollupRecalc rollups, Rollups.FrozenRecordsLoader loader,
    Dynamic.LedgerService.ImmutableDataGuard immutable, Common.Security.FieldLocks locks, IApprovalFlowRepository approvalFlows,
    ITaskRuleRepository taskRules, Dynamic.ApprovalService.PendingApprovalGuard pending,
    Dynamic.ApprovalService.ApprovalClosureRecheck closureRecheck, TraceService.TraceTotalDependencies traceTotals,
    AllocationService.AllocationFieldGuard allocationFields, EventService.EventValidator eventValidator, EventService.EventHiddenGuard hiddenGuard,
    ICheckRepository checks, PlanService.PlanFieldGuard planFields, PeriodLockService.PeriodLockDesignGuard periodLocks, WorkCalendarService.FormulaScheduleCheck scheduleCheck,
    PlanService.PlanMaskGuard planMasks)
    : IRequestHandler<SetFieldStatusRequest, ServiceResult>
{
    public async Task<ServiceResult> Handle(SetFieldStatusRequest request, CancellationToken ct)
    {
        var module = await modules.GetByFieldIdAsync(request.FieldId, ct);
        if (module is null) return ServiceResult.NotFound(MessageRef.Of(MessageText.FieldNotFound));

        if (request.Status == FieldStatus.Inactive && module.TitleFieldId == request.FieldId)
            return FieldRules.Invalid("Status", "記錄標題欄位不能停用");
        if (request.Status == FieldStatus.Inactive && module.TitleFieldIds().Contains(request.FieldId))
            return FieldRules.Invalid("Status", "標題樣板用到的欄位不能停用");

        if (request.Status == FieldStatus.Inactive
            && await periodLocks.DateFieldInUseAsync([request.FieldId], MessageText.PeriodLockFieldDisable, ct) is { } periodLockDate)
            return FieldRules.Invalid("Status", periodLockDate);
        // 資料範圍依據（記錄主體）引用的欄位不能停用（HRM 設計 §8.4）；經參照的主體只看目標模組自己的主體欄位，所以只查宣告它的模組
        if (request.Status == FieldStatus.Inactive && ModuleService.ModuleSubjectRules.UsedBy([module], request.FieldId) is { } subjectOwner)
            return ServiceResult.Conflict(MessageRef.Of(MessageText.SubjectFieldInUse, subjectOwner.NameI18n), ModuleService.ModuleSubjectRules.FieldInUseCode);
        if (request.Status == FieldStatus.Inactive && module.Workflow?.StatusFieldId == request.FieldId)
            return FieldRules.Invalid("Status", "這是狀態流程的狀態欄位，請先移除狀態流程");

        var field = module.Blocks.SelectMany(b => b.Fields).Single(f => f.Id == request.FieldId);
        if (request.Status == FieldStatus.Inactive && field is { Type: FieldType.Reference, Config.Relation: ReferenceRelation.Detail })
            return FieldRules.Invalid("Status", "明細的表頭欄位不能停用");

        if (request.Status == FieldStatus.Inactive
            && (module.Blocks.SelectMany(b => b.Fields).Any(f =>
                    f.Type == FieldType.Formula && f.Status == FieldStatus.Active && f.Id != request.FieldId
                    && FormulaGraph.RefsOf(f).Contains(request.FieldId))
                || module.Rules.Any(r => r.Active && RuleReferences.FieldIdsOf(r).Contains(request.FieldId))))
            return FieldRules.Invalid("Status", "此欄位被公式或規則引用，不能停用");
        if (request.Status == FieldStatus.Inactive
            && await FieldRules.DetailFormulaUsingAsync(module, request.FieldId, modules, ct) is { } detailFormula)
            return ServiceResult.Invalid("Status", MessageRef.Of(MessageText.FieldUsedByDetailFormula, detailFormula.LabelI18n));

        if (request.Status == FieldStatus.Inactive
            && (await modules.ListRollupsBySourceModuleAsync(module.Id, ct))
                .Any(x => ModuleRelations.RollupRefsOf(x.Rollup).Contains(request.FieldId)))
            return FieldRules.Invalid("Status", "此欄位被彙總欄位引用，不能停用");

        if (request.Status == FieldStatus.Inactive
            && (await approvalFlows.ListDefinitionsInUseAsync(module.Id, ct))
                .FirstOrDefault(x => Domain.Approvals.FieldClosure.ReferencedFields(x.Definition).Contains(request.FieldId)) is { FlowKey: { } flowKey })
            return ServiceResult.Conflict($"欄位被簽核流程「{flowKey}」使用");

        // 任務規則（含停用的）引用的欄位不能停用，否則規則壞掉、連停用開關都存不了（同刪除欄位的 taskRule 阻擋）
        if (request.Status == FieldStatus.Inactive
            && (await taskRules.ListByModuleAsync(module.Id, ct))
                .FirstOrDefault(r => TaskRuleReferences.FieldIdsOf(r).Contains(request.FieldId)) is { Key: { } ruleKey })
            return ServiceResult.Conflict($"欄位被任務規則「{ruleKey}」使用");

        // 自動轉移條件引用的欄位（s2e §4.9「依賴保護」）
        if (request.Status == FieldStatus.Inactive
            && ((await WorkflowService.Auto.AutoTransitionRules.FieldIdsOnLinesAsync(module, modules, ct)).Contains(request.FieldId)
                || WorkflowService.Auto.AutoTransitionRules.HeaderFieldIds(module).Contains(request.FieldId)))
            return FieldRules.InvalidRef("Status", MessageText.FieldUsedByAutoTransition);
        // 履約來源引用的欄位、可手選追溯 derive 的目標欄位（s2e §4.3、§4.4、T-A9）
        if (request.Status == FieldStatus.Inactive && (await traceTotals.FieldIdsAsync(ct)).Contains(request.FieldId))
            return FieldRules.InvalidRef("Status", MessageText.FieldUsedByTraceTotal);
        if (request.Status == FieldStatus.Inactive
            && module.Blocks.SelectMany(b => b.Fields).Any(f => f.Status == FieldStatus.Active && f.Config.Derive?.Any(d => d.To == request.FieldId) == true))
            return FieldRules.InvalidRef("Status", MessageText.FieldUsedByTraceTotal);
        // 容許比例欄位與帶值鏈引用的欄位不能停用（s2f §8.1 依賴保護）
        if (request.Status == FieldStatus.Inactive
            && FieldRules.ToleranceReferences(await modules.ListWithFieldsAsync(ct)).FirstOrDefault(r => r.FieldId == request.FieldId) is { Owner: { } owner })
            return ServiceResult.Invalid("Status", MessageRef.Of(MessageText.FieldUsedByTolerance, owner.NameI18n));

        // 餘額與佔用定義引用的欄位（審查 R3）
        if (request.Status == FieldStatus.Inactive && await allocationFields.RejectDeactivateAsync(field, ct) is { } allocationLocked) return allocationLocked;
        // 計畫引用的欄位（s4p4，T-P51）
        if (request.Status == FieldStatus.Inactive && await planFields.RejectDeactivateAsync(field, ct) is { } planLocked) return planLocked;
        // 進入狀態時檢查引用的表頭欄位（比較日期、表頭條件）：停用後檢查會改用今天或條件失效，不能停用（含停用的檢查，它隨時可能重新啟用）
        if (request.Status == FieldStatus.Inactive
            && (await checks.ListAsync(ct)).FirstOrDefault(c => EventService.EffectReferences.OnEnterFieldIds(c).Contains(request.FieldId)) is { } entering)
            return ServiceResult.Conflict(MessageRef.Of(MessageText.FieldUsedByCheckOnEnter, entering.Key));

        // 停用期間來源可能成了計畫的執行紀錄（s4p 設計 D-97）
        if (request.Status == FieldStatus.Active && field.Status == FieldStatus.Inactive
            && await planMasks.RejectAsync("Status", PlanService.PlanMaskGuard.RefsOf(field.Type, field.Config), ct) is { } planMasked) return planMasked;
        if (request.Status == FieldStatus.Active && field.Status == FieldStatus.Inactive && field.Type == FieldType.Rollup)
        {
            // 停用期間來源、對象或條件欄位可能已被停用或改型別，重新啟用前重驗設定並寫回重推的 ResultType、Scale
            var (badRollup, derived) = await FieldRules.CheckRollupAsync(module, field.Config, modules, registry, ct);
            if (badRollup is not null) return badRollup;
            field.Config = derived;
        }

        var reactivated = field.Status == FieldStatus.Inactive && request.Status == FieldStatus.Active;
        // 停用期間公式寫到的班別可能已不存在（早期資料、直接匯入）：重新啟用會整批重算，先重驗（審查 r2 #2）
        if (reactivated && field.Type == FieldType.Formula && await scheduleCheck.CheckAsync(field.Config.Formula, ct, "Status") is { } unknownSchedule)
            return unknownSchedule;
        // 重新啟用公式或彙總欄位會整批重算並寫回記錄值；Closed 的資料唯讀。停用本身不動資料，照常放行
        if (reactivated && field.Type == FieldType.Formula && await ClosedDataGuard.RejectFormulaRecalcAsync(module, modules, ct) is { } closedFormula)
            return closedFormula;
        if (reactivated && field.Type == FieldType.Rollup && ClosedDataGuard.Reject(module) is { } closedRollup) return closedRollup;
        if (reactivated && field.Type is FieldType.Formula or FieldType.Rollup && await immutable.RejectAsync(module, ct) is { } ledgerFrozen) return ledgerFrozen;
        if (reactivated && field.Type is FieldType.Formula or FieldType.Rollup && await pending.RejectValueRewriteAsync(module, ct) is { } pendingApproval) return pendingApproval;

        if (reactivated && field.Type is FieldType.Formula or FieldType.Rollup
            && await closureRecheck.RejectNewAsync(module, field, field.Config, FieldStatus.Active, ct) is { } closureHit) return closureHit;
        // 重新啟用的公式若引用隱藏來源（停用期間改過內容），被事件複製或算佔用量時拒絕（複審 R2，同 UpdateField 的隱藏來源檢查）
        if (reactivated && field.Type == FieldType.Formula && (await eventValidator.HiddenAsync(module, ct)).Contains(field.Id)
            && await hiddenGuard.FindViolationAsync(module, new HashSet<long> { field.Id }, ct) is { } hiddenViolation)
            return FieldRules.Invalid("Status", hiddenViolation);

        var now = time.Now;
        field.Status = request.Status;
        // 停用期間存檔不寫此欄索引列，重新啟用時補回；公式欄位停用期間值也沒更新，改整批重算（同時重建索引）
        if (reactivated && field.Type == FieldType.Formula)
            await FormulaRecalc.RecalculateAsync(module, records, registry, rollups, loader, time.Today, ct, locks, modules);
        else if (reactivated && field.Type == FieldType.Rollup)
        {
            // 重算只在值有變時寫索引；停用期間缺的索引列另外補回
            await rollups.RecalculateModuleAsync(module, time.Today, ct);
            await RecordIndexBackfill.RebuildAsync(records, module, field, registry, ct);
        }
        else if (reactivated && RecordIndexer.ShouldIndex(field))
            await RecordIndexBackfill.RebuildAsync(records, module, field, registry, ct);
        field.StampModified(user.UserId, now);
        module.TouchVersion(user.UserId, now);
        await uow.CommitAsync(ct);
        return ServiceResult.Success(field.ToResponse());
    }
}

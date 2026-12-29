using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Common.Time;
using DynamicModules.Application.Dynamic.FieldService.Data;
using DynamicModules.Application.Dynamic.ModuleService.Data;
using DynamicModules.Application.Dynamic.References;
using DynamicModules.Application.Dynamic.Rollups;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.FieldTypes;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Domain.Modules;
using MediatR;

namespace DynamicModules.Application.Dynamic.FieldService.Commands.AddField;

public class AddFieldHandler(
    IModuleRepository modules, IRecordRepository records, IUnitOfWork uow, FieldTypeRegistry registry, ICurrentUser user, IBusinessTime time,
    ReferenceProviderRegistry providers, RollupRecalc rollups, Rollups.FrozenRecordsLoader loader,
    Dynamic.LedgerService.ImmutableDataGuard immutable, Dynamic.ApprovalService.PendingApprovalGuard pending, Dynamic.ApprovalService.ApprovalClosureRecheck closureRecheck, Common.Security.FieldLocks locks,
    Dynamic.AppService.SharedMasters.MasterDesigner masterDesigner, Common.RequestLocale requestLocale, PermissionAdminGate gate, ILedgerRepository ledgers,
    PeriodLockService.PeriodLockDesignGuard periodLocks, WorkCalendarService.FormulaScheduleCheck scheduleCheck,
    Common.Behaviors.AnnotationChangeContext annotations, PlanService.PlanMaskGuard planMasks)
    : IRequestHandler<AddFieldRequest, ServiceResult>
{
    public async Task<ServiceResult> Handle(AddFieldRequest request, CancellationToken ct)
    {
        var module = await modules.GetByKeyAsync(request.ModuleKey, includeChildren: true, ct);
        if (module is null) return ServiceResult.NotFound(MessageRef.Of(MessageText.ModuleNotFound));
        var block = module.Blocks.FirstOrDefault(b => b.Id == request.BlockId);
        if (block is null) return ServiceResult.NotFound(MessageRef.Of(MessageText.BlockNotFound));
        // 「不提供給 AI」標 true 要權限設定（mcp1a 計畫判斷 4）：先檢查，不讓設計檢查的錯誤洩漏給沒權限的人；寫入在下面的 gate 許可內
        if (request.ExcludeFromAi && await gate.CheckAsync(ct) is var aiCheck && aiCheck != PermissionAdminCheck.Allowed)
            return PermissionAdminGate.Denied(aiCheck);
        if (request.Designer && await masterDesigner.RejectAddFieldAsync(module, block.Id, request.Type, request.Config, ct) is { } rejected) return rejected;

        if (PlanService.PlanRunGuard.RestrictedField(module, request.Type, request.Config) is { } planRun) return planRun;

        // 新增公式或彙總欄位會替既有記錄算值並寫回；Closed 的資料唯讀
        if (request.Type == FieldType.Formula && !request.MasterBase
            && await ClosedDataGuard.RejectFormulaRecalcAsync(module, modules, ct) is { } closedFormula)
            return closedFormula;
        if (request.Type == FieldType.Rollup && ClosedDataGuard.Reject(module) is { } closedRollup) return closedRollup;
        if (request.Type is FieldType.Formula or FieldType.Rollup && await immutable.RejectAsync(module, ct) is { } ledgerFrozen) return ledgerFrozen;
        if (request.Type is FieldType.Formula or FieldType.Rollup && await pending.RejectValueRewriteAsync(module, ct) is { } pendingApproval) return pendingApproval;

        // 新增當下還沒有選項，下拉欄位的預設值要等加完選項後用 UpdateField 設定。
        var field = new Field { ModuleId = module.Id, BlockId = block.Id, Type = request.Type };
        var invalid = FieldRules.CheckDefault(registry, field, request.Config, await modules.ListUserIdsAsync(ct), out var config);
        if (invalid is not null) return invalid;

        if (FieldRules.KeepLockSettings(field, config, request.Designer).Error is { } settingLocked) return settingLocked;
        // 履約欄位只能由積木包定義（§4.4 D-F3、審查 M3）：設計器帶 traceTotal 回 400；樣板與套件路徑驗欄位層規則
        if (request.Designer && config.TraceTotal is not null) return FieldRules.InvalidRef("Config.TraceTotal", MessageText.TraceTotalDesignerLocked);
        if (await FieldRules.CheckTraceTotalAsync(module, 0, request.Type, config, ledgers, ct) is { } badTotal) return badTotal;

        var badDynamic = FieldRules.CheckDynamicDefaults(
            module, field, config, await FieldRules.ParentOfAsync(module, modules, ct));
        if (badDynamic is not null) return badDynamic;

        var badFill = await FieldRules.CheckFillAsync(module, field, 0, config, modules, requestLocale.Current, ct);
        if (badFill is not null) return badFill;

        var badGuard = await FieldRules.CheckRefGuardAsync(field, config, modules, ct);
        if (badGuard is not null) return badGuard;

        var badParent = await FieldRules.CheckParentFilterAsync(module, field, 0, config, modules, ct);
        if (badParent is not null) return badParent;

        if (config.Lookup is { } lookup
            && await FieldRules.CheckLookupAsync(module, field, config, lookup, modules, requestLocale.Current, ct) is { } badLookup) return badLookup;
        if (config.Lookup is { } cycleLookup
            && FieldRules.CheckLookupCycle(module, field, request.Label.Resolve(requestLocale.Current), cycleLookup) is { } lookupCycle) return lookupCycle;

        if (await FieldRules.CheckScaleFromAsync(module, request.Type, config, modules, requestLocale.Current, ct) is { } badScale) return badScale;

        if (FieldRules.CheckPerUnitOf(module, 0, request.Type, config, requestLocale.Current) is { } badUnit) return badUnit;
        if (FieldRules.CheckFromUser(module, request.Type, config, requestLocale.Current) is { } badFrom) return badFrom;

        config = FieldRules.KeepToleranceSettings(field, config);
        if (FieldRules.KeepAsSystem(field, config, request.Designer).Error is { } systemLocked) return systemLocked;
        if (FieldRules.CheckToleranceField(module, 0, config) is { } badTolerance) return badTolerance;
        if (await FieldRules.CheckDefaultChainAsync(module, field, config, modules, requestLocale.Current, ct) is { } badChain) return badChain;

        if (request.Type == FieldType.Reference)
        {
            if (FieldRules.CheckLineTrace(config, request.Designer, wasLineTrace: false) is { } badTrace) return badTrace;
            if (await FieldRules.CheckLinePickAsync(module, 0, config, modules, ct) is { } badPick) return badPick;
            if (config.Relation == ReferenceRelation.Detail)
            {
                var notDetail = await FieldRules.CheckDetailAsync(module, config, modules, records, ct, subLines: !request.Designer);
                if (notDetail is not null) return notDetail;
                if (await periodLocks.BecomesDetailAsync(module, ct) is { } periodLockMember) return FieldRules.Invalid("Config.Relation", periodLockMember);
                config = config with { Required = true, OnDelete = ReferenceOnDelete.Cascade };
            }
            // 子表（s2g5 C-05）：明細參照的目標可以是明細模組，深度已由 CheckDetailAsync 把關
            var targetOk = config.Relation == ReferenceRelation.LineTrace
                ? await FieldRules.IsValidLineTraceTargetAsync(config.RefTarget, modules, ct)
                // 表頭追溯（s3c K-04）：目標是一般（非明細）的動態模組
                : config.Relation == ReferenceRelation.HeaderTrace
                ? config.RefTarget is { Kind: Domain.ValueObjects.ReferenceTarget.ModuleKind } && await FieldRules.IsValidRefTargetAsync(config.RefTarget, modules, providers, ct)
                : config.Relation == ReferenceRelation.Detail && !request.Designer && await FieldRules.IsValidLineTraceTargetAsync(config.RefTarget, modules, ct)
                  || await FieldRules.IsValidRefTargetAsync(config.RefTarget, modules, providers, ct);
            var bad = FieldRules.CheckReference(config, targetOk);
            if (bad is not null) return bad;
        }

        if (request.Type == FieldType.Formula)
        {
            var bad = FieldRules.CheckFormula(module, 0, config, await FieldRules.FormulaParentAsync(module, modules, ct));
            if (bad is not null) return bad;
            if (await scheduleCheck.CheckAsync(config.Formula, ct) is { } unknownSchedule) return unknownSchedule;
        }

        if (request.Type == FieldType.Attachment && ModuleRelations.IsDetail(module))
            return ServiceResult.Invalid(new Dictionary<string, string[]> { ["Type"] = [FieldRules.AttachmentInDetailError] });

        var badScope = FieldRules.CheckScope(module, request.Type, config);
        if (badScope is not null) return badScope;

        if (request.Type == FieldType.Rollup)
        {
            var (badRollup, derived) = await FieldRules.CheckRollupAsync(module, config, modules, registry, ct);
            if (badRollup is not null) return badRollup;
            config = derived;
        }

        if (await closureRecheck.RejectLockFillIntoEditableAsync(module, config, ct) is { } fillEditable) return fillEditable;
        // 計畫依讀者遮住的欄位不能被引用（s4p4）：排在設定都驗過之後，結構不對的先回 400
        if (await planMasks.RejectAsync("Config", PlanService.PlanMaskGuard.RefsOf(request.Type, config), ct) is { } planMasked) return planMasked;

        var now = time.Now;
        field.LabelI18n = request.Label;
        field.Config = config;
        field.Sequence = module.Blocks.SelectMany(b => b.Fields).Where(f => f.BlockId == block.Id)
            .Select(f => f.Sequence).DefaultIfEmpty(0).Max() + 1;
        field.Status = FieldStatus.Active;
        field.StampCreated(user.UserId, now);
        field.ExcludeFromAi = request.ExcludeFromAi;
        if (request.ExcludeFromAi)
        {
            // 被拒時欄位不掛上區塊，不在共用的 DbContext 留下待存的變更
            var added = await gate.RunAsync(async () =>
            {
                block.Fields.Add(field);
                await uow.CommitAsync(ct);
                return ServiceResult.Success();
            }, ct);
            if (!added.IsSuccess) return added;
        }
        else
        {
            block.Fields.Add(field);
            await uow.CommitAsync(ct);
        }

        // Field.Key = f_<Id> 需先有 Id；(ModuleId, Key) 唯一，所以先以空 Key 插入再回填。
        field.Key = $"f_{field.Id}";
        int? preserved = null;
        if (request.Type == FieldType.Formula)
            preserved = await FormulaRecalc.RecalculateAsync(module, records, registry, rollups, loader, time.Today, ct, locks, modules, field);
        else if (request.Type == FieldType.Rollup)
            preserved = await rollups.RecalculateModuleAsync(module, time.Today, ct);
        module.TouchVersion(user.UserId, now);
        await uow.CommitAsync(ct);
        if (field.Config.EditableAfterBooking) annotations.Flagged(field.Id);   // 資格由 AnnotationGuardBehavior 在存檔後判斷（fl1 §4.3）
        if (request.Designer) await masterDesigner.BindFieldAsync(module, field, ct);
        return ServiceResult.Created(field.ToResponse() with { PreservedRecordCount = preserved });
    }
}

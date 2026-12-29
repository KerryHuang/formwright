using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Common.Time;
using DynamicModules.Application.Dynamic.ModuleService.Data;
using DynamicModules.Application.Dynamic.RecordService;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Domain.ValueObjects;
using MediatR;

namespace DynamicModules.Application.Dynamic.FieldService.Commands.UpdateOption;

public class UpdateOptionHandler(
    IModuleRepository modules, IRecordRepository records, IUnitOfWork uow, ICurrentUser user, IBusinessTime time,
    Dynamic.LedgerService.ImmutableDataGuard immutable, Dynamic.ModuleService.TitleRewriteGuard fixedRecords,
    Dynamic.ApprovalService.PendingApprovalGuard pending, RequiredTextGuard requiredText,
    RequestLocale requestLocale, ITraceTotalRepository traceTotals, PlanService.PlanFieldGuard planFields)
    : IRequestHandler<UpdateOptionRequest, ServiceResult>
{
    public async Task<ServiceResult> Handle(UpdateOptionRequest request, CancellationToken ct)
    {
        var module = await modules.GetByOptionIdAsync(request.OptionId, ct);
        if (module is null) return ServiceResult.NotFound(MessageRef.Of(MessageText.OptionNotFound));

        var now = time.Now;
        var field = module.Blocks.SelectMany(b => b.Fields).Single(f => f.Options.Any(o => o.Id == request.OptionId));
        var option = field.Options.Single(o => o.Id == request.OptionId);
        if (requiredText.CheckRef(request.Label, option.LabelI18n, MessageRef.Of(MessageText.SubjectName)) is { } labelError) return Data.FieldRules.Invalid("Label", labelError);
        if (option.Active && !request.Active && await pending.RejectOptionDeactivateAsync(module, option.Id, ct) is { } optionInUse) return optionInUse;
        // 履約來源適用條件引用的選項（s2e §4.12，審查 3）：停用會讓條件判斷失效，同被引用欄位不能停用的守衛（鐵則 2 可寫死的完整性守衛）
        if (option.Active && !request.Active
            && (await traceTotals.ListSourcesAsync(ct)).Any(s => s.Where is { } w && w.FieldId == field.Id && w.In.Contains(option.Id)))
            return Data.FieldRules.InvalidRef("Active", MessageText.OptionUsedByTraceTotal);
        if (option.Active && !request.Active && await planFields.RejectOptionAsync(field, option.Id, ct) is { } planLocked) return planLocked;
        // 標題樣板用到這個下拉欄位時，改名會重寫既有記錄的 Title（跟換標題欄位一樣受 Closed、帳本凍結與已固定的記錄限制）
        // 與 TitleTemplate.Render 用同一個語系（系統預設語系，N1），否則改名判斷會錯；判斷與 AI 的影響檢查共用（mcp3b R2）
        var retitle = DesignChangeImpact.OptionRenameRetitles(module, field, option, request.Label, requestLocale.SystemDefault);
        if (retitle && ClosedDataGuard.Reject(module) is { } closed) return closed;
        if (retitle && await immutable.RejectAsync(module, ct) is { } frozen) return frozen;
        if (retitle && await pending.RejectValueRewriteAsync(module, ct) is { } pendingApproval) return pendingApproval;
        List<Domain.Entities.Dynamic.Record> rows = retitle ? await records.ListAllByModuleAsync(module.Id, ct) : [];
        if (retitle && await fixedRecords.RejectAsync(module, rows, ct) is { } fixedRecord) return fixedRecord;
        option.LabelI18n = request.Label;
        option.Color = request.Color;
        option.Active = request.Active;
        option.StampModified(user.UserId, now);
        if (retitle)
            foreach (var record in rows)
                record.Title = RecordValueProcessor.TitleOf(module, RecordValueProcessor.Parse(record.ValuesJson), requestLocale.SystemDefault);
        module.TouchVersion(user.UserId, now);
        await uow.CommitAsync(ct);
        return ServiceResult.Success(option.ToResponse());
    }
}

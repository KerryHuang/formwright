using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Dynamic.ImportService.Data;
using DynamicModules.Application.Dynamic.RecordService;
using DynamicModules.Application.Dynamic.RecordService.Commands.CreateRecord;
using DynamicModules.Application.Dynamic.RecordService.Commands.UpdateRecord;
using DynamicModules.Application.Dynamic.RecordService.Data;
using DynamicModules.Application.Dynamic.WorkflowService;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;
using MediatR;

namespace DynamicModules.Application.Dynamic.ImportService.Commands.ImportRecords;

/// <summary>
/// 確認匯入（決策 6）：不信任前一次預覽，重新驗證；任何一列有錯整批不寫。每一列走和畫面相同的新增請求，
/// 狀態欄填了下一個狀態的再送一次修改（匯入設計 §4、§5.4、§5.8），依檔案順序處理，停在第一個失敗的列。
/// </summary>
public class ImportRecordsHandler(
    ImportPlanner planner, ImportStatusPlanner statuses, SequentialWriter writer, IRecordRepository records, IModuleRepository modules, IUnitOfWork uow, IWriteJournal journal,
    IDynamicAccessGuard guard, StateEditGate stateEdit, HistoryCause cause, IOperationContext operation, WriteAcknowledgement acknowledgement)
    : IRequestHandler<ImportRecordsRequest, ServiceResult>
{
    public async Task<ServiceResult> Handle(ImportRecordsRequest request, CancellationToken ct)
    {
        using var sharedUsers = modules.ShareUserIds();
        var (plan, failure) = await planner.PlanAsync(request.ModuleKey, request.Content, ct);
        if (plan is null) return failure!;
        var errors = plan.Rows
            .SelectMany(r => r.Errors.Select(e => (Key: $"rows[{r.Line}].{e.Key}", e.Value)))
            .ToDictionary(e => e.Key, e => e.Value);
        if (errors.Count > 0) return ServiceResult.Invalid(errors);

        using var imported = cause.Enter(new HistoryCauseInfo(HistoryCauses.Import, operation.OperationId, null));
        using var warnings = acknowledgement.Collect();
        var steps = plan.Rows.Select(row => new SequentialStep((sender, token) =>
        {
            warnings.Line = row.Line;
            return WriteAsync(sender, plan.Module, row, token);
        }));
        if (await writer.RunAsync(steps, ct) is { } failed) return failed.Result.ForRow(plan.Rows[failed.Index].Line);
        // 警告要整份一起問：確認鍵是檢查代號，只給看第一列就等於放行全部（§5.8）
        return warnings.Unacknowledged() ?? ServiceResult.Success(new ImportResultResponse(plan.Rows.Count));
    }

    private async Task<ServiceResult> WriteAsync(ISender sender, Module module, ImportRowPlan row, CancellationToken ct)
    {
        try
        {
            var created = await sender.Send(new CreateRecordRequest(module.Key, row.Input), ct);
            return !created.IsSuccess || row.Target is not { } target ? created
                : await TransitAsync(sender, module, ((DynamicRecordResponse)created.Data!).Id, target, row, ct);
        }
        catch (FrozenFieldException frozen)
        {
            return ImportMessages.Frozen(frozen);
        }
    }

    private async Task<ServiceResult> TransitAsync(
        ISender sender, Module module, long id, long target, ImportRowPlan row, CancellationToken ct)
    {
        var later = row.Later;
        var wf = module.Workflow!;
        var notPermitted = ServiceResult.Invalid(wf.StatusFieldKey, MessageRef.Of(MessageText.WorkflowNotPermitted));
        // 重讀：事件回寫、彙總、自動轉移都在新增的 handler 之後才跑，回應裡的版本與狀態可能已經過時
        uow.Discard();
        if (await records.GetAsync(id, ct) is not { DeleteFlag: false } current) return notPermitted;
        // 填了下一個狀態就是要改這筆：不管接下來走哪一條，都先看它在不在匯入者的修改範圍（§5.4）
        if ((await guard.AuthorizeAsync(module, PermissionAction.Edit, ct)).Permissions is not { } perms || !await records.InScopeAsync(perms, current, ct)) return notPermitted;
        // 接下來不管成功、失敗、先問警告還是報別的錯，都會讓人推得出這筆停在哪個狀態：看不到狀態的人在這裡一律同一句
        if (!await stateEdit.StatusVisibleAsync(module, current, ct)) return notPermitted;
        var state = wf.StateOf(RecordValueProcessor.Parse(current.ValuesJson)) ?? wf.InitialOptionId;
        var moved = state == target;
        if (!moved && state != wf.InitialOptionId)
            return ServiceResult.Conflict(MessageRef.Of(MessageText.ImportTransitionAutoMoved,
                ImportStatusPlanner.StateName(module, state), ImportStatusPlanner.StateName(module, target)), MessageText.ImportTransitionAutoMoved);
        if (moved && later.Count == 0) return ServiceResult.Success();

        var values = new Dictionary<string, System.Text.Json.JsonElement?>(later);
        if (!moved) values[wf.StatusFieldKey] = System.Text.Json.JsonSerializer.SerializeToElement($"opt_{target}");
        var saved = RecordValueProcessor.Parse(current.ValuesJson);
        var updated = await sender.Send(new UpdateRecordRequest(id, values, current.RowVersion) { ManualKeys = later.Keys.ToHashSet(), KeptKeys = row.Input.Keys.ToHashSet() }, ct);
        // 新增得了、但不在修改的資料範圍內（§5.4）
        if (updated.IsNotFound) return notPermitted;
        if (!updated.IsSuccess) return updated;

        // 不可寫的輸入會被寫入管線靜默拿掉，所以看日誌裡有沒有真的轉過去、留下的欄位有沒有存進去；之後又被自動轉移帶走不算錯
        var written = journal.Entries.Where(e => e.RecordId == id && e.BeforeValues is not null)
            .Select(e => (Before: RecordValueProcessor.Parse(e.BeforeValues!), After: RecordValueProcessor.Parse(e.AfterValues))).ToList();
        if (!moved && !written.Any(e => (wf.StateOf(e.Before) ?? wf.InitialOptionId) == state && wf.StateOf(e.After) == target)) return notPermitted;
        // 建立時存好的欄位只看這次修改自己寫的那一筆（日誌的第一筆）：之後的自動動作要改它是另一回事
        bool Lost(Field f) => later.TryGetValue(f.Key, out var sent)
            ? !written.Any(e => statuses.Stored(f, sent, e.After.GetValueOrDefault(f.Key)))
            : row.Input.TryGetValue(f.Key, out var first) && written.Count > 0
                && statuses.Stored(f, first, saved.GetValueOrDefault(f.Key)) && !statuses.Stored(f, first, written[0].After.GetValueOrDefault(f.Key));
        var lost = module.Blocks.SelectMany(b => b.Fields).Where(Lost)
            .ToDictionary(f => f.Key, _ => new[] { MessageRef.Of(MessageText.ImportCellNotWritable) });
        return lost.Count > 0 ? ServiceResult.Invalid(lost) : updated;
    }
}

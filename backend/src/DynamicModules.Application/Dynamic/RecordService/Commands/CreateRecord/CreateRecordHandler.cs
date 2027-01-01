using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Dynamic.RecordService.Data;
using DynamicModules.Application.Dynamic.References;
using DynamicModules.Application.Dynamic.Rollups;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Domain.Modules;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace DynamicModules.Application.Dynamic.RecordService.Commands.CreateRecord;

public class CreateRecordHandler(
    IModuleRepository modules, IRecordRepository records, IUnitOfWork uow, IDynamicAccessGuard guard, ReferenceResolver resolver,
    ReferenceProviderRegistry providers, DetailWriter details, DetailReader detailReader, RollupRecalc rollups, RecordCreator creator,
    IDatabaseErrors databaseErrors, LookupHints hints, PeriodLockService.PeriodLockGuard periodLock, AmountScaleResponses scales,
    PlanService.PlanWritePermit planPermit, ISystemIdentity system, IServiceProvider services, Common.Visibility.IRecordGate gate)
    : IRequestHandler<CreateRecordRequest, ServiceResult>
{
    public async Task<ServiceResult> Handle(CreateRecordRequest request, CancellationToken ct)
    {
        var module = await modules.GetByKeyAsync(request.ModuleKey, includeChildren: true, ct);
        if (module is null || ModuleRelations.IsDetail(module)) return ServiceResult.NotFound(RecordMapper.ModuleNotFound);
        if (await ModuleGate.RejectUnwritableAsync(module, guard, ct) is { } blocked) return blocked;

        // 計畫的執行紀錄（s4p4 K-06）：新增就是執行計畫；只有計畫自己持寫入許可時才走下面的一般新增，系統身分也不例外
        if (PlanService.PlanRunGuard.IsRunLog(module) && !planPermit.Allows(module.Id)) return await RunPlanAsync(module, request, ct);

        var access = await guard.AuthorizeAsync(module, PermissionAction.Add, ct);
        if (access.Permissions is not { } perms) return access.Denied!;

        string? hostKey = null, hostTitle = null;
        if (module.Kind == ModuleKind.Extension)
        {
            hostKey = request.HostKey;
            if (string.IsNullOrEmpty(hostKey)) return HostInvalid("擴充模組的記錄必須指定既有資料");
            // 舊資料庫可能留著指向已移除實體的擴充模組，找不到提供者就當作既有資料不存在
            if (providers.Get(module.HostEntityKey!) is not { } provider) return HostInvalid("既有資料不存在");
            var titles = await provider.TitlesAsync([hostKey], ct);
            if (!titles.TryGetValue(hostKey, out hostTitle)) return HostInvalid("既有資料不存在");
            if (await records.GetByHostAsync(module.Id, hostKey, ct) is not null) return HostConflict;
        }

        // 決策 4：先處理明細列並算出彙總，表頭的公式與規則才看得到新值；全部錯誤收齊後才取號、寫入
        var plan = await details.PrepareAsync(module, null, PermissionAction.Add, request.Details, perms, ct,
            async () => (await creator.ValidateAsync(module, perms, request.Values, null, ct, request.SystemKeys,
                request.Mirrors ? request.SystemKeys : null)).Values,
            mirroredHeader: request.Mirrors ? request.SystemKeys : null);
        if (plan.Failure is { } failure) return failure;
        // 決策 7：明細彙總已依這次的列算好；其他彙總（一般參照）新記錄還沒有子記錄，由 RecordCreator 取空集合的值
        var (values, errors, denied) = await creator.ValidateAsync(module, perms, request.Values, plan.RollupValues, ct, request.SystemKeys,
            request.Mirrors ? request.SystemKeys : null, requiredMissing: request.RequiredMissing, detailSets: plan.Sets);
        if (denied is not null) return denied;
        foreach (var (key, messages) in plan.Errors) errors[key] = messages;
        if (errors.Count > 0) return ServiceResult.Invalid(errors);
        // 期間鎖定第一道（s3b 設計 §4.5）：日期落在鎖定期間不能新增（400，鍵為依據欄位）
        if (await periodLock.RejectDateAsync(module, values, ct) is { } dateLocked) return dateLocked;
        var record = await creator.InsertAsync(module, values, hostKey, hostTitle, ct);
        try
        {
            await uow.CommitAsync(ct);
        }
        catch (DbUpdateException ex) when (hostKey is not null && databaseErrors.IsUniqueViolation(ex))
        {
            // 查重與寫入之間被別人搶先：唯一索引兜底。只接唯一鍵衝突；死結、忙碌照忙碌（503）處理，其他儲存失敗照 500
            return HostConflict;
        }
        if (plan.Sets.Any(x => x.Changes.Count > 0))
        {
            // 表頭先提交取得 Id，明細列才能指向它；失敗時 TransactionBehavior 一起回滾
            await details.ApplyAsync(plan, record, ct);
        }
        await rollups.AfterHeaderSaveAsync(module, record, null, values, plan, ct);
        // 寫入範圍檢查（HRM 設計 §8.3）：表頭已落盤，用同一個範圍述詞查新的這筆，不在範圍內整筆回滾
        if (await WriteScopeCheck.RejectAsync(records, module, perms, record, ct) is { } outOfScope) return outOfScope;
        return await RespondAsync(module, record, values, perms, ct);
    }

    private async Task<ServiceResult> RespondAsync(
        Module module, Record record, IReadOnlyDictionary<string, System.Text.Json.JsonElement?> values, EffectivePermissions perms, CancellationToken ct)
    {
        var shown = await resolver.ResolveAsync(module, perms, [record], ct);
        var written = gate.Written(module, perms, record);
        return ServiceResult.Created(await scales.WithAsync(module, record, written.ToResponse(shown.GetValueOrDefault(record.Id))
            with { Details = await detailReader.ReadAsync(written, PermissionAction.Add, ct), Hints = await hints.ForAsync(module, values, perms, ct) }, null, ct));
    }

    /// <summary>執行計畫並回寫好的那筆紀錄（依執行者的權限遮罩）。計畫會回頭呼叫這個 handler 建單，所以執行時才取，避免建構時循環。</summary>
    private async Task<ServiceResult> RunPlanAsync(Module module, CreateRecordRequest request, CancellationToken ct)
    {
        if (system.Active || request.SystemKeys is not null) return PlanService.PlanMessages.Immutable();
        var (note, rejected) = await services.GetRequiredService<PlanService.PlanRunGuard>().InputAsync(module, request.Values, request.Details,
            (await guard.AuthorizeAsync(module, PermissionAction.Add, ct)).Permissions, ct);
        if (rejected is not null) return rejected;
        var (run, failure) = await services.GetRequiredService<PlanService.PlanRunner>().RunAsync(module.PlanKey!, note, ct);
        if (failure is not null) return failure;
        var access = await guard.AuthorizeAsync(module, PermissionAction.Add, ct);
        if (access.Permissions is not { } perms) return access.Denied!;
        // 產出在寫入後的階段才存好（PlanBaselineStage），單號與連結要等全部階段跑完再組，內容和讀單筆一致
        services.GetRequiredService<Common.Behaviors.WriteResponseRefresh>().After(request, async (_, after) =>
        {
            var outputs = services.GetRequiredService<PlanService.PlanOutputText>();
            var response = (DynamicRecordResponse)(await RespondAsync(module, run!, RecordValueProcessor.Parse(run!.ValuesJson), perms, after)).Data!;
            return ServiceResult.Created((await outputs.ApplyAsync(module, perms, [run], [response], after))[0] with { PlanOutputs = await outputs.LinksAsync(module, perms, run.Id, after) });
        });
        return ServiceResult.Created(gate.Written(module, perms, run!).ToResponse());
    }

    private static readonly ServiceResult HostConflict = ServiceResult.Conflict("這筆既有資料已經有擴充資料");

    private static ServiceResult HostInvalid(string message) =>
        ServiceResult.Invalid(new Dictionary<string, string[]> { ["hostKey"] = [message] });
}

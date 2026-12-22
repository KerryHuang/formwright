using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Common.Time;
using DynamicModules.Application.Dynamic.PolicyService;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Policies;
using DynamicModules.Domain.Repositories.Dynamic;
using MediatR;

namespace DynamicModules.Application.Dynamic.CheckService;

public class CreateCheckHandler(
    ICheckRepository checks, IModuleRepository modules, CheckValidator validator, CheckIndexer indexer, IUnitOfWork uow, ICurrentUser user, IBusinessTime time,
    WorkflowService.StateLockGuard stateLocks)
    : IRequestHandler<CreateCheckRequest, ServiceResult>
{
    public async Task<ServiceResult> Handle(CreateCheckRequest request, CancellationToken ct)
    {
        var input = request.Input;
        if (request.Designer && input.Definition is { OnEnter: not null }) return CheckDesignerLocks.OnEnterLocked();
        if (await validator.ValidateAsync(input, ct) is { } invalid) return invalid;
        if (await checks.GetByKeyAsync(input.Key, ct) is not null) return ServiceResult.Conflict("檢查代碼已存在");
        var module = (await modules.GetByKeyAsync(input.ModuleKey, includeChildren: true, ct))!;
        var (indexFailure, notices) = await indexer.PrepareAsync(module, input.Definition, ct);
        if (indexFailure is not null) return indexFailure;
        var c = new ModuleCheck { Key = input.Key, NameI18n = input.Name, ModuleId = module.Id, Active = input.Active, Definition = input.Definition };
        // s2e §4.7 規則 2、3：新檢查讓鎖定下游的重開失效時擋下
        if (module.Workflow is { } wf
            && await stateLocks.CheckAsync(module, wf, null, [.. await checks.ListByModuleAsync(module.Id, ct), c], ct) is { } lockFailure)
            return lockFailure;
        c.StampCreated(user.UserId, time.Now);
        checks.Add(c);
        await uow.CommitAsync(ct);
        return ServiceResult.Created(c.ToResponse(module.Key, notices));
    }
}

public class UpdateCheckHandler(
    ICheckRepository checks, IModuleRepository modules, CheckValidator validator, CheckIndexer indexer, IUnitOfWork uow, ICurrentUser user, IBusinessTime time,
    WorkflowService.StateLockGuard stateLocks)
    : IRequestHandler<UpdateCheckRequest, ServiceResult>
{
    public async Task<ServiceResult> Handle(UpdateCheckRequest request, CancellationToken ct)
    {
        var c = await checks.GetByKeyAsync(request.Key, ct);
        if (c is null) return ServiceResult.NotFound(MessageRef.Of(MessageText.CheckNotFound));
        var input = request.Input;
        // 進入狀態時才驗（D-105）只能由積木包宣告（fix2 N11）：設計器沒帶保留原值，帶了且不同（含清掉）回 400
        if (request.Designer && input.Definition is { } inDef)
        {
            // 明確送 null 是「清掉」，和原值不同就拒絕；只有省略才保留（D-130、最終審查 F契2）
            if (inDef.OnEnter is null && request.OnEnterExplicitNull && c.Definition.OnEnter is not null) return CheckDesignerLocks.OnEnterLocked();
            if (inDef.OnEnter is null && c.Definition.OnEnter is { } keptEnter) input = input with { Definition = inDef with { OnEnter = keptEnter } };
            else if (!CheckDesignerLocks.SameOnEnter(inDef.OnEnter, c.Definition.OnEnter)) return CheckDesignerLocks.OnEnterLocked();
        }
        if (input.Key != c.Key) return ServiceResult.Invalid(new Dictionary<string, string[]> { ["key"] = ["檢查代碼不能更改"] });
        var module = (await modules.GetByIdAsync(c.ModuleId, includeChildren: true, ct))!;
        if (input.ModuleKey != module.Key) return ServiceResult.Invalid(new Dictionary<string, string[]> { ["moduleKey"] = ["模組不能更改"] });
        if (await validator.ValidateAsync(input, ct, (c.NameI18n, c.Definition.Message)) is { } invalid) return invalid;
        var (indexFailure, notices) = await indexer.PrepareAsync(module, input.Definition, ct);
        if (indexFailure is not null) return indexFailure;
        if (module.Workflow is { } wf)
        {
            var after = (await checks.ListByModuleAsync(module.Id, ct)).Where(x => x.Id != c.Id)
                .Append(new ModuleCheck { Id = c.Id, Key = c.Key, ModuleId = c.ModuleId, Active = input.Active, Definition = input.Definition });
            if (await stateLocks.CheckAsync(module, wf, null, after, ct) is { } lockFailure) return lockFailure;
        }
        c.NameI18n = input.Name;
        c.Active = input.Active;
        c.Definition = input.Definition;
        c.StampModified(user.UserId, time.Now);
        await uow.CommitAsync(ct);
        return ServiceResult.Success(c.ToResponse(module.Key, notices));
    }
}

internal static class CheckDesignerLocks
{
    public static ServiceResult OnEnterLocked() =>
        ServiceResult.Invalid(new Dictionary<string, MessageRef[]> { ["definition.onEnter"] = [MessageRef.Of(MessageText.FieldPackageSettingLocked)] });

    public static bool SameOnEnter(CheckOnEnter? a, CheckOnEnter? b) =>
        System.Text.Json.JsonSerializer.Serialize(a) == System.Text.Json.JsonSerializer.Serialize(b);
}

public class DeleteCheckHandler(ICheckRepository checks, IUnitOfWork uow) : IRequestHandler<DeleteCheckRequest, ServiceResult>
{
    public async Task<ServiceResult> Handle(DeleteCheckRequest request, CancellationToken ct)
    {
        var c = await checks.GetByKeyAsync(request.Key, ct);
        if (c is null) return ServiceResult.NotFound(MessageRef.Of(MessageText.CheckNotFound));
        checks.Remove(c);
        await uow.CommitAsync(ct);
        return ServiceResult.Success();
    }
}

public class GetChecksHandler(ICheckRepository checks, IModuleRepository modules) : IRequestHandler<GetChecksRequest, ServiceResult>
{
    public async Task<ServiceResult> Handle(GetChecksRequest request, CancellationToken ct)
    {
        List<ModuleCheck> list;
        if (request.Key is not null)
        {
            var one = await checks.GetByKeyAsync(request.Key, ct);
            if (one is null) return ServiceResult.NotFound(MessageRef.Of(MessageText.CheckNotFound));
            list = [one];
        }
        else if (request.ModuleKey is not null)
        {
            var module = await modules.GetByKeyAsync(request.ModuleKey, includeChildren: false, ct);
            list = module is null ? [] : await checks.ListByModuleAsync(module.Id, ct);
        }
        else list = await checks.ListAsync(ct);

        var keys = new Dictionary<long, string>();
        foreach (var id in list.Select(c => c.ModuleId).Distinct())
            if (await modules.GetByIdAsync(id, includeChildren: false, ct) is { } m) keys[id] = m.Key;
        var items = list.Select(c => c.ToResponse(keys.GetValueOrDefault(c.ModuleId, ""))).ToList();
        return ServiceResult.Success(request.Key is not null ? items[0] : (IReadOnlyList<CheckResponse>)items);
    }
}

public class ScanCheckHandler(
    ICheckRepository checks, IModuleRepository modules, IRecordRepository records, CheckEvaluator evaluator, IPolicyReader policies)
    : IRequestHandler<ScanCheckRequest, ServiceResult>
{

    public async Task<ServiceResult> Handle(ScanCheckRequest request, CancellationToken ct)
    {
        var check = await checks.GetByKeyAsync(request.Key, ct);
        if (check is null) return ServiceResult.NotFound(MessageRef.Of(MessageText.CheckNotFound));
        var module = (await modules.GetByIdAsync(check.ModuleId, includeChildren: true, ct))!;
        // 試跑回傳 Value／Limit 數字：來源看不到時設成 null（回應 JSON 省略該欄位），與訊息同一套遮罩（#85 審查）
        var (prepared, failure) = await evaluator.PrepareAsync(module, check, ct, maskNumbers: true);
        if (failure is not null) return failure;

        var maxViolations = await policies.IntAsync(PolicyCatalog.CheckScanMaxViolations, null, ct);
        var maxGroups = await policies.IntAsync(PolicyCatalog.CheckScanMaxGroups, null, ct);
        var seen = new HashSet<string>();
        var violations = new List<CheckViolation>();
        long after = 0;
        while (true)
        {
            var batch = await records.ListBatchByModuleAsync(module.Id, after, CheckIndexer.BatchSize, ct);
            if (batch.Count == 0) break;
            foreach (var record in batch)
            {
                // 只掃操作者讀得到的記錄（fix2 N2）：模組可讀、讀取權、根表頭範圍。分組與訊息的 {f:} 只用帶範圍那次查詢讀到的值（#539 修正第一輪），
                // 批次讀取只提供 Id 與游標
                if (await evaluator.ReadSeenAsync(prepared!, record.Id, ct) is not { } visible) continue;
                if (evaluator.GroupOf(prepared!, RecordService.RecordValueProcessor.Parse(visible.ValuesJson), visible.Id) is not { } group || !seen.Add(group.Id)) continue;
                var outcome = await evaluator.EvaluateAsync(prepared!, group, ct);
                if (outcome.Failure is not null) return outcome.Failure;
                if (outcome.Violation is not null) violations.Add(new CheckViolation(
                    outcome.ValueHidden ? null : outcome.Value, outcome.LimitHidden ? null : outcome.Limit, outcome.Violation));
                if (violations.Count >= maxViolations || seen.Count >= maxGroups)
                    return ServiceResult.Success(new CheckScanResponse(violations, Truncated: true));
            }
            records.ReleaseTracked(batch);
            after = batch[^1].Id;
        }
        return ServiceResult.Success(new CheckScanResponse(violations, Truncated: false));
    }
}

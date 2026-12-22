using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Localization;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Dynamic.RecordService;
using DynamicModules.Application.Dynamic.RecordService.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;
using MediatR;

namespace DynamicModules.Application.Dynamic.EventService.CatchUp;

/// <summary>對一筆來源記錄補連動（s2e §4.14）。寫入請求：管線各階段（守衛、事件連鎖、履約、自動轉移、檢查）照常跑。</summary>
public record CatchUpRecordRequest(long Id, string Event) : IRequest<ServiceResult>, IRecordWriteRequest;

public record CatchUpResult(string Event);

public class CatchUpRecordHandler(
    CatchUpPlanner planner, EffectApplier applier, IRecordRepository records, IModuleRepository modules, RecordHistoryWriter history,
    HistoryCause cause, IOperationContext operation, IUnitOfWork uow) : IRequestHandler<CatchUpRecordRequest, ServiceResult>
{
    public static readonly MessageRef EventNotFound = MessageRef.Of(MessageText.CatchUpEventNotFound);

    public async Task<ServiceResult> Handle(CatchUpRecordRequest request, CancellationToken ct)
    {
        if (await RecordReadGate.LoadAsync(request.Id, records, modules, ct) is not { } loaded) return RecordReadGate.NotFound();
        var (record, module) = loaded;
        // 事件不存在、沒有 catchUp、不是整合事件、不是這筆記錄模組上的事件 → 404
        if (await planner.FindAsync(request.Event ?? "", ct) is not { } target || target.Event.SourceModuleId != module.Id)
            return ServiceResult.NotFound(EventNotFound);
        // 沒有觸發那個操作的權限、記錄不在資料範圍 → 403（fail closed）
        if (!await planner.AuthorizedAsync(target, record, module, ct)) return ServiceResult.Forbidden();
        if (await planner.ReasonAsync(target, record, module, ct) is { } reason)
            return ServiceResult.Conflict(MessageRef.Of(MessageText.CatchUpNotAllowed, reason), MessageText.CatchUpNotAllowed);

        var run = new EffectRun(target.Event, module, record.Id, record.OwnerUserId, RecordValueProcessor.Parse(record.ValuesJson), 1);
        if (await applier.ApplyAsync(run, ct) is { } failure) return failure;
        // 來源記錄的歷程註記列：只有這一列帶 catchUp 來由（補出來的記錄與一般連動相同）
        using (cause.Enter(new HistoryCauseInfo(HistoryCauses.CatchUp, operation.OperationId, null)))
            history.Noted(record, target.Event.Key);
        await uow.CommitAsync(ct);
        return ServiceResult.Success(new CatchUpResult(target.Event.Key));
    }
}

/// <summary>候選記錄（MCP 與維運用，s2e §4.14）：依 Id 順序逐筆判斷，湊滿一頁就停，單次最多掃 <see cref="MaxScan"/> 筆。</summary>
public record GetCatchUpCandidatesRequest(string AppKey, string Code, string Event, long? After, int? Size) : IRequest<ServiceResult>;

/// <summary>標題含讀者看不到的欄位時是 null（同記錄回應的 TitleVisibleTo）。</summary>
public record CatchUpCandidate(long Id, string? Title);

public record CatchUpCandidatesResponse(IReadOnlyList<CatchUpCandidate> Items, bool HasMore, long? Next);

public class GetCatchUpCandidatesHandler(CatchUpPlanner planner, IRecordRepository records, IModuleRepository modules, IDynamicAccessGuard guard)
    : IRequestHandler<GetCatchUpCandidatesRequest, ServiceResult>
{
    /// <summary>單次請求最多掃的來源記錄筆數（技術限制：逐筆判斷的成本上限，交付說明列出）。</summary>
    public const int MaxScan = 500;
    /// <summary>每頁筆數上限與預設（技術限制）。</summary>
    public const int MaxSize = 50, DefaultSize = 20;

    public async Task<ServiceResult> Handle(GetCatchUpCandidatesRequest request, CancellationToken ct)
    {
        if (await planner.FindAsync(request.Event ?? "", ct) is not { } target
            || target.Owner.Key != request.AppKey || target.Row.Code != request.Code)
            return ServiceResult.NotFound(CatchUpRecordHandler.EventNotFound);
        if (await modules.GetByIdAsync(target.Event.SourceModuleId, includeChildren: true, ct) is not { } module)
            return ServiceResult.NotFound(CatchUpRecordHandler.EventNotFound);
        var read = (await guard.AuthorizeAsync(module, PermissionAction.Read, ct)).Permissions;
        var size = Math.Clamp(request.Size ?? DefaultSize, 1, MaxSize);
        var items = new List<CatchUpCandidate>();
        // 觸發操作的權限（含轉移群組限制）不看記錄，先判斷一次；沒有就沒有候選
        var act = read is null ? null : await planner.ActionPermissionsAsync(target, module, ct);
        if (read is null || act is null) return ServiceResult.Success(new CatchUpCandidatesResponse(items, false, null));
        var scope = read.Records.And(act.Records);

        var titleVisible = module.TitleVisibleTo(read);
        var after = request.After ?? 0;
        var scanned = 0;
        var exhausted = false;
        while (items.Count < size && scanned < MaxScan)
        {
            var batch = await records.ListBatchByModuleAsync(module.Id, after, Math.Min(100, MaxScan - scanned), ct);
            if (batch.Count == 0) { exhausted = true; break; }
            // 批次掃描只提供 Id 與分頁游標；讀取範圍與觸發操作的範圍一起套在同一次查詢上，資格、原因與標題都用那次讀到、
            // 未刪除的記錄（#539 修正第一、二輪），不再逐筆另查範圍
            var seen = (await records.ListInScopeAsync(module.Id, batch.Select(r => r.Id).ToList(), scope, ct))
                .Where(r => !r.DeleteFlag).ToDictionary(r => r.Id);
            foreach (var scannedRecord in batch)
            {
                after = scannedRecord.Id;
                scanned++;
                if (seen.TryGetValue(scannedRecord.Id, out var record) && await planner.ReasonAsync(target, record, module, ct) is null)
                    items.Add(new CatchUpCandidate(record.Id, titleVisible ? record.Title : null));
                if (items.Count >= size || scanned >= MaxScan) break;
            }
        }
        // 湊滿一頁或掃到上限：還有沒看過的記錄才算 hasMore；next 是最後掃到的 Id（下一頁從它之後接續）
        var hasMore = !exhausted && (await records.ListBatchByModuleAsync(module.Id, after, 1, ct)).Count > 0;
        return ServiceResult.Success(new CatchUpCandidatesResponse(items, hasMore, hasMore ? after : null));
    }
}

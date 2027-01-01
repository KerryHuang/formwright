using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Visibility;
using DynamicModules.Application.Dynamic.RecordService.Data;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Domain.ValueObjects;
using MediatR;

namespace DynamicModules.Application.Dynamic.EventService;

/// <summary>TargetModuleName 帶整份多語系文字，前端依介面語系挑。Title 為 null：看不到這筆記錄的標題欄位。看不到的目標記錄不列出，只計入 HiddenCount。</summary>
public record EffectItem(
    string EventKey, string EffectCode, string Kind, string TargetModuleKey, I18nText TargetModuleName,
    long TargetRecordId, string? Title, DateTime CreatedTime);

public record RecordEffectsResponse(IReadOnlyList<EffectItem> Items, int HiddenCount);

/// <summary>這筆記錄產生了哪些連動記錄（設計 §11.2）。</summary>
public record GetRecordEffectsRequest(long Id) : IRequest<ServiceResult>;

public class GetRecordEffectsHandler(IRecordGate gate, IEventFactRepository facts, ILedgerRepository ledgers)
    : IRequestHandler<GetRecordEffectsRequest, ServiceResult>
{
    public async Task<ServiceResult> Handle(GetRecordEffectsRequest request, CancellationToken ct)
    {
        // 看不到這筆就和不存在相同（#15）
        if (await gate.FindAsync(request.Id, ct) is not { } record) return RecordReadGate.NotFound();

        var items = new List<EffectItem>();
        var hidden = 0;
        var produced = await facts.ListBySourceAsync(record.Id, ct);
        var targets = await gate.FindManyAsync(produced.Select(f => f.TargetRecordId).ToList(), ct);
        var reversals = (await ledgers.ListReversalIdsAsync(targets.Values.Where(t => t is not null).Select(t => t!.Id).ToList(), ct)).ToHashSet();
        foreach (var fact in produced)
        {
            if (!targets.TryGetValue(fact.TargetRecordId, out var target)) continue;   // 已刪除
            if (target is null)
            {
                hidden++;
                continue;
            }
            var kind = reversals.Contains(target.Id) ? "reverse" : "create";
            var module = target.View.Module;
            items.Add(new EffectItem(fact.EventKey, fact.EffectCode, kind, module.Key, module.NameI18n, target.Id, target.Title, fact.CreatedTime));
        }
        return ServiceResult.Success(new RecordEffectsResponse(items, hidden));
    }
}

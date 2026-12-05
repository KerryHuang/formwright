using System.Globalization;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Security;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Domain.ValueObjects;
using DynamicModules.Domain.Modules;
using MediatR;

namespace DynamicModules.Application.Dynamic.AllocationService;

/// <summary>可用量報表（s2g4 C-06，設計 §15.3 D-48）：佔用帳模組依全部維度列出現量、已佔用、可用；first 只看單一第一維度（例：單一主檔記錄）。</summary>
public record GetAvailabilityRequest(string AllocationModuleKey, long? First) : IRequest<ServiceResult>;

/// <summary>單點可用量（明細列的提示）：dims 依餘額維度順序，空白＝不限。</summary>
public record GetAvailableRequest(string AllocationModuleKey, IReadOnlyList<long?> Dims) : IRequest<ServiceResult>;

/// <summary>明細模組的可用量提示描述（D-47）：哪些佔用帳以這個明細為 each，各維度從列或表頭的哪個欄位取值。</summary>
public record GetAvailabilityHintsRequest(string LineModuleKey) : IRequest<ServiceResult>;

public sealed record AvailabilityDim(long Id, string Title);
public sealed record AvailabilityRowResponse(IReadOnlyList<AvailabilityDim?> Dims, decimal OnHand, decimal Excluded, decimal Allocated, decimal Available, string? Unit);
public sealed record AvailabilityResponse(string AllocationModuleKey, I18nText Name, IReadOnlyList<I18nText> DimLabels, IReadOnlyList<AvailabilityRowResponse> Rows);
public sealed record AvailableResponse(decimal? Available, decimal? OnHand, decimal? Allocated, string? Unit);
public sealed record AvailabilityHintDim(string Side, string FieldKey);
public sealed record AvailabilityHint(string AllocationModuleKey, IReadOnlyList<AvailabilityHintDim> Dims);

/// <summary>讀取權限：餘額分錄與佔用帳兩個模組都要能讀（fail closed）。</summary>
public class AvailabilityAccess(IModuleRepository modules, IDynamicAccessGuard guard, AvailabilityCalculator calculator)
{
    public async Task<(AllocationSetup? Setup, ServiceResult? Failure)> LoadAsync(string allocationKey, CancellationToken ct)
    {
        var module = await modules.GetByKeyAsync(allocationKey, includeChildren: true, ct);
        if (module is null || await calculator.SetupAsync(module, ct) is not { } setup) return (null, ServiceResult.NotFound(MessageRef.Of(MessageText.LedgerNoAllocation)));
        foreach (var m in new[] { setup.Balance, setup.Allocation })
            if ((await guard.AuthorizeAsync(m, PermissionAction.Read, ct)).Denied is { } denied) return (null, denied);
        return (setup, null);
    }
}

public class GetAvailabilityHandler(AvailabilityAccess access, AvailabilityCalculator calculator, IRecordRepository records)
    : IRequestHandler<GetAvailabilityRequest, ServiceResult>
{
    public async Task<ServiceResult> Handle(GetAvailabilityRequest request, CancellationToken ct)
    {
        var (setup, failure) = await access.LoadAsync(request.AllocationModuleKey, ct);
        if (failure is not null) return failure;
        List<AvailabilityRow> rows;
        try { rows = await calculator.ListAsync(setup!, request.First?.ToString(CultureInfo.InvariantCulture), ct); }
        catch (AllocationIndexIncompleteException) { return ServiceResult.Conflict(MessageRef.Of(MessageText.AllocationIndexIncomplete), MessageText.AllocationIndexIncomplete); }
        var titles = new Dictionary<long, (string Title, string? Unit)>();
        var result = new List<AvailabilityRowResponse>();
        foreach (var r in rows)
        {
            var dims = new List<AvailabilityDim?>();
            foreach (var k in r.Keys)
                dims.Add(k is null ? null : new AvailabilityDim(long.Parse(k, CultureInfo.InvariantCulture), (await TitleAsync(setup!, long.Parse(k, CultureInfo.InvariantCulture), titles, ct)).Title));
            var unit = dims[0] is { } first ? (await TitleAsync(setup!, first.Id, titles, ct)).Unit : null;
            result.Add(new AvailabilityRowResponse(dims, r.OnHand, r.Excluded, r.Allocated, r.Available, unit));
        }
        result = result.OrderBy(r => r.Dims[0]?.Title, StringComparer.Ordinal).ThenBy(r => r.Dims.Count > 1 ? r.Dims[1]?.Title ?? "" : "", StringComparer.Ordinal).ToList();
        return ServiceResult.Success(new AvailabilityResponse(setup!.Allocation.Key, setup.Allocation.NameI18n, setup.BalanceDims.Select(f => f.LabelI18n).ToList(), result));
    }

    private async Task<(string Title, string? Unit)> TitleAsync(AllocationSetup s, long id, Dictionary<long, (string, string?)> cache, CancellationToken ct)
    {
        if (cache.TryGetValue(id, out var hit)) return hit;
        var record = await records.GetAsync(id, ct);
        string? unit = null;
        if (record is not null && s.BalanceDef.UnitFieldId is { } uf
            && EventService.EffectApplier.ReferenceId(RecordService.RecordValueProcessor.Parse(record.ValuesJson).GetValueOrDefault($"f_{uf}")) is { } unitId)
            unit = (await records.GetAsync(unitId, ct))?.Title;
        return cache[id] = (record?.Title ?? id.ToString(CultureInfo.InvariantCulture), unit);
    }
}

public class GetAvailableHandler(AvailabilityAccess access, AvailabilityCalculator calculator, IRecordRepository records)
    : IRequestHandler<GetAvailableRequest, ServiceResult>
{
    public async Task<ServiceResult> Handle(GetAvailableRequest request, CancellationToken ct)
    {
        var (setup, failure) = await access.LoadAsync(request.AllocationModuleKey, ct);
        if (failure is not null) return failure;
        var dims = request.Dims.Select(d => d?.ToString(CultureInfo.InvariantCulture)).ToList();
        List<AvailabilityLevel> levels;
        try { levels = await calculator.LevelsAsync(setup!, dims, ct); }
        catch (AllocationIndexIncompleteException) { return ServiceResult.Conflict(MessageRef.Of(MessageText.AllocationIndexIncomplete), MessageText.AllocationIndexIncomplete); }
        if (levels.Count == 0) return ServiceResult.Success(new AvailableResponse(null, null, null, null));
        var tightest = levels.MinBy(l => l.Available)!;
        var deepest = levels[^1];
        string? unit = null;
        if (setup!.BalanceDef.UnitFieldId is { } uf && await records.GetAsync(request.Dims[0]!.Value, ct) is { } item
            && EventService.EffectApplier.ReferenceId(RecordService.RecordValueProcessor.Parse(item.ValuesJson).GetValueOrDefault($"f_{uf}")) is { } unitId)
            unit = (await records.GetAsync(unitId, ct))?.Title;
        return ServiceResult.Success(new AvailableResponse(tightest.Available, deepest.OnHand, deepest.Allocated, unit));
    }
}

/// <summary>
/// 提示描述（D-47）：啟用中的自動動作裡、以這個明細模組為 each 的 claim 效果，它的佔用帳就是提示對象。
/// 維度從 claim 的對應取來源（line／header 的欄位）；沒有對應的維度改找列上、再找表頭指向同一個模組的參照欄位；第一個維度找不到就不提示。
/// </summary>
public class GetAvailabilityHintsHandler(IModuleRepository modules, IEventRepository events, AvailabilityCalculator calculator)
    : IRequestHandler<GetAvailabilityHintsRequest, ServiceResult>
{
    public async Task<ServiceResult> Handle(GetAvailabilityHintsRequest request, CancellationToken ct)
    {
        var line = await modules.GetByKeyAsync(request.LineModuleKey, includeChildren: true, ct);
        if (line is null) return ServiceResult.Success(Array.Empty<AvailabilityHint>());
        var header = ModuleRelations.ParentKeyOf(line) is { } parentKey ? await modules.GetByKeyAsync(parentKey, includeChildren: true, ct) : null;
        var hints = new List<AvailabilityHint>();
        foreach (var e in (await events.ListAsync(ct)).Where(e => e.Active))
            foreach (var fx in e.Definition.Effects.Where(fx => fx.Kind == EventEffect.ClaimKind && fx.Each == line.Key))
            {
                if (hints.Any(h => h.AllocationModuleKey == fx.TargetModuleKey)) continue;
                if (await modules.GetByKeyAsync(fx.TargetModuleKey!, includeChildren: true, ct) is not { } target || await calculator.SetupAsync(target, ct) is not { } setup) continue;
                var dims = new List<AvailabilityHintDim>();
                foreach (var dim in setup.AllocDims)
                {
                    var set = fx.Set?.FirstOrDefault(s => s.To == dim.Id && s.From is { Row: false, ViaFieldId: null });
                    var from = set?.From is { } f ? FieldKey(f.Side == "line" ? line : header, f.FieldId) is { } k ? new AvailabilityHintDim(f.Side, k) : null : null;
                    from ??= Match(line, "line", dim) ?? Match(header, "header", dim);
                    if (from is null) break;
                    dims.Add(from);
                }
                if (dims.Count > 0) hints.Add(new AvailabilityHint(setup.Allocation.Key, dims));
            }
        return ServiceResult.Success(hints);
    }

    private static string? FieldKey(Module? m, long id) => m?.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Id == id && f.Status == FieldStatus.Active)?.Key;

    private static AvailabilityHintDim? Match(Module? m, string side, Field dim) =>
        m?.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Status == FieldStatus.Active && f.Type == FieldType.Reference
            && f.Config.Relation is null or ReferenceRelation.Lookup && f.Config.RefTarget?.Kind == ReferenceTarget.ModuleKind
            && f.Config.RefTarget.Key == dim.Config.RefTarget?.Key) is { } field ? new AvailabilityHintDim(side, field.Key) : null;
}

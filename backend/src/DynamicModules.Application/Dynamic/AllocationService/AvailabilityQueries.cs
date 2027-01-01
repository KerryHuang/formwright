using DynamicModules.Domain.Authorization;
using System.Globalization;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Dynamic.RecordService.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Domain.ValueObjects;
using DynamicModules.Domain.Modules;
using MediatR;

namespace DynamicModules.Application.Dynamic.AllocationService;

/// <summary>
/// 可用量報表（s2g4 C-06，設計 §15.3 D-48）：佔用帳模組依全部維度列出現量、已佔用、可用；first 只看單一第一維度（例：單一主檔記錄）。
/// Where（審查 S2，§9.7）：第一維度主檔上可篩選的下拉或參照欄位 Id → 值（下拉是 opt_&lt;id&gt;，參照是記錄 Id），全部符合才列出。
/// </summary>
public record GetAvailabilityRequest(string AllocationModuleKey, long? First, IReadOnlyDictionary<long, string>? Where = null) : IRequest<ServiceResult>;

/// <summary>單點可用量（明細列的提示）：dims 依餘額維度順序，空白＝不限。</summary>
public record GetAvailableRequest(string AllocationModuleKey, IReadOnlyList<long?> Dims) : IRequest<ServiceResult>;

/// <summary>明細模組的可用量提示描述（D-47）：哪些佔用帳以這個明細為 each，各維度從列或表頭的哪個欄位取值。</summary>
public record GetAvailabilityHintsRequest(string LineModuleKey) : IRequest<ServiceResult>;

/// <summary>Title 是 null：呼叫者看不到那筆記錄（沒有讀取權或不在資料範圍），只給 Id（審查 R1）。</summary>
public sealed record AvailabilityDim(long Id, string? Title)
{
    /// <summary>到期標示（最終審查 F前2，<see cref="DueMarks"/>）：只有建議回應會填；沒有時省略。</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? DueState { get; init; }
}
public sealed record AvailabilityRowResponse(IReadOnlyList<AvailabilityDim?> Dims, decimal OnHand, decimal Excluded, decimal Allocated, decimal Available, string? Unit);
/// <summary>篩選項目（審查 S2）：Key 是 first（第一維度）或第一維度主檔上的欄位 Id；選項來自目前全部資料列，Title null＝看不到。</summary>
public sealed record AvailabilityFilterOption(string Value, string? Title);
public sealed record AvailabilityFilter(string Key, I18nText Label, IReadOnlyList<AvailabilityFilterOption> Options);
/// <summary>
/// 合計（審查 S2）：列出的列加總；可用＝現量－已佔用（等於全部列共同的上層可用量）。
/// 列的單位記錄不同、或有單位卻看不到名稱而無法確認相同時，不加總數量，四個數字與單位都是 null、MixedUnits 為 true（複審 N4、二次複審 F3）；
/// 沒宣告單位欄位的帳照常合計、Unit 為 null。
/// </summary>
public sealed record AvailabilityTotals(decimal? OnHand, decimal? Excluded, decimal? Allocated, decimal? Available, string? Unit, bool MixedUnits);
public sealed record AvailabilityResponse(string AllocationModuleKey, I18nText Name, IReadOnlyList<I18nText> DimLabels, IReadOnlyList<AvailabilityRowResponse> Rows)
{
    public IReadOnlyList<AvailabilityFilter> Filters { get; init; } = [];
    public AvailabilityTotals? Totals { get; init; }
}
/// <summary>Dims 和請求的維度同順序（沒指定的是 null）；看不到任何一筆維度記錄時整個請求 403（D-58），所以回得來的都帶標題（#251）。</summary>
public sealed record AvailableResponse(decimal? Available, decimal? OnHand, decimal? Allocated, string? Unit, IReadOnlyList<AvailabilityDim?> Dims);
public sealed record AvailabilityHintDim(string Side, string FieldKey);
public sealed record AvailabilityHint(string AllocationModuleKey, IReadOnlyList<AvailabilityHintDim> Dims);

/// <summary>
/// 讀取權限（fail closed，審查 R1）：可用量是帳上全部記錄的加總，所以餘額分錄與實際參與加總的每一本佔用帳（佔同一份餘額的全部，
/// D-61、複審 N1）都要能讀、資料範圍是全部、數量與維度欄位沒有被隱藏，否則 403（不給任何數字）。
/// 維度指向的記錄另外逐筆看讀取權與資料範圍，看不到就不給標題；單位要看得到維度記錄上的單位欄位與單位記錄（複審 R1b）。
/// </summary>
public class AvailabilityAccess(IModuleRepository modules, IDynamicAccessGuard guard, AvailabilityCalculator calculator, IRecordRepository records) : IPerRequestState
{
    private readonly Dictionary<long, EffectivePermissions?> _byModule = [];

    void IPerRequestState.BeginRequest() => _byModule.Clear();

    public async Task<(AllocationSetup? Setup, ServiceResult? Failure)> LoadAsync(string allocationKey, CancellationToken ct)
    {
        var module = await modules.GetByKeyAsync(allocationKey, includeChildren: true, ct);
        AllocationSetup? setup;
        try { setup = module is null ? null : await calculator.SetupAsync(module, ct); }
        catch (AllocationIndexIncompleteException e) { return (null, e.ToResult()); }
        if (setup is null) return (null, ServiceResult.NotFound(MessageRef.Of(MessageText.LedgerNoAllocation)));
        List<AllocationSetup> shared;
        try { shared = await calculator.SetupsOfBalanceAsync(setup.Balance.Id, ct); }
        catch (AllocationIndexIncompleteException e) { return (null, e.ToResult()); }
        var sources = new List<(Module, IEnumerable<Field>)> { (setup.Balance, [setup.BalanceQty, .. setup.BalanceDims]) };
        sources.AddRange(shared.Append(setup).DistinctBy(a => a.Allocation.Id).Select(a => (a.Allocation, (IEnumerable<Field>)[a.AllocQty, .. a.AllocDims])));
        foreach (var (m, fields) in sources)
        {
            var access = await guard.AuthorizeAsync(m, PermissionAction.Read, ct);
            // 查的這本帳本身不能讀照一般 403；其他參與加總的帳不能讀時說明是可用量受限（使用者未必知道有那本帳）
            if (access.Denied is { } denied && m.Id == setup.Allocation.Id) return (null, denied);
            if (access.Denied is not null)
                return (null, ServiceResult.Forbidden(MessageRef.Of(MessageText.AvailabilityRestricted), MessageText.AvailabilityRestricted));
            if (access.Permissions is not { Records.IsAll: true } p || fields.Any(f => !p.CanSee(f)))
                return (null, ServiceResult.Forbidden(MessageRef.Of(MessageText.AvailabilityRestricted), MessageText.AvailabilityRestricted));
        }
        return (setup, null);
    }

    /// <summary>
    /// 維度記錄（例：品項）上單位欄位所指的單位名稱：維度記錄、它上面的單位欄位（沒被隱藏）、單位記錄與它的標題都要看得到，否則 null（複審 R1b）。
    /// <paramref name="seenDim"/> 要是 <see cref="VisibleAsync"/> 交出的（帶範圍那次查詢讀到的）記錄。
    /// </summary>
    public async Task<string?> UnitTitleAsync(AllocationSetup s, Record seenDim, CancellationToken ct) => (await UnitOfAsync(s, seenDim, ct)).Name;

    /// <summary>
    /// 單位：Known 表示呼叫者能確認這筆維度記錄的單位（沒宣告單位欄位，或維度記錄看得到且單位欄位沒被隱藏）；
    /// 確認不了時 Id、Name 都是 null，呼叫端一律當「無法證明同單位」（#539 修正第一輪：不解析看不到的記錄或欄位，
    /// 免得從合計反推隱藏的單位欄位有沒有填）。<paramref name="seenDim"/> 是 null 表示維度記錄看不到。
    /// </summary>
    public async Task<(string? Name, long? Id, bool Known)> UnitOfAsync(AllocationSetup s, Record? seenDim, CancellationToken ct)
    {
        if (s.BalanceDef.UnitFieldId is not { } uf) return (null, null, true);
        if (seenDim is null) return (null, null, false);
        var module = await modules.GetByIdAsync(seenDim.ModuleId, includeChildren: true, ct);
        if (module?.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Id == uf) is not { } unitField
            || await ReadPermissionsAsync(seenDim.ModuleId, ct) is not { } p || !p.CanSee(unitField)) return (null, null, false);
        if (EventService.EffectApplier.ReferenceId(RecordService.RecordValueProcessor.Parse(seenDim.ValuesJson).GetValueOrDefault(unitField.Key)) is not { } unitId)
            return (null, null, true);
        return (await VisibleTitleAsync(unitId, ct), unitId, true);
    }

    /// <summary>呼叫者看得到的記錄標題：記錄看得到（<see cref="VisibleAsync"/>）而且標題欄位都看得到（TitleVisibleTo）才回，否則 null。</summary>
    public async Task<string?> VisibleTitleAsync(long id, CancellationToken ct) =>
        await VisibleAsync(id, ct) is { } seen ? await TitleOfAsync(seen, ct) : null;

    /// <summary><paramref name="seen"/>（<see cref="VisibleAsync"/> 交出的記錄）的標題：標題欄位對呼叫者隱藏時 null（#539 修正第一輪）。</summary>
    public async Task<string?> TitleOfAsync(Record seen, CancellationToken ct) =>
        await modules.GetByIdAsync(seen.ModuleId, includeChildren: true, ct) is { } module
        && await ReadPermissionsAsync(seen.ModuleId, ct) is { } p && module.TitleVisibleTo(p) ? seen.Title : null;

    /// <summary>
    /// 呼叫者看得到的那筆記錄：模組可讀、記錄未刪除且在資料範圍內；讀不到權限當看不到（null）。
    /// 範圍判斷與取值同一次查詢，交出那次讀到的記錄（#539）；第一次讀取只用來定位所屬模組，它的值不回給呼叫者。
    /// </summary>
    public async Task<Record?> VisibleAsync(long id, CancellationToken ct) =>
        await records.GetAsync(id, ct) is { } located && await ReadPermissionsAsync(located.ModuleId, ct) is { } p
            ? await records.ReadInScopeAsync(p, located, ct)
            : null;

    /// <summary><see cref="VisibleAsync"/> 的多筆版（同一個模組）：一次查詢，看不到、已刪除的不在結果裡（#594）。</summary>
    public async Task<IReadOnlyList<Record>> VisibleAmongAsync(Module module, IReadOnlyCollection<long> ids, CancellationToken ct) =>
        await ReadPermissionsAsync(module.Id, ct) is { } p
            ? (await records.ListInScopeAsync(module.Id, ids, p.Records, ct)).Where(r => !r.DeleteFlag).ToList()
            : [];

    /// <summary>呼叫者對模組的讀取權限；不能讀回 null。</summary>
    public async Task<EffectivePermissions?> ReadPermissionsAsync(long moduleId, CancellationToken ct)
    {
        if (_byModule.TryGetValue(moduleId, out var p)) return p;
        var module = await modules.GetByIdAsync(moduleId, includeChildren: true, ct);
        var access = module is null ? null : await guard.AuthorizeAsync(module, PermissionAction.Read, ct);
        return _byModule[moduleId] = access is { Denied: null } ? access.Permissions : null;
    }
}

public class GetAvailabilityHandler(AvailabilityAccess access, AvailabilityCalculator calculator,
    IModuleRepository modules, Common.RequestLocale requestLocale)
    : IRequestHandler<GetAvailabilityRequest, ServiceResult>
{
    public async Task<ServiceResult> Handle(GetAvailabilityRequest request, CancellationToken ct)
    {
        var (setup, failure) = await access.LoadAsync(request.AllocationModuleKey, ct);
        if (failure is not null) return failure;
        List<AvailabilityRow> rows;
        try { rows = await calculator.ListAsync(setup!, null, ct); }
        catch (AllocationIndexIncompleteException e) { return e.ToResult(); }
        var titles = new Dictionary<long, (string? Title, string? Unit, long? UnitId, bool UnitKnown)>();

        // 篩選（審查 S2）：選項取自全部資料列；第一維度主檔上看得到的可篩選下拉與參照欄位
        var firstIds = rows.Select(r => long.Parse(r.Keys[0]!, CultureInfo.InvariantCulture)).Distinct().ToList();
        var filters = new List<AvailabilityFilter>();
        var firstOptions = new List<AvailabilityFilterOption>();
        foreach (var id in firstIds) firstOptions.Add(new(id.ToString(CultureInfo.InvariantCulture), (await TitleAsync(setup!, id, titles, ct)).Title));
        filters.Add(new AvailabilityFilter("first", setup!.BalanceDims[0].LabelI18n, firstOptions.OrderBy(o => o.Title ?? "", StringComparer.Ordinal).ToList()));
        var values = new Dictionary<long, Dictionary<string, System.Text.Json.JsonElement?>>();
        var groupFields = new List<Field>();
        if (setup.BalanceDims[0].Config.RefTarget?.Key is { } mainKey && await modules.GetByKeyAsync(mainKey, includeChildren: true, ct) is { } main
            && await access.ReadPermissionsAsync(main.Id, ct) is { } mainPermissions)
        {
            groupFields = main.Blocks.SelectMany(b => b.Fields).Where(f => f.Status == FieldStatus.Active && f.Config.IsFilterable && mainPermissions.CanSee(f)
                && (f.Type == FieldType.Enum || f is { Type: FieldType.Reference, Config.RefTarget.Kind: ReferenceTarget.ModuleKind } && f.Config.Relation is null or ReferenceRelation.Lookup)).ToList();
            foreach (var id in firstIds)
                if (await access.VisibleAsync(id, ct) is { } r) values[id] = RecordService.RecordValueProcessor.Parse(r.ValuesJson);
            foreach (var f in groupFields)
            {
                var options = new Dictionary<string, string?>();
                foreach (var v in values.Values.Select(x => ValueText(x.GetValueOrDefault(f.Key))).OfType<string>().Distinct())
                    options[v] = f.Type == FieldType.Enum
                        ? f.Options.FirstOrDefault(o => $"opt_{o.Id}" == v)?.LabelI18n.Resolve(requestLocale.Current)
                        : await access.VisibleTitleAsync(long.Parse(v, CultureInfo.InvariantCulture), ct);
                filters.Add(new AvailabilityFilter(f.Id.ToString(CultureInfo.InvariantCulture), f.LabelI18n,
                    options.Select(o => new AvailabilityFilterOption(o.Key, o.Value)).OrderBy(o => o.Title ?? "", StringComparer.Ordinal).ToList()));
            }
        }
        foreach (var fieldId in request.Where?.Keys ?? [])
            if (groupFields.All(f => f.Id != fieldId)) return ServiceResult.Invalid("where", MessageRef.Of(MessageText.AvailabilityFilterInvalid));
        bool Keep(AvailabilityRow r)
        {
            var id = long.Parse(r.Keys[0]!, CultureInfo.InvariantCulture);
            if (request.First is { } first && id != first) return false;
            foreach (var (fieldId, wanted) in request.Where ?? new Dictionary<long, string>())
                if (!values.TryGetValue(id, out var v) || ValueText(v.GetValueOrDefault(groupFields.First(f => f.Id == fieldId).Key)) != wanted) return false;
            return true;
        }
        rows = rows.Where(Keep).ToList();

        var result = new List<AvailabilityRowResponse>();
        var rowUnits = new List<(string? Name, long? Id, bool Known)>();
        foreach (var r in rows)
        {
            var dims = new List<AvailabilityDim?>();
            foreach (var k in r.Keys)
                dims.Add(k is null ? null : new AvailabilityDim(long.Parse(k, CultureInfo.InvariantCulture), (await TitleAsync(setup!, long.Parse(k, CultureInfo.InvariantCulture), titles, ct)).Title));
            var (_, unit, unitId, known) = dims[0] is { } first ? await TitleAsync(setup!, first.Id, titles, ct) : (null, null, null, true);
            rowUnits.Add((unit, unitId, known));
            result.Add(new AvailabilityRowResponse(dims, r.OnHand, r.Excluded, r.Allocated, r.Available, unit));
        }
        result = result.OrderBy(r => r.Dims[0]?.Title ?? "", StringComparer.Ordinal).ThenBy(r => r.Dims[0]?.Id)
            .ThenBy(r => r.Dims.Count > 1 ? r.Dims[1]?.Title ?? "" : "", StringComparer.Ordinal).ToList();
        // 合計是否同單位（二次複審 F3）：以單位記錄 Id 判斷，不看遮罩後的名稱；有單位卻看不到名稱就無法證明相同，不合計，
        // 也不讓合計透露隱藏的單位是否相同。確認不了單位的列（維度記錄或單位欄位看不到）同樣不合計，不管它實際有沒有填（#539 修正第一輪）。
        // 沒宣告單位欄位的帳照常合計、不帶單位。
        var sameUnit = setup.BalanceDef.UnitFieldId is null
                       || (rowUnits.All(u => u.Known && (u.Name is not null || u.Id is null)) && rowUnits.Select(u => u.Id).Distinct().Count() <= 1);
        var totals = sameUnit
            ? new AvailabilityTotals(rows.Sum(r => r.OnHand), rows.Sum(r => r.Excluded), rows.Sum(r => r.Allocated), rows.Sum(r => r.OnHand) - rows.Sum(r => r.Allocated),
                rowUnits.Select(u => u.Name).FirstOrDefault(), MixedUnits: false)
            : new AvailabilityTotals(null, null, null, null, null, MixedUnits: true);
        return ServiceResult.Success(new AvailabilityResponse(setup.Allocation.Key, setup.Allocation.NameI18n, setup.BalanceDims.Take(setup.AllocDims.Count).Select(f => f.LabelI18n).ToList(), result)
            { Filters = filters, Totals = totals });
    }

    /// <summary>篩選比對用的值文字：下拉是 opt_&lt;id&gt; 字串，參照是記錄 Id。</summary>
    private static string? ValueText(System.Text.Json.JsonElement? v) => v switch
    {
        { ValueKind: System.Text.Json.JsonValueKind.String } s => s.GetString(),
        { ValueKind: System.Text.Json.JsonValueKind.Number } n => n.GetRawText(),
        _ => null,
    };

    /// <summary>
    /// 標題與單位：看不到的記錄不給標題（審查 R1），標題欄位看不到也不給；單位見 <see cref="AvailabilityAccess.UnitOfAsync"/>。
    /// UnitId 是看得到的維度記錄上單位參照的記錄 Id，只在內部判斷合計是否同單位（二次複審 F3），不回給呼叫者；
    /// 都只取自帶範圍那次查詢讀到的記錄（#539），看不到的記錄不解析它的值（#539 修正第一輪）。
    /// </summary>
    private async Task<(string? Title, string? Unit, long? UnitId, bool UnitKnown)> TitleAsync(
        AllocationSetup s, long id, Dictionary<long, (string?, string?, long?, bool)> cache, CancellationToken ct)
    {
        if (cache.TryGetValue(id, out var hit)) return hit;
        var seen = await access.VisibleAsync(id, ct);
        var (unit, unitId, known) = await access.UnitOfAsync(s, seen, ct);
        return cache[id] = (seen is null ? null : await access.TitleOfAsync(seen, ct), unit, unitId, known);
    }
}

public class GetAvailableHandler(AvailabilityAccess access, AvailabilityCalculator calculator)
    : IRequestHandler<GetAvailableRequest, ServiceResult>
{
    public async Task<ServiceResult> Handle(GetAvailableRequest request, CancellationToken ct)
    {
        var (setup, failure) = await access.LoadAsync(request.AllocationModuleKey, ct);
        if (failure is not null) return failure;
        // 查詢的每個維度記錄都要看得到（審查 R1）：看不到就不回數字
        var titled = new List<AvailabilityDim?>();
        foreach (var dim in request.Dims)
        {
            if (dim is not { } id) { titled.Add(null); continue; }
            if (await access.VisibleAsync(id, ct) is not { } dimRecord) return ServiceResult.Forbidden();
            titled.Add(new AvailabilityDim(id, await access.TitleOfAsync(dimRecord, ct)));
        }
        var dims = request.Dims.Select(d => d?.ToString(CultureInfo.InvariantCulture)).ToList();
        List<AvailabilityLevel> levels;
        try { levels = await calculator.LevelsAsync(setup!, dims, ct); }
        catch (AllocationIndexIncompleteException e) { return e.ToResult(); }
        if (levels.Count == 0) return ServiceResult.Success(new AvailableResponse(null, null, null, null, titled));
        var tightest = levels.MinBy(l => l.Available)!;
        var deepest = levels[^1];
        var unit = await access.VisibleAsync(request.Dims[0]!.Value, ct) is { } item ? await access.UnitTitleAsync(setup!, item, ct) : null;
        return ServiceResult.Success(new AvailableResponse(tightest.Available, deepest.OnHand, deepest.Allocated, unit, titled));
    }
}

/// <summary>
/// 提示描述（D-47）：啟用中的自動動作裡、以這個明細模組為 each 的 claim 或 release 效果（release 是 S1：例如只有釋放效果的明細），它的佔用帳就是提示對象。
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
        // 先看 claim（它的對應最準），再看 release；同一本佔用帳只提示一次
        var effects = (await events.ListAsync(ct)).Where(e => e.Active).SelectMany(e => e.Definition.Effects)
            .Where(fx => fx.IsAllocationKind && fx.Each == line.Key).OrderBy(fx => fx.Kind == EventEffect.ClaimKind ? 0 : 1).ToList();
        foreach (var fx in effects)
            {
                if (hints.Any(h => h.AllocationModuleKey == fx.TargetModuleKey)) continue;
                if (await modules.GetByKeyAsync(fx.TargetModuleKey!, includeChildren: true, ct) is not { } target) continue;
                AllocationSetup? setup;
                // 定義失效時不給提示（查可用量本身會 409，審查 R3）
                try { setup = await calculator.SetupAsync(target, ct); }
                catch (AllocationIndexIncompleteException) { continue; }
                if (setup is null) continue;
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

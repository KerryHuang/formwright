using System.Globalization;
using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Behaviors;
using DynamicModules.Application.Common.Visibility;
using DynamicModules.Application.Dynamic.EventService;
using DynamicModules.Application.Dynamic.RecordService;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Modules;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Domain.ValueObjects;

namespace DynamicModules.Application.Dynamic.AllocationService;

/// <summary>
/// 佔用不鎖來源時的來源守衛（s4p3 K-10、U-46，設計 §7.4）：佔用效果寫 <c>locksSource: false</c> 時來源不會變成已記帳，
/// 改了佔用維度或刪了列，佔用帳上的量會一直佔著沒人釋放（佔用帳不算下游，追溯守衛擋不到）。
/// 所以本次寫入之後，來源列（有 each 時是明細列，否則是來源記錄）在佔用帳上還有未釋放的量時：
/// 對應佔用維度的來源欄位不能改、列不能刪，整筆 409 <see cref="MessageText.AllocationSourceInUse"/>。數量、說明等其他欄位照常可改。
/// 「還有未釋放的量」依維度分組看淨額（D-88）：改維度時只擋和這一列現在的維度不同的組——同一次存檔改了維度又觸發佔用，
/// 事件先以新維度佔用（Order 8 在前），那是正常的佔用；刪列時任何一組有量就擋。不同維度的正負不相抵。
/// 來源欄位在列的上層（表頭，或子表所屬的明細列）時，改那個欄位等於改了底下每一列的維度，任何一列還有未釋放的量就擋（D-84）。
/// 每個維度都追得回一個來源欄位由 EventValidator 保證（追不回的宣告不能存）。
/// 掛在寫入日誌上，所以一般 API、批次、匯入、MCP、事件效果、明細同步都經過這裡。
/// 只看 locksSource: false 的 claim（含停用的事件，事實優先）；鎖來源的佔用由事實鎖與變更調和處理（D-72）。
/// 佔用帳只在真的要判斷時才讀：定義失效或索引缺漏時，只有改維度、刪列的寫入 409，其他寫入照常（D-85）。
/// 操作者看不到這一列、或看不到被改的來源欄位時回通用的 409（vg1 設計 §7.1）；看得到時數量仍只給看得到這個量的人（D-86），
/// 見 <see cref="QtyVisibleAsync"/>。守衛照完整資料判斷，不因看不到就放行。
/// 套件的 <see cref="EventEffect.InUseHint"/> 接在核心訊息後面（寫做得到的步驟）。只讀不寫。
/// </summary>
public class AllocationSourceInUseStage(
    IWriteJournal journal, IEventRepository events, IModuleRepository modules, IRecordRepository records, ITraceTotalRepository traceTotals,
    ILedgerRepository ledgers, AvailabilityCalculator availability, IRecordGate gate, IUnitOfWork uow)
    : IWriteStage
{
    public int Order => 9;

    /// <summary>
    /// 一組受守衛的佔用：來源列模組、來源表頭模組、佔用帳、佔用帳上指向來源列的鍵欄位、維度的來源欄位（依所在模組：來源列、所屬明細列或表頭）、
    /// 每個 claim 的寫入設定（算這一列現在的維度用）、來源列往上每一層的明細參照欄位（由近到遠）、套件提示。
    /// </summary>
    private sealed record Guarded(Module Line, Module Header, Module Allocation, long KeyFieldId, Dictionary<long, List<Field>> Sources,
        List<List<EventSet>> Claims, IReadOnlyList<(long DetailFieldId, long ParentModuleId)> Parents, I18nText? Hint);

    public async Task<ServiceResult?> RunAsync(CancellationToken ct)
    {
        var entries = JournalView.Merge(journal.Entries).Where(e => e.Kind == JournalKind.Modified && e.BeforeValues is not null && !e.BeforeDeleted).ToList();
        if (entries.Count == 0) return null;
        var guards = await GuardsAsync(ct);
        if (guards.Count == 0) return null;
        try
        {
            var flushed = false;
            foreach (var entry in entries)
            {
                var before = RecordValueProcessor.Parse(entry.BeforeValues!);
                var after = RecordValueProcessor.Parse(entry.AfterValues);
                foreach (var g in guards)
                {
                    // 上層記錄刪除時底下的列會各自進日誌，由列那一筆判斷
                    var deleted = entry.AfterDeleted && entry.ModuleId == g.Line.Id;
                    var changed = entry.AfterDeleted ? null : ChangedDimension(g.Sources.GetValueOrDefault(entry.ModuleId) ?? [], before, after);
                    if (!deleted && changed is null) continue;
                    if (await availability.SetupAsync(g.Allocation, ct) is not { } setup) continue;
                    if (!flushed)
                    {
                        await uow.CommitAsync(ct);   // 先刷進資料庫，佔用帳的加總才看得到本次請求的釋放（比照 CheckStage）
                        flushed = true;
                    }
                    foreach (var rowId in await RowsOfAsync(g, entry, ct))
                    {
                        var values = before;
                        if (rowId != entry.RecordId)
                        {
                            // 已刪除的列不擋上層（#565）：同一次一起刪的列有自己的刪除紀錄，由那一筆判斷並回「還有佔用」
                            if (await records.GetAsync(rowId, ct) is not { DeleteFlag: false } row) continue;
                            values = RecordValueProcessor.Parse(row.ValuesJson);
                        }
                        var groups = await OutstandingAsync(g, setup, rowId, ct);
                        if (groups.Count > 0 && !deleted)
                        {
                            var current = await CurrentDimensionsAsync(g, setup, rowId, ct);
                            groups = groups.Where(x => !current.Any(c => c.SequenceEqual(x.Dims))).ToList();
                        }
                        if (groups.Count == 0) continue;
                        var outstanding = groups.Sum(x => x.Qty);
                        return await ConflictAsync(g, setup, entry, rowId, values, changed, outstanding, ct);
                    }
                }
            }
        }
        catch (AllocationIndexIncompleteException e) { return e.ToResult(); }
        return null;
    }

    /// <summary>
    /// 全部不鎖來源的佔用。維度直接讀佔用帳的宣告，不驗它現在算不算得出來：定義失效不能連累用不到它的寫入。
    /// 同一佔用帳、同一鍵欄位的多個 claim（不同觸發時機的佔用事件）合成一組：來源欄位聯集，提示取第一個有寫的。
    /// </summary>
    private async Task<List<Guarded>> GuardsAsync(CancellationToken ct)
    {
        var claims = (await events.ListAsync(ct))
            .SelectMany(ev => ev.Definition.Effects.Where(fx => fx.Kind == EventEffect.ClaimKind && !fx.FactLocksSource && fx.KeyFieldId is not null)
                .Select(fx => (Event: ev, Effect: fx)))
            .OrderBy(x => x.Event.Key, StringComparer.Ordinal).ThenBy(x => x.Effect.Code, StringComparer.Ordinal).ToList();
        var guards = new List<Guarded>();
        foreach (var (ev, fx) in claims)
        {
            if (await modules.GetByIdAsync(ev.SourceModuleId, includeChildren: true, ct) is not { } header) continue;
            var line = string.IsNullOrEmpty(fx.Each) ? header : await modules.GetByKeyAsync(fx.Each, includeChildren: true, ct);
            if (line is null || await modules.GetByKeyAsync(fx.TargetModuleKey!, includeChildren: true, ct) is not { } target) continue;
            if ((await ledgers.GetByModuleAsync(target.Id, ct))?.Definition.Allocation is not { } allocation) continue;

            var parents = new List<(long DetailFieldId, long ParentModuleId)>();
            var levels = new List<Module> { line };
            while (levels[^1].Id != header.Id && ModuleRelations.DetailFieldOf(levels[^1]) is { } link
                   && await modules.GetByKeyAsync(link.Config.RefTarget!.Key, includeChildren: true, ct) is { } parent && levels.All(m => m.Id != parent.Id))
            {
                parents.Add((link.Id, parent.Id));
                levels.Add(parent);
            }

            var g = guards.FirstOrDefault(x => x.Allocation.Id == target.Id && x.KeyFieldId == fx.KeyFieldId && x.Line.Id == line.Id && x.Header.Id == header.Id);
            if (g is null) guards.Add(g = new Guarded(line, header, target, fx.KeyFieldId!.Value, [], [], parents, fx.InUseHint));
            else if (g.Hint is null && fx.InUseHint is not null) guards[guards.IndexOf(g)] = g = g with { Hint = fx.InUseHint };
            g.Claims.Add(fx.Set ?? []);
            foreach (var from in (fx.Set ?? []).Where(s => allocation.Dims.Contains(s.To)).Select(s => s.From).OfType<EventFrom>().Where(f => f is { Row: false, As: null }))
                if (SourceOf(from, from.Side == "header" ? header : line, levels) is var (moduleId, field))
                {
                    if (!g.Sources.TryGetValue(moduleId, out var fields)) g.Sources[moduleId] = fields = [];
                    if (fields.All(f => f.Id != field.Id)) fields.Add(field);
                }
        }
        return guards;
    }

    /// <summary>
    /// 維度的來源欄位在哪個模組的哪個欄位：直接讀就是那個欄位；經一般參照讀一層時守那個參照欄位；
    /// 經明細參照讀上層（子表取所屬明細列的值）時，會變的是上層記錄的欄位。
    /// </summary>
    private static (long ModuleId, Field Field)? SourceOf(EventFrom from, Module side, IReadOnlyList<Module> levels)
    {
        static Field? Find(Module m, long id) => m.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Id == id);
        if (from.ViaFieldId is not { } viaId) return Find(side, from.FieldId) is { } own ? (side.Id, own) : null;
        if (Find(side, viaId) is not { } via) return null;
        return via.Config.Relation == ReferenceRelation.Detail && levels.FirstOrDefault(m => m.Key == via.Config.RefTarget?.Key) is { } parent
               && Find(parent, from.FieldId) is { } inherited
            ? (parent.Id, inherited) : (side.Id, via);
    }

    /// <summary>這次改到的記錄底下的來源列：改的是列本身就是它，改的是上層就逐層往下找（依 Id 排序）。</summary>
    private async Task<IReadOnlyList<long>> RowsOfAsync(Guarded g, JournalEntry entry, CancellationToken ct)
    {
        if (entry.ModuleId == g.Line.Id) return [entry.RecordId];
        var level = g.Parents.ToList().FindIndex(p => p.ParentModuleId == entry.ModuleId);
        var ids = new List<long> { entry.RecordId };
        for (var i = level; i >= 0; i--)
        {
            var next = new List<long>();
            foreach (var id in ids) next.AddRange(await records.ListDetailRowIdsAsync(g.Parents[i].DetailFieldId, id.ToString(CultureInfo.InvariantCulture), ct));
            ids = next;
        }
        ids.Sort();
        return level < 0 ? [] : ids;
    }

    /// <summary>佔用帳上指向這一列、依維度分組還有未釋放量（淨額大於 0）的組；索引不完整丟例外（fail closed，不當成沒有佔用）。</summary>
    private async Task<List<(IReadOnlyList<string?> Dims, decimal Qty)>> OutstandingAsync(Guarded g, AllocationSetup setup, long key, CancellationToken ct)
    {
        var rows = await records.SumBalanceAsync(new BalanceSumQuery(g.Allocation.Id, setup.AllocQty.Id, [g.KeyFieldId, .. setup.AllocDims.Select(f => f.Id)],
            [key.ToString(CultureInfo.InvariantCulture)], []), ct);
        if (rows.Any(r => r.MissingScaled > 0)) throw new AllocationIndexIncompleteException();
        return rows.Select(r => (Dims: (IReadOnlyList<string?>)r.Keys.Skip(1).ToList(), Qty: AvailabilityCalculator.Scaled(r.ScaledSum, setup.AllocQty)))
            .Where(x => x.Qty > 0).ToList();
    }

    /// <summary>
    /// 這一列現在（本次寫入之後）各個 claim 會佔的維度，取值和佔用效果一致（列、表頭、經參照讀一層、固定值；沒寫的維度是空白）。
    /// 讀不到列或表頭、或存著的宣告不是這幾種來源時算不出來，丟例外走 409（D-85），不當成對得上。
    /// </summary>
    private async Task<List<List<string?>>> CurrentDimensionsAsync(Guarded g, AllocationSetup setup, long rowId, CancellationToken ct)
    {
        async Task<IReadOnlyDictionary<string, JsonElement?>> ValuesAsync(long id) =>
            await records.GetAsync(id, ct) is { DeleteFlag: false } r ? RecordValueProcessor.Parse(r.ValuesJson) : throw AllocationIndexIncompleteException.Broken();
        var line = await ValuesAsync(rowId);
        var header = line;
        if ((g.Parents.Count == 0 ? g.Line.Id : g.Parents[^1].ParentModuleId) != g.Header.Id) throw AllocationIndexIncompleteException.Broken();
        foreach (var (detailFieldId, _) in g.Parents)
            header = await ValuesAsync(EffectApplier.ReferenceId(header.GetValueOrDefault($"f_{detailFieldId}")) ?? throw AllocationIndexIncompleteException.Broken());

        async Task<JsonElement?> ReadAsync(EventSet set)
        {
            if (set is { From: null, Formula: null, Lookup: null, Chain: null }) return set.Const;
            if (set.From is not { Row: false, As: null } from) throw AllocationIndexIncompleteException.Broken();
            var (module, values) = from.Side == "line" ? (g.Line, line) : (g.Header, header);
            if (from.ViaFieldId is { } via) values = await EffectApplier.ReadViaAsync(modules, records, module, values, via, ct);
            return values?.GetValueOrDefault($"f_{from.FieldId}");
        }
        var result = new List<List<string?>>();
        foreach (var claim in g.Claims)
        {
            var dims = new List<string?>();
            foreach (var dim in setup.AllocDims)
                dims.Add(claim.LastOrDefault(s => s.To == dim.Id) is { } set ? EffectApplier.ReferenceId(await ReadAsync(set))?.ToString(CultureInfo.InvariantCulture) : null);
            result.Add(dims);
        }
        return result;
    }

    private async Task<ServiceResult> ConflictAsync(Guarded g, AllocationSetup setup, JournalEntry entry, long rowId,
        IReadOnlyDictionary<string, JsonElement?> values, Field? changed, decimal outstanding, CancellationToken ct)
    {
        // 刪列時這一列剛軟刪；被改的欄位可能在列的上層，看那一層的欄位可見性
        if (await gate.SeeForMessageAsync(g.Line, new Record { Id = rowId, ModuleId = g.Line.Id }, ct, includeDeleted: changed is null) is not { } row
            || (changed is not null && !await SourceVisibleAsync(g, entry.ModuleId, changed, row, ct))) return HiddenReason.Conflict();
        // 列次：明細依表頭編號（看得到時），沒有或看不到時用列 Id；不是明細時不寫列次
        var line = g.Line.Id != g.Header.Id
            ? MessageRef.Of(MessageText.AllocationSourceRow, RecordAutoNumbers.LineNoOf(g.Line, row)) : MessageRef.Literal("");
        var qty = await QtyVisibleAsync(g, setup, row, values, outstanding, ct) ? outstanding.ToString("0.############", CultureInfo.InvariantCulture) : null;
        var core = (changed, qty) switch
        {
            (null, null) => MessageRef.Of(MessageText.AllocationSourceInUseDeleteHidden, line),
            (null, { } q) => MessageRef.Of(MessageText.AllocationSourceInUseDelete, line, q),
            ({ } f, null) => MessageRef.Of(MessageText.AllocationSourceInUseHidden, line, f.LabelI18n),
            ({ } f, { } q) => MessageRef.Of(MessageText.AllocationSourceInUse, line, q, f.LabelI18n),
        };
        return ServiceResult.Conflict(g.Hint is { } hint ? MessageRef.Of(MessageText.AllocationSourceHint, core, hint) : core, MessageText.AllocationSourceInUse);
    }

    /// <summary>被改的來源欄位操作者看不看得到：在列上看這一列，在上層（表頭、所屬明細列）看那個模組。</summary>
    private async Task<bool> SourceVisibleAsync(Guarded g, long moduleId, Field changed, VisibleRecord row, CancellationToken ct) =>
        moduleId == g.Line.Id ? row.CanSee(changed)
            : await modules.GetByIdAsync(moduleId, includeChildren: true, ct) is { } upper
              && await gate.OpenForMessageAsync(upper, ct) is { } view && view.CanSee(changed);

    /// <summary>
    /// 這個量讀者本來就看得到才寫進訊息，兩條路擇一：
    /// 自己加總得出來——佔用帳可讀、範圍全部，數量、維度與指向來源列的鍵都沒隱藏（和可用量查詢 AvailabilityQueries 同一判準）；
    /// 或列上加總這本佔用帳的履約欄位看得到，而且現在就是這個數字（加總次數量、還有別的來源時可能不同）。
    /// </summary>
    private async Task<bool> QtyVisibleAsync(Guarded g, AllocationSetup setup, VisibleRecord row,
        IReadOnlyDictionary<string, JsonElement?> values, decimal outstanding, CancellationToken ct)
    {
        var key = g.Allocation.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Id == g.KeyFieldId);
        if (key is not null && await gate.OpenForMessageAsync(g.Allocation, ct) is { Unrestricted: true } ledger
            && setup.AllocDims.Append(setup.AllocQty).Append(key).All(ledger.CanSee)) return true;
        var totals = (await traceTotals.ListSourcesAsync(ct))
            .Where(s => s.SourceModuleId == g.Allocation.Id && s.TargetModuleId == g.Line.Id && s.TraceFieldId == g.KeyFieldId).Select(s => s.TargetFieldId).ToHashSet();
        return g.Line.Blocks.SelectMany(b => b.Fields).Any(f => totals.Contains(f.Id) && row.CanSee(f)
            && values.GetValueOrDefault(f.Key) is { ValueKind: JsonValueKind.Number } v && v.TryGetDecimal(out var shown) && shown == outstanding);
    }

    /// <summary>第一個值有變的來源欄位；和事實鎖同一把尺（<see cref="EventFactLock.Same"/>：數字比數值、空與沒有相同、文字比內容），不比 JSON 原文。</summary>
    public static Field? ChangedDimension(IEnumerable<Field> fields, IReadOnlyDictionary<string, JsonElement?> before, IReadOnlyDictionary<string, JsonElement?> after) =>
        fields.FirstOrDefault(f => !EventFactLock.Same(before.GetValueOrDefault(f.Key), after.GetValueOrDefault(f.Key)));
}

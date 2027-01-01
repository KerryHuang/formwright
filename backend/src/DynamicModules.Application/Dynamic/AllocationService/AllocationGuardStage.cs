using System.Globalization;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Behaviors;
using DynamicModules.Application.Common.Localization;
using DynamicModules.Application.Common.Visibility;
using DynamicModules.Application.Dynamic.EventService;
using DynamicModules.Application.Dynamic.RecordService;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;

namespace DynamicModules.Application.Dynamic.AllocationService;

/// <summary>
/// 佔用守衛（s2g4 C-06，Order 12：事件、履約、檢查之後）：這次寫入讓某本餘額分錄的某組維度數量變少，寫完後那組的可用量（餘額－佔用）小於 0，
/// 代表用掉了其他單據已佔用的量。佔用設定的守衛等級 warn → 409 等使用者確認（鍵 <c>allocation:&lt;佔用模組&gt;</c>），block → 409 不能執行。
/// 佔用自己被釋放（例：同一次寫入扣減餘額時也釋放了這筆來源自己的佔用）時可用量不變，不會觸發。
/// </summary>
public sealed class AllocationGuardStage(
    IWriteJournal journal, IUnitOfWork uow, ILedgerRepository ledgers, IRecordGate gate,
    AvailabilityCalculator availability, WriteAcknowledgement acknowledgement, IMessageCatalog messages, RequestLocale requestLocale)
    : IWriteStage
{
    public int Order => 12;

    public async Task<ServiceResult?> RunAsync(CancellationToken ct)
    {
        var merged = JournalView.Merge(journal.Entries);
        if (merged.Count == 0) return null;
        var warnings = new List<WriteWarning>();
        var blocked = new List<string>();
        var flushed = false;
        foreach (var byModule in merged.GroupBy(e => e.ModuleId))
        {
            if ((await ledgers.GetByModuleAsync(byModule.Key, ct))?.Definition.Balance is null) continue;
            List<AllocationSetup> setups;
            try { setups = await availability.SetupsOfBalanceAsync(byModule.Key, ct); }
            catch (AllocationIndexIncompleteException e) { return e.ToResult(); }
            if (setups.Count == 0) continue;
            // 可用量已合計佔這本餘額的所有佔用帳（D-61，審查 R4）：只算一次；任一本帳的守衛是 block 就擋。
            // 分組與計算深度取維度最多的那本（s2g5 審查 R6）：LevelsAsync 逐層合計各本帳，深層的可用量才不會被淺層的總量蓋過；
            // 確認鍵沿用第一本帳，維持既有的確認流程
            {
                var setup = setups.OrderByDescending(x => x.AllocDims.Count).First();
                var groups = new Dictionary<string, List<string?>>();
                foreach (var e in byModule)
                {
                    var after = e.AfterDeleted ? null : RecordValueProcessor.Parse(e.AfterValues);
                    var before = e.BeforeValues is null || e.BeforeDeleted ? null : RecordValueProcessor.Parse(e.BeforeValues);
                    var delta = (Number(after, setup.BalanceQty) ?? 0) - (Number(before, setup.BalanceQty) ?? 0);
                    if (delta >= 0) continue;
                    var source = after ?? before!;
                    var dims = setup.BalanceDims.Take(setup.AllocDims.Count).Select(f => EffectApplier.ReferenceId(source.GetValueOrDefault(f.Key))?.ToString(CultureInfo.InvariantCulture)).ToList();
                    if (dims[0] is not null) groups.TryAdd(DynamicModules.Domain.Conversions.ConversionGrouping.TupleKey(dims), dims);
                }
                if (groups.Count == 0) continue;
                if (!flushed) { await uow.CommitAsync(ct); flushed = true; }
                var lacking = new List<(List<string?> Dims, decimal Qty)>();
                foreach (var dims in groups.Values)
                {
                    decimal? available;
                    try { available = await availability.AvailableAsync(setup, dims, ct); }
                    catch (AllocationIndexIncompleteException e) { return e.ToResult(); }
                    if (available is < 0) lacking.Add((dims, -available.Value));
                }
                if (lacking.Count == 0) continue;
                var text = string.Join(Text(MessageText.ListSeparator), await DescribeAsync(setup, lacking, ct));
                if (setups.Any(x => x.Def.Guard.Severity == LedgerGuard.Block)) blocked.Add(text);
                else warnings.Add(new WriteWarning(WriteWarnings.AllocationPrefix + setups[0].Allocation.Key, Text(MessageText.AllocationGuardWarning, text)));
            }
        }
        if (blocked.Count > 0)
            return ServiceResult.Conflict(MessageRef.Of(MessageText.AllocationGuardBlocked, MessageRef.Literal(string.Join(Text(MessageText.ListSeparator), blocked))),
                MessageText.AllocationGuardBlocked);
        return WriteWarnings.Unacknowledged(warnings, acknowledgement,
            MessageRef.Literal(string.Join(" ", warnings.Select(w => w.Message))), MessageText.AllocationGuardWarning);
    }

    /// <summary>
    /// 「第一維度（其餘維度） 數量 單位」：維度用記錄標題，單位取第一個維度記錄上的單位參照。
    /// 守衛照真實值擋；操作者看不到的維度只說「其他記錄」，看不到單位就不帶單位（vg1 U4）。標題一批查，不逐組查。
    /// </summary>
    private async Task<List<string>> DescribeAsync(AllocationSetup setup, IReadOnlyList<(List<string?> Dims, decimal Qty)> lacking, CancellationToken ct)
    {
        var groups = lacking.Select(l => (Ids: l.Dims.Where(d => d is not null).Select(d => long.Parse(d!, CultureInfo.InvariantCulture)).ToList(), l.Qty)).ToList();
        var seen = await gate.FindManyForMessageAsync(groups.SelectMany(g => g.Ids).ToHashSet(), ct);
        long? UnitOf(long id) => setup.BalanceDef.UnitFieldId is { } unitField && seen.GetValueOrDefault(id) is { } first
            ? EffectApplier.ReferenceId(first.VisibleValues.GetValueOrDefault($"f_{unitField}")) : null;
        var unitIds = groups.Select(g => UnitOf(g.Ids[0])).OfType<long>().ToHashSet();
        var units = unitIds.Count == 0 ? new Dictionary<long, VisibleRecord>() : await gate.FindManyForMessageAsync(unitIds, ct);
        return groups.Select(g =>
        {
            var titles = g.Ids.Select(id => seen.GetValueOrDefault(id)?.Title is { Length: > 0 } title ? title : Text(MessageText.ReferenceOtherRecords)).ToList();
            var where = titles.Count == 1 ? titles[0] : Text(MessageText.AllocationWithin, titles[0], string.Join(Text(MessageText.ListSeparator), titles.Skip(1)));
            var unit = UnitOf(g.Ids[0]) is { } unitId ? units.GetValueOrDefault(unitId)?.Title ?? "" : "";
            return Text(MessageText.AllocationQuantity, where, (g.Qty.ToString("0.############", CultureInfo.InvariantCulture) + " " + unit).Trim());
        }).ToList();
    }

    private string Text(string key, params object[] args) => messages.Get(requestLocale.Current, key, args);

    private static decimal? Number(IReadOnlyDictionary<string, System.Text.Json.JsonElement?>? values, Field f) =>
        values?.GetValueOrDefault(f.Key) is { ValueKind: System.Text.Json.JsonValueKind.Number } n ? n.GetDecimal() : null;
}

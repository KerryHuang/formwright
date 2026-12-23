using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Behaviors;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Dynamic.ConversionService.Commands.ConvertRecord;
using DynamicModules.Application.Dynamic.RecordService;
using DynamicModules.Application.Dynamic.RecordService.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Modules;
using DynamicModules.Domain.Repositories.Dynamic;

namespace DynamicModules.Application.Dynamic.ConversionService;

/// <summary>
/// 寫入後重驗轉換數量上限（pb1 設計 D-02、D-06、D-07、D-08、TD-03；超轉容許設計 D-02、D-06、D-07）：對本次寫入影響到的每個來源明細列，
/// 算寫入前、後的已轉量、來源數量與有效容許比例（<see cref="TolerancePercent.Of"/>，s2f §8.4 前後各用自己的比例）；
/// 不符 <see cref="ConversionTolerance.Allows"/>（寫入後超過上限，而且這次讓情況變糟：已轉量變多或上限變小）才整筆 409。
/// 看所有轉換（含停用、整合暫停的），不看開關（事實優先）。寫入後已轉量走 <see cref="ConversionLedger.ConvertedForLinesAsync"/>，
/// 和轉換時的剩餘量同一條路徑；寫入前已轉量由它扣掉日誌裡受影響目標列的寫入後貢獻、加回寫入前貢獻，不另查歷史。
/// 互斥：SQLite 由 WriteGate（BEGIN IMMEDIATE）、PostgreSQL 由閘門加全庫 advisory lock 序列化所有寫入交易（TD-04），這裡只在同一交易、寫完之後求值。
/// 只讀不寫，不依賴同層（Order 9）其他階段的結果。
/// </summary>
public class ConversionQuantityStage(
    IWriteJournal journal, IConversionRepository conversions, IModuleRepository modules, IRecordRepository records,
    IDynamicAccessGuard guard, IUnitOfWork uow, ConversionLedger ledger, TraceService.FulfillsOffset fulfills)
    : IWriteStage
{
    public int Order => 9;

    private sealed record Snapshot(IReadOnlyDictionary<string, JsonElement?> Values, bool Deleted);

    /// <summary>一筆記錄的寫入前（null：本次新增）與寫入後狀態。</summary>
    private sealed record State(Snapshot? Before, Snapshot? After);

    public async Task<ServiceResult?> RunAsync(CancellationToken ct)
    {
        var merged = JournalView.Merge(journal.Entries);
        if (merged.Count == 0) return null;
        var all = await conversions.ListAsync(ct);
        if (all.Count == 0) return null;

        // 本次寫入碰到的模組代號（只在有轉換時才查）
        var touchedKeys = new Dictionary<long, string>();
        foreach (var id in merged.Select(e => e.ModuleId).Distinct())
            if (await modules.GetByIdAsync(id, includeChildren: false, ct) is { } m) touchedKeys[id] = m.Key;
        var keys = touchedKeys.Values.ToHashSet(StringComparer.Ordinal);
        var flushed = false;
        foreach (var conversion in all.OrderBy(c => c.Key, StringComparer.Ordinal))
        {
            var lines = conversion.Definition.Lines;
            // K-09：只在轉換當下限制的轉換，存檔時不再驗這條轉換的明細數量（轉換執行端照舊扣剩餘量；履約上下限與檢查不受影響）
            if (lines is { LimitsOnSave: false }) continue;
            var touched = touchedKeys.ContainsKey(conversion.TargetModuleId)
                          || (lines is not null && (keys.Contains(lines.TargetModuleKey) || keys.Contains(lines.SourceModuleKey)));
            // fulfills（s2e §4.5）：本次只寫了該履約欄位的其他來源（另一個積木包的來源記錄）時，轉換的模組都沒碰到，仍要檢查
            if (!touched && lines is { FulfillsFieldId: not null } && await modules.GetByKeyAsync(lines.SourceModuleKey, includeChildren: false, ct) is { } source)
                touched = (await fulfills.GrownAsync(conversion, source.Id, ct)).Any();
            if (!touched) continue;
            if (!flushed)
            {
                await uow.CommitAsync(ct);   // 先把本次請求的變更刷進資料庫，帳本查詢才看得到（比照 CheckStage）
                flushed = true;
            }
            var failure = lines is null
                ? await CheckHeaderConversionAsync(conversion, merged, ct)
                : await CheckLinesAsync(conversion, lines, merged, ct);
            if (failure is not null) return failure;
        }
        return null;
    }

    /// <summary>D-07：表頭轉換的目標從取消類轉回、或還原，同一來源已有另一張佔量的目標 → 409「這張單據已經轉換過了」。</summary>
    private async Task<ServiceResult?> CheckHeaderConversionAsync(Conversion conversion, IReadOnlyList<JournalEntry> merged, CancellationToken ct)
    {
        var target = await modules.GetByIdAsync(conversion.TargetModuleId, includeChildren: true, ct);
        if (target is null) return null;
        var traceKey = $"f_{conversion.Definition.Header.SourceFieldId}";
        foreach (var entry in merged.Where(e => e.ModuleId == target.Id && e.Kind == JournalKind.Modified && e.BeforeValues is not null))
        {
            var before = RecordValueProcessor.Parse(entry.BeforeValues!);
            var after = RecordValueProcessor.Parse(entry.AfterValues);
            if (!Occupies(target, before, entry.BeforeDeleted) && Occupies(target, after, entry.AfterDeleted)
                && ConversionLedger.NumberOf(after, traceKey) is { } sourceId
                && (await ledger.ActiveTargetsOfAsync(conversion, target, (long)sourceId, ct)).Any(r => r.Id != entry.RecordId))
                return ServiceResult.Conflict(ConvertRecordHandler.AlreadyConverted);
        }
        return null;
    }

    private async Task<ServiceResult?> CheckLinesAsync(Conversion conversion, ConversionLines lines, IReadOnlyList<JournalEntry> merged, CancellationToken ct)
    {
        var target = await modules.GetByIdAsync(conversion.TargetModuleId, includeChildren: true, ct);
        var targetLine = await modules.GetByKeyAsync(lines.TargetModuleKey, includeChildren: true, ct);
        var sourceLine = await modules.GetByKeyAsync(lines.SourceModuleKey, includeChildren: true, ct);
        if (target is null || targetLine is null || sourceLine is null
            || ModuleRelations.DetailFieldOf(targetLine) is not { } targetParent
            || ModuleRelations.DetailFieldOf(sourceLine) is not { } sourceParent) return null;

        if (sourceLine.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Id == lines.Quantity.From) is not { } sourceQtyField) return null;
        var fromKey = $"f_{lines.SourceLineFieldId}";
        var qtyKey = $"f_{lines.Quantity.To}";
        var sourceQtyKey = $"f_{lines.Quantity.From}";
        var headerTraceKey = $"f_{conversion.Definition.Header.SourceFieldId}";
        // 明細追溯（lineTrace）的帳本不比對表頭追溯（TD-05），貢獻也照同一條件算
        var lineTrace = ConversionLedger.IsLineTrace(conversion, targetLine);

        // 1. 受影響的目標列：日誌裡的目標明細，加上取消類歸屬、刪除、來源追溯有變化的目標表頭底下（資料庫目前）的所有明細；依列 Id 去重，日誌優先
        var rows = new Dictionary<long, State>();
        foreach (var e in merged.Where(e => e.ModuleId == targetLine.Id)) rows[e.RecordId] = StateOf(e);
        var headers = new Dictionary<long, State>();
        foreach (var e in merged.Where(e => e.ModuleId == target.Id))
        {
            var state = StateOf(e);
            headers[e.RecordId] = state;
            if (state.Before is not { } b || state.After is not { } a) continue;   // 新增的表頭：它的明細本身就在日誌裡
            if (Occupies(target, b.Values, b.Deleted) == Occupies(target, a.Values, a.Deleted)
                && ConversionLedger.NumberOf(b.Values, headerTraceKey) == ConversionLedger.NumberOf(a.Values, headerTraceKey)) continue;
            foreach (var row in await records.ListByRefAsync(targetParent.Id, e.RecordId.ToString(), ct))
                rows.TryAdd(row.Id, Current(row));
        }

        // 2. 受影響的來源列：目標列寫入前後的追溯值，加上本次數量變小的來源明細
        var sourceEntries = merged.Where(e => e.ModuleId == sourceLine.Id).ToDictionary(e => e.RecordId);
        var affected = new SortedSet<long>();
        foreach (var state in rows.Values)
            foreach (var snap in new[] { state.Before, state.After })
                if (snap is not null && ConversionLedger.NumberOf(snap.Values, fromKey) is { } from) affected.Add((long)from);
        // 逐列容許比例（s2f §8.4）：比例調低的來源明細也要檢查
        foreach (var (id, e) in sourceEntries)
        {
            if (e.BeforeValues is null || e.AfterDeleted) continue;
            var afterValues = RecordValueProcessor.Parse(e.AfterValues);
            var beforeValues = RecordValueProcessor.Parse(e.BeforeValues);
            if (Qty(afterValues, sourceQtyKey) < Qty(beforeValues, sourceQtyKey)
                || (TolerancePercent.Of(sourceQtyField, afterValues, lines.TolerancePercent) ?? 0) < (TolerancePercent.Of(sourceQtyField, beforeValues, lines.TolerancePercent) ?? 0))
                affected.Add(id);
        }
        // fulfills（s2e §4.5）：履約欄位的基準量或其他來源合計變大的來源列也要檢查
        foreach (var id in await fulfills.GrownAsync(conversion, sourceLine.Id, ct)) affected.Add(id);
        if (affected.Count == 0) return null;
        var (offsets, broken) = await fulfills.ChangeAsync(conversion, affected, ct);
        if (broken is not null) return TraceService.TraceTotalMessages.DependencyBroken(broken);

        // 3. 寫入後已轉量走帳本；寫入前 ＝ 寫入後 − Σ受影響列的寫入後貢獻 ＋ Σ寫入前貢獻
        var after = await ledger.ConvertedForLinesAsync(conversion, target, targetLine, affected, ct);
        var headerCache = new Dictionary<long, Snapshot?>();
        // 依寫入前、後的追溯值分組：每個來源列只走指到它的目標列（貢獻本來就只算追溯＝該列的，結果不變）
        var rowsByFrom = rows.Values
            .SelectMany(state => new[] { state.Before, state.After }
                .Select(snap => snap is null ? null : ConversionLedger.NumberOf(snap.Values, fromKey))
                .Where(from => from is not null).Select(from => (long)from!.Value).Distinct()
                .Select(from => (From: from, State: state)))
            .ToLookup(x => x.From, x => x.State);
        foreach (var lineId in affected)
        {
            // 來源列已刪除（或不是這個轉換的來源明細）不檢查
            if (sourceEntries.TryGetValue(lineId, out var se) && se.AfterDeleted) continue;
            if (await records.GetAsync(lineId, ct) is not { } line || line.ModuleId != sourceLine.Id) continue;
            var lineValues = RecordValueProcessor.Parse(line.ValuesJson);
            if (ConversionLedger.NumberOf(lineValues, sourceParent.Key) is not { } sourceHeader) continue;

            var afterQty = after.GetValueOrDefault(lineId);
            var beforeQty = afterQty;
            foreach (var state in rowsByFrom[lineId])
            {
                beforeQty -= await ContributionAsync(state.After, false);
                beforeQty += await ContributionAsync(state.Before, true);
            }
            if (offsets?.GetValueOrDefault(lineId) is { } offset)
            {
                afterQty += offset.After;
                beforeQty += offset.Before;
            }
            // 來源數量與有效比例：日誌裡有就取寫入前值，否則寫入前＝寫入後＝目前值（已刷進資料庫）；null 當 0
            var lineBefore = se?.BeforeValues is { } sb ? RecordValueProcessor.Parse(sb) : lineValues;
            var qtyAfter = Qty(lineValues, sourceQtyKey);
            var qtyBefore = Qty(lineBefore, sourceQtyKey);
            var pAfter = TolerancePercent.Of(sourceQtyField, lineValues, lines.TolerancePercent);
            var limitAfter = ConversionTolerance.Limit(qtyAfter, pAfter);
            var limitBefore = ConversionTolerance.Limit(qtyBefore, TolerancePercent.Of(sourceQtyField, lineBefore, lines.TolerancePercent));

            if (ConversionTolerance.Allows(afterQty, beforeQty, limitAfter, limitBefore)) continue;
            if (limitAfter < limitBefore)
                return ServiceResult.Conflict(ConversionMessages.BelowConverted(afterQty, qtyAfter, pAfter));
            return ServiceResult.Conflict(await OverSourceMessageAsync(sourceLine, lines, (long)sourceHeader, line, lineValues, qtyAfter, afterQty, pAfter, ct));

            async Task<decimal> ContributionAsync(Snapshot? row, bool before)
            {
                if (row is null || row.Deleted || ConversionLedger.NumberOf(row.Values, fromKey) != lineId) return 0;
                if (ConversionLedger.NumberOf(row.Values, targetParent.Key) is not { } headerId) return 0;
                var header = await HeaderAsync((long)headerId, before);
                if (header is null || !Occupies(target, header.Values, header.Deleted)
                    || (!lineTrace && ConversionLedger.NumberOf(header.Values, headerTraceKey) != sourceHeader)) return 0;
                return Qty(row.Values, qtyKey);
            }
        }
        return null;

        async Task<Snapshot?> HeaderAsync(long id, bool before)
        {
            if (headers.TryGetValue(id, out var state)) return before ? state.Before : state.After;
            if (!headerCache.TryGetValue(id, out var current))
            {
                var record = await records.GetAsync(id, ct);
                headerCache[id] = current = record is null || record.ModuleId != target.Id ? null : Current(record).After;
            }
            return current;
        }
    }

    /// <summary>
    /// D-08：讀者讀得到來源表頭（Read＋資料範圍）且看得到它的標題欄位（<see cref="RecordResponses.TitleVisibleTo"/>）、
    /// 對來源明細有 Read、看得到來源數量欄位，都成立才帶標題、列次與數量，
    /// 否則用無權版本（fail closed）。列次取明細依表頭編號的自動編號欄位（讀者看得到時），沒有時用列 Id。
    /// </summary>
    private async Task<MessageRef> OverSourceMessageAsync(
        Module sourceLine, ConversionLines lines, long sourceHeaderId, Record line, IReadOnlyDictionary<string, JsonElement?> lineValues,
        decimal sourceQty, decimal converted, decimal? percent, CancellationToken ct)
    {
        if (await RecordReadGate.ReadAsync(sourceHeaderId, records, modules, guard, ct) is not { } seen
            || !seen.Module.TitleVisibleTo(seen.Read))
            return ConversionMessages.OverSourceHidden;
        if ((await guard.AuthorizeDetailAsync(seen.Module, sourceLine, PermissionAction.Read, ct)).Permissions is not { } linePerms)
            return ConversionMessages.OverSourceHidden;
        var fields = sourceLine.Blocks.SelectMany(b => b.Fields).ToList();
        if (fields.FirstOrDefault(f => f.Id == lines.Quantity.From) is not { } qtyField || !linePerms.CanSee(qtyField))
            return ConversionMessages.OverSourceHidden;
        var lineNo = RecordAutoNumbers.LineNoOf(sourceLine, linePerms, line.Id, lineValues);
        return ConversionMessages.OverSource(seen.Record.Title, lineNo, sourceQty, converted, percent);
    }

    /// <summary>佔量：未刪除、不在目標模組狀態機的取消類狀態。</summary>
    private static bool Occupies(Module target, IReadOnlyDictionary<string, JsonElement?> values, bool deleted) =>
        !deleted && !(target.Workflow?.IsCancelled(values) ?? false);

    private static decimal Qty(IReadOnlyDictionary<string, JsonElement?> values, string key) => ConversionLedger.NumberOf(values, key) ?? 0;

    private static State StateOf(JournalEntry e) => new(
        e.BeforeValues is null ? null : new Snapshot(RecordValueProcessor.Parse(e.BeforeValues), e.BeforeDeleted),
        new Snapshot(RecordValueProcessor.Parse(e.AfterValues), e.AfterDeleted));

    private static State Current(Record r)
    {
        var snap = new Snapshot(RecordValueProcessor.Parse(r.ValuesJson), r.DeleteFlag);
        return new State(snap, snap);
    }
}

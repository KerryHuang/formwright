using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Behaviors;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Common.Visibility;
using DynamicModules.Application.Dynamic.ConversionService;
using DynamicModules.Application.Dynamic.RecordService;
using DynamicModules.Application.Dynamic.RecordService.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.FieldTypes;
using DynamicModules.Domain.Modules;
using DynamicModules.Domain.Repositories.Dynamic;

namespace DynamicModules.Application.Dynamic.TraceService;

/// <summary>
/// 履約欄位的寫入階段（s2e 設計 §4.4「重算步驟」，Order 9，與轉換數量階段同層）：向 <see cref="TraceTotalSnapshot"/> 取受影響列的前後值，
/// 處理人工輸入的結果、檢查上下限（max：變多或上限變小時；min：越界才擋，T-19），再以系統身分寫回基準量與欄位值（值相同不寫）。
/// 寫回標成靜默，不觸發事件；事實後盾、簽核後盾豁免履約欄位。目標模組不可寫（擁有者關閉）時只檢查不寫回，重開時整批重算。
/// 寫回不改變任何來源合計（履約欄位不能當合計），所以快照不會過期。
/// 上游唯讀守衛第 5 種（s2g2 U-01）：來源合計變小（例如退回過帳）而被追溯列的單據處於鎖定下游的狀態 → 409 TraceUpstreamLocked；
/// 人工改基準量不在此列（有自己的規則），取消、刪除、改掛由 <see cref="TraceGuardStage"/> 先擋。
/// max 的「上限變小」只看本次寫入時讀得到的值：上限欄位是隨履約回寫重算的公式時，上限因回寫變小不觸發 max（ac2r R-02，T-AR10）。
/// </summary>
public sealed class TraceTotalStage(
    TraceTotalSnapshot snapshot, IRecordRepository records, IModuleRepository modules, IConversionRepository conversions,
    ITraceTotalRepository repo, IWriteJournal journal, IUnitOfWork uow, FieldTypeRegistry registry, IRecordGate gate,
    ICurrentUser user, TraceGraph graph, TraceMessages messages, WorkCalendarService.FormulaEnvSource envs)
    : IWriteStage
{
    /// <summary>履約衍生公式（s2g4 D-51）隨回寫重算；其餘公式不動（已記帳的保留記帳當時的值，§4.7）。</summary>
    private static void RecomputeDerived(Module module, Dictionary<string, JsonElement?> values, Domain.Formulas.FormulaEnv env)
    {
        var derived = Domain.Formulas.FormulaGraph.TraceDerived(module);
        if (derived.Count == 0) return;
        var keep = module.Blocks.SelectMany(b => b.Fields).Where(f => f.Type == FieldType.Formula && !derived.Contains(f.Id)).Select(f => f.Id).ToHashSet();
        RecordValueProcessor.ApplyFormulas(module, values, env, keep: keep);
    }

    public int Order => 9;

    public async Task<ServiceResult?> RunAsync(CancellationToken ct)
    {
        var view = await snapshot.GetAsync(ct);
        if (view.Failure is not null) return view.Failure;
        if (view.Rows.Count == 0) return null;
        var merged = JournalView.Merge(journal.Entries).ToDictionary(e => e.RecordId);
        var percents = await PercentsAsync(ct);

        foreach (var group in view.Rows.GroupBy(r => r.RowId))
        {
            var current = await records.GetAsync(group.Key, ct);
            if (current is null) continue;   // 列已刪除：不檢查、不寫回
            var module = group.First().Module;
            var after = RecordValueProcessor.Parse(current.ValuesJson);
            var before = merged.TryGetValue(group.Key, out var e) ? TraceTotalCalculator.BeforeOf(e)?.Values : after;
            var byField = group.ToDictionary(r => r.Field.Id);
            if (await UpstreamLockedAsync(current, module, group, ct) is { } locked) return locked;
            foreach (var row in group)
            {
                var cfg = row.Field.Config.TraceTotal!;
                if (cfg.MaxFieldId is { } maxId && Field(module, maxId) is { } maxField)
                {
                    var limitAfter = MaxLimit(row, maxField, after, byField, true, percents);
                    var limitBefore = before is null ? limitAfter : MaxLimit(row, maxField, before, byField, false, percents);
                    if ((row.After > row.Before || limitAfter < limitBefore) && row.After > limitAfter)
                        return ServiceResult.Conflict(await MessageAsync(current, module, row, maxField, limitAfter, true, ct));
                }
                if (cfg.MinFieldId is { } minId && Field(module, minId) is { } minField)
                {
                    var lowerAfter = Value(minField, after, byField, true);
                    var lowerBefore = before is null ? 0 : Value(minField, before, byField, false);
                    if (row.After < row.Before && row.Before >= lowerBefore && row.After < lowerAfter)
                        return ServiceResult.Conflict(await MessageAsync(current, module, row, minField, lowerAfter, false, ct));
                }
            }
            if (!module.IsWritable()) continue;   // 目標擁有者關閉：只檢查不寫回（T-9）
            await WriteBackAsync(current, module, group.ToList(), after, ct);
        }
        await uow.CommitAsync(ct);
        return null;
    }

    /// <summary>max 的上限值。有效容許比例（s2f §8.2）：明細上的比例優先，空白退回轉換比例；寫入前後各用自己的。</summary>
    private static decimal MaxLimit(TraceTotalRow row, Field max, IReadOnlyDictionary<string, JsonElement?> values, Dictionary<long, TraceTotalRow> byField,
        bool after, IReadOnlyDictionary<long, decimal?> percents) =>
        ConversionTolerance.Limit(Value(max, values, byField, after), TolerancePercent.Of(max, values, percents.GetValueOrDefault(row.Field.Id)));

    /// <summary>
    /// 升級改了加總來源公式後的上下限（ac2r 設計 §18）：<paramref name="rows"/> 的 Before 是升級前的存值、After 是重算值，用最終設定判斷；
    /// 超出的量比升級前多才擋，原本就超出、沒有變差的放行。升級前沒有上下限的值時以現在的值比較；上下限本身是履約欄位時沒有值就是 0（算出 0 不存）。
    /// </summary>
    internal async Task<MessageRef?> WorsenedBoundAsync(Record record, Module module, IReadOnlyList<TraceTotalRow> rows,
        IReadOnlyDictionary<string, JsonElement?> before, IReadOnlyDictionary<string, JsonElement?> after, IReadOnlyDictionary<long, decimal?> percents, CancellationToken ct)
    {
        var byField = rows.ToDictionary(r => r.Field.Id);
        foreach (var row in rows)
        {
            var cfg = row.Field.Config.TraceTotal!;
            if (cfg.MaxFieldId is { } maxId && Field(module, maxId) is { } max)
            {
                var limit = MaxLimit(row, max, after, byField, true, percents);
                var was = HasBefore(max) ? MaxLimit(row, max, before, byField, false, percents) : limit;
                if (row.After > limit && row.After - limit > row.Before - was) return await MessageAsync(record, module, row, max, limit, true, ct);
            }
            if (cfg.MinFieldId is { } minId && Field(module, minId) is { } min)
            {
                var limit = Value(min, after, byField, true);
                var was = HasBefore(min) ? Value(min, before, byField, false) : limit;
                if (row.After < limit && limit - row.After > was - row.Before) return await MessageAsync(record, module, row, min, limit, false, ct);
            }
        }
        return null;

        bool HasBefore(Field bound) => bound.Config.TraceTotal is not null || before.ContainsKey(bound.Key);
    }

    /// <summary>
    /// 來源合計變小的列，所屬單據鎖定下游時回 409（看表頭寫入前的值；第 5 種上游唯讀守衛）。
    /// 讀者看得到履約欄位與上游的狀態時才寫原因與錯誤代碼，否則是通用 409（vg1 設計 §7.4）。
    /// </summary>
    private async Task<ServiceResult?> UpstreamLockedAsync(Record row, Module module, IEnumerable<TraceTotalRow> rows, CancellationToken ct)
    {
        if (rows.FirstOrDefault(r => r.SumsAfter.Values.Sum() < r.SumsBefore.Values.Sum()) is not { } reduced) return null;
        if (await graph.DocOfAsync(row, module, ct) is not { } doc || doc.Module.Workflow is not { } wf) return null;
        var first = journal.Entries.FirstOrDefault(x => x.RecordId == doc.Record.Id);
        var values = RecordValueProcessor.Parse(first is null ? doc.Record.ValuesJson : first.BeforeValues ?? first.AfterValues);
        if (!wf.LocksDownstream(values)) return null;
        var trace = new TraceDoc(doc.Record, doc.Module, wf.IsCancelled(values));
        return (await gate.SeeForMessageAsync(module, row, ct))?.CanSee(reduced.Field) == true
               && await messages.UpstreamReducedAsync([trace], reduced.Field.LabelI18n, ct) is { } message
            ? ServiceResult.Conflict(message, MessageText.TraceUpstreamLocked)
            : HiddenReason.Conflict();
    }

    /// <summary>寫回基準量與欄位值（靜默）。整批重算（<see cref="TraceTotalRecompute"/>）也用這裡。</summary>
    internal async Task WriteBackAsync(Record record, Module module, IReadOnlyList<TraceTotalRow> rows, Dictionary<string, JsonElement?> values, CancellationToken ct)
    {
        foreach (var row in rows.Where(r => r.HasInput && r.BaseAfter != r.BaseBefore))
        {
            var saved = (await repo.ListBaselinesAsync([record.Id], [row.Field.Id], ct)).FirstOrDefault();
            if (saved is null) repo.AddBaseline(saved = new TraceTotalBaseline { RecordId = record.Id, FieldId = row.Field.Id });
            saved.Qty = row.BaseAfter;
            saved.UpdatedTimeUtc = DateTime.UtcNow;
            saved.UpdatedBy = user.UserId;
        }
        var changed = false;
        foreach (var row in rows)
        {
            // 沒存過值視同 0：新列算出 0 時不寫，免得建立後列的 rowVersion 被靜默改掉、緊接的編輯撞版本
            var stored = ConversionLedger.NumberOf(values, row.Field.Key) ?? 0;
            if (stored == row.After) continue;
            values[row.Field.Key] = JsonSerializer.SerializeToElement(row.After);
            changed = true;
        }
        if (!changed) return;
        await DeriveAsync(module, values, ct);
        record.ValuesJson = RecordValueProcessor.Serialize(values);
        record.RowVersion = Guid.NewGuid().ToString();
        journal.MarkSilent(record);   // 履約寫回不觸發事件（§4.4），但仍列入驗證
        await records.ReplaceIndexAsync(record, RecordIndexer.Build(module, values, registry), ct);
    }

    /// <summary>履約值改了之後，重算同一筆裡由它衍生的公式。</summary>
    internal async Task DeriveAsync(Module module, Dictionary<string, JsonElement?> values, CancellationToken ct) =>
        RecomputeDerived(module, values, await envs.ForAsync(module, ct));

    /// <summary>max 的允許超轉比例：宣告 fulfills 指向本欄位的轉換（含停用的）取最大值；沒有時 0（§4.4「max」）。</summary>
    internal async Task<Dictionary<long, decimal?>> PercentsAsync(CancellationToken ct)
    {
        var result = new Dictionary<long, decimal?>();
        foreach (var c in await conversions.ListAsync(ct))
            if (c.Definition.Lines is { FulfillsFieldId: { } fid } lines)
                result[fid] = Math.Max(result.GetValueOrDefault(fid) ?? 0, lines.TolerancePercent ?? 0);
        return result;
    }

    private static Field? Field(Module m, long id) => m.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Id == id && f.Status == FieldStatus.Active);

    /// <summary>上下限欄位的值；它本身也是履約欄位時用快照算的值。</summary>
    private static decimal Value(Field f, IReadOnlyDictionary<string, JsonElement?> values, Dictionary<long, TraceTotalRow> byField, bool after) =>
        byField.TryGetValue(f.Id, out var r) ? (after ? r.After : r.Before) : ConversionLedger.NumberOf(values, f.Key) ?? 0;

    /// <summary>
    /// 讀者讀得到表頭與這一列（都在資料範圍內）、看得到標題與兩個欄位時帶標題、列次與數字，否則用無權版本（同 pb1 D-08）。
    /// 上限另依容許比例欄位的可見性遮蔽。
    /// </summary>
    private async Task<MessageRef> MessageAsync(Record line, Module lineModule, TraceTotalRow row, Field bound, decimal boundValue, bool max, CancellationToken ct)
    {
        if (await gate.SeeForMessageAsync(lineModule, line, ct) is not { } seen || !seen.CanSee(row.Field) || !seen.CanSee(bound))
            return TraceTotalMessages.BoundHidden;
        var limit = seen.Disclose(boundValue, TolerancePercent.DependsOn(bound, lineModule));
        if (ModuleRelations.DetailFieldOf(lineModule) is not { } parent)
            // 履約欄位在表頭（K-04）；表頭下限還沒有用例，用無權版本
            return max && seen.Title is { } own ? TraceTotalMessages.HeaderOverMax(own, row.Field, row.After, limit) : TraceTotalMessages.BoundHidden;
        if (ConversionLedger.NumberOf(RecordValueProcessor.Parse(line.ValuesJson), parent.Key) is not { } headerId
            || parent.Config.RefTarget is not { } target || await modules.GetByKeyAsync(target.Key, includeChildren: true, ct) is not { } header
            || (await gate.SeeForMessageAsync(header, new Record { Id = (long)headerId, ModuleId = header.Id }, ct))?.Title is not { } title)
            return TraceTotalMessages.BoundHidden;
        var lineNo = RecordAutoNumbers.LineNoOf(lineModule, seen);
        return max
            ? TraceTotalMessages.OverMax(title, lineNo, row.Field, row.After, limit)
            : TraceTotalMessages.BelowMin(title, lineNo, row.Field, row.After, bound, boundValue);
    }
}

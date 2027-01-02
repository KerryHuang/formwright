using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Behaviors;
using DynamicModules.Application.Common.Visibility;
using DynamicModules.Application.Dynamic.RecordService;
using DynamicModules.Application.Dynamic.References;
using DynamicModules.Application.Dynamic.TraceService;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.FieldTypes.Handlers;
using DynamicModules.Domain.Modules;
using DynamicModules.Domain.Repositories.Dynamic;

namespace DynamicModules.Application.Dynamic.ConversionService;

/// <summary>
/// 轉換的表頭一致欄位（s2g2 C-18，header.same，Order 7，事件之前）：只看使用者這次的寫入；事件與系統回寫之後由
/// <see cref="HeaderSameBackstopStage"/> 以完整日誌補驗（審查 M1）。
/// - 目標表頭或目標明細有寫入：目標表頭（非取消類）的上游表頭（表頭追溯欄位指到的、明細追溯列所屬的）逐一比對，
///   一致欄位不等於上游對應的複製來源欄位 → 400 HeaderSameMismatch（含手選追溯列與事後改表頭）。
/// - 來源表頭的複製來源欄位（對應到一致欄位的）改了，而它有未取消的目標表頭 → 409 HeaderSameLocked。
/// 判斷不看操作者權限；下游清單與欄位名稱依權限過濾（<see cref="TraceMessages"/>、<see cref="ErrorAudience"/>）。沒有宣告 same 的轉換時不做任何查詢。
/// </summary>
public class HeaderSameStage(
    IWriteJournal journal, IConversionRepository conversions, IModuleRepository modules, IRecordRepository records, IUnitOfWork uow,
    TraceMessages messages, ErrorAudience audience)
    : IWriteStage
{
    public virtual int Order => 7;

    protected IWriteJournal Journal => journal;

    /// <summary>這一輪要驗的日誌項目（已合併）；空的就不驗。</summary>
    protected virtual IReadOnlyList<JournalEntry> Entries() => JournalView.Merge(journal.Entries.Where(e => e.Seq <= journal.InputSeqEnd));

    public async Task<ServiceResult?> RunAsync(CancellationToken ct)
    {
        var merged = Entries();
        if (merged.Count == 0) return null;
        var declared = (await conversions.ListAsync(ct)).Where(c => c.Definition.Header.Same is { Count: > 0 }).OrderBy(c => c.Key, StringComparer.Ordinal).ToList();
        if (declared.Count == 0) return null;
        await uow.CommitAsync(ct);   // 先把本次請求的變更刷進資料庫，明細查詢才看得到（比照轉換數量階段）
        foreach (var c in declared)
            if (await CheckAsync(c, merged, ct) is { } failure) return failure;
        return null;
    }

    private async Task<ServiceResult?> CheckAsync(Conversion c, IReadOnlyList<JournalEntry> merged, CancellationToken ct)
    {
        var target = await modules.GetByIdAsync(c.TargetModuleId, includeChildren: true, ct);
        var source = await modules.GetByIdAsync(c.SourceModuleId, includeChildren: true, ct);
        if (target is null || source is null) return null;
        var lines = c.Definition.Lines;
        var targetLine = lines is null ? null : await modules.GetByKeyAsync(lines.TargetModuleKey, includeChildren: true, ct);
        var sourceLine = lines is null ? null : await modules.GetByKeyAsync(lines.SourceModuleKey, includeChildren: true, ct);
        var targetParent = targetLine is null ? null : ModuleRelations.DetailFieldOf(targetLine);
        var sourceParent = sourceLine is null ? null : ModuleRelations.DetailFieldOf(sourceLine);
        var pairs = c.Definition.Header.Same!
            .Select(id => (To: Field(target, id), From: c.Definition.Header.Copy.FirstOrDefault(m => m.To == id) is { } m ? Field(source, m.From) : null))
            .Where(p => p.To is not null && p.From is not null).Select(p => (To: p.To!, From: p.From!)).ToList();
        if (pairs.Count == 0) return null;

        // 1. 目標端：本次寫入碰到的目標表頭（含明細所屬的）
        var headerIds = new SortedSet<long>();
        foreach (var e in merged.Where(e => !e.AfterDeleted))
        {
            if (e.ModuleId == target.Id) headerIds.Add(e.RecordId);
            else if (targetLine is not null && targetParent is not null && e.ModuleId == targetLine.Id
                     && ConversionLedger.NumberOf(RecordValueProcessor.Parse(e.AfterValues), targetParent.Key) is { } h) headerIds.Add((long)h);
        }
        foreach (var id in headerIds)
        {
            if (await records.GetAsync(id, ct) is not { DeleteFlag: false } header || header.ModuleId != target.Id) continue;
            var values = RecordValueProcessor.Parse(header.ValuesJson);
            if (target.Workflow?.IsCancelled(values) == true) continue;
            foreach (var up in await UpstreamHeadersAsync(c, header, values, targetLine, targetParent, sourceParent, ct))
            {
                var upValues = RecordValueProcessor.Parse(up.ValuesJson);
                foreach (var (to, from) in pairs)
                    if (!Same(values.GetValueOrDefault(to.Key), upValues.GetValueOrDefault(from.Key)))
                    {
                        var added = merged.Any(e => e.RecordId == id && e.Kind == JournalKind.Added);
                        return await audience.OfOperator(target, added ? null : id).SeesAsync(to, ct)
                            ? ServiceResult.Invalid(to.Key, MessageRef.Of(MessageText.HeaderSameMismatch, to.LabelI18n)) : HiddenReason.Conflict();
                    }
            }
        }

        // 2. 來源端：一致欄位對應的來源欄位被改，而有未取消的下游
        foreach (var e in merged.Where(e => e.ModuleId == source.Id && e.BeforeValues is not null && !e.AfterDeleted))
        {
            var before = RecordValueProcessor.Parse(e.BeforeValues!);
            var after = RecordValueProcessor.Parse(e.AfterValues);
            if (pairs.FirstOrDefault(p => !Same(before.GetValueOrDefault(p.From.Key), after.GetValueOrDefault(p.From.Key))) is not { From: { } changed }) continue;
            var live = await DownstreamHeadersAsync(c, e.RecordId, target, targetLine, targetParent, sourceParent, ct);
            if (live.Count == 0) continue;
            if (!await audience.OfOperator(source, e).SeesAsync(changed, ct)) return HiddenReason.Conflict();
            return ServiceResult.Conflict(
                MessageRef.Of(MessageText.HeaderSameLocked, await messages.ListDownstreamAsync(live, ct), changed.LabelI18n), MessageText.HeaderSameLocked);
        }
        return null;
    }

    /// <summary>目標表頭的上游表頭：表頭追溯欄位指到的，加上明細追溯列所屬的表頭（未刪除、依 Id 去重）。</summary>
    private async Task<List<Record>> UpstreamHeadersAsync(
        Conversion c, Record header, IReadOnlyDictionary<string, JsonElement?> values, Module? targetLine, Field? targetParent, Field? sourceParent,
        CancellationToken ct)
    {
        var found = new Dictionary<long, Record>();
        if (ConversionLedger.NumberOf(values, $"f_{c.Definition.Header.SourceFieldId}") is { } upId
            && await records.GetAsync((long)upId, ct) is { DeleteFlag: false } up && up.ModuleId == c.SourceModuleId) found[up.Id] = up;
        if (c.Definition.Lines is { } lines && targetLine is not null && targetParent is not null && sourceParent is not null)
            foreach (var row in (await records.ListByRefAsync(targetParent.Id, header.Id.ToString(), ct)).Where(r => r.ModuleId == targetLine.Id && !r.DeleteFlag).ToList())
            {
                if (ConversionLedger.NumberOf(RecordValueProcessor.Parse(row.ValuesJson), $"f_{lines.SourceLineFieldId}") is not { } lineId
                    || await records.GetAsync((long)lineId, ct) is not { DeleteFlag: false } line
                    || ConversionLedger.NumberOf(RecordValueProcessor.Parse(line.ValuesJson), sourceParent.Key) is not { } headerId
                    || found.ContainsKey((long)headerId)
                    || await records.GetAsync((long)headerId, ct) is not { DeleteFlag: false } upHeader || upHeader.ModuleId != c.SourceModuleId) continue;
                found[upHeader.Id] = upHeader;
            }
        return found.Values.OrderBy(r => r.Id).ToList();
    }

    /// <summary>來源表頭的未取消目標表頭：表頭追溯指向它的，加上明細追溯指向它明細列的目標明細所屬表頭。</summary>
    private async Task<List<TraceDoc>> DownstreamHeadersAsync(
        Conversion c, long sourceId, Module target, Module? targetLine, Field? targetParent, Field? sourceParent, CancellationToken ct)
    {
        var found = new Dictionary<long, Record>();
        foreach (var r in await records.ListByRefAsync(c.Definition.Header.SourceFieldId, sourceId.ToString(), ct))
            if (!r.DeleteFlag && r.ModuleId == target.Id) found[r.Id] = r;
        if (c.Definition.Lines is { } lines && targetLine is not null && targetParent is not null && sourceParent is not null)
        {
            var sourceLineIds = (await records.ListByRefAsync(sourceParent.Id, sourceId.ToString(), ct)).Where(r => !r.DeleteFlag).Select(r => r.Id.ToString()).ToList();
            var rows = sourceLineIds.Count == 0 ? [] : await records.ListByRefKeysAsync(lines.SourceLineFieldId, sourceLineIds, ct);
            foreach (var row in rows.Where(r => !r.DeleteFlag && r.ModuleId == targetLine.Id).ToList())
                if (ConversionLedger.NumberOf(RecordValueProcessor.Parse(row.ValuesJson), targetParent.Key) is { } h && !found.ContainsKey((long)h)
                    && await records.GetAsync((long)h, ct) is { DeleteFlag: false } header && header.ModuleId == target.Id)
                    found[header.Id] = header;
        }
        return found.Values.OrderBy(r => r.Id)
            .Select(r => new TraceDoc(r, target, target.Workflow?.IsCancelled(RecordValueProcessor.Parse(r.ValuesJson)) == true))
            .Where(d => !d.Cancelled).ToList();
    }

    private static Field? Field(Module m, long id) => m.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Id == id && f.Status == FieldStatus.Active);

    /// <summary>值相等：空值彼此相等；參照比鍵、數字比值、其他比原文。</summary>
    private static bool Same(JsonElement? a, JsonElement? b)
    {
        static bool Empty(JsonElement? v) => v is null || v.Value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined
            || v.Value.ValueKind == JsonValueKind.String && string.IsNullOrEmpty(v.Value.GetString());
        if (Empty(a) || Empty(b)) return Empty(a) && Empty(b);
        var x = a!.Value; var y = b!.Value;
        if (ReferenceHandler.KeyOf(x) is { Length: > 0 } kx && ReferenceHandler.KeyOf(y) is { Length: > 0 } ky) return kx == ky;
        if (x.ValueKind == JsonValueKind.Number && y.ValueKind == JsonValueKind.Number) return x.GetDecimal() == y.GetDecimal();
        return x.GetRawText() == y.GetRawText();
    }
}

/// <summary>
/// 表頭一致欄位的補驗（審查 M1，Order 9，事件之後）：事件、整合事件與系統回寫直接呼叫更新，不經 Order 7 的入口檢查；
/// 有使用者輸入以外的寫入時，以完整日誌（使用者輸入＋其後的回寫，逐筆合併成寫入前→寫入後）再驗一次，規則與錯誤碼相同。
/// </summary>
public sealed class HeaderSameBackstopStage(
    IWriteJournal journal, IConversionRepository conversions, IModuleRepository modules, IRecordRepository records, IUnitOfWork uow,
    TraceMessages messages, ErrorAudience audience)
    : HeaderSameStage(journal, conversions, modules, records, uow, messages, audience)
{
    public override int Order => 9;

    protected override IReadOnlyList<JournalEntry> Entries() =>
        Journal.Entries.Any(e => e.Seq > Journal.InputSeqEnd) ? JournalView.Merge(Journal.Entries) : [];
}

using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Behaviors;
using DynamicModules.Application.Dynamic.RecordService;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Modules;
using DynamicModules.Domain.Repositories.Dynamic;

namespace DynamicModules.Application.Dynamic.EventService;

/// <summary>
/// 事實鎖的後盾（設計 §2 步驟 9、§4.7）：請求開始前就有事實的來源記錄，除狀態欄位與彙總之外的值被改（含公式重算、連帶清空）或被軟刪除，
/// 整筆回滾 409。本次請求才剛記帳的來源不誤擋（以本請求自己加入的事實判斷，不看 OperationId：Idempotency-Key 是客戶端給的，別的請求可以重用）。不依賴每個 handler 都記得擋。
/// </summary>
public class FactBackstopStage(
    IWriteJournal journal, IEventFactRepository facts, IModuleRepository modules, Domain.FieldTypes.FieldTypeRegistry registry, Common.Time.IBusinessTime time,
    IRecordRepository records)
    : IWriteStage
{
    public int Order => 9;

    public async Task<ServiceResult?> RunAsync(CancellationToken ct)
    {
        var candidates = JournalView.Merge(journal.Entries).Where(e => e.Kind == JournalKind.Modified && e.BeforeValues is not null).ToList();
        if (candidates.Count == 0) return null;

        // 明細列自己沒有事實，鎖在表頭上（設計 §4.7）：把明細的表頭 Id 一併拿去查
        var modulesById = new Dictionary<long, Module?>();
        var headerOf = new Dictionary<long, long>();
        foreach (var c in candidates)
        {
            if (!modulesById.TryGetValue(c.ModuleId, out var m)) modulesById[c.ModuleId] = m = await modules.GetByIdAsync(c.ModuleId, includeChildren: true, ct);
            if (m is not null && ModuleRelations.DetailFieldOf(m) is { } parentField
                && RecordValueProcessor.Parse(c.BeforeValues!).TryGetValue(parentField.Key, out var raw)
                && raw is { ValueKind: System.Text.Json.JsonValueKind.Number } n && n.TryGetInt64(out var headerId))
                headerOf[c.RecordId] = headerId;
        }
        var frozen = await facts.ListFrozenBeforeAsync(candidates.Select(c => c.RecordId).Concat(headerOf.Values).Distinct().ToList(), ct);
        IReadOnlySet<string>? userIds = null;
        var amendingHeaders = new Dictionary<long, bool>();
        foreach (var entry in candidates)
        {
            var viaHeader = headerOf.TryGetValue(entry.RecordId, out var header) && frozen.Contains(header);
            if (!frozen.Contains(entry.RecordId) && !viaHeader) continue;
            // 變更狀態中（s2f §4.3）：以請求開始前的狀態判定，項目本身或它的表頭在變更中就不擋（整筆刪除另由 DeleteRecordChecks 擋）
            if (AmendService.AmendGate.IsAmending(modulesById[entry.ModuleId]?.Workflow, RecordValueProcessor.Parse(entry.BeforeValues!))) continue;
            if (viaHeader && await HeaderAmendingAsync(header, candidates, amendingHeaders, modulesById, ct)) continue;
            var message = $"記錄 {entry.RecordId} 已經記帳（產生過連動記錄），這次請求改動了它的內容，已取消";            if (entry.AfterDeleted) return ServiceResult.Conflict(message);
            var module = modulesById[entry.ModuleId];
            if (module is null) continue;
            // 狀態欄位、彙總與履約欄位（s2e §4.4，同彙總由系統寫回）照常可變；公式不在豁免內：已記帳的來源公式保留記帳當時的值（§4.7），不隨彙總重算。
            // 例外是履約衍生公式（s2g4 D-51）：隨履約回寫重算，其餘輸入已由這裡守住
            var derived = Domain.Formulas.FormulaGraph.TraceDerived(module);
            var skip = module.Blocks.SelectMany(b => b.Fields)
                .Where(f => f.Id == module.Workflow?.StatusFieldId || f.Type == FieldType.Rollup || f.Config.TraceTotal is not null || derived.Contains(f.Id))
                .Select(f => f.Key).ToHashSet();
            var before = RecordValueProcessor.Parse(entry.BeforeValues!);
            // 入帳後仍可補的註記欄位（fl1 D-10）：與入口同一份集合；寫入前在取消類狀態的不豁免（D-05 B'，唯讀但非取消類照樣豁免）
            if (module.Workflow?.IsCancelled(before) != true) skip.UnionWith(EventFactLock.AnnotationKeysOf(module));
            var after = RecordValueProcessor.Parse(entry.AfterValues);
            // 隨這次狀態變更才必填的欄位（例：取消原因）同屬狀態變更，與 EventFactLock 用同一個判斷
            if (module.Workflow?.StatusFieldKey is { } status && after.TryGetValue(status, out var nextStatus) && Raw(before, status) != Raw(after, status))
                skip.UnionWith(EventFactLock.RequiredByStatusChange(module, before, new Dictionary<string, System.Text.Json.JsonElement?> { [status] = nextStatus },
                    registry, userIds ??= await modules.ListUserIdsAsync(ct), time.Today));
            if (before.Keys.Union(after.Keys).Where(k => !skip.Contains(k)).Any(k => Raw(before, k) != Raw(after, k)))
                return ServiceResult.Conflict(message);
        }
        return null;
    }

    /// <summary>表頭在這次請求開始前是否在變更狀態：表頭在日誌就看它的寫入前值，否則讀表頭目前的值。</summary>
    private async Task<bool> HeaderAmendingAsync(
        long headerId, List<JournalEntry> candidates, Dictionary<long, bool> cache, Dictionary<long, Module?> modulesById, CancellationToken ct)
    {
        if (cache.TryGetValue(headerId, out var known)) return known;
        string? values;
        long moduleId;
        if (JournalView.Merge(journal.Entries).FirstOrDefault(e => e.RecordId == headerId) is { } inJournal)
            (values, moduleId) = (inJournal.Kind == JournalKind.Added ? null : inJournal.BeforeValues, inJournal.ModuleId);
        else if (await records.GetAsync(headerId, ct) is { } stored)
            (values, moduleId) = (stored.ValuesJson, stored.ModuleId);
        else return cache[headerId] = false;
        if (!modulesById.TryGetValue(moduleId, out var module)) modulesById[moduleId] = module = await modules.GetByIdAsync(moduleId, includeChildren: true, ct);
        return cache[headerId] = values is not null && AmendService.AmendGate.IsAmending(module?.Workflow, RecordValueProcessor.Parse(values));
    }

    private static string? Raw(IReadOnlyDictionary<string, System.Text.Json.JsonElement?> d, string key) =>
        d.TryGetValue(key, out var v) && v is { ValueKind: not System.Text.Json.JsonValueKind.Null } e ? e.GetRawText() : null;
}

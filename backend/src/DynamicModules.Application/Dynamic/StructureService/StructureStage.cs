using System.Globalization;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Behaviors;
using DynamicModules.Application.Common.Localization;
using DynamicModules.Application.Common.Visibility;
using DynamicModules.Application.Dynamic.RecordService;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Domain.Structures;
using DynamicModules.Domain.ValueObjects;

namespace DynamicModules.Application.Dynamic.StructureService;

/// <summary>
/// 結構的生效檢查（s4p2 K-02，s4p 設計 §6.3）：表頭轉成生效狀態（或新增時就是生效）、生效表頭的產出被改、或生效表頭的明細被改時，
/// 把所有生效表頭（不分日期，保守，D-10）當成「產出 → 元件」的邊，加上這一張：有循環 409 StructureCycle，
/// 經過這一張的最長鏈超過 <see cref="StructureGraph.MaxDepth"/> 層 409 StructureTooDeep。草稿不檢查。
/// 資料完整性守衛，系統寫入同樣受限；排在事件之後（事件可能寫入表頭與明細）。
/// 自動轉移（Order 10 與管線外的整批重算）直接呼叫寫入 handler、不經過這個階段，由 <see cref="WorkflowService.Auto.AutoTransitionExecutor"/>
/// 寫完後以同一份 <see cref="EvaluateAsync"/> 檢查（s4p2 修正第一輪）。
/// </summary>
public sealed class StructureStage(
    IWriteJournal journal, StructureCatalog catalog, IRecordRepository records, IRecordGate gate,
    IMessageCatalog messages, RequestLocale locale)
    : IWriteStage
{
    public int Order => 9;

    public Task<ServiceResult?> RunAsync(CancellationToken ct) => EvaluateAsync(JournalView.Merge(journal.Entries), ct);

    /// <summary>對指定的（已合併）日誌項目檢查；寫入階段與自動轉移共用。</summary>
    public async Task<ServiceResult?> EvaluateAsync(IReadOnlyList<JournalEntry> merged, CancellationToken ct)
    {
        var entries = merged.Where(e => !e.AfterDeleted).ToList();
        if (entries.Count == 0) return null;
        var structures = await catalog.ListAsync(ct);
        if (structures.Count == 0) return null;
        var checkedHeaders = new HashSet<(string, long)>();
        foreach (var e in entries)
            foreach (var st in structures)
            {
                long? headerId = null;
                if (e.ModuleId == st.Header.Id)
                {
                    var after = RecordValueProcessor.Parse(e.AfterValues);
                    var before = e.BeforeValues is null || e.BeforeDeleted ? null : RecordValueProcessor.Parse(e.BeforeValues);
                    // 生效中改產出也要檢查（不依賴套件把生效設成唯讀）
                    if (st.IsActive(after) && (before is null || !st.IsActive(before)
                        || ResolvedStructure.RefId(before.GetValueOrDefault(st.Output.Key)) != ResolvedStructure.RefId(after.GetValueOrDefault(st.Output.Key))))
                        headerId = e.RecordId;
                }
                else if (e.ModuleId == st.Lines.Id
                         && ResolvedStructure.RefId(RecordValueProcessor.Parse(e.AfterValues).GetValueOrDefault(st.LinesParent.Key)) is { } parentId
                         && await records.GetAsync(parentId, ct) is { DeleteFlag: false } header && st.IsActive(RecordValueProcessor.Parse(header.ValuesJson)))
                    headerId = parentId;
                if (headerId is not { } id || !checkedHeaders.Add((st.Code, id))) continue;
                if (await CheckAsync(st, id, ct) is { } failed) return failed;
            }
        return null;
    }

    private async Task<ServiceResult?> CheckAsync(ResolvedStructure st, long headerId, CancellationToken ct)
    {
        var edges = await EdgesAsync(st, ct);
        var header = await records.GetAsync(headerId, ct);
        if (header is null || ResolvedStructure.RefId(RecordValueProcessor.Parse(header.ValuesJson).GetValueOrDefault(st.Output.Key)) is not { } output) return null;
        // 這一張的邊用目前（寫入後）的明細，取代圖裡同產出的生效表頭不會造成誤判：多張生效版本的邊取聯集（保守）
        if (!edges.TryGetValue(output, out var own)) edges[output] = own = [];
        foreach (var c in await ComponentsAsync(st, headerId, ct)) own.Add(c);
        var graph = edges.ToDictionary(kv => kv.Key, kv => (IReadOnlyCollection<long>)kv.Value);
        if (StructureGraph.FindCycle(graph, output) is { } cycle)
        {
            var seen = await gate.FindManyForMessageAsync(cycle.ToHashSet(), ct);
            var names = cycle.Select(node => seen.GetValueOrDefault(node)?.Title is { Length: > 0 } title ? title : messages.Get(locale.Current, MessageText.ReferenceOtherRecords));
            return ServiceResult.Conflict(MessageRef.Of(MessageText.StructureCycle, string.Join(" → ", names)), MessageText.StructureCycle);
        }
        if (StructureGraph.Up(graph, output) + StructureGraph.Down(graph, output) > StructureGraph.MaxDepth)
            return ServiceResult.Conflict(MessageRef.Of(MessageText.StructureTooDeep, StructureGraph.MaxDepth), MessageText.StructureTooDeep);
        return null;
    }

    /// <summary>所有生效表頭的「產出 → 元件」邊（未刪除）。</summary>
    private async Task<Dictionary<long, HashSet<long>>> EdgesAsync(ResolvedStructure st, CancellationToken ct)
    {
        var edges = new Dictionary<long, HashSet<long>>();
        var headers = (await records.ListAllByModuleAsync(st.Header.Id, ct)).Where(r => !r.DeleteFlag)
            .Select(r => (r.Id, Values: RecordValueProcessor.Parse(r.ValuesJson))).Where(r => st.IsActive(r.Values)).ToList();
        foreach (var (id, values) in headers)
        {
            if (ResolvedStructure.RefId(values.GetValueOrDefault(st.Output.Key)) is not { } output) continue;
            if (!edges.TryGetValue(output, out var set)) edges[output] = set = [];
            foreach (var c in await ComponentsAsync(st, id, ct)) set.Add(c);
        }
        return edges;
    }

    private async Task<List<long>> ComponentsAsync(ResolvedStructure st, long headerId, CancellationToken ct) =>
        (await records.ListByRefAsync(st.LinesParent.Id, headerId.ToString(CultureInfo.InvariantCulture), ct)).Where(r => !r.DeleteFlag)
            .Select(r => ResolvedStructure.RefId(RecordValueProcessor.Parse(r.ValuesJson).GetValueOrDefault(st.Component.Key))).OfType<long>().ToList();
}

using System.Text.Json;
using DynamicModules.Application.Common.Visibility;
using DynamicModules.Application.Dynamic.ConversionService;
using DynamicModules.Application.Dynamic.RecordService;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Modules;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Domain.ValueObjects;

namespace DynamicModules.Application.Dynamic.TraceService;

/// <summary>下游（或上游）單據：表頭或獨立模組的記錄；明細列一律歸到它的表頭。</summary>
public sealed record TraceDoc(Record Record, Module Module, bool Cancelled);

/// <summary>
/// 追溯關係（s2e 設計 §4.7「下游」的定義）：
/// 1. 轉換的表頭追溯（header.sourceField，欄位在目標表頭、指向來源表頭）；
/// 2. 轉換的整數明細追溯（lines.sourceLineField 不是 lineTrace 時，走 ConversionLedger 既有的表頭 → 明細路徑，T-14）；
/// 3. 任何 lineTrace 欄位（含可手選的），走參照索引；
/// 4. 任何 headerTrace 欄位（指向一般模組的記錄，s3c K-04），同樣走參照索引，被指向的記錄就是上游單據。
/// 一般參照不是追溯。只看直接上下游，不沿鏈。請求範圍：拓撲第一次用到才載入，同一請求共用。
/// </summary>
public sealed class TraceGraph(IConversionRepository conversions, IModuleRepository modules, IRecordRepository records,
    ILedgerRepository ledgers, IEventFactRepository facts, Common.Security.GrantEpoch epoch)
{
    private sealed record HeaderLink(long FieldId, long HolderModuleId, long UpstreamModuleId);
    private sealed record LineLink(long FieldId, long HolderModuleId, string UpstreamLineModuleKey);
    private sealed record IntLineLink(long HeaderFieldId, long HolderHeaderModuleId, string HolderLineModuleKey, long LineFieldId, string UpstreamLineModuleKey);

    private sealed record Topology(
        IReadOnlyList<HeaderLink> Headers, IReadOnlyList<LineLink> Lines, IReadOnlyList<IntLineLink> IntLines);

    private Topology? _topology;
    private readonly Dictionary<long, Module?> _modules = [];
    private int? _seen;

    /// <summary>定義跟著請求換代重讀（#638）。</summary>
    private void Renew()
    {
        if (!epoch.RequestChanged(ref _seen)) return;
        _topology = null;
        _modules.Clear();
    }

    private async Task<Topology> LoadAsync(CancellationToken ct)
    {
        Renew();
        if (_topology is not null) return _topology;
        // 含停用模組：停用模組裡的下游仍存在，漏掉就會 fail-open（審查 M2；轉換的表頭連結本來就不看啟用狀態）
        var all = await modules.ListWithFieldsAsync(ct);
        var byKey = all.ToDictionary(m => m.Key, StringComparer.Ordinal);
        var headers = new List<HeaderLink>();
        var ints = new List<IntLineLink>();
        foreach (var c in await conversions.ListAsync(ct))
        {
            if (c.Definition.Header.SourceFieldId != 0)
                headers.Add(new HeaderLink(c.Definition.Header.SourceFieldId, c.TargetModuleId, c.SourceModuleId));
            if (c.Definition.Lines is not { } l || !byKey.TryGetValue(l.TargetModuleKey, out var targetLine)) continue;
            if (ConversionLedger.IsLineTrace(c, targetLine)) continue;   // lineTrace 由第 3 種涵蓋
            ints.Add(new IntLineLink(c.Definition.Header.SourceFieldId, c.TargetModuleId, l.TargetModuleKey, l.SourceLineFieldId, l.SourceModuleKey));
        }
        var lines = all.SelectMany(m => m.Blocks.SelectMany(b => b.Fields)
                .Where(f => f is { Type: FieldType.Reference, Config.Relation: ReferenceRelation.LineTrace or ReferenceRelation.HeaderTrace }
                            && f.Config.RefTarget is { Kind: ReferenceTarget.ModuleKind })
                .Select(f => new LineLink(f.Id, m.Id, f.Config.RefTarget!.Key)))
            .ToList();
        return _topology = new Topology(headers.DistinctBy(h => h.FieldId).ToList(), lines, ints);
    }

    public async Task<Module?> ModuleAsync(long id, CancellationToken ct)
    {
        Renew();
        if (!_modules.TryGetValue(id, out var m)) _modules[id] = m = await modules.GetByIdAsync(id, includeChildren: true, ct);
        return m;
    }

    /// <summary>
    /// 不必載入拓撲就能判斷「這個模組有沒有持有追溯欄位」：lineTrace 欄位看模組本身；表頭追溯與整數明細追溯看轉換目標。
    /// 回傳持有的追溯欄位 Id（空集合＝沒有）。
    /// </summary>
    public async Task<IReadOnlySet<long>> HeldTraceFieldsAsync(Module module, CancellationToken ct)
    {
        var ids = module.Blocks.SelectMany(b => b.Fields)
            .Where(f => f is { Type: FieldType.Reference, Config.Relation: ReferenceRelation.LineTrace or ReferenceRelation.HeaderTrace }).Select(f => f.Id).ToHashSet();
        var topo = await LoadAsync(ct);
        foreach (var h in topo.Headers.Where(h => h.HolderModuleId == module.Id)) ids.Add(h.FieldId);
        foreach (var i in topo.IntLines.Where(i => i.HolderLineModuleKey == module.Key)) ids.Add(i.LineFieldId);
        return ids;
    }

    /// <summary>
    /// 整數明細追溯欄位指向哪個來源明細模組。欄位沒有參照目標，幾個轉換也可能共用同一個；來源都是同一個模組就沒有歧義。
    /// 不只一個模組時，看這一列的表頭記著從哪些來源表頭轉來，留下對得上的轉換；剩下的不是恰好一個模組就回 null（認不出來），不猜第一個（#597）。
    /// 結果會給讀者看，所以表頭要是讀者看得到的那一份（<paramref name="headerOf"/>，看不到回 null），
    /// 而且判斷用到的追溯欄位有任何一個看不到就回 null：帶出模組等於透露那個欄位有沒有值。
    /// </summary>
    public async Task<string?> UpstreamLineModuleKeyAsync(long lineFieldId, Func<Task<VisibleRecord?>> headerOf, CancellationToken ct)
    {
        var links = (await LoadAsync(ct)).IntLines.Where(i => i.LineFieldId == lineFieldId).ToList();
        if (OnlyModule(links) is { } only) return only;
        if (links.Count == 0 || await headerOf() is not { } header || await ModuleAsync(header.ModuleId, ct) is not { } module) return null;
        var fields = module.Blocks.SelectMany(b => b.Fields).ToDictionary(f => f.Id);
        if (links.Any(i => i.HeaderFieldId != 0 && !(fields.TryGetValue(i.HeaderFieldId, out var field) && header.CanSee(field)))) return null;
        return OnlyModule(links.Where(i => ConversionLedger.NumberOf(header.VisibleValues, $"f_{i.HeaderFieldId}") is not null));
    }

    private static string? OnlyModule(IEnumerable<IntLineLink> links) =>
        links.Select(i => i.UpstreamLineModuleKey).Distinct(StringComparer.Ordinal).ToList() is [var key] ? key : null;

    /// <summary>
    /// 被下游追溯時不能改的參照欄位（s2f 設計 §5 第 3 條）：別的模組以 lineTrace 追溯本明細模組時，下游「由它推得」的來源欄位（derive 的 From），
    /// 以及來源明細是本模組的轉換複製的來源欄位（Lines.Copy 的 From）。只收本模組的參照欄位。
    /// </summary>
    public async Task<IReadOnlySet<long>> LockedLineFieldIdsAsync(Module lineModule, CancellationToken ct)
    {
        var refs = lineModule.Blocks.SelectMany(b => b.Fields).Where(f => f.Type == FieldType.Reference).Select(f => f.Id).ToHashSet();
        if (refs.Count == 0) return refs;
        var from = new HashSet<long>();
        foreach (var m in await modules.ListWithFieldsAsync(ct))
            foreach (var f in m.Blocks.SelectMany(b => b.Fields).Where(f => f is { Type: FieldType.Reference, Config.Relation: ReferenceRelation.LineTrace }
                                                                            && f.Config.RefTarget?.Key == lineModule.Key))
                from.UnionWith((f.Config.Derive ?? []).Select(d => d.From));
        foreach (var c in await conversions.ListAsync(ct))
            if (c.Definition.Lines is { } l && l.SourceModuleKey == lineModule.Key) from.UnionWith(l.Copy.Select(x => x.From));
        from.IntersectWith(refs);
        return from;
    }

    /// <summary>一筆記錄所屬的單據：明細列回表頭，其他回自己。找不到表頭回 null。</summary>
    public async Task<(Record Record, Module Module)?> DocOfAsync(Record record, Module module, CancellationToken ct)
    {
        if (ModuleRelations.DetailFieldOf(module) is not { } parent) return (record, module);
        if (ConversionLedger.NumberOf(RecordValueProcessor.Parse(record.ValuesJson), parent.Key) is not { } headerId) return null;
        if (await records.GetAsync((long)headerId, ct) is not { } header) return null;
        return await ModuleAsync(header.ModuleId, ct) is { } hm ? (header, hm) : null;
    }

    /// <summary>
    /// 直接下游單據（未刪除，含取消類的；依單據 Id 去重、遞增）。<paramref name="record"/> 是表頭或獨立模組時含它所有未刪除的明細列；
    /// 是明細列時只看這一列（刪單一明細列）。
    /// </summary>
    public async Task<IReadOnlyList<TraceDoc>> DownstreamAsync(Record record, Module module, CancellationToken ct)
    {
        var topo = await LoadAsync(ct);
        var found = new List<Record>();
        var detail = ModuleRelations.DetailFieldOf(module);
        var lines = new List<(Record Line, Module LineModule, long HeaderId)>();
        if (detail is null)
        {
            foreach (var h in topo.Headers.Where(h => h.UpstreamModuleId == module.Id))
                found.AddRange(await records.ListByRefAsync(h.FieldId, record.Id.ToString(), ct));
            // 表頭追溯（s3c K-04）：指向本記錄的追溯欄位（lineTrace 的目標一定是明細模組，不會命中這裡）
            foreach (var link in topo.Lines.Where(l => l.UpstreamLineModuleKey == module.Key))
                found.AddRange(await records.ListByRefAsync(link.FieldId, record.Id.ToString(), ct));
            foreach (var (child, parent) in await modules.ListDetailModulesAsync(module.Key, ct))
                foreach (var row in await records.ListByRefAsync(parent.Id, record.Id.ToString(), ct))
                    lines.Add((row, child, record.Id));
        }
        else if (ConversionLedger.NumberOf(RecordValueProcessor.Parse(record.ValuesJson), detail.Key) is { } headerId)
            lines.Add((record, module, (long)headerId));

        foreach (var group in lines.GroupBy(l => l.LineModule.Key))
        {
            var ids = group.Select(l => l.Line.Id.ToString()).ToList();
            foreach (var link in topo.Lines.Where(l => l.UpstreamLineModuleKey == group.Key))
                found.AddRange(await records.ListByRefKeysAsync(link.FieldId, ids, ct));
            foreach (var link in topo.IntLines.Where(l => l.UpstreamLineModuleKey == group.Key))
            {
                if (await ModuleAsync(link.HolderHeaderModuleId, ct) is null) continue;
                var holderLine = await modules.GetByKeyAsync(link.HolderLineModuleKey, includeChildren: true, ct);
                if (holderLine is null || ModuleRelations.DetailFieldOf(holderLine) is not { } holderParent) continue;
                var wanted = group.Select(l => (decimal)l.Line.Id).ToHashSet();
                foreach (var headerId in group.Select(l => l.HeaderId).Distinct())
                    foreach (var target in await records.ListByRefAsync(link.HeaderFieldId, headerId.ToString(), ct))
                    {
                        var rows = await records.ListByRefAsync(holderParent.Id, target.Id.ToString(), ct);
                        if (rows.Any(r => ConversionLedger.NumberOf(RecordValueProcessor.Parse(r.ValuesJson), $"f_{link.LineFieldId}") is { } from
                                          && wanted.Contains(from)))
                            found.Add(target);
                    }
            }
        }
        return await DocsAsync(await WithoutEventLedgerRowsAsync(found.Where(r => r.Id != record.Id), ct), ct);
    }

    /// <summary>
    /// C-15（s2g4，設計 §15.3 D-46）：流水帳模組裡由自動動作建立的記錄（例：來源確認時建的佔用列）不算擋上游的下游——
    /// 它們由同一套自動動作負責收尾（釋放、沖銷），上游取消或刪除時不該被它們擋住。人工建的分錄照舊算。
    /// </summary>
    private async Task<IEnumerable<Record>> WithoutEventLedgerRowsAsync(IEnumerable<Record> found, CancellationToken ct)
    {
        var result = new List<Record>();
        var isLedger = new Dictionary<long, bool>();
        foreach (var r in found)
        {
            if (!isLedger.TryGetValue(r.ModuleId, out var ledger)) isLedger[r.ModuleId] = ledger = await ledgers.IsLedgerModuleAsync(r.ModuleId, ct);
            if (ledger && await facts.FirstByTargetAsync(r.Id, ct) is not null) continue;
            result.Add(r);
        }
        return result;
    }

    /// <summary>
    /// 直接上游表頭（未刪除；依 Id 去重）。看 <paramref name="values"/> 裡本模組持有的追溯欄位；
    /// <paramref name="withRows"/> 時一併看它未刪除的明細列（取消整張單據時）。
    /// </summary>
    public async Task<IReadOnlyList<TraceDoc>> UpstreamAsync(
        Module module, IReadOnlyDictionary<string, JsonElement?> values, long? recordId, bool withRows, CancellationToken ct)
    {
        var topo = await LoadAsync(ct);
        var found = new List<Record>();
        await CollectAsync(module, values);
        if (withRows && recordId is { } id && ModuleRelations.DetailFieldOf(module) is null)
            foreach (var (child, parent) in await modules.ListDetailModulesAsync(module.Key, ct))
                foreach (var row in await records.ListByRefAsync(parent.Id, id.ToString(), ct))
                    await CollectAsync(child, RecordValueProcessor.Parse(row.ValuesJson));
        return await DocsAsync(found, ct);

        async Task CollectAsync(Module m, IReadOnlyDictionary<string, JsonElement?> v)
        {
            foreach (var h in topo.Headers.Where(h => h.HolderModuleId == m.Id))
                if (ConversionLedger.NumberOf(v, $"f_{h.FieldId}") is { } up && await records.GetAsync((long)up, ct) is { DeleteFlag: false } r)
                    found.Add(r);
            var lineFields = topo.Lines.Where(l => l.HolderModuleId == m.Id).Select(l => l.FieldId)
                .Concat(topo.IntLines.Where(i => i.HolderLineModuleKey == m.Key).Select(i => i.LineFieldId)).Distinct();
            foreach (var f in lineFields)
                if (ConversionLedger.NumberOf(v, $"f_{f}") is { } lineId)
                    found.AddRange(await LineHeaderAsync((long)lineId));
        }

        async Task<IEnumerable<Record>> LineHeaderAsync(long lineId)
        {
            if (await records.GetAsync(lineId, ct) is not { } line || await ModuleAsync(line.ModuleId, ct) is not { } lm) return [];
            return await DocOfAsync(line, lm, ct) is { } doc && !doc.Record.DeleteFlag ? [doc.Record] : [];
        }
    }

    /// <summary>上游表頭（單一追溯值）：追溯欄位 <paramref name="fieldId"/> 的值 <paramref name="value"/> 指到的表頭。</summary>
    public async Task<IReadOnlyList<TraceDoc>> UpstreamOfValueAsync(Module holder, long fieldId, decimal value, CancellationToken ct)
    {
        var json = JsonSerializer.SerializeToElement(value);
        var values = new Dictionary<string, JsonElement?> { [$"f_{fieldId}"] = json };
        return await UpstreamAsync(holder, values, null, false, ct);
    }

    private async Task<IReadOnlyList<TraceDoc>> DocsAsync(IEnumerable<Record> found, CancellationToken ct)
    {
        var docs = new Dictionary<long, TraceDoc>();
        foreach (var r in found.DistinctBy(r => r.Id).ToList())
        {
            if (r.DeleteFlag || await ModuleAsync(r.ModuleId, ct) is not { } m) continue;
            if (await DocOfAsync(r, m, ct) is not { } doc || doc.Record.DeleteFlag || docs.ContainsKey(doc.Record.Id)) continue;
            var cancelled = doc.Module.Workflow?.IsCancelled(RecordValueProcessor.Parse(doc.Record.ValuesJson)) == true;
            docs[doc.Record.Id] = new TraceDoc(doc.Record, doc.Module, cancelled);
        }
        return docs.Values.OrderBy(d => d.Record.Id).ToList();
    }
}

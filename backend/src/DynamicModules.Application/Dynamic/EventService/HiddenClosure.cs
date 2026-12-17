using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Formulas;
using DynamicModules.Domain.Modules;
using DynamicModules.Domain.Repositories.Dynamic;

namespace DynamicModules.Application.Dynamic.EventService;

/// <summary>
/// 隱藏欄位的閉包（s3c4 複審必修 A）：從每個模組的起始隱藏欄位出發，一起擴張三種相依到不再增加——
/// 本模組公式（{id}，含停用中的公式）、明細公式引用表頭（{$parent.id}）、彙總（來源參照、加總對象、條件與來源模組的公式閉包）。
/// 事件驗證（EventValidator.HiddenAsync）與事後隱藏的守衛（EventHiddenGuard）共用，兩邊判斷一致。
/// 表頭或彙總來源解析不到時，相依的欄位一律當成隱藏（fail closed）。
/// </summary>
public sealed class HiddenClosure(IModuleRepository modules, Func<Module, CancellationToken, Task<HashSet<long>>> seedOf)
{
    private readonly Dictionary<long, Module> loaded = [];
    private readonly Dictionary<long, HashSet<long>> hidden = [];
    private readonly Dictionary<long, long?> parentOf = [];
    private readonly Dictionary<long, long?> rollupSourceOf = [];   // 彙總欄位 Id → 來源模組 Id；null 是解析不到

    /// <summary><paramref name="module"/> 上算隱藏的欄位 Id。</summary>
    public async Task<HashSet<long>> OfAsync(Module module, CancellationToken ct)
    {
        await AddAsync(module, ct);
        for (var grew = true; grew;)
        {
            grew = false;
            foreach (var m in loaded.Values.ToList())
                grew |= Expand(m);
        }
        return hidden[module.Id];
    }

    private async Task AddAsync(Module m, CancellationToken ct)
    {
        if (loaded.ContainsKey(m.Id)) return;
        loaded[m.Id] = m;
        hidden[m.Id] = await seedOf(m, ct);
        // 表頭：明細公式引用表頭欄位
        if (ModuleRelations.ParentKeyOf(m) is { } parentKey)
        {
            var parent = await modules.GetByKeyAsync(parentKey, includeChildren: true, ct);
            parentOf[m.Id] = parent?.Id;
            if (parent is not null) await AddAsync(parent, ct);
        }
        // 彙總來源模組
        foreach (var f in m.Blocks.SelectMany(b => b.Fields).Where(f => f.Type == FieldType.Rollup))
        {
            Module? source = null;
            if (f.Config.Rollup is { } cfg && await modules.GetByFieldIdAsync(cfg.SourceFieldId, ct) is { } owner)
                source = owner.Id == m.Id ? m : await modules.GetByIdAsync(owner.Id, includeChildren: true, ct);
            rollupSourceOf[f.Id] = source?.Id;
            if (source is not null) await AddAsync(source, ct);
        }
    }

    private bool Expand(Module m)
    {
        var set = hidden[m.Id];
        var grew = false;
        var parentHidden = parentOf.TryGetValue(m.Id, out var parentId) ? parentId is { } p ? hidden[p] : null : [];
        foreach (var f in m.Blocks.SelectMany(b => b.Fields))
        {
            if (set.Contains(f.Id)) continue;
            var hit = f.Type switch
            {
                FieldType.Formula => FormulaGraph.RefsOf(f).Overlaps(set)
                    || FormulaReferences.HasParent(f.Config.Formula) && (parentHidden is null || FormulaGraph.ParentRefsOf(f).Overlaps(parentHidden)),
                FieldType.Rollup => rollupSourceOf[f.Id] is not { } sourceId
                    || ModuleRelations.RollupDependenciesOf(loaded[sourceId], f).Overlaps(hidden[sourceId]),
                _ => false,
            };
            if (hit) grew |= set.Add(f.Id);
        }
        return grew;
    }
}

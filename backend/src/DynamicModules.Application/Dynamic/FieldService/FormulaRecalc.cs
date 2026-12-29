using System.Text.Json;
using DynamicModules.Application.Dynamic.FieldService.Data;
using DynamicModules.Application.Dynamic.RecordService;
using DynamicModules.Application.Dynamic.Rollups;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.FieldTypes;
using DynamicModules.Domain.Formulas;
using DynamicModules.Domain.Modules;
using DynamicModules.Domain.Repositories.Dynamic;

namespace DynamicModules.Application.Dynamic.FieldService;

/// <summary>公式新增或變更後，對模組內每筆未刪除、未固定的記錄重算公式、重建索引並換新 RowVersion；
/// 之後以這個模組為來源的彙總跟著重算（決策 8）。回傳本模組被跳過（已固定）的未刪除記錄數；連帶重算的父模組不計。
/// 有給 modules 時，明細公式引用表頭（s3c K-03）：明細模組逐列讀所屬表頭求值；表頭模組重算後，引用它的明細公式也跟著重算。
/// 新增的欄位（added）是履約衍生公式時，固定的記錄也補算這一個欄位、其他公式不動（s4p D-60）：履約回寫本來就會對它們重算同一類公式，不補會一直空白。</summary>
public static class FormulaRecalc
{
    public static async Task<int> RecalculateAsync(
        Module module, IRecordRepository records, FieldTypeRegistry registry, RollupRecalc rollups, FrozenRecordsLoader loader,
        DateOnly today, CancellationToken ct, Common.Security.FieldLocks locks, IModuleRepository? modules = null, Field? added = null)
    {
        var all = await records.ListAllByModuleAsync(module.Id, ct);
        var frozen = await loader.LoadAsync(module, all, ct);             // 已固定的記錄保留原值（設計 §8.6、§10.4）
        var locked = await locks.FrozenAsync(module, ct);                 // 凍結的貢獻欄位不重算（共用主檔設計 §7）
        var live = all.Where(r => !r.DeleteFlag).ToLookup(frozen.Contains);   // 每列只判定一次
        var preserved = live[true].Count();
        var env = (await rollups.Envs.ForAsync(module, ct)) with { Today = today };
        var header = modules is not null && HasParentFormulas(module) ? await FieldRules.FormulaParentAsync(module, modules, ct) : null;
        var link = header is null ? null : ModuleRelations.DetailFieldOf(module);
        var headers = new Dictionary<long, Dictionary<string, JsonElement?>?>();
        // 固定的記錄只補新增的履約衍生公式；其他公式保留原值
        var keep = added is not null && FormulaGraph.TraceDerived(module).Contains(added.Id)
            ? module.Blocks.SelectMany(b => b.Fields).Where(f => f.Type == FieldType.Formula && f.Id != added.Id).Select(f => f.Id).ToHashSet() : null;
        foreach (var record in keep is null ? live[false] : live[false].Concat(live[true]))
        {
            var values = RecordValueProcessor.Parse(record.ValuesJson);
            var rowEnv = env;
            if (header is not null && link is not null && HeaderIdOf(values.GetValueOrDefault(link.Key)) is { } headerId)
            {
                if (!headers.TryGetValue(headerId, out var headerValues))
                    headers[headerId] = headerValues = await records.GetAsync(headerId, ct) is { } h ? RecordValueProcessor.Parse(h.ValuesJson) : null;
                if (headerValues is not null) rowEnv = env with { Parent = new FormulaParent(header, headerValues) };
            }
            RecordValueProcessor.ApplyFormulas(module, values, rowEnv, locked, keep is not null && frozen.Contains(record) ? keep : null,
                scaleOverrides: await rollups.Scales.FormulaOverridesAsync(module, values, null, ct));
            record.ValuesJson = RecordValueProcessor.Serialize(values);
            record.RowVersion = Guid.NewGuid().ToString();
            await records.ReplaceIndexAsync(record, RecordIndexer.Build(module, values, registry), ct);
        }
        await rollups.RecalculateForSourceModuleAsync(module, today, ct);
        if (modules is not null)
            foreach (var child in await DetailWriter.ReadableDetailModulesAsync(modules, module, ct))
                if (HasParentFormulas(child)) await RecalculateAsync(child, records, registry, rollups, loader, today, ct, locks, modules);
        return preserved;
    }

    private static bool HasParentFormulas(Module module) => module.Blocks.SelectMany(b => b.Fields)
        .Any(f => f is { Type: FieldType.Formula, Status: FieldStatus.Active } && FormulaReferences.HasParent(f.Config.Formula));

    private static long? HeaderIdOf(JsonElement? v) => v switch
    {
        { ValueKind: JsonValueKind.Number } n when n.TryGetInt64(out var id) => id,
        { ValueKind: JsonValueKind.String } s when long.TryParse(s.GetString(), out var id) => id,
        _ => null,
    };
}

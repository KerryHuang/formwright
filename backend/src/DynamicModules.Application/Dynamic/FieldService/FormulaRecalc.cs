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
        var formulas = await FormulaBatch.CreateAsync(module, all, records, rollups, loader, today, ct, locks, modules);
        var live = all.Where(r => !r.DeleteFlag).ToLookup(formulas.IsFrozen);   // 每列只判定一次
        var preserved = live[true].Count();
        // 固定的記錄只補新增的履約衍生公式；其他公式保留原值
        var keep = added is not null && FormulaGraph.TraceDerived(module).Contains(added.Id)
            ? module.Blocks.SelectMany(b => b.Fields).Where(f => f.Type == FieldType.Formula && f.Id != added.Id).Select(f => f.Id).ToHashSet() : null;
        foreach (var record in keep is null ? live[false] : live[false].Concat(live[true]))
        {
            var values = await formulas.EvaluateAsync(record, keep is not null && formulas.IsFrozen(record) ? keep : null, ct);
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

    internal static bool HasParentFormulas(Module module) => module.Blocks.SelectMany(b => b.Fields)
        .Any(f => f is { Type: FieldType.Formula, Status: FieldStatus.Active } && FormulaReferences.HasParent(f.Config.Formula));
}

/// <summary>
/// 一個模組逐筆求公式值的規則：已固定的記錄、凍結的貢獻欄位、表頭公式、小數位。定義變更的整批重算（<see cref="FormulaRecalc"/>）
/// 與還原已刪除的記錄（階段 5 設計 §8.6a）共用這一份，兩邊才會算出一樣的值。
/// </summary>
public sealed class FormulaBatch
{
    private readonly Module _module;
    private readonly IRecordRepository _records;
    private readonly FrozenRecords _frozen;
    private readonly IReadOnlyDictionary<long, Common.Security.FieldLock> _locked;
    private readonly FormulaEnv _env;
    private readonly Module? _header;
    private readonly Field? _link;
    private readonly Dictionary<long, Dictionary<string, JsonElement?>?> _headers = [];
    private readonly IReadOnlyDictionary<long, Dictionary<string, int>?> _scales;

    private FormulaBatch(Module module, IRecordRepository records, IReadOnlyDictionary<long, Dictionary<string, int>?> scales, FrozenRecords frozen,
        IReadOnlyDictionary<long, Common.Security.FieldLock> locked, FormulaEnv env, Module? header)
    {
        (_module, _records, _scales, _frozen, _locked, _env, _header) = (module, records, scales, frozen, locked, env, header);
        _link = header is null ? null : ModuleRelations.DetailFieldOf(module);
    }

    /// <param name="rows">之後要求值的全部記錄（判斷是不是已固定、一次解析小數位）；它們的表頭要已經在資料庫裡、未刪除。</param>
    public static async Task<FormulaBatch> CreateAsync(
        Module module, IReadOnlyCollection<Record> rows, IRecordRepository records, RollupRecalc rollups, FrozenRecordsLoader loader,
        DateOnly today, CancellationToken ct, Common.Security.FieldLocks locks, IModuleRepository? modules)
    {
        var frozen = await loader.LoadAsync(module, rows, ct);   // 已固定的記錄保留原值（設計 §8.6、§10.4）
        var locked = await locks.FrozenAsync(module, ct);        // 凍結的貢獻欄位不重算（共用主檔設計 §7）
        var env = (await rollups.Envs.ForAsync(module, ct)) with { Today = today };
        var header = modules is not null && FormulaRecalc.HasParentFormulas(module) ? await FieldRules.FormulaParentAsync(module, modules, ct) : null;
        var list = rows.ToList();
        var scales = await rollups.Scales.FormulaOverridesAsync(module, list.Select(r =>
        {
            var values = RecordValueProcessor.Parse(r.ValuesJson);
            return new References.ScaleFromResolver.AmountRow(values, null, values);
        }).ToList(), ct);
        return new FormulaBatch(module, records, list.Select((r, i) => (r.Id, Scales: scales[i])).ToDictionary(x => x.Id, x => x.Scales), frozen, locked, env, header);
    }

    public bool IsFrozen(Record record) => _frozen.Contains(record);

    /// <summary>這筆記錄重算公式後的值；<paramref name="keep"/> 的公式保留原值。不寫回記錄。</summary>
    public async Task<Dictionary<string, JsonElement?>> EvaluateAsync(Record record, IReadOnlySet<long>? keep, CancellationToken ct)
    {
        var values = RecordValueProcessor.Parse(record.ValuesJson);
        var env = _env;
        if (_header is not null && _link is not null && HeaderIdOf(values.GetValueOrDefault(_link.Key)) is { } headerId)
        {
            if (!_headers.TryGetValue(headerId, out var headerValues))
                _headers[headerId] = headerValues = await _records.GetAsync(headerId, ct) is { } h ? RecordValueProcessor.Parse(h.ValuesJson) : null;
            if (headerValues is not null) env = _env with { Parent = new FormulaParent(_header, headerValues) };
        }
        RecordValueProcessor.ApplyFormulas(_module, values, env, _locked, keep,
            scaleOverrides: _scales[record.Id]);
        return values;
    }

    private static long? HeaderIdOf(JsonElement? v) => v switch
    {
        { ValueKind: JsonValueKind.Number } n when n.TryGetInt64(out var id) => id,
        { ValueKind: JsonValueKind.String } s when long.TryParse(s.GetString(), out var id) => id,
        _ => null,
    };
}

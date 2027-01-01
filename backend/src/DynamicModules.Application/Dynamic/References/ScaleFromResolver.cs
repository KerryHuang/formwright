using System.Globalization;
using System.Text.Json;
using DynamicModules.Application.Common.Visibility;
using DynamicModules.Application.Dynamic.RecordService;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Lookups;
using DynamicModules.Domain.Modules;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Domain.ValueObjects;

namespace DynamicModules.Application.Dynamic.References;

/// <summary>
/// 位數來源 Config.ScaleFrom（s2g1 C-02）。值與表頭以 Field.Key 為鍵。以系統身分讀（位數不是機密）。
/// </summary>
public class ScaleFromResolver(IModuleRepository modules, IRecordRepository records, Common.RequestLocale locale)
{
    private const int DefaultScale = 2;

    /// <returns>
    /// 要套用的位數、來源欄位的標籤（位數在本列或表頭上時）、來源記錄的 id（經參照取位數時，標題由呼叫端經讀者關卡取）；
    /// 任一層參照或位數欄位空白回 null（不限制）。
    /// </returns>
    public Task<(int Scale, string SourceLabel, long? SourceId)?> ResolveAsync(
        Module module, Field field, IReadOnlyDictionary<string, JsonElement?> row, IReadOnlyDictionary<string, JsonElement?>? header,
        CancellationToken ct, bool describe = true) =>
        ResolveAsync(module, field, row, header, id => records.GetAsync(id, ct), describe, ct);

    private async Task<(int Scale, string SourceLabel, long? SourceId)?> ResolveAsync(
        Module module, Field field, IReadOnlyDictionary<string, JsonElement?> row, IReadOnlyDictionary<string, JsonElement?>? header,
        Func<long, Task<Record?>> read, bool describe, CancellationToken ct)
    {
        if (field.Config.ScaleFrom is not { } from) return null;
        var values = from.Parent ? header : row;
        var label = "";
        long? sourceId = null;
        foreach (var refId in from.Via ?? [])
        {
            if (IdOf(values?.GetValueOrDefault(LookupReader.KeyOfField(refId))) is not { } recordId
                || await read(recordId) is not { DeleteFlag: false } record) return null;
            values = RecordValueProcessor.Parse(record.ValuesJson);
            sourceId = record.Id;
        }
        if (values?.GetValueOrDefault(LookupReader.KeyOfField(from.FieldId)) is not { ValueKind: JsonValueKind.Number } n) return null;
        if (describe && from.Via is not { Count: > 0 })
        {
            var holder = from.Parent ? await ParentOfAsync(module, ct) : module;
            label = holder?.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Id == from.FieldId)?.LabelI18n.Resolve(locale.Current) ?? "";
        }
        return (Clamp(field, n.GetDecimal()), label, sourceId);
    }

    /// <summary>
    /// 這筆各金額欄位的位數（#532，欄位鍵 → 位數）：只列 <paramref name="shownKeys"/> 裡有值、有位數來源且解析得到的；沒有時回 null。
    /// <paramref name="row"/> 是保存值（位數來源欄位讀者看不到也照解，位數不是機密）；明細的表頭沒給時讀保存的表頭。
    /// </summary>
    public async Task<Dictionary<string, int>?> AmountScalesAsync(
        Module module, IReadOnlyDictionary<string, JsonElement?> row, IReadOnlyDictionary<string, JsonElement?>? header,
        IReadOnlyDictionary<string, JsonElement?> shownKeys, CancellationToken ct) =>
        (await AmountScalesAsync(module, [new AmountRow(row, header, shownKeys)], ct))[0];

    /// <summary>要取金額位數的一筆：保存值、明細的表頭（null 表示要讀保存的表頭）、這筆要列的欄位值。</summary>
    public sealed record AmountRow(
        IReadOnlyDictionary<string, JsonElement?> Values, IReadOnlyDictionary<string, JsonElement?>? Header,
        IReadOnlyDictionary<string, JsonElement?> Shown);

    /// <summary>
    /// 同一模組一批記錄的金額位數，結果和 <paramref name="rows"/> 同序。表頭與經參照的記錄都收齊後一次查回，
    /// 查詢數不隨列數增加：清單類的呼叫端用這支，不要逐列呼叫單筆版。
    /// </summary>
    public Task<IReadOnlyList<Dictionary<string, int>?>> AmountScalesAsync(Module module, IReadOnlyList<AmountRow> rows, CancellationToken ct) =>
        ScalesAsync(module, module.Blocks.SelectMany(b => b.Fields).Where(f =>
                f.Status == FieldStatus.Active && f.Config.ScaleFrom is not null && Display.FieldDisplay.IsAmount(f)).ToList(),
            rows, (r, f) => r.Shown.GetValueOrDefault(f.Key) is { ValueKind: JsonValueKind.Number }, ct);

    /// <summary>同上，記錄來自讀者關卡，<paramref name="shown"/> 是第幾筆要列的欄位值；明細的表頭讀保存的。</summary>
    public Task<IReadOnlyList<Dictionary<string, int>?>> VisibleAmountScalesAsync(
        Module module, IReadOnlyList<VisibleRecord> rows, Func<int, IReadOnlyDictionary<string, JsonElement?>> shown, CancellationToken ct) =>
        AmountScalesAsync(module, rows.Select((r, i) => new AmountRow(r.ScaleInputs(module), null, shown(i))).ToList(), ct);

    /// <summary>每一列、<paramref name="wanted"/> 的欄位各自的位數；沒有任何一欄解析得到的列是 null。</summary>
    private async Task<IReadOnlyList<Dictionary<string, int>?>> ScalesAsync(
        Module module, IReadOnlyList<Field> fields, IReadOnlyList<AmountRow> rows, Func<AmountRow, Field, bool> wanted, CancellationToken ct)
    {
        var result = new Dictionary<string, int>?[rows.Count];
        if (fields.Count == 0) return result;
        var headers = await StoredHeadersAsync(module, rows
            .Where(r => r.Header is null && fields.Any(f => f.Config.ScaleFrom!.Parent && wanted(r, f)))
            .Select(r => HeaderIdOf(module, r.Values)).OfType<long>().Distinct().ToList(), ct);
        var cells = rows.SelectMany((row, i) =>
        {
            var header = row.Header ?? (HeaderIdOf(module, row.Values) is { } headerId ? headers.GetValueOrDefault(headerId) : null);
            return fields.Where(f => wanted(row, f)).Select(f => (Row: i, Field: f, row.Values, Header: header));
        }).ToList();
        var read = await ReferencedAsync(module, cells.Select(c => (c.Field.Config.ScaleFrom!, c.Values, c.Header)).ToList(), rows.Count == 1, ct);
        foreach (var (i, field, values, header) in cells)
            if (await ResolveAsync(module, field, values, header, read, describe: false, ct) is { } resolved)
                (result[i] ??= [])[field.Key] = resolved.Scale;
        return result;
    }

    /// <summary>
    /// 位數來源沿途經過的記錄（#594）：照參照的層次一層一層收齊，同一個目標模組一次查回。
    /// 只有一列時照舊逐筆走追蹤查詢（次數只看欄位數）：寫入途中拿得到同一個交易內還沒存的值。
    /// </summary>
    private async Task<Func<long, Task<Record?>>> ReferencedAsync(
        Module module, IReadOnlyList<(ScaleFromConfig From, IReadOnlyDictionary<string, JsonElement?> Values, IReadOnlyDictionary<string, JsonElement?>? Header)> cells,
        bool single, CancellationToken ct)
    {
        var loaded = new Dictionary<long, Record?>();
        if (single) return async id => loaded.TryGetValue(id, out var known) ? known : loaded[id] = await records.GetAsync(id, ct);
        var targets = new Dictionary<string, Module?>(StringComparer.Ordinal);
        var parent = cells.Any(c => c.From is { Parent: true, Via.Count: > 0 }) ? await ParentOfAsync(module, ct) : null;
        var level = cells.Select(c => (c.From, Holder: c.From.Parent ? parent : module, Values: c.From.Parent ? c.Header : c.Values)).ToList();
        for (var depth = 0; level.Count > 0; depth++)
        {
            var steps = new List<(ScaleFromConfig From, Module Target, long Id)>();
            foreach (var (from, holder, values) in level)
            {
                if (from.Via is not { } via || depth >= via.Count || IdOf(values?.GetValueOrDefault(LookupReader.KeyOfField(via[depth]))) is not { } id
                    || holder?.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Id == via[depth])?.Config.RefTarget is not { Kind: ReferenceTarget.ModuleKind, Key: var key })
                    continue;
                if (!targets.TryGetValue(key, out var target)) targets[key] = target = await modules.GetByKeyAsync(key, includeChildren: true, ct);
                if (target is not null) steps.Add((from, target, id));
            }
            foreach (var group in steps.Where(s => !loaded.ContainsKey(s.Id)).GroupBy(s => s.Target.Id))
            {
                var ids = group.Select(s => s.Id).Distinct().ToList();
                foreach (var id in ids) loaded[id] = null;
                foreach (var record in await records.ListByIdsAsync(group.Key, ids, ct)) loaded[record.Id] = record;
            }
            level = steps.Where(s => loaded[s.Id] is not null).Select(s => (s.From, Holder: (Module?)s.Target,
                Values: (IReadOnlyDictionary<string, JsonElement?>?)RecordValueProcessor.Parse(loaded[s.Id]!.ValuesJson))).ToList();
        }
        return id => Task.FromResult(loaded.GetValueOrDefault(id));
    }

    /// <summary>記錄回應附上金額位數（#532）。</summary>
    public async Task<RecordService.Data.DynamicRecordResponse> WithAmountScalesAsync(
        Module module, Record record, RecordService.Data.DynamicRecordResponse response,
        IReadOnlyDictionary<string, JsonElement?>? header, CancellationToken ct) =>
        await AmountScalesAsync(module, RecordValueProcessor.Parse(record.ValuesJson), header, response.Values, ct) is { } scales
            ? response with { AmountScales = scales }
            : response;

    /// <summary>一批記錄的回應附上金額位數，順序不變；查詢數不隨筆數成長（#594）。<paramref name="headerOf"/> 給明細列所屬表頭的值，沒給就讀保存的表頭。</summary>
    public async Task<List<RecordService.Data.DynamicRecordResponse>> WithAmountScalesAsync(
        Module module, IReadOnlyList<Record> rows, IReadOnlyList<RecordService.Data.DynamicRecordResponse> responses,
        Func<Record, IReadOnlyDictionary<string, JsonElement?>>? headerOf, CancellationToken ct)
    {
        var found = await AmountScalesAsync(module, rows.Select((r, i) =>
            new AmountRow(RecordValueProcessor.Parse(r.ValuesJson), headerOf?.Invoke(r), responses[i].Values)).ToList(), ct);
        return responses.Select((r, i) => found[i] is { } scales ? r with { AmountScales = scales } : r).ToList();
    }

    public static int Clamp(Field field, decimal scale) => (int)Math.Clamp(decimal.Truncate(scale), 0, field.Config.Scale ?? DefaultScale);

    /// <summary>公式（不含擋下模式）要取位的欄位：欄位鍵 → 位數。位數只依參照與整數欄位，可以在公式求值前解析。</summary>
    public async Task<Dictionary<string, int>?> FormulaOverridesAsync(
        Module module, IReadOnlyDictionary<string, JsonElement?> row, IReadOnlyDictionary<string, JsonElement?>? header, CancellationToken ct) =>
        (await FormulaOverridesAsync(module, [new AmountRow(row, header, row)], ct))[0];

    /// <summary>同上，一批記錄一次解析（公式整批重算），結果和 <paramref name="rows"/> 同序；查詢數不隨列數增加（#594）。</summary>
    public Task<IReadOnlyList<Dictionary<string, int>?>> FormulaOverridesAsync(Module module, IReadOnlyList<AmountRow> rows, CancellationToken ct) =>
        ScalesAsync(module, module.Blocks.SelectMany(b => b.Fields).Where(f =>
            f is { Type: FieldType.Formula, Status: FieldStatus.Active, Config.ScaleFrom.Reject: false }).ToList(), rows, (_, _) => true, ct);

    /// <summary>值超過位數時取位；不是數字或不超過原樣回傳。</summary>
    public static JsonElement Round(JsonElement value, int scale) =>
        value.ValueKind == JsonValueKind.Number && Exceeds(value, scale)
            ? JsonSerializer.SerializeToElement(Math.Round(value.GetDecimal(), scale, MidpointRounding.AwayFromZero))
            : value;

    public static bool Exceeds(JsonElement? value, int scale) =>
        value is { ValueKind: JsonValueKind.Number } n && Math.Round(n.GetDecimal(), scale) != n.GetDecimal();

    private async Task<Module?> ParentOfAsync(Module module, CancellationToken ct) =>
        ModuleRelations.DetailFieldOf(module)?.Config.RefTarget?.Key is { } key
            ? await modules.GetByKeyAsync(key, includeChildren: true, ct)
            : null;

    private static long? HeaderIdOf(Module module, IReadOnlyDictionary<string, JsonElement?> row) =>
        ModuleRelations.DetailFieldOf(module) is { } parent ? IdOf(row.GetValueOrDefault(parent.Key)) : null;

    private static long? IdOf(JsonElement? value) =>
        long.TryParse(LookupMatch.KeyOf(value), NumberStyles.None, CultureInfo.InvariantCulture, out var id) ? id : null;

    private async Task<Dictionary<long, IReadOnlyDictionary<string, JsonElement?>>> StoredHeadersAsync(
        Module module, IReadOnlyList<long> ids, CancellationToken ct)
    {
        IReadOnlyList<Record> found = ids.Count switch
        {
            0 => [],
            // 單筆走追蹤查詢：寫入回應拿得到同一個交易內的表頭
            1 => await records.GetAsync(ids[0], ct) is { } one ? [one] : [],
            _ => await ParentOfAsync(module, ct) is { } parent ? await records.ListByIdsAsync(parent.Id, ids, ct) : [],
        };
        return found.ToDictionary(r => r.Id, r => (IReadOnlyDictionary<string, JsonElement?>)RecordValueProcessor.Parse(r.ValuesJson));
    }
}

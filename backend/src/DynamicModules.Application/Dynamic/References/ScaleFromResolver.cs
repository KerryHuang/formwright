using System.Globalization;
using System.Text.Json;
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

    /// <returns>要套用的位數、來源名稱與來源記錄（經參照取位數時；顯示名稱前要由呼叫端確認讀得到）；任一層參照或位數欄位空白回 null（不限制）。</returns>
    public async Task<(int Scale, string SourceTitle, long? SourceId)?> ResolveAsync(
        Module module, Field field, IReadOnlyDictionary<string, JsonElement?> row, IReadOnlyDictionary<string, JsonElement?>? header,
        CancellationToken ct, bool describe = true)
    {
        if (field.Config.ScaleFrom is not { } from) return null;
        var values = from.Parent ? header : row;
        var title = "";
        long? sourceId = null;
        foreach (var refId in from.Via ?? [])
        {
            if (!long.TryParse(LookupMatch.KeyOf(values?.GetValueOrDefault(LookupReader.KeyOfField(refId))),
                    NumberStyles.None, CultureInfo.InvariantCulture, out var recordId)
                || await records.GetAsync(recordId, ct) is not { DeleteFlag: false } record) return null;
            values = RecordValueProcessor.Parse(record.ValuesJson);
            title = record.Title;
            sourceId = record.Id;
        }
        if (values?.GetValueOrDefault(LookupReader.KeyOfField(from.FieldId)) is not { ValueKind: JsonValueKind.Number } n) return null;
        if (describe && from.Via is not { Count: > 0 })
        {
            var holder = from.Parent ? await ParentOfAsync(module, ct) : module;
            title = holder?.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Id == from.FieldId)?.LabelI18n.Resolve(locale.Current) ?? "";
        }
        return (Clamp(field, n.GetDecimal()), title, sourceId);
    }

    /// <summary>
    /// 這筆各金額欄位的位數（#532，欄位鍵 → 位數）：只列 <paramref name="shownKeys"/> 裡有值、有位數來源且解析得到的；沒有時回 null。
    /// <paramref name="row"/> 是保存值（位數來源欄位讀者看不到也照解，位數不是機密）；明細的表頭沒給時讀保存的表頭。
    /// </summary>
    public async Task<Dictionary<string, int>?> AmountScalesAsync(
        Module module, IReadOnlyDictionary<string, JsonElement?> row, IReadOnlyDictionary<string, JsonElement?>? header,
        IReadOnlyDictionary<string, JsonElement?> shownKeys, CancellationToken ct)
    {
        Dictionary<string, int>? result = null;
        foreach (var field in module.Blocks.SelectMany(b => b.Fields).Where(f =>
                     f.Status == FieldStatus.Active && f.Config.ScaleFrom is not null && Display.FieldDisplay.IsAmount(f)))
        {
            if (shownKeys.GetValueOrDefault(field.Key) is not { ValueKind: JsonValueKind.Number }) continue;
            if (header is null && field.Config.ScaleFrom!.Parent) header = await StoredHeaderAsync(module, row, ct);
            if (await ResolveAsync(module, field, row, header, ct, describe: false) is { } resolved)
                (result ??= [])[field.Key] = resolved.Scale;
        }
        return result;
    }

    /// <summary>記錄回應附上金額位數（#532）。</summary>
    public async Task<RecordService.Data.DynamicRecordResponse> WithAmountScalesAsync(
        Module module, Record record, RecordService.Data.DynamicRecordResponse response,
        IReadOnlyDictionary<string, JsonElement?>? header, CancellationToken ct) =>
        await AmountScalesAsync(module, RecordValueProcessor.Parse(record.ValuesJson), header, response.Values, ct) is { } scales
            ? response with { AmountScales = scales }
            : response;

    public static int Clamp(Field field, decimal scale) => (int)Math.Clamp(decimal.Truncate(scale), 0, field.Config.Scale ?? DefaultScale);

    /// <summary>公式（不含擋下模式）要取位的欄位：欄位鍵 → 位數。位數只依參照與整數欄位，可以在公式求值前解析。</summary>
    public async Task<Dictionary<string, int>?> FormulaOverridesAsync(
        Module module, IReadOnlyDictionary<string, JsonElement?> row, IReadOnlyDictionary<string, JsonElement?>? header, CancellationToken ct)
    {
        Dictionary<string, int>? result = null;
        foreach (var field in module.Blocks.SelectMany(b => b.Fields).Where(f =>
                     f is { Type: FieldType.Formula, Status: FieldStatus.Active, Config.ScaleFrom.Reject: false }))
        {
            var values = header;
            if (values is null && field.Config.ScaleFrom!.Parent) values = await StoredHeaderAsync(module, row, ct);
            if (await ResolveAsync(module, field, row, values, ct) is { } resolved)
                (result ??= [])[field.Key] = resolved.Scale;
        }
        return result;
    }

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

    private async Task<IReadOnlyDictionary<string, JsonElement?>?> StoredHeaderAsync(
        Module module, IReadOnlyDictionary<string, JsonElement?> row, CancellationToken ct) =>
        ModuleRelations.DetailFieldOf(module) is { } parent
        && long.TryParse(LookupMatch.KeyOf(row.GetValueOrDefault(parent.Key)), NumberStyles.None, CultureInfo.InvariantCulture, out var id)
        && await records.GetAsync(id, ct) is { } record
            ? RecordValueProcessor.Parse(record.ValuesJson)
            : null;
}

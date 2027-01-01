using System.Text.Json;
using DynamicModules.Application.Dynamic.RecordService;
using DynamicModules.Application.Dynamic.RecordService.Data;
using DynamicModules.Domain.Entities.Dynamic;

namespace DynamicModules.Application.Dynamic.References;

/// <summary>記錄回應附上金額位數（#532）。位數由 <see cref="ScaleFromResolver"/> 算，只列回應裡看得到、有值的金額欄位。</summary>
public class AmountScaleResponses(ScaleFromResolver scales)
{
    public async Task<DynamicRecordResponse> WithAsync(
        Module module, Record record, DynamicRecordResponse response, IReadOnlyDictionary<string, JsonElement?>? header, CancellationToken ct) =>
        await scales.AmountScalesAsync(module, RecordValueProcessor.Parse(record.ValuesJson), header, response.Values, ct) is { } found
            ? response with { AmountScales = found }
            : response;

    /// <summary>同上，一批記錄，順序不變；查詢數不隨筆數成長（#594）。<paramref name="headerOf"/> 給明細列所屬表頭的值，沒給就讀保存的表頭。</summary>
    public async Task<List<DynamicRecordResponse>> WithAsync(
        Module module, IReadOnlyList<Record> rows, IReadOnlyList<DynamicRecordResponse> responses,
        Func<Record, IReadOnlyDictionary<string, JsonElement?>>? headerOf, CancellationToken ct)
    {
        var found = await scales.AmountScalesAsync(module, rows.Select((r, i) =>
            new ScaleFromResolver.AmountRow(RecordValueProcessor.Parse(r.ValuesJson), headerOf?.Invoke(r), responses[i].Values)).ToList(), ct);
        return responses.Select((r, i) => found[i] is { } one ? r with { AmountScales = one } : r).ToList();
    }
}

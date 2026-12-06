using System.Globalization;
using System.Text.Json;
using DynamicModules.Application.Dynamic.AllocationService;
using DynamicModules.Application.Dynamic.RecordService.Commands.UpdateRecord;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.FieldTypes.Handlers;
using DynamicModules.Domain.Modules;
using DynamicModules.Domain.Repositories.Dynamic;
using MediatR;

namespace DynamicModules.Application.Dynamic.RecordService;

/// <summary>
/// 存檔時自動分配（s2g5 §10.4）：餘額帳宣告了 <see cref="LedgerFill"/> 的子表，在明細列這次沒送任何子表列、資料庫也沒有列時，
/// 以操作者身分呼叫依序建議（沿用它的授權，看不到就不填；事件的系統身分不帶進建議查詢），把建議轉成子表列；之後照一般子表列驗證、彙總。
/// 建議只填得到的部分，不夠或不填的交給過帳時的分配檢查。
/// </summary>
public class SubLineAutoFill(ILedgerRepository ledgers, IModuleRepository modules, IRecordRepository records, ISender sender,
    Common.Security.ISystemIdentity system)
{
    private List<(string BalanceKey, LedgerFill Fill)>? _fills;

    private async Task<List<(string BalanceKey, LedgerFill Fill)>> FillsAsync(CancellationToken ct)
    {
        if (_fills is not null) return _fills;
        var list = new List<(string, LedgerFill)>();
        foreach (var l in await ledgers.ListAsync(ct))
            if (l.Definition.Balance?.Suggest?.Fill is { Count: > 0 } fills
                && await modules.GetByIdAsync(l.ModuleId, includeChildren: false, ct) is { } balance)
                list.AddRange(fills.Select(f => (balance.Key, f)));
        return _fills = list;
    }

    /// <param name="subModules">明細列可寫入的子表模組。</param>
    /// <param name="header">表頭這次存檔後的值（伺服器內部用，不依欄位權限過濾）；null 時只看明細列。</param>
    public async Task<Dictionary<string, List<DetailRowInput>>?> AddAsync(
        Module line, IReadOnlyList<Module> subModules, Record? lineRecord, IReadOnlyDictionary<string, JsonElement?> lineValues,
        Dictionary<string, List<DetailRowInput>>? subRows, Func<Task<IReadOnlyDictionary<string, JsonElement?>>>? header, CancellationToken ct)
    {
        var fills = await FillsAsync(ct);
        if (fills.Count == 0) return subRows;
        IReadOnlyDictionary<string, JsonElement?>? headerValues = null;
        Module? headerModule = null;
        foreach (var sub in subModules)
        {
            if (subRows?.ContainsKey(sub.Key) == true) continue;
            var subFields = sub.Blocks.SelectMany(b => b.Fields).Where(f => f.Status == FieldStatus.Active).ToDictionary(f => f.Id);
            var (balanceKey, fill) = fills.FirstOrDefault(x => subFields.ContainsKey(x.Fill.DimFieldId) && subFields.ContainsKey(x.Fill.QtyFieldId));
            if (fill is null) continue;
            if (lineRecord is not null && ModuleRelations.DetailFieldOf(sub) is { } link
                && (await records.ListByRefAsync(link.Id, lineRecord.Id.ToString(CultureInfo.InvariantCulture), ct)).Count > 0)
                continue;

            if (header is not null && headerValues is null)
            {
                headerValues = await header();
                headerModule = ModuleRelations.ParentKeyOf(line) is { } key ? await modules.GetByKeyAsync(key, includeChildren: true, ct) : null;
            }
            var lineFields = line.Blocks.SelectMany(b => b.Fields).ToDictionary(f => f.Id);
            var headerFields = headerModule?.Blocks.SelectMany(b => b.Fields).ToDictionary(f => f.Id) ?? [];
            JsonElement? ValueOf(long id) =>
                lineFields.TryGetValue(id, out var lf) ? lineValues.GetValueOrDefault(lf.Key)
                : headerFields.TryGetValue(id, out var hf) ? headerValues?.GetValueOrDefault(hf.Key) : null;

            if (!fill.When.All(w => ValueOf(w.FieldId) is { } v && Same(v, w.EqualsValue))) continue;
            if (ValueOf(fill.NeedFieldId) is not { ValueKind: JsonValueKind.Number } raw || !raw.TryGetDecimal(out var need)) continue;
            if (fill.Negate) need = -need;
            if (need <= 0) continue;
            var dims = fill.Dims.Select(id => ValueOf(id) is { } v && ReferenceHandler.KeyOf(v) is { } k
                && long.TryParse(k, CultureInfo.InvariantCulture, out var dimId) ? dimId : (long?)null).ToList();
            if (dims.Any(d => d is null)) continue;

            // 事件效果在系統身分下寫入時，建議查詢仍以原操作者授權（D-128，最終審查 F權2）：看不到就不填
            Common.ServiceResult result;
            using (system.Suspend())
                result = await sender.Send(new GetSuggestionRequest(balanceKey, dims, need), ct);
            if (!result.IsSuccess || result.Data is not SuggestionResponse suggestion) continue;
            var rows = suggestion.Rows.Where(r => r.Qty > 0).Select(r =>
            {
                var values = new Dictionary<string, JsonElement?>
                {
                    [subFields[fill.QtyFieldId].Key] = JsonSerializer.SerializeToElement(fill.Negate ? -r.Qty : r.Qty)
                };
                if (r.Dim is { } dim) values[subFields[fill.DimFieldId].Key] = JsonSerializer.SerializeToElement(dim.Id);
                return new DetailRowInput(null, values, null);
            }).ToList();
            if (rows.Count == 0) continue;
            subRows ??= [];
            subRows[sub.Key] = rows;
        }
        return subRows;
    }

    private static bool Same(JsonElement value, JsonElement expected) => expected.ValueKind switch
    {
        JsonValueKind.True or JsonValueKind.False => value.ValueKind is JsonValueKind.True or JsonValueKind.False && value.GetBoolean() == expected.GetBoolean(),
        JsonValueKind.String => value.ValueKind == JsonValueKind.String && value.GetString() == expected.GetString(),
        _ => false
    };
}

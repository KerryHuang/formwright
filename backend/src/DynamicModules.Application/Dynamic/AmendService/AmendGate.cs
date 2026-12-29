using System.Text.Json;
using DynamicModules.Domain.Entities.Dynamic;

namespace DynamicModules.Application.Dynamic.AmendService;

/// <summary>
/// 「這筆記錄是否在變更狀態」的唯一判斷（s2f 設計 §4.3）：事實鎖的各讀取點都經它豁免。
/// 呼叫端一律傳<b>請求開始前</b>的值（保存值），所以進入變更的那次請求仍照事實鎖檢查、離開變更的那次照變更中處理。
/// </summary>
public static class AmendGate
{
    public static bool IsAmending(Workflow? wf, IReadOnlyDictionary<string, JsonElement?>? values) =>
        wf is not null && values is not null && wf.IsAmendingState(wf.StateOf(values) ?? wf.InitialOptionId);

    /// <summary>
    /// 進入變更時表頭內容有沒有被改（s2f 設計 §4.2：進入變更不能同時改內容）的唯一判斷：狀態欄位與系統算的欄位（公式、彙總、追溯合計）不算；
    /// 值以值比較（字串比字串、數字比 decimal；已存的 JSON 會跳脫非 ASCII，不能比原文），沒有值與 null 相同。
    /// 使用者請求（UpdateRecordHandler 的提早檢查）與整個請求的寫入日誌（<see cref="AmendmentRecorder"/>）都用它。
    /// </summary>
    public static bool HeaderEdited(Module module, IReadOnlyDictionary<string, JsonElement?> before, IReadOnlyDictionary<string, JsonElement?> after)
    {
        var skip = module.Blocks.SelectMany(b => b.Fields)
            .Where(f => f.Id == module.Workflow?.StatusFieldId || f.Type is FieldType.Formula or FieldType.Rollup || f.Config.TraceTotal is not null)
            .Select(f => f.Key).ToHashSet();
        return before.Keys.Union(after.Keys).Where(k => !skip.Contains(k))
            .Any(k => !Same(before.GetValueOrDefault(k), after.GetValueOrDefault(k)));
    }

    /// <summary>單一欄位值的比較（同 <see cref="HeaderEdited"/>）；簽核中撤回提示（ApprovalGate）也用它。</summary>
    internal static bool Same(JsonElement? a, JsonElement? b)
    {
        var x = a is { ValueKind: not (JsonValueKind.Null or JsonValueKind.Undefined) } ? a : null;
        var y = b is { ValueKind: not (JsonValueKind.Null or JsonValueKind.Undefined) } ? b : null;
        if (x is null || y is null) return x is null && y is null;
        return (x.Value.ValueKind, y.Value.ValueKind) switch
        {
            (JsonValueKind.String, JsonValueKind.String) => x.Value.GetString() == y.Value.GetString(),
            // 超出 decimal 範圍的輸入（如 1e30）比不了就算不同，不丟例外（保存值都過了數字驗證）
            (JsonValueKind.Number, JsonValueKind.Number) => x.Value.TryGetDecimal(out var dx) && y.Value.TryGetDecimal(out var dy) && dx == dy,
            (JsonValueKind.Array, JsonValueKind.Array) => Domain.FieldTypes.JsonContent.SameArray(x.Value, y.Value),
            _ => x.Value.GetRawText() == y.Value.GetRawText(),
        };
    }
}

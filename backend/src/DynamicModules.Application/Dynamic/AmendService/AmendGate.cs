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
}

using DynamicModules.Application.Common;
using DynamicModules.Domain.Entities.Dynamic;

namespace DynamicModules.Application.Dynamic.EventService.Amend;

/// <summary>
/// 事件 amend 宣告的語意規則（s2f 設計 §6.1）的唯一實作：套件匯入、開啟預覽（AppPackageValidator，以代號換成暫時 Id）
/// 與設計器保存、建立事件（EventValidator，資料庫 Id）共用，違反時回第一個錯誤的訊息。
/// </summary>
public static class AmendRules
{
    /// <param name="target">目標模組的狀態機；沒有狀態機時 null（updateWhen 必然不合法）。</param>
    /// <param name="effectSets">效果 set 的目標欄位 Id → 是否是 $row 追溯。</param>
    /// <param name="cancelFieldOfEach">歸零取消依據的欄位是不是屬於 each 來源明細的數字欄位（設計器用資料庫欄位、套件用 <see cref="CancelFieldOfEach"/>）。</param>
    /// <param name="labelOf">set 錯誤訊息裡的欄位名稱。</param>
    public static MessageRef? FirstError(
        Workflow? target, IReadOnlyCollection<long> updateWhen, IReadOnlyCollection<long> setFieldIds,
        IReadOnlyDictionary<long, bool> effectSets, EventAmendCancel? cancel, Func<long, bool> cancelFieldOfEach, Func<long, object> labelOf)
    {
        if (target is null || updateWhen.Any(id => target.States.FirstOrDefault(s => s.OptionId == id) is not { ReadOnly: false, Cancelled: false }))
            return MessageRef.Of(MessageText.EventAmendUpdateWhen);
        if (SetError(setFieldIds, effectSets, target.StatusFieldId, labelOf) is { } set) return set;
        if (cancel is not null)
        {
            if (!cancelFieldOfEach(cancel.FieldId)) return MessageRef.Of(MessageText.EventAmendCancelField);
            if (!target.IsCancelledState(cancel.ToState) || updateWhen.Any(s => target.Find(s, cancel.ToState) is null))
                return MessageRef.Of(MessageText.EventAmendCancelTo);
        }
        return null;
    }

    /// <summary>要重新套用的欄位都要在效果的 set 裡，且不是追溯或狀態欄位；看不到目標模組時（<paramref name="statusFieldId"/> 是 null）只比 set。</summary>
    public static MessageRef? SetError(IReadOnlyCollection<long> setFieldIds, IReadOnlyDictionary<long, bool> effectSets, long? statusFieldId, Func<long, object> labelOf)
    {
        foreach (var id in setFieldIds)
            if (!effectSets.TryGetValue(id, out var row) || row || id == statusFieldId)
                return MessageRef.Of(MessageText.EventAmendSet, labelOf(id));
        return null;
    }

    /// <summary>
    /// 套件代號版的「屬於 each 來源明細」：欄位代號要是「&lt;each&gt;.&lt;欄位&gt;」（夥伴符號同樣先比前綴）；
    /// <paramref name="localNumeric"/> 回該欄位在本套件裡是不是數字欄位，each 不在本套件（夥伴符號）時回 null，型別交安裝時的 EventValidator 驗。
    /// </summary>
    public static bool CancelFieldOfEach(string field, string each, Func<string, bool?> localNumeric) =>
        field.StartsWith(each + ".", StringComparison.Ordinal) && (localNumeric(field[(each.Length + 1)..]) ?? true);

    public static bool IsNumeric(FieldType t) => t is FieldType.Integer or FieldType.Decimal or FieldType.Currency or FieldType.Percent;
}

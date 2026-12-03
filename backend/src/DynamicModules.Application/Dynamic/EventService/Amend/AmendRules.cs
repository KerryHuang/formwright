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
    /// <param name="cancelFieldNumeric">歸零取消依據的欄位是不是來源明細的數字欄位；判斷不了（例：別的積木包）回 true，交安裝時再驗。</param>
    /// <param name="labelOf">set 錯誤訊息裡的欄位名稱。</param>
    public static MessageRef? FirstError(
        Workflow? target, IReadOnlyCollection<long> updateWhen, IReadOnlyCollection<long> setFieldIds,
        IReadOnlyDictionary<long, bool> effectSets, EventAmendCancel? cancel, Func<long, bool> cancelFieldNumeric, Func<long, object> labelOf)
    {
        if (target is null || updateWhen.Any(id => target.States.FirstOrDefault(s => s.OptionId == id) is not { ReadOnly: false, Cancelled: false }))
            return MessageRef.Of(MessageText.EventAmendUpdateWhen);
        foreach (var id in setFieldIds)
            if (!effectSets.TryGetValue(id, out var row) || row || id == target.StatusFieldId)
                return MessageRef.Of(MessageText.EventAmendSet, labelOf(id));
        if (cancel is not null)
        {
            if (!cancelFieldNumeric(cancel.FieldId)) return MessageRef.Of(MessageText.EventAmendCancelField);
            if (!target.IsCancelledState(cancel.ToState) || updateWhen.Any(s => target.Find(s, cancel.ToState) is null))
                return MessageRef.Of(MessageText.EventAmendCancelTo);
        }
        return null;
    }

    public static bool IsNumeric(FieldType t) => t is FieldType.Integer or FieldType.Decimal or FieldType.Currency or FieldType.Percent;
}

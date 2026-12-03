namespace DynamicModules.Domain.Amendments;

/// <summary>再確認時對一個既有目標的處理。</summary>
public enum AmendAction
{
    None,
    Update,
    Cancel,
    NotifyChange,
    NotifyReopen,
}

/// <summary>事件變更調和的判斷（s2f 設計 §6.3 第 1～4 條，依序判斷）。</summary>
public static class AmendDecision
{
    /// <param name="lineChanged">來源列在這次變更的差異裡（修改）。</param>
    /// <param name="targetGoneOrCancelled">目標已刪除或在取消類狀態。</param>
    /// <param name="lineQtyAfter">來源列變更後 <c>cancelWhenZero</c> 欄位的值；沒宣告或沒有值為 null。</param>
    /// <param name="hasCancelWhenZero">事件宣告了 <c>cancelWhenZero</c>。</param>
    /// <param name="targetInUpdateWhen">目標目前的狀態在 <c>updateWhen</c> 裡。</param>
    /// <param name="targetUntouched">目標上 <c>set</c> 的欄位都等於以變更前來源列算出的值。</param>
    public static AmendAction Decide(bool lineChanged, bool targetGoneOrCancelled, decimal? lineQtyAfter, bool hasCancelWhenZero,
        bool targetInUpdateWhen, bool targetUntouched)
    {
        if (!lineChanged) return AmendAction.None;
        if (targetGoneOrCancelled) return lineQtyAfter > 0 ? AmendAction.NotifyReopen : AmendAction.None;
        if (hasCancelWhenZero && lineQtyAfter == 0) return targetInUpdateWhen ? AmendAction.Cancel : AmendAction.NotifyChange;
        return targetInUpdateWhen && targetUntouched ? AmendAction.Update : AmendAction.NotifyChange;
    }
}

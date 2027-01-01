using DynamicModules.Application.Dynamic.RecordService;

namespace DynamicModules.Application.Common.Visibility;

/// <summary>
/// 擋下的原因依賴讀者看不到的資料時的通用結果（vg1 設計 §5.4）：狀態碼、訊息、錯誤代碼、參數與欄位鍵一起通用化，
/// 所以一律重新建立，不從原本的結果改。
/// </summary>
public static class HiddenReason
{
    public static ServiceResult Conflict() => ServiceResult.Conflict(MessageRef.Of(MessageText.RecordReadOnly));

    /// <summary>欄位值不合規定、但讀者看不到那個欄位（#637）：400，掛在整筆、不說是哪一欄。</summary>
    public static ServiceResult Invalid() => ServiceResult.Invalid(RecordValueProcessor.RecordErrorKey, MessageRef.Of(MessageText.RefParentMismatchHidden));
}

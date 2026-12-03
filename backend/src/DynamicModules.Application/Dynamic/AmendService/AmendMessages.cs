using DynamicModules.Application.Common;
using DynamicModules.Domain.Entities.Dynamic;

namespace DynamicModules.Application.Dynamic.AmendService;

/// <summary>變更狀態的錯誤結果（s2f 設計 §9.4）；錯誤碼＝MessageText 鍵名。</summary>
public static class AmendMessages
{
    public static ServiceResult AlreadyOpen() =>
        ServiceResult.Conflict(MessageRef.Of(MessageText.AmendAlreadyOpen), MessageText.AmendAlreadyOpen);

    /// <param name="eventNames">事件名稱（多語文字；定義已不存在時是 key 字串）。</param>
    public static ServiceResult NotSupported(IEnumerable<object> eventNames) =>
        ServiceResult.Conflict(MessageRef.Of(MessageText.AmendNotSupported,
                new MessageJoin(MessageText.ListSeparator, eventNames.Select(n => MessageRef.Of(MessageText.AmendEventName, n)).ToList())),
            MessageText.AmendNotSupported);

    public static ServiceResult ReasonRequired(string statusKey) =>
        ServiceResult.Invalid(statusKey, MessageRef.Of(MessageText.AmendReasonRequired), MessageText.AmendReasonRequired);

    public static ServiceResult ReasonTooLong(string statusKey) =>
        ServiceResult.Invalid(statusKey, MessageRef.Of(MessageText.AmendReasonTooLong, RecordAmendment.MaxReasonLength), MessageText.AmendReasonTooLong);

    public static ServiceResult Missing() =>
        ServiceResult.Conflict(MessageRef.Of(MessageText.AmendmentMissing), MessageText.AmendmentMissing);

    public static ServiceResult EditWithTransition() =>
        ServiceResult.Invalid(RecordService.RecordValueProcessor.RecordErrorKey, MessageRef.Of(MessageText.AmendEditWithTransition),
            MessageText.AmendEditWithTransition);
}

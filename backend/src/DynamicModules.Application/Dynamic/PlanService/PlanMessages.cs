using DynamicModules.Application.Common;
using DynamicModules.Domain.ValueObjects;

namespace DynamicModules.Application.Dynamic.PlanService;

/// <summary>計畫的使用者訊息（s4p 設計 §12.4）；參數只放模組、應用程式、整合、使用者、設定的名稱與筆數，不放記錄的值。</summary>
public static class PlanMessages
{
    public static ServiceResult Forbidden(IReadOnlyList<PlanNeed> missing) =>
        ServiceResult.Forbidden(ForbiddenText(missing), MessageText.PlanForbidden);

    public static MessageRef ForbiddenText(IReadOnlyList<PlanNeed> missing) => MessageRef.Of(MessageText.PlanForbidden,
        (object)missing.Select(m => MessageRef.Of(MessageText.PlanNeed, m.Module, MessageRef.Of(m.Action))).ToArray());

    public static ServiceResult Unavailable(object name) => Coded(MessageText.PlanUnavailable, name);
    public static ServiceResult PartnerOutdated(I18nText partner) => Coded(MessageText.PlanPartnerOutdated, partner);
    public static ServiceResult IndexIncomplete(I18nText module) => Coded(MessageText.PlanIndexIncomplete, module);
    public static ServiceResult AmountOverflow(I18nText module) => Coded(MessageText.PlanAmountOverflow, module);
    public static ServiceResult SourceOutdated(I18nText module, object owner) => Coded(MessageText.PlanSourceOutdated, module, owner);
    public static ServiceResult Immutable() => Coded(MessageText.PlanRunImmutable);
    public static ServiceResult TooManyWrites(int outputs, int max) =>
        Coded(MessageText.PlanTooManyWrites, outputs, max, MessageRef.Of(MessageText.PlanWriteLimitSetting));

    private static ServiceResult Coded(string key, params object[] args) => ServiceResult.Conflict(MessageRef.Of(key, args), key);
}

/// <summary>缺的一項權限：哪個模組、哪個動作（<see cref="MessageText.PlanActionRead"/> 等固定三種）。</summary>
public sealed record PlanNeed(I18nText Module, string Action);

/// <summary>哪個模組的產出存不進去（回應的 params）；排程的失敗原因只取它，不取驗證訊息。</summary>
public sealed record PlanRejectedOutput(I18nText Module);

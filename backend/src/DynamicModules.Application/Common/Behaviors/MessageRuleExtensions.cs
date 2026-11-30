using DynamicModules.Domain.ValueObjects;
using FluentValidation;
using FluentValidation.Results;

namespace DynamicModules.Application.Common.Behaviors;

public static class MessageRuleExtensions
{
    /// <summary>驗證訊息走 <see cref="MessageText"/>：WithMessage 給繁中（FluentValidation 本身的結果不變），state 帶鍵讓 <see cref="ValidationBehavior{TReq,TRes}"/> 依語系解析。</summary>
    public static IRuleBuilderOptions<T, TProperty> WithText<T, TProperty>(
        this IRuleBuilderOptions<T, TProperty> rule, string key, params object[] args) =>
        rule.WithMessage(MessageText.Get(null, key, args)).WithState(_ => MessageRef.Of(key, args));

    /// <summary>自訂規則（<c>Custom</c>／<c>CustomAsync</c>）用的失敗，與 <see cref="WithText"/> 同一套：訊息給繁中，state 帶鍵依語系解析。</summary>
    public static ValidationFailure TextFailure(string propertyPath, string key, params object[] args) =>
        new(propertyPath, MessageText.Get(null, key, args)) { CustomState = MessageRef.Of(key, args) };

    /// <summary>自訂規則已經有 <see cref="MessageRef"/>（例如必填語系檢查）時的失敗，同 <see cref="TextFailure"/>。</summary>
    public static ValidationFailure RefFailure(string propertyPath, MessageRef message) =>
        new(propertyPath, message.Resolve(I18nText.FallbackLocale)) { CustomState = message };

    /// <summary>
    /// 驗證失敗轉成欄位錯誤：用 <see cref="WithText"/> 的規則帶字串表的鍵（依請求語系解析），其餘照舊是字面值。
    /// <paramref name="keyOf"/> 把屬性名稱換成錯誤鍵（null 時就用屬性名稱）。
    /// </summary>
    public static Dictionary<string, MessageRef[]> ToMessageRefs(
        this IEnumerable<ValidationFailure> failures, Func<string, string>? keyOf = null) =>
        failures.GroupBy(f => keyOf?.Invoke(f.PropertyName) ?? f.PropertyName)
            .ToDictionary(g => g.Key, g => g.DistinctBy(f => f.ErrorMessage)
                .Select(f => f.CustomState as MessageRef ?? MessageRef.Literal(f.ErrorMessage)).ToArray());
}

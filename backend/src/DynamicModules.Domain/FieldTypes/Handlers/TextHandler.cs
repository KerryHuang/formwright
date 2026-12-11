using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using DynamicModules.Domain.Entities.Dynamic;

namespace DynamicModules.Domain.FieldTypes.Handlers;

public sealed class TextHandler : IFieldTypeHandler
{
    public FieldType Type => FieldType.Text;

    public IReadOnlyList<FilterOperator> Operators => HandlerHelpers.TextOperators;

    public IReadOnlyList<IndexValue> ToIndex(JsonElement value, Field field) =>
        HandlerHelpers.SingleText(value);

    public FieldValueResult Normalize(JsonElement? input, Field field, FieldTypeContext ctx) =>
        CheckPattern(HandlerHelpers.NormalizeText(input, field.Config.MaxLength ?? 255), field, ctx);

    /// <summary>
    /// 格式樣式（s3c K-10）：只在記錄寫入時、值是新的或改過的才檢查（政策調嚴不溯及既有資料）；和請求前的值相同就放行，
    /// 沖銷鏡像（<see cref="FieldTypeContext.CheckPattern"/> 為 false）也放行。
    /// </summary>
    private static FieldValueResult CheckPattern(FieldValueResult result, Field field, FieldTypeContext ctx)
    {
        if (!result.IsValid || result.Value is not { } value || field.Config.Pattern is not { Length: > 0 } pattern
            || !ctx.EnforceWriteLimits || !ctx.CheckPattern) return result;
        var text = value.GetString()!;
        if (ctx.PreviousValue is { ValueKind: JsonValueKind.String } prev && prev.GetString()?.Trim() == text) return result;
        return Domain.Text.TextPattern.IsMatch(pattern, text) ? result : FieldValueResult.Fail(FieldErrors.PatternMismatch, field.LabelI18n);
    }
}

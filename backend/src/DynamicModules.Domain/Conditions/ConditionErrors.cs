namespace DynamicModules.Domain.Conditions;

/// <summary>條件解析失敗的原因：訊息鍵（四語在 Application 的字串表）與繁中範本（string.Format 參數）。</summary>
public sealed record ConditionMessage(string Key, string Zh);

public static class ConditionErrors
{
    public static readonly ConditionMessage
        Malformed = new("ConditionMalformed", "篩選條件格式錯誤"),
        TooDeep = new("ConditionTooDeep", "篩選條件最多 {0} 層"),
        TooMany = new("ConditionTooMany", "篩選條件最多 {0} 個"),
        FieldRefInList = new("ConditionFieldRefInList", "列表篩選不支援 fieldRef"),
        FieldMissing = new("ConditionFieldMissing", "欄位 {0} 不存在或未啟用"),
        FieldNotFilterable = new("ConditionFieldNotFilterable", "欄位 {0} 未開放篩選"),
        OperatorUnsupported = new("ConditionOperatorUnsupported", "欄位 {0} 不支援運算子 {1}"),
        ValueInvalid = new("ConditionValueInvalid", "欄位 {0} 的條件值格式錯誤"),
        FieldRefTypeMismatch = new("ConditionFieldRefTypeMismatch", "欄位 {0} 的 fieldRef 型別不符");
}

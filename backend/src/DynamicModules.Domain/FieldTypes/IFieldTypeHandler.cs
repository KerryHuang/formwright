using System.Text.Json;
using DynamicModules.Domain.Entities.Dynamic;

namespace DynamicModules.Domain.FieldTypes;

public interface IFieldTypeHandler
{
    FieldType Type { get; }

    /// <summary>此型別可用的篩選運算子（順序即 shared/filter-operators.json 的順序）。</summary>
    IReadOnlyList<FilterOperator> Operators { get; }

    /// <summary>依欄位設定決定的運算子；預設同 Operators，公式依結果型別覆寫。</summary>
    IReadOnlyList<FilterOperator> OperatorsFor(Field field) => Operators;

    /// <summary>把已正規化的非 null 值投影成索引列；不索引的型別回空清單。</summary>
    IReadOnlyList<IndexValue> ToIndex(JsonElement value, Field field);

    /// <summary>輸入 null 或 JSON null 一律回 Ok(null)；必填檢查不在這裡。</summary>
    FieldValueResult Normalize(JsonElement? input, Field field, FieldTypeContext ctx);
}

/// <summary>Error 是 <see cref="FieldErrors"/> 的訊息鍵，ErrorArgs 是文字裡的參數（如字數上限）；文字由 Application 依語系產生。</summary>
public sealed record FieldValueResult(bool IsValid, JsonElement? Value, string? Error, object[]? ErrorArgs = null)
{
    public static FieldValueResult Ok(JsonElement? value) => new(true, value, null);
    public static FieldValueResult Fail(string error, params object[] args) => new(false, null, error, args.Length == 0 ? null : args);
}

public sealed record FieldTypeContext(
    IReadOnlySet<long> ActiveOptionIds,
    IReadOnlySet<long> AllOptionIds,
    IReadOnlyDictionary<long, int> OptionSequence,
    JsonElement? PreviousValue,
    IReadOnlySet<string> UserIds,
    IReadOnlySet<string>? ValidRefKeys = null,
    bool EnforceWriteLimits = true)
{
    /// <summary>文字樣式（s3c K-10）要不要檢查：沖銷鏡像過來的值視同未變動，不檢查。只在 <see cref="EnforceWriteLimits"/> 時有作用。</summary>
    public bool CheckPattern { get; init; } = true;
}

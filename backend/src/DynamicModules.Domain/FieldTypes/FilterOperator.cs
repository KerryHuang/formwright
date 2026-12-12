namespace DynamicModules.Domain.FieldTypes;

/// <summary>篩選運算子；JSON 名稱是 camelCase（例如 notIn、withinNextDays）。BeforeToday 是嚴格早於業務日，不帶值。</summary>
public enum FilterOperator
{
    Eq, Ne, In, NotIn, Gt, Gte, Lt, Lte, Between, Contains, StartsWith,
    WithinNextDays, WithinLastDays, IsEmpty, IsNotEmpty, BeforeToday,

    /// <summary>使用者欄位「是我」（不帶值）：只在清單、檢視、報表篩選，依讀者改寫成 in（HRM 設計 §8.5，H-09）。</summary>
    IsMe,

    /// <summary>使用者欄位「帳號啟用中」（布林值）：只在清單、檢視、報表篩選，依執行當下的帳號狀態改寫成 in（H-09）。</summary>
    UserActive
}
